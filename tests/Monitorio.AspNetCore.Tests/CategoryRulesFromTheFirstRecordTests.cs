using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Monitorio.AspNetCore.Tests;

/// <summary>
/// The category rules of the ASP.NET Core package apply to the first record a host logs, also one
/// logged during startup before anything else asked the container for the client.
/// </summary>
public class CategoryRulesFromTheFirstRecordTests
{
    internal const string IgnoredCategory = "Microsoft.AspNetCore.Diagnostics.ExceptionHandlerMiddleware";

    [Fact]
    public async Task OnAWebApplicationTheFirstRecordFollowsTheCategoryRules()
    {
        var loggers = new List<string?>();
        var builder = WebApplication.CreateBuilder();
        builder.UseMonitorio(o => Configure(o, loggers));
        await using var app = builder.Build();

        LogFirstRecords(app.Services);

        Assert.True(app.Services.GetRequiredService<MonitorioClient>().Flush(TimeSpan.FromSeconds(5)));
        Assert.Equal(new[] { "MyApp.Startup" }, Snapshot(loggers));
    }

    [Fact]
    public void OnAGenericHostTheFirstRecordFollowsTheCategoryRules()
    {
        var loggers = new List<string?>();
        using var host = Host.CreateDefaultBuilder()
            .ConfigureWebHost(web => web.UseTestServerless())
            .UseMonitorio(o => Configure(o, loggers), configureAspNetCore: null)
            .Build();

        LogFirstRecords(host.Services);

        Assert.True(host.Services.GetRequiredService<MonitorioClient>().Flush(TimeSpan.FromSeconds(5)));
        Assert.Equal(new[] { "MyApp.Startup" }, Snapshot(loggers));
    }

    internal static void Configure(MonitorioOptions options, List<string?> loggers)
    {
        options.IngestKey = "0123456789abcdef0123456789abcdef";
        options.IngestUrl = "http://127.0.0.1:9";
        options.CaptureUnhandledExceptions = false;
        options.BeforeSend = ev =>
        {
            lock (loggers)
            {
                loggers.Add(ev.Logger);
            }

            return null;
        };
    }

    internal static List<string?> Snapshot(List<string?> loggers)
    {
        lock (loggers)
        {
            return loggers.ToList();
        }
    }

    // The first records of the host: nothing has resolved the client before them.
    private static void LogFirstRecords(IServiceProvider services)
    {
        var factory = services.GetRequiredService<ILoggerFactory>();
        factory.CreateLogger(IgnoredCategory).LogError(new InvalidOperationException("handled by the middleware"), "Unhandled exception");
        factory.CreateLogger("MyApp.Startup").LogError(new InvalidOperationException("startup failed"), "Startup failed");
    }
}

internal static class ServerlessWebHostExtensions
{
    /// <summary>A web host that is built but never started: the tests only log through it.</summary>
    public static IWebHostBuilder UseTestServerless(this IWebHostBuilder web) =>
        web.Configure(_ => { });
}
