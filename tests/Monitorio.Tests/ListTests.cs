using System.Net;

namespace Monitorio.Tests;

public class ListTests
{
    private const string ApiKey = "cb54ac4fd16142469f2d84fc1bbebd84XXXDEADXXX";

    private static (MonitorioClient Client, FakeHttpMessageHandler Http) Build()
    {
        var http = new FakeHttpMessageHandler();
        var options = new MonitorioOptions { ApiKey = ApiKey, ApiVersion = null, Environment = null, RetryBackoff = TimeSpan.Zero };
        return (new MonitorioClient(options, http), http);
    }

    private static string Page(params string[] keys) =>
        "{\"monitors\":[" + string.Join(",", keys.Select(k => $"{{\"key\":\"{k}\",\"name\":\"Monitor {k}\",\"type\":\"job\"}}")) + "]}";

    [Fact]
    public async Task List_with_keys_fetches_each_monitor_individually()
    {
        var (client, http) = Build();
        http.Respond(HttpStatusCode.OK, "{\"key\":\"key1\",\"name\":\"Monitor 1\",\"type\":\"job\"}")
            .Respond(HttpStatusCode.OK, "{\"key\":\"key2\",\"name\":\"Monitor 2\",\"type\":\"check\"}");

        var monitors = await client.ListAsync(new ListOptions { Keys = new[] { "key1", "key2" } });

        Assert.Equal(2, monitors.Count);
        Assert.Equal("key1", monitors[0].Key);
        Assert.Equal("Monitor 1", monitors[0].Data!.Name);
        Assert.Equal("check", monitors[1].Data!.Type);
        Assert.Equal(2, http.Requests.Count);
        Assert.Equal("https://monitor.io/api/monitors/key1", http.Requests[0].Path);
        Assert.Equal("https://monitor.io/api/monitors/key2", http.Requests[1].Path);
    }

    [Fact]
    public async Task List_with_filters_sends_them_as_query_params_with_default_paging()
    {
        var (client, http) = Build();
        http.Respond(HttpStatusCode.OK, Page("job1", "job2"));

        var monitors = await client.ListAsync(new ListOptions
        {
            Type = "job",
            Group = "production",
            Tag = "nightly",
            State = "failing",
            Env = "staging",
            Search = "backup",
            Sort = "name",
        });

        Assert.Equal(2, monitors.Count);
        Assert.Equal("job1", monitors[0].Key);
        Assert.Equal("job2", monitors[1].Data!.Key);
        var req = Assert.Single(http.Requests);
        Assert.Equal(HttpMethod.Get, req.Method);
        Assert.Equal("https://monitor.io/api/monitors", req.Path);
        Assert.NotNull(req.Message.Headers.Authorization);
        Assert.Equal("job", req.QueryValue("type"));
        Assert.Equal("production", req.QueryValue("group"));
        Assert.Equal("nightly", req.QueryValue("tag"));
        Assert.Equal("failing", req.QueryValue("state"));
        Assert.Equal("staging", req.QueryValue("env"));
        Assert.Equal("backup", req.QueryValue("search"));
        Assert.Equal("name", req.QueryValue("sort"));
        Assert.Equal("1", req.QueryValue("page"));
        Assert.Equal("100", req.QueryValue("pageSize"));
    }

    [Fact]
    public async Task List_with_no_options_requests_the_first_page()
    {
        var (client, http) = Build();
        http.Respond(HttpStatusCode.OK, Page("job1"));

        var monitors = await client.ListAsync();

        Assert.Single(monitors);
        var req = http.Requests.Single();
        Assert.Equal(new[] { "page", "pageSize" }, req.Query.Select(kv => kv.Key).OrderBy(k => k));
    }

    [Fact]
    public async Task List_with_explicit_page_and_page_size()
    {
        var (client, http) = Build();
        http.Respond(HttpStatusCode.OK, Page("job1"));

        await client.ListAsync(new ListOptions { Page = 3, PageSize = 25 });

        Assert.Equal("3", http.Requests.Single().QueryValue("page"));
        Assert.Equal("25", http.Requests.Single().QueryValue("pageSize"));
    }

    [Fact]
    public async Task List_auto_paginate_fetches_until_a_short_page()
    {
        var (client, http) = Build();
        http.Respond(HttpStatusCode.OK, Page("job1", "job2"))
            .Respond(HttpStatusCode.OK, Page("job3"));

        var monitors = await client.ListAsync(new ListOptions { PageSize = 2, AutoPaginate = true });

        Assert.Equal(new[] { "job1", "job2", "job3" }, monitors.Select(m => m.Key));
        Assert.Equal(2, http.Requests.Count);
        Assert.Equal("1", http.Requests[0].QueryValue("page"));
        Assert.Equal("2", http.Requests[1].QueryValue("page"));
    }

    [Fact]
    public async Task List_without_auto_paginate_stops_after_one_full_page()
    {
        var (client, http) = Build();
        http.Respond(HttpStatusCode.OK, Page("job1", "job2"));

        var monitors = await client.ListAsync(new ListOptions { PageSize = 2 });

        Assert.Equal(2, monitors.Count);
        Assert.Single(http.Requests);
    }

    [Fact]
    public async Task List_returns_empty_when_nothing_matches()
    {
        var (client, http) = Build();
        http.Respond(HttpStatusCode.OK, "{\"monitors\":[]}");

        var monitors = await client.ListAsync(new ListOptions { Type = "nonexistent" });

        Assert.Empty(monitors);
    }

    [Fact]
    public async Task List_maps_api_errors()
    {
        var (client, http) = Build();
        http.Respond(HttpStatusCode.Forbidden, "Forbidden");

        var ex = await Assert.ThrowsAsync<MonitorioApiException>(() => client.ListAsync(new ListOptions { Type = "job" }));

        Assert.Equal(403, ex.StatusCode);
        Assert.Contains("Forbidden", ex.Message);
    }
}
