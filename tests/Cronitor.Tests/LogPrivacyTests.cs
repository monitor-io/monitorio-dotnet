using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Cronitor.Tests;

/// <summary>What the logging integration lets through of URLs, credentials and personal data.</summary>
public class LogPrivacyTests
{
    private const string ApiKey = "api-key-0123456789abcdef";

    [Fact]
    public async Task WhatAnHttpClientLogsDuringPingsAndMonitorApiCallsAddsNoBreadcrumb()
    {
        ILoggerFactory? factory = null;
        var fake = new FakeHttpMessageHandler();
        using var http = new HttpClient(new RequestLoggingHandler(() => factory) { InnerHandler = fake });
        using var client = NewClient(http);
        using var logging = factory = LoggerFactory.Create(b => b.AddCronitor(client));

        Assert.True(await client.Monitor("nightly-import").PingAsync(new PingOptions { State = PingState.Run }));
        Assert.True(await client.Monitor("nightly-import").PauseAsync(1));
        await http.GetAsync("https://partner.example/orders");
        client.CaptureMessage("after the calls");

        var ev = Event(client, fake);
        var crumbs = Messages(ev);
        Assert.Equal(new[] { "Sending HTTP request GET https://partner.example/orders" }, crumbs);
        Assert.DoesNotContain(ApiKey, ev.GetRawText());
    }

    internal static CronitorClient NewClient(HttpClient http, Action<CronitorOptions>? configure = null)
    {
        var options = new CronitorOptions
        {
            ApiKey = ApiKey,
            ApiVersion = null,
            Environment = null,
            IngestKey = CaptureHarness.IngestKey,
            CaptureUnhandledExceptions = false,
            RetryBackoff = TimeSpan.Zero,
        };
        configure?.Invoke(options);
        return new CronitorClient(http, options);
    }

    internal static JsonElement Event(CronitorClient client, FakeHttpMessageHandler fake)
    {
        Assert.True(client.Flush(TimeSpan.FromSeconds(10)));
        lock (fake.Requests)
        {
            var post = Assert.Single(fake.Requests, r => r.Method == HttpMethod.Post && r.Path.EndsWith("/e", StringComparison.Ordinal));
            return SentEnvelope.Parse(post).Event;
        }
    }

    internal static List<string?> Messages(JsonElement ev) =>
        ev.TryGetProperty("breadcrumbs", out var crumbs)
            ? crumbs.GetProperty("values").EnumerateArray().Select(c => c.GetProperty("message").GetString()).ToList()
            : new List<string?>();

    /// <summary>Logs each request the way the handler of an <c>IHttpClientFactory</c> client does on .NET 8.</summary>
    internal sealed class RequestLoggingHandler : DelegatingHandler
    {
        private readonly Func<ILoggerFactory?> _factory;

        public RequestLoggingHandler(Func<ILoggerFactory?> factory) => _factory = factory;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            _factory()?.CreateLogger("System.Net.Http.HttpClient.partner.ClientHandler")
                .LogInformation("Sending HTTP request {HttpMethod} {Uri}", request.Method, request.RequestUri);
            return base.SendAsync(request, cancellationToken);
        }
    }
}
