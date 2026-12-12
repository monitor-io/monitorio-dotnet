using System.Net;
using System.Text;
using System.Text.Json;

namespace Monitorio.Tests;

public class MonitorApiTests
{
    private const string ApiKey = "cb54ac4fd16142469f2d84fc1bbebd84XXXDEADXXX";
    private const string Key = "a-test_key";

    private static readonly string ExpectedAuth = "Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes(ApiKey + ":"));

    private const string MonitorJson = """
        {
          "key": "a-test_key",
          "name": "A Test Monitor",
          "type": "job",
          "schedule": "* * * * *",
          "passing": true,
          "assertions": ["metric.duration < 10 seconds"],
          "attributes": { "code": "ABC123", "group_name": "production" },
          "latest_event": { "stamp": 1234567890.5, "event": "complete", "metrics": { "duration": 1.5 } },
          "latest_events": [ { "event": "run" }, { "event": "complete" } ]
        }
        """;

    private static (MonitorioClient Client, FakeHttpMessageHandler Http) Build(Action<MonitorioOptions>? configure = null)
    {
        var http = new FakeHttpMessageHandler();
        var options = new MonitorioOptions { ApiKey = ApiKey, ApiVersion = null, Environment = null, RetryBackoff = TimeSpan.Zero };
        configure?.Invoke(options);
        return (new MonitorioClient(options, http), http);
    }

    [Fact]
    public async Task Fetch_gets_the_monitor_with_basic_auth_and_headers()
    {
        var (client, http) = Build(o => o.ApiVersion = "2020-10-01");
        http.Respond(HttpStatusCode.OK, MonitorJson);

        var data = await client.Monitor(Key).FetchAsync();

        var req = Assert.Single(http.Requests);
        Assert.Equal(HttpMethod.Get, req.Method);
        Assert.Equal($"https://monitor.io/api/monitors/{Key}", req.Path);
        Assert.Equal(ExpectedAuth, req.Message.Headers.Authorization!.ToString());
        Assert.Equal(MonitorioClient.UserAgent, req.Header("User-Agent"));
        Assert.Equal("2020-10-01", req.Header("Cronitor-Version"));
        Assert.Equal(Key, data.Key);
    }

    [Fact]
    public async Task Fetch_omits_Cronitor_Version_when_unset()
    {
        var (client, http) = Build();
        http.Respond(HttpStatusCode.OK, MonitorJson);

        await client.Monitor(Key).FetchAsync();

        Assert.Null(http.Requests.Single().Header("Cronitor-Version"));
    }

    [Fact]
    public async Task MonitorData_exposes_typed_and_nested_values()
    {
        var (client, http) = Build();
        http.Respond(HttpStatusCode.OK, MonitorJson);

        var data = await client.Monitor(Key).FetchAsync();

        Assert.Equal("a-test_key", data.Key);
        Assert.Equal("A Test Monitor", data.Name);
        Assert.Equal("job", data.Type);
        Assert.Equal("* * * * *", data.Schedule);
        Assert.Equal(JsonValueKind.Object, data.Raw.ValueKind);

        Assert.Equal("ABC123", data.GetString("attributes", "code"));
        Assert.Equal("production", data.GetString("attributes.group_name"));
        Assert.Equal("complete", data.GetString("latest_event.event"));
        Assert.Equal(1234567890.5, data.GetDouble("latest_event.stamp"));
        Assert.Equal(1.5, data.GetDouble("latest_event", "metrics", "duration"));
        Assert.True(data.GetBoolean("passing"));
        Assert.Equal("complete", data.Get("latest_events", "1", "event")!.Value.GetString());
        Assert.Null(data.Get("does", "not", "exist"));
        Assert.Null(data.GetString("nope"));
        Assert.True(data.TryGet("attributes", out var attributes));
        Assert.Equal(JsonValueKind.Object, attributes.ValueKind);
        Assert.Contains("\n", data.ToString());
        Assert.Contains("a-test_key", data.ToString());
    }

    [Fact]
    public async Task Fetch_maps_404_to_MonitorNotFound()
    {
        var (client, http) = Build();
        http.Respond(HttpStatusCode.NotFound, "{\"detail\":\"Not found.\"}");

        var ex = await Assert.ThrowsAsync<MonitorNotFoundException>(() => client.Monitor("I don't exist").FetchAsync());

        Assert.Contains("I don't exist", ex.Message);
    }

