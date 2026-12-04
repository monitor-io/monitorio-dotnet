using Microsoft.Extensions.Logging;

namespace Cronitor.Tests;

[Collection("env")]
public class IngestSettingsTests
{
    private const string ApiKey = "ping-api-key";
    private const string Key = "d3x0c1";

    private static readonly string[] IngestVariables =
    {
        "CRONITOR_INGEST_KEY", "CRONITOR_INGEST_URL", "CRONITOR_INGEST_TIMEOUT", "CRONITOR_RELEASE",
    };

    private static EnvScope Env(params (string Name, string? Value)[] vars) =>
        EnvScope.Set(IngestVariables.Select(name => (name, (string?)null)).Concat(vars).ToArray());

    [Fact]
    public void Ingest_settings_have_defaults_when_env_is_empty()
    {
        using var _ = Env();

        var options = new CronitorOptions();

        Assert.Null(options.IngestKey);
        Assert.Equal("https://cronitor.link", options.IngestUrl);
        Assert.Equal(TimeSpan.FromSeconds(5), options.IngestTimeout);
        Assert.Null(options.Release);
        Assert.True(options.CaptureExceptions);
        Assert.Equal("https://cronitor.link/p", options.PingBaseUrl);
    }

    [Fact]
    public void Ingest_settings_read_their_environment_variables()
    {
        using var _ = Env(
            ("CRONITOR_INGEST_KEY", "env-ingest-key"),
            ("CRONITOR_INGEST_URL", "https://eu.cronitor.link"),
            ("CRONITOR_INGEST_TIMEOUT", "2.5"),
            ("CRONITOR_RELEASE", "2.4.1"));

        var options = new CronitorOptions();

        Assert.Equal("env-ingest-key", options.IngestKey);
        Assert.Equal("https://eu.cronitor.link", options.IngestUrl);
        Assert.Equal(TimeSpan.FromSeconds(2.5), options.IngestTimeout);
        Assert.Equal("2.4.1", options.Release);
        Assert.Equal("https://eu.cronitor.link/p", options.PingBaseUrl);
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("0")]
    [InlineData("-3")]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("1e400")]
    [InlineData("1e300")]
    [InlineData(" ")]
    public void An_ingest_timeout_that_is_not_a_positive_number_gives_five_seconds(string raw)
    {
        using var _ = Env(("CRONITOR_INGEST_TIMEOUT", raw));

        Assert.Equal(TimeSpan.FromSeconds(5), new CronitorOptions().IngestTimeout);
    }

    [Theory]
    [InlineData("https://eu.cronitor.link", "https://eu.cronitor.link/p")]
    [InlineData("https://eu.cronitor.link/", "https://eu.cronitor.link/p")]
    [InlineData("eu.cronitor.link", "https://eu.cronitor.link/p")]
    [InlineData("localhost:8080/base/", "https://localhost:8080/base/p")]
    [InlineData("http://127.0.0.1:9000/ingest", "http://127.0.0.1:9000/ingest/p")]
    [InlineData("  ", "https://cronitor.link/p")]
    public async Task Pings_follow_the_ingest_url(string ingestUrl, string expectedBase)
    {
        var http = new FakeHttpMessageHandler();
        var client = new CronitorClient(new CronitorOptions { ApiKey = ApiKey, IngestUrl = ingestUrl }, http);

        Assert.True(await client.Monitor(Key).PingAsync());

        Assert.Equal($"{expectedBase}/{ApiKey}/{Key}", http.Requests.Single().Path);
    }

    [Fact]
    public async Task An_explicit_ping_base_url_wins_over_the_ingest_url()
    {
        var http = new FakeHttpMessageHandler();
        var options = new CronitorOptions
        {
            ApiKey = ApiKey,
            IngestUrl = "https://eu.cronitor.link",
            PingBaseUrl = "http://localhost:9999/p",
        };
        var client = new CronitorClient(options, http);

        await client.Monitor(Key).PingAsync();

        Assert.Equal($"http://localhost:9999/p/{ApiKey}/{Key}", http.Requests.Single().Path);
    }

    [Fact]
    public async Task Pings_time_out_after_the_ingest_timeout_and_the_log_leaves_out_the_api_key()
    {
        var log = new TestLogger();
        var options = new CronitorOptions { ApiKey = ApiKey, IngestTimeout = TimeSpan.FromMilliseconds(50) };
        var client = new CronitorClient(options, new HangingHandler(), log);

        var started = DateTime.UtcNow;
        var sent = await client.Monitor(Key).PingAsync(new PingOptions { State = PingState.Run });

        Assert.False(sent);
        Assert.InRange(DateTime.UtcNow - started, TimeSpan.Zero, TimeSpan.FromSeconds(3));
        var entry = Assert.Single(log.Entries);
        Assert.Equal(LogLevel.Error, entry.Level);
        Assert.Contains(Key, entry.Message);
        Assert.DoesNotContain(ApiKey, log.Text);
    }

    [Fact]
    public async Task An_ingest_timeout_that_is_not_positive_falls_back_to_five_seconds()
    {
        var http = new FakeHttpMessageHandler();
        var client = new CronitorClient(new CronitorOptions { ApiKey = ApiKey, IngestTimeout = TimeSpan.FromSeconds(-1) }, http);

        Assert.True(await client.Monitor(Key).PingAsync());
    }
}

/// <summary>Never answers; completes only when the request is cancelled.</summary>
public sealed class HangingHandler : HttpMessageHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        await Task.Delay(Timeout.Infinite, cancellationToken);
        throw new InvalidOperationException("unreachable");
    }
}
