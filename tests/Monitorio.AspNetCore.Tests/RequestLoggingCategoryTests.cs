using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Monitorio.AspNetCore.Tests;

/// <summary>
/// Serilog's request logging (<c>app.UseSerilogRequestLogging()</c>) writes one completion line per
/// request under the category <c>Serilog.AspNetCore.RequestLoggingMiddleware</c>: at Error with the
/// exception when the request failed, and at Error without one for a 5xx response. It then lets the
/// exception continue. These tests write the same entries through <c>ILogger</c>, which is how they
/// reach Monitor.io when Serilog forwards to the logging providers.
/// </summary>
public class RequestLoggingCategoryTests
{
    private const string RequestLoggingCategory = "Serilog.AspNetCore.RequestLoggingMiddleware";
    private const string CompletionTemplate =
        "HTTP {RequestMethod} {RequestPath} responded {StatusCode} in {Elapsed:0.0000} ms";

    [Fact]
    public async Task AnExceptionLoggedByRequestLoggingIsReportedOnceAsUnhandled()
    {
        await using var app = await StartWithRequestLoggingAsync();

        using var response = await app.Http.GetAsync("/boom");

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        var envelope = Assert.Single(app.Harness.Envelopes());
        var exception = Assert.Single(envelope.Exceptions.EnumerateArray());
        Assert.Equal("handler failed", exception.GetProperty("value").GetString());
        Assert.Equal("AspNetCore.UnhandledException", exception.GetProperty("mechanism").GetProperty("type").GetString());
        Assert.False(exception.GetProperty("mechanism").GetProperty("handled").GetBoolean());
        Assert.Equal("GET /boom", envelope.Event.GetProperty("transaction").GetString());
        Assert.False(envelope.Event.TryGetProperty("logentry", out _));

        // The completion line is still useful as a breadcrumb of the failed request.
        Assert.Contains(
            envelope.Event.GetProperty("breadcrumbs").GetProperty("values").EnumerateArray(),
            crumb => crumb.GetProperty("message").GetString() == "HTTP GET /boom responded 500 in 1.5000 ms");
    }

    [Fact]
    public async Task AServerErrorStatusLoggedByRequestLoggingIsNotAnEvent()
    {
        await using var app = await StartWithRequestLoggingAsync();

        using var response = await app.Http.GetAsync("/status500");

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Empty(app.Harness.Envelopes());
    }

    [Fact]
    public async Task AnErrorTheApplicationLogsItselfIsStillAnEvent()
    {
        await using var app = await StartWithRequestLoggingAsync();

        using var response = await app.Http.GetAsync("/logged");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var envelope = Assert.Single(app.Harness.Envelopes());
        Assert.Equal("Shop.Orders", envelope.Event.GetProperty("logger").GetString());
        Assert.Equal("Order 7 failed", envelope.Event.GetProperty("logentry").GetProperty("formatted").GetString());
    }

    private static Task<KestrelTestApp> StartWithRequestLoggingAsync() =>
        KestrelTestApp.StartAsync(
            configureApp: web =>
            {
                // What Serilog.AspNetCore's RequestLoggingMiddleware does, written with ILogger.
                web.Use(async (ctx, next) =>
                {
                    var logger = ctx.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(RequestLoggingCategory);
                    try
                    {
                        await next();
                    }
                    catch (Exception ex)
                    {
                        logger.LogError(ex, CompletionTemplate, ctx.Request.Method, ctx.Request.Path.Value, 500, 1.5);
                        throw;
                    }

                    if (ctx.Response.StatusCode > 499)
                    {
                        logger.LogError(CompletionTemplate, ctx.Request.Method, ctx.Request.Path.Value, ctx.Response.StatusCode, 1.5);
                    }
                    else
                    {
                        logger.LogInformation(CompletionTemplate, ctx.Request.Method, ctx.Request.Path.Value, ctx.Response.StatusCode, 1.5);
                    }
                });
                web.MapGet("/boom", string () => throw new InvalidOperationException("handler failed"));
                web.MapGet("/status500", () => Results.StatusCode(500));
                web.MapGet("/logged", (ILoggerFactory loggers) =>
                {
                    loggers.CreateLogger("Shop.Orders").LogError("Order {OrderId} failed", 7);
                    return "logged";
                });
            });
}
