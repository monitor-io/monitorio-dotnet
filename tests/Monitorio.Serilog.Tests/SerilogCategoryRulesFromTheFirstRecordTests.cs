using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Serilog;

namespace Monitorio.Serilog.Tests;

/// <summary>
/// The category rules of the ASP.NET Core package apply in the Serilog sink from the first record
/// of a host, also one logged during startup before anything else asked for the client.
/// </summary>
public class SerilogCategoryRulesFromTheFirstRecordTests
{
    private const string IgnoredCategory = "Microsoft.AspNetCore.Diagnostics.ExceptionHandlerMiddleware";

    [Fact]
    public async Task WithTheClientOfTheContainerTheFirstSerilogRecordFollowsTheCategoryRules()
    {
        var loggers = new List<string?>();
        var builder = WebApplication.CreateBuilder();
        builder.UseMonitorio(o => Configure(o, loggers));
        await using var app = builder.Build();
        var client = app.Services.GetRequiredService<MonitorioClient>();
        using var serilog = new LoggerConfiguration().WriteTo.Monitorio(client).CreateLogger();

        LogFirstRecords(serilog);

        Assert.True(client.Flush(TimeSpan.FromSeconds(5)));
        Assert.Equal(new[] { "MyApp.Startup" }, Snapshot(loggers));
    }

    [Fact]
    public async Task WithAnAppSuppliedClientOnAWebApplicationTheFirstSerilogRecordFollowsTheCategoryRules()
    {
        var loggers = new List<string?>();
        var options = new MonitorioOptions();
        Configure(options, loggers);
        using var client = new MonitorioClient(options);
        using var serilog = new LoggerConfiguration().WriteTo.Monitorio(client).CreateLogger();
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddMonitorio(client);
        builder.Services.AddMonitorioAspNetCore();
        await using var app = builder.Build();

        LogFirstRecords(serilog);

        Assert.True(client.Flush(TimeSpan.FromSeconds(5)));
        Assert.Equal(new[] { "MyApp.Startup" }, Snapshot(loggers));
    }

    [Fact]
    public void WithAnAppSuppliedClientOnAGenericHostTheFirstSerilogRecordFollowsTheCategoryRules()
    {
        var loggers = new List<string?>();
        var options = new MonitorioOptions();
        Configure(options, loggers);
        using var client = new MonitorioClient(options);
        using var serilog = new LoggerConfiguration().WriteTo.Monitorio(client).CreateLogger();
        using var host = Host.CreateDefaultBuilder()
            .ConfigureWebHost(web => web.Configure(_ => { }))
            .ConfigureServices(services =>
            {
                services.AddMonitorio(client);
                services.AddMonitorioAspNetCore();
            })
            .Build();

        LogFirstRecords(serilog);

        Assert.True(client.Flush(TimeSpan.FromSeconds(5)));
        Assert.Equal(new[] { "MyApp.Startup" }, Snapshot(loggers));
    }

    private static void Configure(MonitorioOptions options, List<string?> loggers)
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

    private static List<string?> Snapshot(List<string?> loggers)
    {
        lock (loggers)
        {
            return loggers.ToList();
        }
    }

    // The first records of the host, before it starts.
    private static void LogFirstRecords(ILogger serilog)
    {
        serilog.ForContext("SourceContext", IgnoredCategory)
            .Error(new InvalidOperationException("handled by the middleware"), "Unhandled exception");
        serilog.ForContext("SourceContext", "MyApp.Startup")
            .Error(new InvalidOperationException("startup failed"), "Startup failed");
    }
}
