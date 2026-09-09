using System.Globalization;
using System.Net;
using System.Text.Json;

namespace Cronitor.Tests;

public class JobTests
{
    private const string ApiKey = "ping-api-key";
    private const string Key = "ping-decorator-test";

    private static (CronitorClient Client, FakeHttpMessageHandler Http) Build(Action<CronitorOptions>? configure = null)
    {
        var http = new FakeHttpMessageHandler();
        var options = new CronitorOptions { ApiKey = ApiKey, ApiVersion = null, Environment = null, RetryBackoff = TimeSpan.Zero };
        configure?.Invoke(options);
        return (new CronitorClient(options, http), http);
    }

    [Fact]
    public async Task JobAsync_pings_run_then_complete_with_series_duration_and_output()
    {
        var (client, http) = Build();

        var result = await client.JobAsync(Key, async () =>
        {
            await Task.Delay(20);
            return 42;
        });

        Assert.Equal(42, result);
        Assert.Equal(2, http.Requests.Count);
        var run = http.Requests[0];
        var complete = http.Requests[1];
        Assert.Equal($"https://cronitor.link/p/{ApiKey}/{Key}", run.Path);
        Assert.Equal("run", run.QueryValue("state"));
        Assert.Null(run.QueryValue("metric"));
        Assert.Equal("complete", complete.QueryValue("state"));
        Assert.Equal("42", complete.QueryValue("message"));

        var series = run.QueryValue("series");
        Assert.NotNull(series);
        Assert.Equal(series, complete.QueryValue("series"));
        var start = double.Parse(series!, CultureInfo.InvariantCulture);
        Assert.InRange(start, 1_600_000_000, 10_000_000_000);

        var metric = Assert.Single(complete.QueryValues("metric"));
        Assert.StartsWith("duration:", metric);
        var duration = double.Parse(metric["duration:".Length..], CultureInfo.InvariantCulture);
        Assert.InRange(duration, 0.02, 30);
    }

    [Fact]
    public async Task JobAsync_pings_run_then_fail_and_rethrows()
    {
        var (client, http) = Build();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.JobAsync<int>(Key, () => throw new InvalidOperationException("kaboom")));

        Assert.Equal("kaboom", ex.Message);
        Assert.Equal(2, http.Requests.Count);
        Assert.Equal("run", http.Requests[0].QueryValue("state"));
        var fail = http.Requests[1];
        Assert.Equal("fail", fail.QueryValue("state"));
        Assert.Equal("kaboom", fail.QueryValue("message"));
        Assert.Equal(http.Requests[0].QueryValue("series"), fail.QueryValue("series"));
        Assert.StartsWith("duration:", Assert.Single(fail.QueryValues("metric")));
    }

    [Fact]
    public async Task JobAsync_omits_output_when_LogOutput_is_false()
    {
        var (client, http) = Build();

        await client.JobAsync(Key, () => Task.FromResult("secret"), new JobOptions { LogOutput = false });

        Assert.Null(http.Requests[1].QueryValue("message"));
    }

    [Fact]
    public async Task JobAsync_non_generic_overload_sends_no_message()
    {
        var (client, http) = Build();
        var ran = false;

        await client.JobAsync(Key, () =>
        {
            ran = true;
            return Task.CompletedTask;
        });

        Assert.True(ran);
        Assert.Equal("complete", http.Requests[1].QueryValue("state"));
        Assert.Null(http.Requests[1].QueryValue("message"));
    }

    [Fact]
    public async Task JobAsync_uses_the_environment_override()
    {
        var (client, http) = Build();

        await client.JobAsync(Key, () => Task.FromResult(0), new JobOptions { Environment = "staging" });

        Assert.All(http.Requests, r => Assert.Equal("staging", r.QueryValue("env")));
    }

    [Fact]
    public void Job_sync_overloads_ping_run_and_complete_or_fail()
    {
        var (client, http) = Build();

        var value = client.Job(Key, () => "done");
        Assert.Equal("done", value);
        Assert.Equal("complete", http.Requests[1].QueryValue("state"));
        Assert.Equal("done", http.Requests[1].QueryValue("message"));

        client.Job(Key, () => { });
        Assert.Equal(4, http.Requests.Count);

        Assert.Throws<ApplicationException>(() => client.Job(Key, () => throw new ApplicationException("nope")));
        Assert.Equal("fail", http.Requests[5].QueryValue("state"));
        Assert.Equal("nope", http.Requests[5].QueryValue("message"));
    }

    [Fact]
    public async Task Job_attributes_are_queued_and_synced_with_put()
    {
        var (client, http) = Build();
        http.Respond(HttpStatusCode.OK).Respond(HttpStatusCode.OK)
            .Respond(HttpStatusCode.OK, "{\"monitors\":[{\"key\":\"ping-decorator-test\",\"name\":\"Ping Decorator Test\"}]}");

        await client.JobAsync(Key, () => Task.FromResult(1), new JobOptions
        {
            Attributes = new Dictionary<string, object?> { ["name"] = "Ping Decorator Test", ["schedule"] = "0 8 * * *" },
        });

        Assert.Equal(2, http.Requests.Count);
        Assert.Single(client.PendingMonitorAttributes);

        var synced = await client.SyncMonitorsAsync();

        Assert.Single(synced);
        Assert.Empty(client.PendingMonitorAttributes);
        var put = http.Requests[2];
        Assert.Equal(HttpMethod.Put, put.Method);
        Assert.Equal("https://cronitor.io/api/monitors", put.Path);
        using var body = JsonDocument.Parse(put.Body!);
        var monitor = Assert.Single(body.RootElement.GetProperty("monitors").EnumerateArray());
        Assert.Equal(Key, monitor.GetProperty("key").GetString());
        Assert.Equal("Ping Decorator Test", monitor.GetProperty("name").GetString());
        Assert.Equal("0 8 * * *", monitor.GetProperty("schedule").GetString());
    }

    [Fact]
    public async Task SyncMonitors_is_a_no_op_when_nothing_is_queued()
    {
        var (client, http) = Build();

        var synced = await client.SyncMonitorsAsync();

        Assert.Empty(synced);
        Assert.Empty(http.Requests);
    }

    [Fact]
    public async Task Job_without_api_key_still_runs_the_function()
    {
        var (client, http) = Build(o => o.ApiKey = null);

        var result = await client.JobAsync(Key, () => Task.FromResult("ran"));

        Assert.Equal("ran", result);
        Assert.Empty(http.Requests);
    }
}
