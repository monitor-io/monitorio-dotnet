namespace Monitorio.Tests;

[Collection("env")]
public class MonitorioOptionsTests
{
    private static readonly string[] OptionVariables =
    {
        "MONITORIO_API_KEY",
        "MONITORIO_API_VERSION",
        "MONITORIO_ENVIRONMENT",
        "MONITORIO_TIMEOUT",
        "MONITORIO_CONFIG",
        "CRONITOR_API_KEY",
        "CRONITOR_API_VERSION",
        "CRONITOR_ENVIRONMENT",
        "CRONITOR_TIMEOUT",
        "CRONITOR_CONFIG",
    };

    private static EnvScope CleanEnv(params (string Name, string? Value)[] vars) =>
        EnvScope.Set(OptionVariables.Select(name => (name, (string?)null)).Concat(vars).ToArray());

    [Fact]
    public void Options_read_defaults_from_monitorio_environment_variables()
    {
        using var _ = CleanEnv(
            ("MONITORIO_API_KEY", "env-key"),
            ("MONITORIO_API_VERSION", "2020-10-01"),
            ("MONITORIO_ENVIRONMENT", "staging"),
            ("MONITORIO_TIMEOUT", "30"),
            ("MONITORIO_CONFIG", "/tmp/monitorio.yaml"));

        var options = new MonitorioOptions();

        Assert.Equal("env-key", options.ApiKey);
        Assert.Equal("2020-10-01", options.ApiVersion);
        Assert.Equal("staging", options.Environment);
        Assert.Equal(TimeSpan.FromSeconds(30), options.Timeout);
        Assert.Equal("/tmp/monitorio.yaml", options.ConfigPath);
    }

    [Fact]
    public void Options_fall_back_to_cronitor_environment_variables()
    {
        using var _ = CleanEnv(
            ("CRONITOR_API_KEY", "legacy-key"),
            ("CRONITOR_API_VERSION", "2020-10-01"),
            ("CRONITOR_ENVIRONMENT", "staging"),
            ("CRONITOR_TIMEOUT", "30"),
            ("CRONITOR_CONFIG", "/tmp/cronitor.yaml"));

        var options = new MonitorioOptions();

        Assert.Equal("legacy-key", options.ApiKey);
        Assert.Equal("2020-10-01", options.ApiVersion);
        Assert.Equal("staging", options.Environment);
        Assert.Equal(TimeSpan.FromSeconds(30), options.Timeout);
        Assert.Equal("/tmp/cronitor.yaml", options.ConfigPath);
    }

    [Fact]
    public void Monitorio_environment_variables_take_precedence_over_cronitor_fallbacks()
    {
        using var _ = CleanEnv(
            ("MONITORIO_API_KEY", "new-key"),
            ("CRONITOR_API_KEY", "old-key"),
            ("MONITORIO_API_VERSION", "2025-01-01"),
            ("CRONITOR_API_VERSION", "2020-10-01"),
            ("MONITORIO_ENVIRONMENT", "prod"),
            ("CRONITOR_ENVIRONMENT", "staging"),
            ("MONITORIO_TIMEOUT", "45"),
            ("CRONITOR_TIMEOUT", "15"),
            ("MONITORIO_CONFIG", "/tmp/monitorio.yaml"),
            ("CRONITOR_CONFIG", "/tmp/cronitor.yaml"));

        var options = new MonitorioOptions();

        Assert.Equal("new-key", options.ApiKey);
        Assert.Equal("2025-01-01", options.ApiVersion);
        Assert.Equal("prod", options.Environment);
        Assert.Equal(TimeSpan.FromSeconds(45), options.Timeout);
        Assert.Equal("/tmp/monitorio.yaml", options.ConfigPath);
    }

    [Fact]
    public void Options_have_sensible_defaults_when_env_is_empty()
    {
        using var _ = CleanEnv();

        var options = new MonitorioOptions();

        Assert.Null(options.ApiKey);
        Assert.Null(options.ApiVersion);
        Assert.Null(options.Environment);
        Assert.Equal(TimeSpan.FromSeconds(10), options.Timeout);
        Assert.Null(options.ConfigPath);
        Assert.Equal("https://monitor.io/api/monitors", options.MonitorApiBaseUrl);
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("0")]
    [InlineData("-5")]
    [InlineData("NaN")]
    [InlineData("1e300")]
    public void A_timeout_that_is_not_a_positive_number_gives_ten_seconds(string raw)
    {
        using var _ = CleanEnv(("MONITORIO_TIMEOUT", raw));

        Assert.Equal(TimeSpan.FromSeconds(10), new MonitorioOptions().Timeout);
    }

    [Fact]
    public void Options_are_settable_in_code()
    {
        var options = new MonitorioOptions
        {
            ApiKey = "code-key",
            ApiVersion = "v1",
            Environment = "prod",
            Timeout = TimeSpan.FromSeconds(3),
            ConfigPath = "./monitorio.yaml",
        };

        Assert.Equal("code-key", options.ApiKey);
        Assert.Equal("v1", options.ApiVersion);
        Assert.Equal("prod", options.Environment);
        Assert.Equal(TimeSpan.FromSeconds(3), options.Timeout);
        Assert.Equal("./monitorio.yaml", options.ConfigPath);
    }

    [Fact]
    public void All_exceptions_derive_from_MonitorioException()
    {
        Assert.IsAssignableFrom<MonitorioException>(new MonitorNotFoundException("x"));
        Assert.IsAssignableFrom<MonitorioException>(new ConfigValidationException("x"));
        Assert.IsAssignableFrom<MonitorioException>(new ApiValidationException("x"));
        Assert.IsAssignableFrom<MonitorioException>(new AuthenticationException("x"));
        Assert.IsAssignableFrom<MonitorioException>(new MonitorioApiException("x"));
        Assert.IsAssignableFrom<Exception>(new MonitorioException("x"));
    }
}

/// <summary>Temporarily sets environment variables, restoring them on dispose.</summary>
public sealed class EnvScope : IDisposable
{
    private readonly List<(string Name, string? Previous)> _saved = new();

    public static EnvScope Set(params (string Name, string? Value)[] vars)
    {
        var scope = new EnvScope();
        foreach (var (name, value) in vars)
        {
            scope._saved.Add((name, System.Environment.GetEnvironmentVariable(name)));
            System.Environment.SetEnvironmentVariable(name, value);
        }

        return scope;
    }

    public void Dispose()
    {
        foreach (var (name, previous) in _saved)
        {
            System.Environment.SetEnvironmentVariable(name, previous);
        }
    }
}

[CollectionDefinition("env", DisableParallelization = true)]
public class EnvCollection
{
}