    [Fact]
    public async Task Fetch_maps_other_errors_to_MonitorioApiException()
    {
        var (client, http) = Build();
        http.Respond(HttpStatusCode.Forbidden, "nope");

        var ex = await Assert.ThrowsAsync<MonitorioApiException>(() => client.Monitor(Key).FetchAsync());

        Assert.Equal(403, ex.StatusCode);
    }

    [Fact]
    public async Task Fetch_without_api_key_throws_AuthenticationException()
    {
        var (client, http) = Build(o => o.ApiKey = null);

        await Assert.ThrowsAsync<AuthenticationException>(() => client.Monitor(Key).FetchAsync());
        Assert.Empty(http.Requests);
    }

    [Fact]
    public async Task Fetch_uses_the_configured_timeout_and_base_url()
    {
        var (client, http) = Build(o => o.MonitorApiBaseUrl = "http://localhost:9999/api/monitors");
        http.Respond(HttpStatusCode.OK, MonitorJson);

        await client.Monitor(Key).FetchAsync();

        Assert.Equal($"http://localhost:9999/api/monitors/{Key}", http.Requests.Single().Path);
    }

    [Fact]
    public async Task Delete_sends_DELETE_and_succeeds_on_204()
    {
        var (client, http) = Build();
        http.Respond(HttpStatusCode.NoContent);

        await client.Monitor(Key).DeleteAsync();

        var req = Assert.Single(http.Requests);
        Assert.Equal(HttpMethod.Delete, req.Method);
        Assert.Equal($"https://monitor.io/api/monitors/{Key}", req.Path);
        Assert.Equal(ExpectedAuth, req.Message.Headers.Authorization!.ToString());
        Assert.Equal(MonitorioClient.UserAgent, req.Header("User-Agent"));
    }

    [Fact]
    public async Task Delete_maps_404_and_other_errors()
    {
        var (client, http) = Build();
        http.Respond(HttpStatusCode.NotFound).Respond(HttpStatusCode.Forbidden);

        await Assert.ThrowsAsync<MonitorNotFoundException>(() => client.Monitor(Key).DeleteAsync());
        await Assert.ThrowsAsync<MonitorioApiException>(() => client.Monitor(Key).DeleteAsync());
    }

    [Fact]
    public async Task Pause_and_unpause_hit_the_pause_endpoint()
    {
        var (client, http) = Build();
        http.Respond(HttpStatusCode.OK).Respond(HttpStatusCode.OK);

        await client.Monitor(Key).PauseAsync(24);
        await client.Monitor(Key).UnpauseAsync();

        Assert.Equal(2, http.Requests.Count);
        Assert.Equal(HttpMethod.Get, http.Requests[0].Method);
        Assert.Equal($"https://monitor.io/api/monitors/{Key}/pause/24", http.Requests[0].Path);
        Assert.Equal(ExpectedAuth, http.Requests[0].Message.Headers.Authorization!.ToString());
        Assert.Equal($"https://monitor.io/api/monitors/{Key}/pause/0", http.Requests[1].Path);
    }

    [Fact]
    public async Task Pause_uses_the_timeout_option()
    {
        var client = new MonitorioClient(new MonitorioOptions { ApiKey = ApiKey, Timeout = TimeSpan.FromMilliseconds(300) }, new SilentHandler());

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => client.Monitor(Key).PauseAsync(1));

        Assert.Contains("timed out after 0.3s", error.Message);
    }

    private sealed class SilentHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    [Fact]
    public async Task Pause_without_api_key_logs_and_returns_false()
    {
        var http = new FakeHttpMessageHandler();
        var log = new TestLogger();
        var client = new MonitorioClient(new MonitorioOptions { ApiKey = null }, http, log);

        var paused = await client.Monitor(Key).PauseAsync(1);

        Assert.False(paused);
        Assert.Empty(http.Requests);
        Assert.Single(log.Entries);
    }

    [Fact]
    public async Task Pause_maps_errors_to_MonitorioApiException()
    {
        var (client, http) = Build();
        http.Respond(HttpStatusCode.NotFound);

        await Assert.ThrowsAsync<MonitorNotFoundException>(() => client.Monitor(Key).PauseAsync(1));
    }
}
