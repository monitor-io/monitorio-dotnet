using System.Globalization;
using System.Net;

namespace Monitorio.Tests;

public class PingTests
{
    private const string ApiKey = "ping-api-key";
    private const string Key = "d3x0c1";

    private static (MonitorioClient Client, FakeHttpMessageHandler Http, TestLogger Log) Build(Action<MonitorioOptions>? configure = null)
    {
        var http = new FakeHttpMessageHandler();
        var log = new TestLogger();
        var options = new MonitorioOptions { ApiKey = ApiKey, Environment = null, ApiVersion = null };
        configure?.Invoke(options);
        return (new MonitorioClient(options, http, log), http, log);
    }

    [Fact]
    public async Task Ping_hits_the_ping_endpoint_for_the_monitor_key()
    {
        var (client, http, _) = Build();
        http.Respond(HttpStatusCode.OK, "ok", "text/plain");

        var sent = await client.Monitor(Key).PingAsync();

        Assert.True(sent);
        var req = Assert.Single(http.Requests);
        Assert.Equal(HttpMethod.Get, req.Method);
        Assert.Equal($"https://ingest.monitor.io/p/{ApiKey}/{Key}", req.Path);
        Assert.Equal(MonitorioClient.UserAgent, req.Header("User-Agent"));
        Assert.Null(req.Message.Headers.Authorization);
    }

    [Fact]
    public async Task Ping_sends_every_parameter_and_expands_metrics()
    {
        var (client, http, _) = Build(o => o.Environment = "staging");
        var before = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;

        await client.Monitor(Key).PingAsync(new PingOptions
        {
            State = PingState.Run,
            Host = "foo",
            Message = "test message",
            Series = "abc",
            Metrics = new Dictionary<string, double>
            {
                ["duration"] = 100,
                ["count"] = 5,
                ["error_count"] = 2,
            },
        });

        var req = Assert.Single(http.Requests);
        Assert.Equal("run", req.QueryValue("state"));
        Assert.Equal("foo", req.QueryValue("host"));
        Assert.Equal("test message", req.QueryValue("message"));
        Assert.Equal("abc", req.QueryValue("series"));
        Assert.Equal("staging", req.QueryValue("env"));
        Assert.Equal(new[] { "count:5", "duration:100", "error_count:2" }, req.QueryValues("metric").OrderBy(m => m));

        var stamp = double.Parse(req.QueryValue("stamp")!, CultureInfo.InvariantCulture);
        Assert.InRange(stamp, before - 1, before + 60);
    }

    [Theory]
    [InlineData(PingState.Run, "run")]
    [InlineData(PingState.Complete, "complete")]
    [InlineData(PingState.Fail, "fail")]
    [InlineData(PingState.Ok, "ok")]
    public async Task Ping_serialises_each_state(PingState state, string expected)
    {
        var (client, http, _) = Build();

        await client.Monitor(Key).PingAsync(new PingOptions { State = state });

        Assert.Equal(expected, http.Requests.Single().QueryValue("state"));
    }

    [Fact]
    public async Task Ping_omits_unset_parameters_and_defaults_host_to_machine_name()
    {
        var (client, http, _) = Build();

        await client.Monitor(Key).PingAsync();

        var keys = http.Requests.Single().Query.Select(kv => kv.Key).ToList();
        Assert.DoesNotContain("state", keys);
        Assert.DoesNotContain("message", keys);
        Assert.DoesNotContain("series", keys);
        Assert.DoesNotContain("metric", keys);
        Assert.DoesNotContain("env", keys);
        Assert.Equal(System.Environment.MachineName, http.Requests.Single().QueryValue("host"));
        Assert.Contains("stamp", keys);
    }

    [Fact]
    public async Task Ok_pings_with_state_ok()
    {
        var (client, http, _) = Build();

        await client.Monitor(Key).OkAsync();

        Assert.Equal("ok", http.Requests.Single().QueryValue("state"));
    }

    [Fact]
    public async Task Per_monitor_overrides_take_precedence_over_client_options()
    {
        var (client, http, _) = Build(o => o.Environment = "staging");

        await client.Monitor(Key, apiKey: "other-key", environment: "prod").PingAsync();

        var req = http.Requests.Single();
        Assert.Equal($"https://ingest.monitor.io/p/other-key/{Key}", req.Path);
        Assert.Equal("prod", req.QueryValue("env"));
    }

    [Fact]
    public async Task Ping_without_api_key_or_ingest_key_logs_an_error_and_sends_nothing()
    {
        var (client, http, log) = Build(o => o.ApiKey = o.IngestKey = null);

        var sent = await client.Monitor(Key).PingAsync(new PingOptions { State = PingState.Run });

        Assert.False(sent);
        Assert.Empty(http.Requests);
        var entry = Assert.Single(log.Entries);
        Assert.Equal(Microsoft.Extensions.Logging.LogLevel.Error, entry.Level);
        Assert.Contains("No API key or ingest key", entry.Message);
    }

    [Fact]
    public async Task Ping_uses_the_ingest_key_only_without_an_api_key()
    {
        var (client, http, _) = Build();
        client.Options.IngestKey = " Ingest-Key ";

        await client.Monitor(Key).PingAsync();
        client.Options.ApiKey = " ";
        await client.Monitor(Key).PingAsync();

        Assert.Equal($"https://ingest.monitor.io/p/{ApiKey}/{Key}", http.Requests[0].Path);
        Assert.Equal($"https://ingest.monitor.io/p/Ingest-Key/{Key}", http.Requests[1].Path);
    }

    [Fact]
    public async Task Ping_to_a_single_host_retries_connection_errors_and_5xx()
    {
        var (client, http, _) = Build(o =>
        {
            o.RetryBackoff = TimeSpan.Zero;
            o.IngestUrl = "https://proxy.example";
        });
        http.Throw(new HttpRequestException("connection reset"))
            .Respond(HttpStatusCode.BadGateway)
            .Respond(HttpStatusCode.OK);

        var sent = await client.Monitor(Key).PingAsync();

        Assert.True(sent);
        Assert.Equal(3, http.Requests.Count);
    }

    [Fact]
    public async Task Ping_gives_up_after_three_retries()
    {
        var (client, http, _) = Build(o => o.RetryBackoff = TimeSpan.Zero);
        for (var i = 0; i < 10; i++)
        {
            http.Respond(HttpStatusCode.InternalServerError);
        }

        var sent = await client.Monitor(Key).PingAsync();

        Assert.False(sent);
        Assert.Equal(4, http.Requests.Count);
        Assert.All(http.Requests, request => Assert.Equal("ingest.monitor.io", request.Uri.Host));
    }

    [Fact]
    public async Task Ping_that_cannot_be_sent_returns_false_and_the_log_leaves_out_the_api_key()
    {
        var (client, http, log) = Build(o => o.Retries = 0);
        http.Throw(new IOException($"GET https://ingest.monitor.io/p/{ApiKey}/{Key} failed"));

        Assert.False(await client.Monitor(Key).PingAsync());

        client.Options.IngestUrl = "not a url";
        Assert.False(await client.Monitor(Key).PingAsync());

        Assert.Equal(2, log.Entries.Count);
        Assert.DoesNotContain(ApiKey, log.Text);
    }
}
