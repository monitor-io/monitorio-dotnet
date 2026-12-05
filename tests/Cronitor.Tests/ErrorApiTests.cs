using System.Net;
using System.Text;
using System.Text.Json;

namespace Cronitor.Tests;

public class ErrorApiTests
{
    private const string ApiKey = "rest-api-key";
    private const string AppKey = "app_0123456789abcdef";
    private const string GroupKey = "err_0123456789abcdef";

    private static (CronitorClient Client, FakeHttpMessageHandler Http) Build(Action<CronitorOptions>? configure = null)
    {
        var http = new FakeHttpMessageHandler();
        var options = new CronitorOptions { ApiKey = ApiKey, ApiVersion = "2025-01-01", RetryBackoff = TimeSpan.Zero, Retries = 0 };
        configure?.Invoke(options);
        return (new CronitorClient(options, http), http);
    }

    private static string Rows(string listKey, IEnumerable<string> keys) =>
        JsonSerializer.Serialize(new Dictionary<string, object> { [listKey] = keys.Select(k => new { key = k }).ToList() });

    [Fact]
    public async Task CreateErrorApp_posts_the_name_and_attributes_with_basic_auth()
    {
        var (client, http) = Build();
        http.Respond(HttpStatusCode.Created, $"{{\"key\":\"{AppKey}\",\"name\":\"Billing API\",\"ingest_key\":\"ik_1\"}}");

        var app = await client.CreateErrorAppAsync("Billing API", new Dictionary<string, object?> { ["filter_browser_extensions"] = false });

        var request = Assert.Single(http.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://cronitor.io/api/error-apps", request.Path);
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes(ApiKey + ":")), request.Header("Authorization"));
        Assert.Equal("2025-01-01", request.Header("Cronitor-Version"));
        Assert.StartsWith("application/json", request.ContentType);
        using var body = JsonDocument.Parse(request.Body!);
        Assert.Equal("Billing API", body.RootElement.GetProperty("name").GetString());
        Assert.False(body.RootElement.GetProperty("filter_browser_extensions").GetBoolean());
        Assert.Equal(AppKey, app.Key);
        Assert.Equal("Billing API", app.Name);
        Assert.Equal("ik_1", app.IngestKey);
    }

    [Fact]
    public async Task ListErrorApps_returns_one_page()
    {
        var (client, http) = Build();
        http.Respond(HttpStatusCode.OK, Rows("data", new[] { AppKey, "app_1111111111111111" }));

        var apps = await client.ListErrorAppsAsync(new ErrorAppListOptions { Page = 3, PageSize = 2 });

        Assert.Equal(new[] { AppKey, "app_1111111111111111" }, apps.Select(a => a.Key));
        Assert.Equal("app_1111111111111111", apps[1].Data!.Value.GetProperty("key").GetString());
        var request = Assert.Single(http.Requests);
        Assert.Equal("https://cronitor.io/api/error-apps", request.Path);
        Assert.Equal("3", request.QueryValue("page"));
        Assert.Equal("2", request.QueryValue("pageSize"));
    }

    [Fact]
    public async Task Listing_every_page_returns_every_row_and_asks_for_at_most_200_rows_a_page()
    {
        var (client, http) = Build();
        var keys = Enumerable.Range(0, 450).Select(i => $"err_{i:x16}").ToList();
        http.Respond(HttpStatusCode.OK, Rows("errors", keys.Take(200)))
            .Respond(HttpStatusCode.OK, Rows("errors", keys.Skip(200).Take(200)))
            .Respond(HttpStatusCode.OK, Rows("errors", keys.Skip(400)));

        var groups = await client.ListErrorGroupsAsync(new ErrorGroupListOptions { PageSize = 500, AutoPaginate = true });

        Assert.Equal(keys, groups.Select(g => g.Key));
        Assert.Equal(new[] { "1", "2", "3" }, http.Requests.Select(r => r.QueryValue("page")));
        Assert.All(http.Requests, r => Assert.Equal("200", r.QueryValue("pageSize")));
    }

    [Fact]
    public async Task ErrorApp_fetch_update_delete_and_rotate_key_use_the_app_endpoints()
    {
        var (client, http) = Build();
        http.Respond(HttpStatusCode.OK, $"{{\"key\":\"{AppKey}\",\"name\":\"Old\"}}")
            .Respond(HttpStatusCode.OK, $"{{\"key\":\"{AppKey}\",\"name\":\"New\"}}")
            .Respond(HttpStatusCode.OK, $"{{\"key\":\"{AppKey}\",\"name\":\"New\",\"ingest_key\":\"ik_rotated\"}}")
            .Respond(HttpStatusCode.NoContent);
        var app = client.ErrorApp(AppKey);

        Assert.Equal("Old", (await app.FetchAsync()).GetProperty("name").GetString());
        Assert.Same(app, await app.UpdateAsync("New"));
        Assert.Equal("New", app.Name);
        await app.RotateKeyAsync();
        Assert.Equal("ik_rotated", app.IngestKey);
        await app.DeleteAsync();

        Assert.Equal(
            new[]
            {
                $"GET https://cronitor.io/api/error-apps/{AppKey}",
                $"PATCH https://cronitor.io/api/error-apps/{AppKey}",
                $"POST https://cronitor.io/api/error-apps/{AppKey}/rotate-key",
                $"DELETE https://cronitor.io/api/error-apps/{AppKey}",
            },
            http.Requests.Select(r => $"{r.Method} {r.Path}"));
        Assert.Equal("{\"name\":\"New\"}", http.Requests[1].Body);
    }

    [Fact]
    public async Task ListErrorGroups_sends_the_filters()
    {
        var (client, http) = Build();
        http.Respond(HttpStatusCode.OK, Rows("errors", new[] { GroupKey }));

        var groups = await client.ListErrorGroupsAsync(new ErrorGroupListOptions
        {
            App = AppKey,
            Env = "production",
            Status = "open",
            Level = "error",
            Start = "2026-01-01",
            End = "2026-02-01",
            Q = "timeout",
            OrderBy = "-last_seen",
        });

        Assert.Equal(GroupKey, Assert.Single(groups).Key);
        var request = Assert.Single(http.Requests);
        Assert.Equal("https://cronitor.io/api/errors", request.Path);
        Assert.Equal(
            new[] { "app", "env", "status", "level", "start", "end", "q", "orderBy", "page", "pageSize" },
            request.Query.Select(kv => kv.Key));
        Assert.Equal("-last_seen", request.QueryValue("orderBy"));
        Assert.Equal("50", request.QueryValue("pageSize"));
    }

    [Fact]
    public async Task ErrorGroup_fetch_update_events_and_event_use_the_group_endpoints()
    {
        var (client, http) = Build();
        const string eventId = "0123456789abcdef0123456789abcdef";
        http.Respond(HttpStatusCode.OK, $"{{\"key\":\"{GroupKey}\",\"status\":\"open\"}}")
            .Respond(HttpStatusCode.OK, $"{{\"key\":\"{GroupKey}\",\"status\":\"resolved\"}}")
            .Respond(HttpStatusCode.OK, "{\"events\":[],\"next_cursor\":null}")
            .Respond(HttpStatusCode.OK, $"{{\"event_id\":\"{eventId}\"}}");
        var group = client.ErrorGroup(GroupKey);

        Assert.Equal("open", (await group.FetchAsync()).GetProperty("status").GetString());
        await group.UpdateAsync("resolved", env: "production");
        Assert.Equal("resolved", group.Data!.Value.GetProperty("status").GetString());
        var events = await group.EventsAsync(env: "production", cursor: "c2", limit: 10);
        var single = await group.EventAsync(eventId);

        Assert.Equal(JsonValueKind.Array, events.GetProperty("events").ValueKind);
        Assert.Equal(eventId, single.GetProperty("event_id").GetString());
        Assert.Equal(
            new[]
            {
                $"GET https://cronitor.io/api/errors/{GroupKey}",
                $"PATCH https://cronitor.io/api/errors/{GroupKey}",
                $"GET https://cronitor.io/api/errors/{GroupKey}/events",
                $"GET https://cronitor.io/api/errors/{GroupKey}/events/{eventId}",
            },
            http.Requests.Select(r => $"{r.Method} {r.Path}"));
        Assert.Equal("{\"status\":\"resolved\",\"env\":\"production\"}", http.Requests[1].Body);
        Assert.Equal("limit=10&env=production&cursor=c2", http.Requests[2].Uri.Query.TrimStart('?'));
    }

    [Fact]
    public async Task Error_api_failures_raise_the_matching_exceptions()
    {
        var (client, http) = Build();
        http.Respond(HttpStatusCode.NotFound)
            .Respond(HttpStatusCode.NotFound)
            .Respond(HttpStatusCode.Unauthorized, "{\"error\":\"bad key\"}")
            .Respond(HttpStatusCode.BadRequest, "{\"name\":\"required\"}")
            .Respond(HttpStatusCode.InternalServerError, "boom");

        await Assert.ThrowsAsync<ErrorAppNotFoundException>(() => client.ErrorApp(AppKey).FetchAsync());
        await Assert.ThrowsAsync<ErrorGroupNotFoundException>(() => client.ErrorGroup(GroupKey).FetchAsync());
        await Assert.ThrowsAsync<AuthenticationException>(() => client.ListErrorAppsAsync());
        await Assert.ThrowsAsync<ApiValidationException>(() => client.CreateErrorAppAsync(""));
        var unexpected = await Assert.ThrowsAsync<CronitorApiException>(() => client.ListErrorGroupsAsync());
        Assert.Equal(500, unexpected.StatusCode);
    }

    [Fact]
    public async Task Error_api_calls_without_an_api_key_throw_before_sending()
    {
        var (client, http) = Build(o => o.ApiKey = null);

        await Assert.ThrowsAsync<AuthenticationException>(() => client.ListErrorGroupsAsync());
        await Assert.ThrowsAsync<AuthenticationException>(() => client.ErrorApp(AppKey).FetchAsync());

        await client.ErrorApp(AppKey, apiKey: "per-call").FetchAsync();

        var request = Assert.Single(http.Requests);
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes("per-call:")), request.Header("Authorization"));
    }
}
