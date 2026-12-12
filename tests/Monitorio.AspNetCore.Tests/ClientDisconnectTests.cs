using System.Net;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Monitorio.AspNetCore.Tests;

/// <summary>A client that goes away is not an application error.</summary>
public class ClientDisconnectTests
{
    [Fact]
    public async Task AClientThatResetsTheConnectionDuringAnUploadIsNotReported()
    {
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failedWith = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var app = await KestrelTestApp.StartAsync(
            configureApp: web =>
            {
                web.MapPost("/upload", async (HttpContext ctx) =>
                {
                    ctx.Response.OnCompleted(() =>
                    {
                        completed.TrySetResult();
                        return Task.CompletedTask;
                    });
                    var buffer = new byte[8192];
                    long total = 0;
                    try
                    {
                        int read;
                        while ((read = await ctx.Request.Body.ReadAsync(buffer)) > 0)
                        {
                            total += read;
                            reading.TrySetResult();
                        }
                    }
                    catch (Exception ex)
                    {
                        failedWith.TrySetResult(ex);
                        throw;
                    }

                    return Results.Text("uploaded=" + total);
                });
                web.MapGet("/disk", string () => throw new IOException("disk full"));
            });

        using (var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
        {
            await socket.ConnectAsync(IPAddress.Loopback, app.BaseAddress.Port);
            await socket.SendAsync(Encoding.ASCII.GetBytes(
                "POST /upload HTTP/1.1\r\nHost: localhost\r\nContent-Type: application/octet-stream\r\n"
                + "Content-Length: 100000\r\n\r\npartial-body"));
            await reading.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Linger 0 makes Close send a reset instead of an orderly shutdown.
            socket.LingerState = new LingerOption(true, 0);
            socket.Close();
        }

        var thrown = await failedWith.Task.WaitAsync(TimeSpan.FromSeconds(5));
        // A reset arrives as ConnectionResetException (an IOException). Depending on timing the
        // server may report the lost client in one of its other forms; none of them is an event.
        Assert.True(
            thrown is IOException or OperationCanceledException or BadHttpRequestException,
            $"unexpected {thrown.GetType().FullName}");
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // An IOException of the application's own, on a live connection, is still reported.
        using var response = await app.Http.GetAsync("/disk");
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);

        var envelope = Assert.Single(app.Harness.Envelopes());
        Assert.Equal("GET /disk", envelope.Event.GetProperty("transaction").GetString());
        Assert.Equal("disk full", Assert.Single(envelope.Exceptions.EnumerateArray()).GetProperty("value").GetString());
    }

    [Theory]
    [InlineData("drain-failed")]
    [InlineData("drain-aborted")]
    [InlineData("reset")]
    public async Task WhatTheServerLogsAboutALostConnectionIsNotReported(string entry)
    {
        // After a reset in the middle of a read, Kestrel can fail to drain what is left of the body.
        // It logs that at Error, after the request is over, so no exception filter sees it. It
        // happens only some of the time, so this test writes the same log entries itself.
        await using var app = await KestrelTestApp.StartAsync(
            configureApp: web =>
            {
                web.MapGet("/log/{entry}", (string entry, ILoggerFactory loggers) =>
                {
                    var kestrel = loggers.CreateLogger("Microsoft.AspNetCore.Server.Kestrel");
                    switch (entry)
                    {
                        case "drain-failed":
                            // .NET 10 and later.
                            kestrel.LogError(
                                new EventId(67, "RequestBodyDrainBodyReaderInvalidState"),
                                BodyReaderInvalidState(),
                                "Connection id \"{ConnectionId}\", Request id \"{TraceIdentifier}\": automatic draining of the request body failed because the body reader is in an invalid state.",
                                "0HTEST",
                                "0HTEST:00000001");
                            break;
                        case "drain-aborted":
                            // .NET 8 and 9 report the same failure as an aborted connection.
                            kestrel.LogError(
                                new EventId(13, "ApplicationError"),
                                new ConnectionAbortedException("The connection was aborted by the application.", BodyReaderInvalidState()),
                                "Connection id \"{ConnectionId}\", Request id \"{TraceIdentifier}\": An unhandled exception was thrown by the application.",
                                "0HTEST",
                                "0HTEST:00000001");
                            break;
                        case "reset":
                            kestrel.LogError(
                                new ConnectionResetException("Connection reset by peer"),
                                "Connection id \"{ConnectionId}\" reset.",
                                "0HTEST");
                            break;
                        default:
                            // An InvalidOperationException from any other place is still an error.
                            kestrel.LogError(
                                new EventId(13, "ApplicationError"),
                                Thrown(new InvalidOperationException("Reading is already in progress.")),
                                "Connection id \"{ConnectionId}\", Request id \"{TraceIdentifier}\": An unhandled exception was thrown by the application.",
                                "0HTEST",
                                "0HTEST:00000001");
                            break;
                    }

                    return "logged";
                });
            });

        using var lost = await app.Http.GetAsync("/log/" + entry);
        Assert.Equal(HttpStatusCode.OK, lost.StatusCode);
        Assert.Empty(app.Harness.Envelopes());

        using var other = await app.Http.GetAsync("/log/other");
        Assert.Equal(HttpStatusCode.OK, other.StatusCode);
        var envelope = Assert.Single(app.Harness.Envelopes());
        Assert.Equal(
            "Reading is already in progress.",
            Assert.Single(envelope.Exceptions.EnumerateArray()).GetProperty("value").GetString());
    }

    // The exception Kestrel logs when it cannot drain a request body, with the stack trace it has there.
    private static InvalidOperationException BodyReaderInvalidState() =>
        (InvalidOperationException)ExceptionDispatchInfo.SetRemoteStackTrace(
            new InvalidOperationException("Reading is already in progress."),
            "   at Microsoft.AspNetCore.Server.Kestrel.Core.Internal.Http.Http1ContentLengthMessageBody.TryReadInternal(ReadResult& readResult)"
            + Environment.NewLine
            + "   at Microsoft.AspNetCore.Server.Kestrel.Core.Internal.Http.Http1MessageBody.OnConsumeAsync()"
            + Environment.NewLine);

    private static T Thrown<T>(T exception)
        where T : Exception
    {
        try
        {
            throw exception;
        }
        catch (T caught)
        {
            return caught;
        }
    }
}
