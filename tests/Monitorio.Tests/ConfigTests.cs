using System.Net;
using Microsoft.Extensions.Logging;

namespace Monitorio.Tests;

public class ConfigTests
{
    private const string ApiKey = "cb54ac4fd16142469f2d84fc1bbebd84XXXDEADXXX";

    private static readonly string YamlPath = Path.Combine(AppContext.BaseDirectory, "Fixtures", "monitorio.yaml");

    private static (MonitorioClient Client, FakeHttpMessageHandler Http, TestLogger Log) Build(Action<MonitorioOptions>? configure = null)
    {
        var http = new FakeHttpMessageHandler();
        var log = new TestLogger();
        var options = new MonitorioOptions { ApiKey = ApiKey, ApiVersion = null, Environment = null, ConfigPath = null, RetryBackoff = TimeSpan.Zero };
        configure?.Invoke(options);
        return (new MonitorioClient(options, http, log), http, log);
    }

    [Fact]
    public void ReadConfig_parses_the_yaml_and_remembers_the_path()
    {
        var (client, _, _) = Build();

        var data = client.ReadConfig(YamlPath);

        Assert.Contains("jobs", data.Keys);
        Assert.Contains("checks", data.Keys);
        Assert.Contains("heartbeats", data.Keys);
        var jobs = Assert.IsAssignableFrom<IDictionary<string, object?>>(data["jobs"]);
        Assert.Equal(3, jobs.Count);
        var job = Assert.IsAssignableFrom<IDictionary<string, object?>>(jobs["replenishment-report"]);
        Assert.Equal("0 * * * *", job["schedule"]);
        Assert.Equal(YamlPath, client.Options.ConfigPath);
    }

    [Fact]
    public void ReadConfig_uses_the_configured_path_when_none_is_given()
    {
        var (client, _, _) = Build(o => o.ConfigPath = YamlPath);

        var data = client.ReadConfig();

        Assert.Contains("jobs", data.Keys);
    }

    [Fact]
    public void ReadConfig_without_a_path_throws_ConfigValidationException()
    {
        var (client, _, _) = Build();

        Assert.Throws<ConfigValidationException>(() => client.ReadConfig());
    }

    [Fact]
    public void ReadConfig_with_a_missing_file_throws_ConfigValidationException()
    {
        var (client, _, _) = Build();

        Assert.Throws<ConfigValidationException>(() => client.ReadConfig("/nonexistent/monitorio.yaml"));
    }

    [Fact]
    public async Task ValidateConfig_puts_the_yaml_with_rollback_and_logs_the_count()
    {
        var (client, http, log) = Build(o => o.ConfigPath = YamlPath);
        http.Respond(HttpStatusCode.OK, File.ReadAllText(YamlPath), "application/yaml");

        var ok = await client.ValidateConfigAsync();

        Assert.True(ok);
        var req = Assert.Single(http.Requests);
        Assert.Equal(HttpMethod.Put, req.Method);
        Assert.Equal("https://monitor.io/api/monitors.yaml", req.Path);
        Assert.Contains("rollback: true", req.Body);
        Assert.Contains("replenishment-report:", req.Body);
        Assert.Contains("monitorio-homepage:", req.Body);
        Assert.Contains("production-deploy:", req.Body);
        var entry = Assert.Single(log.Entries);
        Assert.Equal(LogLevel.Information, entry.Level);
        Assert.Equal("5 monitors validated.", entry.Message);
    }

    [Fact]
    public async Task ApplyConfig_puts_the_yaml_without_rollback_and_logs_the_count()
    {
        var (client, http, log) = Build(o => o.ConfigPath = YamlPath);
        http.Respond(HttpStatusCode.OK, "jobs:\n  only-one:\n    schedule: '* * * * *'\n", "application/yaml");

        var ok = await client.ApplyConfigAsync();

        Assert.True(ok);
        Assert.DoesNotContain("rollback", http.Requests.Single().Body);
        Assert.Equal("1 monitor synced.", Assert.Single(log.Entries).Message);
    }

    [Fact]
    public async Task ApplyConfig_counts_error_monitors_under_errors()
    {
        var (client, http, log) = Build(o => o.ConfigPath = YamlPath);
        http.Respond(
            HttpStatusCode.OK,
            "jobs:\n  only-one:\n    schedule: '* * * * *'\nerrors:\n  billing-errors:\n    type: error\n    assertions:\n      - error.new = 0\n",
            "application/yaml");

        Assert.True(await client.ApplyConfigAsync());

        Assert.Equal("2 monitors synced.", Assert.Single(log.Entries).Message);
    }

    [Fact]
    public async Task ApplyConfig_without_a_config_path_throws()
    {
        var (client, _, _) = Build();

        await Assert.ThrowsAsync<ConfigValidationException>(() => client.ApplyConfigAsync());
        await Assert.ThrowsAsync<ConfigValidationException>(() => client.ValidateConfigAsync());
    }

    [Fact]
    public async Task ApplyConfig_returns_false_and_logs_on_api_validation_error()
    {
        var (client, http, log) = Build(o => o.ConfigPath = YamlPath);
        http.Respond(HttpStatusCode.BadRequest, "schedule is invalid");

        var ok = await client.ApplyConfigAsync();

        Assert.False(ok);
        var entry = Assert.Single(log.Entries);
        Assert.Equal(LogLevel.Error, entry.Level);
        Assert.Contains("schedule is invalid", entry.Message);
    }

    [Fact]
    public async Task GenerateConfig_writes_as_yaml_to_the_config_path()
    {
        var target = Path.Combine(Path.GetTempPath(), $"monitorio-{Guid.NewGuid():N}.yaml");
        var (client, http, _) = Build(o => o.ConfigPath = target);
        http.Respond(HttpStatusCode.OK, "jobs:\n  a:\n    schedule: '* * * * *'\n", "application/yaml");

        try
        {
            await client.GenerateConfigAsync();

            Assert.Equal("https://monitor.io/api/monitors.yaml", http.Requests.Single().Path);
            Assert.Equal("jobs:\n  a:\n    schedule: '* * * * *'\n", File.ReadAllText(target));
        }
        finally
        {
            File.Delete(target);
        }
    }

    [Fact]
    public void DefaultConfigPath_is_monitorio_yaml_and_falls_back_to_cronitor_yaml()
    {
        Assert.Equal("./monitorio.yaml", MonitorioClient.DefaultConfigPath);

        var tempDir = Path.Combine(Path.GetTempPath(), $"monitorio-cfg-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            Assert.Null(MonitorioClient.ResolveConfigPath(null, null, tempDir));

            var legacyPath = Path.Combine(tempDir, "cronitor.yaml");
            File.WriteAllText(legacyPath, "jobs:\n  legacy:\n    schedule: '* * * * *'\n");
            Assert.Equal(legacyPath, MonitorioClient.ResolveConfigPath(null, null, tempDir));

            var primaryPath = Path.Combine(tempDir, "monitorio.yaml");
            File.WriteAllText(primaryPath, "jobs:\n  primary:\n    schedule: '* * * * *'\n");
            Assert.Equal(primaryPath, MonitorioClient.ResolveConfigPath(null, null, tempDir));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }
}
