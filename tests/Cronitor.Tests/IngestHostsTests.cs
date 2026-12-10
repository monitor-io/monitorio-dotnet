namespace Cronitor.Tests;

public class IngestHostsTests
{
    private const string Key = "nightly";

    private static HttpRequestException Refused() => new("connection refused");

    [Fact]
    public async Task A_ping_without_a_response_goes_to_the_next_host_unchanged()
    {
        using var harness = new CaptureHarness();
        harness.Http.Throw(Refused()).Throw(Refused());

        Assert.True(await harness.Client.Monitor(Key).PingAsync(new PingOptions { State = PingState.Run }));

        Assert.Equal(new[] { "ingest.monitor.io", "cronitor.link", "cronitor.io" }, harness.Http.Requests.Select(r => r.Uri.Host));
        Assert.Single(harness.Http.Requests.Select(r => r.Uri.PathAndQuery).Distinct());
    }

    [Fact]
    public void An_error_event_without_a_response_goes_to_the_second_host_and_never_to_cronitor_io()
    {
        using var harness = new CaptureHarness();
        harness.Http.Throw(Refused()).Throw(Refused()).Throw(Refused());

        harness.Client.CaptureMessage("hello");

        var envelopes = harness.Envelopes();
        Assert.Equal(
            new[] { "https://ingest.monitor.io/e", "https://cronitor.link/e", "https://cronitor.link/e" },
            envelopes.Select(e => e.Request.Uri.AbsoluteUri));
        Assert.Single(envelopes.Select(e => Convert.ToBase64String(e.Request.Bytes!)).Distinct());
    }

    [Theory]
    [InlineData("https://EU.ingest.monitor.io")]
    [InlineData("eu.cronitor.link/")]
    public async Task An_eu_ingest_url_uses_the_eu_hosts_only(string ingestUrl)
    {
        using var harness = new CaptureHarness(o =>
        {
            o.IngestUrl = ingestUrl;
            o.Retries = 0;
        });
        for (var i = 0; i < 5; i++)
        {
            harness.Http.Throw(Refused());
        }

        Assert.False(await harness.Client.Monitor(Key).PingAsync());
        harness.Client.CaptureMessage("hello");
        harness.Envelopes();

        Assert.Equal(
            new[] { "eu.ingest.monitor.io", "eu.cronitor.link", "eu.ingest.monitor.io", "eu.cronitor.link", "eu.cronitor.link" },
            harness.Http.Requests.Select(r => r.Uri.Host));
    }

    [Fact]
    public async Task A_custom_ingest_url_gets_no_fallback()
    {
        using var harness = new CaptureHarness(o =>
        {
            o.IngestUrl = "https://proxy.example";
            o.Retries = 0;
        });
        harness.Http.Throw(Refused());

        Assert.False(await harness.Client.Monitor(Key).PingAsync());

        Assert.Equal("proxy.example", Assert.Single(harness.Http.Requests).Uri.Host);
    }

    [Fact]
    public async Task After_a_fallback_answers_pings_and_error_events_start_at_that_host()
    {
        using var harness = new CaptureHarness();
        harness.Http.Throw(Refused());

        Assert.True(await harness.Client.Monitor(Key).PingAsync());
        Assert.True(await harness.Client.Monitor(Key).PingAsync());
        harness.Client.CaptureMessage("hello");
        harness.Envelopes();

        Assert.Equal(
            new[] { "ingest.monitor.io", "cronitor.link", "cronitor.link", "cronitor.link" },
            harness.Http.Requests.Select(r => r.Uri.Host));
    }
}
