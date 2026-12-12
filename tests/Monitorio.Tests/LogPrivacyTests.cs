using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Monitorio.Tests;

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
        using var logging = factory = LoggerFactory.Create(b => b.AddMonitorio(client));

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
        using var logging = factory = LoggerFactory.Create(b => b.AddMonitorio(client));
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
        using var logging = LoggerFactory.Create(b => b.AddMonitorio(client));
        var logger = logging.CreateLogger("MyApp.Sync");

        using (logger.BeginScope(new Dictionary<string, object?> { ["Callback"] = "https://partner.example/cb?sig=s-1" }))
        {
            logger.LogError("sync failed");
        }

        var ev = Event(client, fake);
        Assert.Equal("https://partner.example/cb?sig=[Filtered]", ev.GetProperty("extra").GetProperty("scope").GetProperty("Callback").GetString());
    }

    [Fact]
    public void AValueWithASensitiveNameIsFilteredInParamsExtraBreadcrumbDataAndTheFormattedText()
    {
        var fake = new FakeHttpMessageHandler();
        using var http = new HttpClient(fake);
        using var client = NewClient(http);
        using var logging = LoggerFactory.Create(b => b.AddMonitorio(client));
        var logger = logging.CreateLogger("MyApp.Accounts");

        logger.LogInformation("login {User} with {Password} after {Attempt,3} tries {{literal}}", "grace", "pw-crumb", 7);
        logger.LogError("order {OrderId} failed for {Customer} pw {Password} key {ApiKey}", 42, "grace", "pw-event", "k-event");

        var ev = Event(client, fake);
        var logEntry = ev.GetProperty("logentry");
        Assert.Equal("order 42 failed for grace pw [Filtered] key [Filtered]", logEntry.GetProperty("formatted").GetString());
        Assert.Equal("order {OrderId} failed for {Customer} pw {Password} key {ApiKey}", logEntry.GetProperty("message").GetString());
        Assert.Equal("[42,\"grace\",\"[Filtered]\",\"[Filtered]\"]", logEntry.GetProperty("params").GetRawText());
        Assert.Equal("[Filtered]", ev.GetProperty("extra").GetProperty("Password").GetString());
        Assert.Equal("[Filtered]", ev.GetProperty("extra").GetProperty("ApiKey").GetString());
        Assert.Equal(42, ev.GetProperty("extra").GetProperty("OrderId").GetInt32());

        var crumb = ev.GetProperty("breadcrumbs").GetProperty("values")[0];
        Assert.Equal("login grace with [Filtered] after   7 tries {literal}", crumb.GetProperty("message").GetString());
        Assert.Equal("[Filtered]", crumb.GetProperty("data").GetProperty("Password").GetString());
        Assert.Equal("grace", crumb.GetProperty("data").GetProperty("User").GetString());
        var raw = ev.GetRawText();
        Assert.DoesNotContain("pw-", raw);
        Assert.DoesNotContain("k-event", raw);
    }

    [Fact]
    public void SensitiveNamesInsideDictionariesAndScopesAreFiltered()
    {
        var fake = new FakeHttpMessageHandler();
        using var http = new HttpClient(fake);
        using var client = NewClient(http);
        using var logging = LoggerFactory.Create(b => b.AddMonitorio(client));
        var logger = logging.CreateLogger("MyApp.Accounts");

        using (logger.BeginScope(new Dictionary<string, object?> { ["SessionId"] = "s-scope", ["Tenant"] = "acme" }))
        {
            logger.LogError("call failed with {Headers}", new Dictionary<string, string> { ["Authorization"] = "Bearer t-dict", ["Accept"] = "*/*" });
        }

        var ev = Event(client, fake);
        var extra = ev.GetProperty("extra");
        Assert.Equal("[Filtered]", extra.GetProperty("Headers").GetProperty("Authorization").GetString());
        Assert.Equal("*/*", extra.GetProperty("Headers").GetProperty("Accept").GetString());
        Assert.Equal("[Filtered]", extra.GetProperty("scope").GetProperty("SessionId").GetString());
        Assert.Equal("acme", extra.GetProperty("scope").GetProperty("Tenant").GetString());
        Assert.DoesNotContain("s-scope", ev.GetRawText());
    }

    [Fact]
    public void WithoutPersonalDataEmailAndIpAddressesInLogTextAndValuesAreMasked()
    {
        var fake = new FakeHttpMessageHandler();
        using var http = new HttpClient(fake);
        using var client = NewClient(http);
        using var logging = LoggerFactory.Create(b => b.AddMonitorio(client));
        var logger = logging.CreateLogger("MyApp.Accounts");

        logger.LogInformation("login {User} from {Address} at 12:34:56", "bob@example.com", "203.0.113.9");
        using (logger.BeginScope(new Dictionary<string, object?> { ["Peer"] = "fe80::1" }))
        {
            logger.LogError(
                new InvalidOperationException("lookup of carol@example.com failed"),
                "sync for {User} from 10.0.0.1 failed",
                "dave@example.com");
        }

        var ev = Event(client, fake);
        var crumb = ev.GetProperty("breadcrumbs").GetProperty("values")[0];
        Assert.Equal("login [Filtered] from [Filtered] at 12:34:56", crumb.GetProperty("message").GetString());
        Assert.Equal("[Filtered]", crumb.GetProperty("data").GetProperty("User").GetString());
        Assert.Equal("[Filtered]", crumb.GetProperty("data").GetProperty("Address").GetString());
        var logEntry = ev.GetProperty("logentry");
        Assert.Equal("sync for [Filtered] from [Filtered] failed", logEntry.GetProperty("formatted").GetString());
        Assert.Equal("sync for {User} from [Filtered] failed", logEntry.GetProperty("message").GetString());
        Assert.Equal("[Filtered]", logEntry.GetProperty("params")[0].GetString());
        Assert.Equal("[Filtered]", ev.GetProperty("extra").GetProperty("User").GetString());
        Assert.Equal("[Filtered]", ev.GetProperty("extra").GetProperty("scope").GetProperty("Peer").GetString());

        // The exception is the application's own text; it is not masked.
        Assert.Equal("lookup of carol@example.com failed", ev.GetProperty("exception").GetProperty("values")[0].GetProperty("value").GetString());
    }

    [Fact]
    public void WithPersonalDataEmailAndIpAddressesInLogTextStay()
    {
        var fake = new FakeHttpMessageHandler();
        using var http = new HttpClient(fake);
        using var client = NewClient(http, o => o.SendDefaultPii = true);
        using var logging = LoggerFactory.Create(b => b.AddMonitorio(client));
        var logger = logging.CreateLogger("MyApp.Accounts");

        logger.LogInformation("login {User} from {Address}", "bob@example.com", "203.0.113.9");
        logger.LogError("sync from 10.0.0.1 failed");

        var ev = Event(client, fake);
        Assert.Equal("login bob@example.com from 203.0.113.9", ev.GetProperty("breadcrumbs").GetProperty("values")[0].GetProperty("message").GetString());
        Assert.Equal("sync from 10.0.0.1 failed", ev.GetProperty("logentry").GetProperty("formatted").GetString());
    }

    internal static MonitorioClient NewClient(HttpClient http, Action<MonitorioOptions>? configure = null)
    {
        var options = new MonitorioOptions
        {
            ApiKey = ApiKey,
            ApiVersion = null,
            Environment = null,
            IngestKey = CaptureHarness.IngestKey,
            CaptureUnhandledExceptions = false,
            RetryBackoff = TimeSpan.Zero,
        };
        configure?.Invoke(options);
        return new MonitorioClient(http, options);
    }

    internal static JsonElement Event(MonitorioClient client, FakeHttpMessageHandler fake)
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
