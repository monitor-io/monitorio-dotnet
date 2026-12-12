using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Monitorio.Tests;

namespace Monitorio.AspNetCore.Tests;

internal sealed class KestrelTestApp : IAsyncDisposable
{
    private readonly WebApplication _app;

    private KestrelTestApp(WebApplication app, CaptureHarness harness, HttpClient httpClient)
    {
        _app = app;
        Harness = harness;
        Http = httpClient;
    }

    public CaptureHarness Harness { get; }

    public HttpClient Http { get; }

    public Uri BaseAddress => Http.BaseAddress!;

    public static async Task<KestrelTestApp> StartAsync(
        Action<MonitorioOptions>? configureCore = null,
        Action<MonitorioAspNetCoreOptions>? configureAspNetCore = null,
        Action<WebApplicationBuilder>? configureBuilder = null,
        Action<WebApplication>? configureApp = null,
        bool addMonitorioAspNetCore = true,
        string environmentName = "Production")
    {
        var harness = new CaptureHarness(configureCore);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = environmentName,
        });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddMonitorio(harness.Client);
        builder.Logging.AddMonitorio();
        if (addMonitorioAspNetCore)
        {
            builder.Services.AddMonitorioAspNetCore(configureAspNetCore);
        }

        configureBuilder?.Invoke(builder);

        var app = builder.Build();
        configureApp?.Invoke(app);
        await app.StartAsync();

        var address = app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!
            .Addresses.First();
        var http = new HttpClient { BaseAddress = new Uri(address) };
        return new KestrelTestApp(app, harness, http);
    }

    public async ValueTask DisposeAsync()
    {
        Http.Dispose();
        await _app.StopAsync();
        await _app.DisposeAsync();
        Harness.Dispose();
    }
}

internal sealed class LoopbackIngestServer : IDisposable
{
    private readonly HttpListener _listener = new();
    private readonly Task _loop;
    private readonly ConcurrentQueue<CapturedRequest> _requests = new();

    public LoopbackIngestServer()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();

        Url = $"http://127.0.0.1:{port}";
        _listener.Prefixes.Add(Url + "/");
        _listener.Start();
        _loop = Task.Run(ServeAsync);
    }

    public string Url { get; }

    public List<SentEnvelope> Envelopes =>
        _requests.Where(r => r.Method == "POST" && r.Path.EndsWith("/e", StringComparison.Ordinal))
            .Select(r => SentEnvelope.Parse(
                new RecordedRequest(new HttpRequestMessage(HttpMethod.Post, Url + r.Path + r.Query), null) { Bytes = r.Body },
                r.Body))
            .ToList();

    public void Dispose()
    {
        _listener.Stop();
        _listener.Close();
        try
        {
            _loop.Wait(TimeSpan.FromSeconds(2));
        }
        catch (Exception)
        {
        }
    }

    private async Task ServeAsync()
    {
        while (_listener.IsListening)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
                break;
            }

            using var body = new MemoryStream();
            await context.Request.InputStream.CopyToAsync(body).ConfigureAwait(false);
            _requests.Enqueue(new CapturedRequest(
                context.Request.HttpMethod,
                context.Request.Url?.AbsolutePath ?? string.Empty,
                context.Request.Url?.Query ?? string.Empty,
                body.ToArray()));

            context.Response.StatusCode = 200;
            context.Response.Close();
        }
    }

    private sealed record CapturedRequest(string Method, string Path, string Query, byte[] Body);
}
