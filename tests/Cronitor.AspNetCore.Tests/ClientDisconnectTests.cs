using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Cronitor.AspNetCore.Tests;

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
}
