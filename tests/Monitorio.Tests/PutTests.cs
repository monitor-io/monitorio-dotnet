using System.Net;
using System.Text.Json;

namespace Monitorio.Tests;

public class PutTests
{
    private const string ApiKey = "cb54ac4fd16142469f2d84fc1bbebd84XXXDEADXXX";

    private static readonly Dictionary<string, object?> MonitorOne = new()
    {
        ["type"] = "job",
        ["key"] = "a-test_key",
        ["schedule"] = "* * * * *",
        ["assertions"] = new[] { "metric.duration < 10 seconds" },
    };

    private static readonly Dictionary<string, object?> MonitorTwo = new()
    {
        ["type"] = "job",
        ["key"] = "another-test-key",
        ["schedule"] = "* * * * *",
    };

    private const string PutResponse = """
        {"monitors":[
          {"key":"a-test_key","type":"job","schedule":"* * * * *","assertions":["metric.duration < 10 seconds"]},
          {"key":"another-test-key","type":"job","schedule":"* * * * *"}
        ]}
        """;

    private static (MonitorioClient Client, FakeHttpMessageHandler Http) Build(Action<MonitorioOptions>? configure = null)
    {
        var http = new FakeHttpMessageHandler();
        var options = new MonitorioOptions { ApiKey = ApiKey, ApiVersion = null, Environment = null, RetryBackoff = TimeSpan.Zero };
        configure?.Invoke(options);
        return (new MonitorioClient(options, http), http);
    }

    [Fact]
    public async Task Put_sends_monitors_as_json_and_returns_them()
    {
        var (client, http) = Build(o => o.ApiVersion = "2020-10-01");
        http.Respond(HttpStatusCode.OK, PutResponse);

        var monitors = await client.PutAsync(new[] { MonitorOne, MonitorTwo });

        Assert.Equal(2, monitors.Count);
        Assert.Equal("a-test_key", monitors[0].Key);
        Assert.Equal("* * * * *", monitors[0].Data!.Schedule);
        Assert.Equal("metric.duration < 10 seconds", monitors[0].Data!.Get("assertions", "0")!.Value.GetString());
        Assert.Equal("another-test-key", monitors[1].Data!.Key);

        var req = Assert.Single(http.Requests);
        Assert.Equal(HttpMethod.Put, req.Method);
        Assert.Equal("https://monitor.io/api/monitors", req.Path);
        Assert.StartsWith("application/json", req.ContentType);
        Assert.NotNull(req.Message.Headers.Authorization);
        Assert.Equal("2020-10-01", req.Header("Cronitor-Version"));
        Assert.Equal(MonitorioClient.UserAgent, req.Header("User-Agent"));

        using var body = JsonDocument.Parse(req.Body!);
        var root = body.RootElement;
        Assert.False(root.TryGetProperty("rollback", out _));
        var sent = root.GetProperty("monitors");
        Assert.Equal(2, sent.GetArrayLength());
        Assert.Equal("a-test_key", sent[0].GetProperty("key").GetString());
        Assert.Equal("metric.duration < 10 seconds", sent[0].GetProperty("assertions")[0].GetString());
    }

    [Fact]
    public async Task Put_with_rollback_adds_the_rollback_flag()
    {
        var (client, http) = Build();
        http.Respond(HttpStatusCode.OK, PutResponse);

        await client.PutAsync(new[] { MonitorOne }, rollback: true);

        using var body = JsonDocument.Parse(http.Requests.Single().Body!);
        Assert.True(body.RootElement.GetProperty("rollback").GetBoolean());
    }

    [Fact]
    public async Task Put_accepts_anonymous_objects_with_snake_case_property_names()
    {
        var (client, http) = Build();
        http.Respond(HttpStatusCode.OK, "{\"monitors\":[{\"key\":\"x\"}]}");

        await client.PutAsync(new object[] { new { Key = "x", Type = "job", Schedule = "0 * * * *", GraceSeconds = 60 } });

        using var body = JsonDocument.Parse(http.Requests.Single().Body!);
        var m = body.RootElement.GetProperty("monitors")[0];
        Assert.Equal("x", m.GetProperty("key").GetString());
        Assert.Equal(60, m.GetProperty("grace_seconds").GetInt32());
    }

