using Microsoft.Extensions.Logging;

namespace Monitorio.Tests;

[Collection("env")]
public class IngestSettingsTests
{
    private const string ApiKey = "ping-api-key";
    private const string Key = "d3x0c1";

    private static readonly string[] IngestVariables =
    {
        "MONITORIO_INGEST_KEY",
        "MONITORIO_INGEST_URL",
        "MONITORIO_INGEST_TIMEOUT",
        "MONITORIO_RELEASE",
        "CRONITOR_INGEST_KEY",
        "CRONITOR_INGEST_URL",
        "CRONITOR_INGEST_TIMEOUT",
        "CRONITOR_RELEASE",
    };

    private static EnvScope Env(params (string Name, string? Value)[] vars) =>
        EnvScope.Set(IngestVariables.Select(name => (name, (string?)null)).Concat(vars).ToArray());

    [Fact]
    public void Ingest_settings_have_defaults_when_env_is_empty()
    {
        using var _ = Env();

        var options = new MonitorioOptions();

        Assert.Null(options.IngestKey);
        Assert.Equal("https://ingest.monitor.io", options.IngestUrl);
        Assert.Equal(TimeSpan.FromSeconds(5), options.IngestTimeout);
        Assert.Null(options.Release);
        Assert.True(options.CaptureExceptions);
        Assert.True(options.CaptureUnhandledExceptions);
        Assert.Equal(100, options.MaxBreadcrumbs);
        Assert.Equal(1.0, options.SampleRate);
        Assert.False(options.SendDefaultPii);
        Assert.Null(options.BeforeSend);
        Assert.Empty(options.InAppInclude);
        Assert.Empty(options.InAppExclude);
    }

    [Fact]
    public void Ingest_settings_read_monitorio_environment_variables()
    {
        using var _ = Env(
            ("MONITORIO_INGEST_KEY", "env-ingest-key"),
            ("MONITORIO_INGEST_URL", "https://eu.ingest.monitor.io"),
            ("MONITORIO_INGEST_TIMEOUT", "2.5"),
            ("MONITORIO_RELEASE", "2.4.1"));

        var options = new MonitorioOptions();

        Assert.Equal("env-ingest-key", options.IngestKey);
        Assert.Equal("https://eu.ingest.monitor.io", options.IngestUrl);
        Assert.Equal(TimeSpan.FromSeconds(2.5), options.IngestTimeout);
        Assert.Equal("2.4.1", options.Release);
    }

    [Fact]
    public void Ingest_settings_fall_back_to_cronitor_environment_variables()
    {
        using var _ = Env(
            ("CRONITOR_INGEST_KEY", "legacy-ingest-key"),
            ("CRONITOR_INGEST_URL", "https://eu.cronitor.link"),
            ("CRONITOR_INGEST_TIMEOUT", "2.5"),
            ("CRONITOR_RELEASE", "2.4.1"));

        var options = new MonitorioOptions();

        Assert.Equal("legacy-ingest-key", options.IngestKey);
        Assert.Equal("https://eu.cronitor.link", options.IngestUrl);
        Assert.Equal(TimeSpan.FromSeconds(2.5), options.IngestTimeout);
        Assert.Equal("2.4.1", options.Release);
    }

    [Fact]
    public void Monitorio_ingest_environment_variables_take_precedence_over_cronitor_fallbacks()
    {
        using var _ = Env(
            ("MONITORIO_INGEST_KEY", "new-ingest-key"),
            ("CRONITOR_INGEST_KEY", "old-ingest-key"),
            ("MONITORIO_INGEST_URL", "https://eu.ingest.monitor.io"),
            ("CRONITOR_INGEST_URL", "https://eu.cronitor.link"),
            ("MONITORIO_INGEST_TIMEOUT", "8"),
            ("CRONITOR_INGEST_TIMEOUT", "2"),
            ("MONITORIO_RELEASE", "3.0.0"),
            ("CRONITOR_RELEASE", "2.0.0"));

        var options = new MonitorioOptions();

        Assert.Equal("new-ingest-key", options.IngestKey);
        Assert.Equal("https://eu.ingest.monitor.io", options.IngestUrl);
        Assert.Equal(TimeSpan.FromSeconds(8), options.IngestTimeout);
        Assert.Equal("3.0.0", options.Release);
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

        Assert.Equal(TimeSpan.FromSeconds(5), new MonitorioOptions().IngestTimeout);
    }

    [Theory]
    [InlineData("https://proxy.example", "https://proxy.example/p")]
    [InlineData("https://proxy.example/", "https://proxy.example/p")]
    [InlineData("proxy.example", "https://proxy.example/p")]
    [InlineData("localhost:8080/base/", "https://localhost:8080/base/p")]
    [InlineData("http://127.0.0.1:9000/ingest", "http://127.0.0.1:9000/ingest/p")]
    [InlineData("  ", "https://ingest.monitor.io/p")]
    public async Task Pings_follow_the_ingest_url(string ingestUrl, string expectedBase)
    {
        var http = new FakeHttpMessageHandler();
        var client = new MonitorioClient(new MonitorioOptions { ApiKey = ApiKey, IngestUrl = ingestUrl }, http);

        Assert.True(await client.Monitor(Key).PingAsync());

        Assert.Equal($"{expectedBase}/{ApiKey}/{Key}", http.Requests.Single().Path);
    }

    [Fact]
    public async Task Pings_time_out_after_the_ingest_timeout_and_the_log_leaves_out_the_api_key()
    {
        var log = new TestLogger();
        var options = new MonitorioOptions { ApiKey = ApiKey, IngestTimeout = TimeSpan.FromMilliseconds(50) };
        var client = new MonitorioClient(options, new HangingHandler(), log);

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
        var client = new MonitorioClient(new MonitorioOptions { ApiKey = ApiKey, IngestTimeout = TimeSpan.FromSeconds(-1) }, http);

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
