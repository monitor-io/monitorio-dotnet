using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Monitorio.Tests;

// Unrelated namespace with no `using Monitorio;` or `using Monitorio.AspNetCore;` to verify minimal Program.cs overload resolution.
namespace MinimalProgramOverloadCheck;

public class BuilderOverloadResolutionTests
{
    [Fact]
    public async Task MinimalWebApplicationBuilderUseMonitorioResolvesToAspNetCoreAndCapturesUnhandled()
    {
        using var ingest = new Monitorio.AspNetCore.Tests.LoopbackIngestServer();

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = "Production",
        });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();

        // Parameterless, 1-arg, and 2-arg UseMonitorio all resolve to WebApplicationBuilder without ambiguity.
        builder.UseMonitorio();
        builder.UseMonitorio(o =>
        {
            o.IngestKey = CaptureHarness.IngestKey;
            o.IngestUrl = ingest.Url;
            o.CaptureUnhandledExceptions = false;
        });
        builder.UseMonitorio(
            o => o.Release = "minimal-program@1.0.0",
            asp => asp.CaptureRequestBody = false);

        var startupFilters = builder.Services.Where(d => d.ServiceType == typeof(IStartupFilter)).ToList();
        Assert.Equal(1, startupFilters.Count(d => d.ImplementationType?.Name == "MonitorioStartupFilter"));

        await using var app = builder.Build();
        app.MapGet("/minimal/{id:int}", (int id) =>
        {
            throw new InvalidOperationException($"minimal boom {id}");
        });

        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!
            .Addresses.First();

        using var http = new HttpClient { BaseAddress = new Uri(address) };
        using var response = await http.GetAsync("/minimal/9");
        Assert.Equal(System.Net.HttpStatusCode.InternalServerError, response.StatusCode);

        await app.StopAsync();

        var envelope = Assert.Single(ingest.Envelopes);
        Assert.Equal("GET /minimal/{id:int}", envelope.Event.GetProperty("transaction").GetString());
        Assert.Equal("minimal-program@1.0.0", envelope.Event.GetProperty("release").GetString());
        var ex = Assert.Single(envelope.Exceptions.EnumerateArray());
        Assert.Equal("AspNetCore.UnhandledException", ex.GetProperty("mechanism").GetProperty("type").GetString());
        Assert.False(ex.GetProperty("mechanism").GetProperty("handled").GetBoolean());
    }

    [Fact]
    public async Task WebHostBuilderAndHostBuilderUseMonitorioWireMiddleware()
    {
        using var ingest = new Monitorio.AspNetCore.Tests.LoopbackIngestServer();

        using var webHostApp = Host.CreateDefaultBuilder()
            .UseEnvironment("Production")
            .ConfigureWebHostDefaults(web =>
            {
                web.UseUrls("http://127.0.0.1:0");
                web.ConfigureLogging(l => l.ClearProviders());
                web.UseMonitorio(
                    o =>
                    {
                        o.IngestKey = CaptureHarness.IngestKey;
                        o.IngestUrl = ingest.Url;
                        o.CaptureUnhandledExceptions = false;
                    },
                    asp => asp.CaptureRequestBody = false);
                web.Configure(app =>
                {
                    app.UseRouting();
                    app.UseEndpoints(endpoints =>
                    {
                        endpoints.MapGet("/webhost/{id:int}", (int id) =>
                        {
                            throw new InvalidOperationException($"webhost boom {id}");
                        });
                    });
                });
            })
            .Build();

        await webHostApp.StartAsync();
        var address = webHostApp.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!
            .Addresses.First();
        using var http = new HttpClient { BaseAddress = new Uri(address) };
        using var response = await http.GetAsync("/webhost/5");
        Assert.Equal(System.Net.HttpStatusCode.InternalServerError, response.StatusCode);
        await webHostApp.StopAsync();

        var envelope = Assert.Single(ingest.Envelopes);
        Assert.Equal("GET /webhost/{id:int}", envelope.Event.GetProperty("transaction").GetString());

        using var hostBuilderIngest = new Monitorio.AspNetCore.Tests.LoopbackIngestServer();
        using var hostApp = Host.CreateDefaultBuilder()
            .UseEnvironment("Production")
            .UseMonitorio()
            .UseMonitorio(
                o =>
                {
                    o.IngestKey = CaptureHarness.IngestKey;
                    o.IngestUrl = hostBuilderIngest.Url;
                    o.CaptureUnhandledExceptions = false;
                },
                asp => asp.CaptureRequestBody = false)
            .ConfigureWebHostDefaults(web =>
            {
                web.UseUrls("http://127.0.0.1:0");
                web.ConfigureLogging(l => l.ClearProviders());
                web.Configure(app =>
                {
                    app.Run(_ => throw new InvalidOperationException("hostbuilder boom"));
                });
            })
            .Build();

        await hostApp.StartAsync();
        var hostAddress = hostApp.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!
            .Addresses.First();
        using var hostHttp = new HttpClient { BaseAddress = new Uri(hostAddress) };
        using var hostResponse = await hostHttp.GetAsync("/raw/path");
        Assert.Equal(System.Net.HttpStatusCode.InternalServerError, hostResponse.StatusCode);
        await hostApp.StopAsync();

        var hostEnvelope = Assert.Single(hostBuilderIngest.Envelopes);
        Assert.Equal("GET /raw/path", hostEnvelope.Event.GetProperty("transaction").GetString());
    }
}