    [Fact]
    public async Task Put_maps_400_to_ApiValidationException()
    {
        var (client, http) = Build();
        http.Respond(HttpStatusCode.BadRequest, "{\"schedule\":[\"invalid\"]}");

        var ex = await Assert.ThrowsAsync<ApiValidationException>(() => client.PutAsync(new[] { MonitorOne }));

        Assert.Contains("invalid", ex.Message);
    }

    [Fact]
    public async Task Put_maps_other_errors_to_MonitorioApiException()
    {
        var (client, http) = Build();
        for (var i = 0; i < 4; i++)
        {
            http.Respond(HttpStatusCode.InternalServerError, "boom");
        }

        var ex = await Assert.ThrowsAsync<MonitorioApiException>(() => client.PutAsync(new[] { MonitorOne }));

        Assert.Equal(500, ex.StatusCode);
        Assert.Equal(4, http.Requests.Count);
    }

    [Fact]
    public async Task PutYaml_sends_a_yaml_document_and_returns_the_parsed_response()
    {
        var (client, http) = Build();
        http.Respond(HttpStatusCode.OK, "jobs:\n  a-test_key:\n    schedule: '* * * * *'\n  another-test-key:\n    schedule: '* * * * *'\n", "application/yaml");

        var config = new Dictionary<string, object?>
        {
            ["jobs"] = new Dictionary<string, object?>
            {
                ["a-test_key"] = new Dictionary<string, object?> { ["schedule"] = "* * * * *" },
                ["another-test-key"] = new Dictionary<string, object?> { ["schedule"] = "* * * * *" },
            },
        };

        var result = await client.PutYamlAsync(config, rollback: true);

        var req = Assert.Single(http.Requests);
        Assert.Equal(HttpMethod.Put, req.Method);
        Assert.Equal("https://monitor.io/api/monitors.yaml", req.Path);
        Assert.StartsWith("application/yaml", req.ContentType);
        Assert.NotNull(req.Message.Headers.Authorization);
        Assert.Contains("rollback: true", req.Body);
        Assert.Contains("a-test_key:", req.Body);
        Assert.Contains("schedule: '* * * * *'", req.Body);

        var jobs = Assert.IsAssignableFrom<IDictionary<string, object?>>(result["jobs"]);
        Assert.Contains("a-test_key", jobs.Keys);
        Assert.Contains("another-test-key", jobs.Keys);
    }

    [Fact]
    public async Task PutYaml_without_rollback_omits_the_flag_and_maps_400()
    {
        var (client, http) = Build();
        http.Respond(HttpStatusCode.OK, "jobs: {}\n", "application/yaml").Respond(HttpStatusCode.BadRequest, "bad");
        var config = new Dictionary<string, object?> { ["jobs"] = new Dictionary<string, object?>() };

        await client.PutYamlAsync(config);
        Assert.DoesNotContain("rollback", http.Requests[0].Body);

        await Assert.ThrowsAsync<ApiValidationException>(() => client.PutYamlAsync(config));
    }

    [Fact]
    public async Task AsYaml_gets_the_yaml_document()
    {
        var (client, http) = Build();
        http.Respond(HttpStatusCode.OK, "jobs:\n  a: {schedule: '* * * * *'}\n", "application/yaml");

        var yaml = await client.AsYamlAsync();

        Assert.StartsWith("jobs:", yaml);
        var req = Assert.Single(http.Requests);
        Assert.Equal(HttpMethod.Get, req.Method);
        Assert.Equal("https://monitor.io/api/monitors.yaml", req.Path);
        Assert.NotNull(req.Message.Headers.Authorization);
    }

    [Fact]
    public async Task AsYaml_maps_errors()
    {
        var (client, http) = Build();
        http.Respond(HttpStatusCode.Unauthorized, "nope");

        await Assert.ThrowsAsync<MonitorioApiException>(() => client.AsYamlAsync());
    }
}
