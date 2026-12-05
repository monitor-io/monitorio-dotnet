namespace Cronitor.Tests;

[Collection("env")]
public class CronitorOptionsTests
{
    [Fact]
    public void Options_read_defaults_from_environment_variables()
    {
        using var _ = EnvScope.Set(
            ("CRONITOR_API_KEY", "env-key"),
            ("CRONITOR_API_VERSION", "2020-10-01"),
            ("CRONITOR_ENVIRONMENT", "staging"),
            ("CRONITOR_TIMEOUT", "30"),
            ("CRONITOR_CONFIG", "/tmp/cronitor.yaml"));

        var options = new CronitorOptions();

        Assert.Equal("env-key", options.ApiKey);
        Assert.Equal("2020-10-01", options.ApiVersion);
        Assert.Equal("staging", options.Environment);
        Assert.Equal(TimeSpan.FromSeconds(30), options.Timeout);
        Assert.Equal("/tmp/cronitor.yaml", options.ConfigPath);
    }

    [Fact]
    public void Options_have_sensible_defaults_when_env_is_empty()
    {
        using var _ = EnvScope.Set(
            ("CRONITOR_API_KEY", null),
            ("CRONITOR_API_VERSION", null),
            ("CRONITOR_ENVIRONMENT", null),
            ("CRONITOR_TIMEOUT", null),
            ("CRONITOR_CONFIG", null));

        var options = new CronitorOptions();

        Assert.Null(options.ApiKey);
        Assert.Null(options.ApiVersion);
        Assert.Null(options.Environment);
        Assert.Equal(TimeSpan.FromSeconds(10), options.Timeout);
        Assert.Null(options.ConfigPath);
        Assert.Equal("https://cronitor.link/p", options.PingBaseUrl);
        Assert.Equal("https://cronitor.io/api/monitors", options.MonitorApiBaseUrl);
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("0")]
    [InlineData("-5")]
    [InlineData("NaN")]
    [InlineData("1e300")]
    public void A_CRONITOR_TIMEOUT_that_is_not_a_positive_number_gives_ten_seconds(string raw)
    {
        using var _ = EnvScope.Set(("CRONITOR_TIMEOUT", raw));

        Assert.Equal(TimeSpan.FromSeconds(10), new CronitorOptions().Timeout);
    }

    [Fact]
    public void Options_are_settable_in_code()
    {
        var options = new CronitorOptions
        {
            ApiKey = "code-key",
            ApiVersion = "v1",
            Environment = "prod",
            Timeout = TimeSpan.FromSeconds(3),
            ConfigPath = "./cronitor.yaml",
        };

        Assert.Equal("code-key", options.ApiKey);
        Assert.Equal("v1", options.ApiVersion);
        Assert.Equal("prod", options.Environment);
        Assert.Equal(TimeSpan.FromSeconds(3), options.Timeout);
        Assert.Equal("./cronitor.yaml", options.ConfigPath);
    }

    [Fact]
    public void All_exceptions_derive_from_CronitorException()
    {
        Assert.IsAssignableFrom<CronitorException>(new MonitorNotFoundException("x"));
        Assert.IsAssignableFrom<CronitorException>(new ConfigValidationException("x"));
        Assert.IsAssignableFrom<CronitorException>(new ApiValidationException("x"));
        Assert.IsAssignableFrom<CronitorException>(new AuthenticationException("x"));
        Assert.IsAssignableFrom<CronitorException>(new CronitorApiException("x"));
        Assert.IsAssignableFrom<Exception>(new CronitorException("x"));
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
