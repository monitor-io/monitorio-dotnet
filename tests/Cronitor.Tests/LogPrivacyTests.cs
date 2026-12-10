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

    [Theory]
    [InlineData(false, "https://[Filtered]@partner.example/orders?token=[Filtered]&page=[Filtered]")]
    [InlineData(true, "https://[Filtered]@partner.example/orders?token=[Filtered]&page=2")]
    public async Task OutboundUrlsInLogEntriesLoseTheirPasswordAndQueryValues(bool sendDefaultPii, string expected)
    {
        ILoggerFactory? factory = null;
        var fake = new FakeHttpMessageHandler();
        using var http = new HttpClient(new RequestLoggingHandler(() => factory) { InnerHandler = fake });
        using var client = NewClient(http, o => o.SendDefaultPii = sendDefaultPii);
        using var logging = factory = LoggerFactory.Create(b => b.AddCronitor(client));
        var url = new Uri("https://svc:pw-1@partner.example/orders?token=t-1&page=2#section");

        await http.GetAsync(url);
        factory.CreateLogger("MyApp.Sync").LogError("Request to {Uri} failed", url);

        var ev = Event(client, fake);
        var crumb = ev.GetProperty("breadcrumbs").GetProperty("values")[0];
        Assert.Equal("Sending HTTP request GET " + expected, crumb.GetProperty("message").GetString());
        Assert.Equal(expected, crumb.GetProperty("data").GetProperty("Uri").GetString());
        Assert.Equal("Request to " + expected + " failed", ev.GetProperty("logentry").GetProperty("formatted").GetString());
        Assert.Equal("Request to {Uri} failed", ev.GetProperty("logentry").GetProperty("message").GetString());
        Assert.Equal(expected, ev.GetProperty("logentry").GetProperty("params")[0].GetString());
        Assert.Equal(expected, ev.GetProperty("extra").GetProperty("Uri").GetString());
        var raw = ev.GetRawText();
        Assert.DoesNotContain("pw-1", raw);
        Assert.DoesNotContain("t-1", raw);
        Assert.DoesNotContain("section", raw);
    }

    [Fact]
    public void UrlsInScopeValuesAreFilteredToo()
    {
        var fake = new FakeHttpMessageHandler();
        using var http = new HttpClient(fake);
        using var client = NewClient(http);
        using var logging = LoggerFactory.Create(b => b.AddCronitor(client));
        var logger = logging.CreateLogger("MyApp.Sync");

        using (logger.BeginScope(new Dictionary<string, object?> { ["Callback"] = "https://partner.example/cb?sig=s-1" }))
        {
            logger.LogError("sync failed");
        }

        var ev = Event(client, fake);
        Assert.Equal("https://partner.example/cb?sig=[Filtered]", ev.GetProperty("extra").GetProperty("scope").GetProperty("Callback").GetString());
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
