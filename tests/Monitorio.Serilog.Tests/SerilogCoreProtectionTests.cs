using System.Text.Json;
using Monitorio.Tests;
using Serilog;

namespace Monitorio.Serilog.Tests;

/// <summary>
/// Protections of the core package that also hold for what the Serilog sink records: entries
/// written while a ping or Monitor API call is sent are ignored, and secrets in log text are
/// scrubbed before an event is queued.
/// </summary>
public class SerilogCoreProtectionTests
{
    private const string ApiKey = "api-key-0123456789abcdef";

    [Fact]
    public async Task WhatAnHttpClientLogsThroughSerilogDuringPingsAndMonitorApiCallsAddsNoBreadcrumb()
    {
        ILogger? logger = null;
        var fake = new FakeHttpMessageHandler();
        using var http = new HttpClient(new RequestLoggingHandler(() => logger) { InnerHandler = fake });
        using var client = NewClient(http);
        using var serilog = new LoggerConfiguration().WriteTo.Monitorio(client).CreateLogger();
        logger = serilog;

        Assert.True(await client.Monitor("nightly-import").PingAsync(new PingOptions { State = PingState.Run }));
        Assert.True(await client.Monitor("nightly-import").PauseAsync(1));
        await http.GetAsync("https://partner.example/orders");
        client.CaptureMessage("after the calls");

        var ev = Event(client, fake);
        var crumbs = ev.GetProperty("breadcrumbs").GetProperty("values").EnumerateArray()
            .Select(c => c.GetProperty("message").GetString())
            .ToList();
        Assert.Equal(new[] { "Sending HTTP request \"GET\" https://partner.example/orders" }, crumbs);
        Assert.DoesNotContain(ApiKey, ev.GetRawText());
    }

    [Fact]
    public void SecretsInSerilogTextAreScrubbedBeforeTheEventIsQueued()
    {
        var fake = new FakeHttpMessageHandler();
        using var http = new HttpClient(fake);
        using var client = NewClient(http, o => o.SendDefaultPii = true);
        using var logger = new LoggerConfiguration().WriteTo.Monitorio(client).CreateLogger();

        logger.Information("retrying with password=crumb-secret-1");
        logger.Error(
            new InvalidOperationException("login failed: Authorization: Bearer exc-token-2"),
            "call failed with api_key=event-secret-3 and key " + ApiKey);

        var ev = Event(client, fake);
        // Without stack traces: their source context lines hold this test's own literals.
        var raw = SerilogPrivacyTests.Raw(ev);
        foreach (var secret in new[] { "crumb-secret-1", "exc-token-2", "event-secret-3", ApiKey })
        {
            Assert.DoesNotContain(secret, raw);
        }

        Assert.Contains("[Filtered]", ev.GetProperty("logentry").GetProperty("formatted").GetString());
    }

    private static MonitorioClient NewClient(HttpClient http, Action<MonitorioOptions>? configure = null)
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

    private static JsonElement Event(MonitorioClient client, FakeHttpMessageHandler fake)
    {
        Assert.True(client.Flush(TimeSpan.FromSeconds(10)));
        lock (fake.Requests)
        {
            var post = Assert.Single(fake.Requests, r => r.Method == HttpMethod.Post && r.Path.EndsWith("/e", StringComparison.Ordinal));
            return SentEnvelope.Parse(post).Event;
        }
    }

    /// <summary>Logs each request through Serilog, as an app that routes HttpClient logs to Serilog does.</summary>
    private sealed class RequestLoggingHandler : DelegatingHandler
    {
        private readonly Func<ILogger?> _logger;

        public RequestLoggingHandler(Func<ILogger?> logger) => _logger = logger;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            _logger()?.ForContext("SourceContext", "System.Net.Http.HttpClient.partner.ClientHandler")
                .Information("Sending HTTP request {HttpMethod} {Uri}", request.Method.Method, request.RequestUri);
            return base.SendAsync(request, cancellationToken);
        }
    }
}
