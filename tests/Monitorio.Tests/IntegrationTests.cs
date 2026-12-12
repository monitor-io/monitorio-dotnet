using System.Text.Json;

namespace Monitorio.Tests;

/// <summary>
/// Tests that talk to the real Monitor.io API. They run only when MONITORIO_TEST_API_KEY (or CRONITOR_TEST_API_KEY) is set:
/// <c>MONITORIO_TEST_API_KEY=... dotnet test</c>.
/// </summary>
public class IntegrationTests
{
    private const string SkipReason = "Set MONITORIO_TEST_API_KEY environment variable to run integration tests";

    private static readonly string? IntegrationApiKey =
        System.Environment.GetEnvironmentVariable("MONITORIO_TEST_API_KEY")
        ?? System.Environment.GetEnvironmentVariable("CRONITOR_TEST_API_KEY");

    private static MonitorioClient Client() => new(new MonitorioOptions { ApiKey = IntegrationApiKey });

    [IntegrationFact]
    public async Task List_all_monitors()
    {
        var monitors = await Client().ListAsync();

        Assert.NotNull(monitors);
        if (monitors.Count > 0)
        {
            Assert.NotNull(monitors[0].Data!.Key);
            Assert.NotNull(monitors[0].Data!.Name);
        }
    }

    [IntegrationFact]
    public async Task List_all_monitors_auto_paginate()
    {
        var client = Client();

        var all = await client.ListAsync(new ListOptions { AutoPaginate = true });
        var firstPage = await client.ListAsync(new ListOptions { PageSize = 100 });

        Assert.True(all.Count >= firstPage.Count);
    }

    [IntegrationFact]
    public async Task List_with_pagination()
    {
        var monitors = await Client().ListAsync(new ListOptions { PageSize = 5 });

        Assert.True(monitors.Count <= 5);
    }

    [IntegrationFact]
    public async Task List_with_filter()
    {
        var monitors = await Client().ListAsync(new ListOptions { Type = "job" });

        Assert.All(monitors, m => Assert.Equal("job", m.Data!.Type));
    }

    [IntegrationFact]
    public async Task List_with_search()
    {
        var monitors = await Client().ListAsync(new ListOptions { Search = "test job" });

        Assert.NotNull(monitors);
    }

    [IntegrationFact]
    public async Task List_specific_keys()
    {
        var client = Client();
        var sample = await client.ListAsync(new ListOptions { PageSize = 2 });
        if (sample.Count == 0)
        {
            return; // nothing to fetch in this account
        }

        var keys = sample.Select(m => m.Data!.Key!).ToList();
        var monitors = await client.ListAsync(new ListOptions { Keys = keys });

        Assert.Equal(keys.Count, monitors.Count);
        Assert.Equal(keys.OrderBy(k => k), monitors.Select(m => m.Data!.Key).OrderBy(k => k));
    }

    [IntegrationFact]
    public async Task Monitor_data_structure()
    {
        var monitors = await Client().ListAsync(new ListOptions { PageSize = 1 });
        if (monitors.Count == 0)
        {
            return;
        }

        var data = monitors[0].Data!;
        Assert.NotNull(data.Key);
        Assert.NotNull(data.Name);
        Assert.NotNull(data.Type);
        Assert.Equal(JsonValueKind.Object, data.Get("attributes")!.Value.ValueKind);
        Assert.NotNull(data.GetString("attributes", "code"));
        Assert.Contains(data.Key!, data.ToString());
        Assert.Contains("\n", data.ToString());
    }

    [IntegrationFact]
    public async Task Ping_endpoints_accept_every_state()
    {
        // a reserved monitor key for running integration tests against ingest.monitor.io
        var monitor = Client().Monitor("d3x0c1");

        Assert.True(await monitor.PingAsync());
        foreach (var state in new[] { PingState.Run, PingState.Complete, PingState.Fail, PingState.Ok })
        {
            Assert.True(await monitor.PingAsync(new PingOptions { State = state }));
        }
    }

    private sealed class IntegrationFactAttribute : FactAttribute
    {
        public IntegrationFactAttribute()
        {
            if (string.IsNullOrEmpty(IntegrationApiKey))
            {
                Skip = SkipReason;
            }
        }
    }
}
