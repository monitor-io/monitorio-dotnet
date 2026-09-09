using System;
using System.Globalization;

namespace Cronitor;

/// <summary>
/// Package configuration. Every setting defaults to its <c>CRONITOR_*</c> environment
/// variable when one is set, and can be overridden in code.
/// </summary>
public sealed class CronitorOptions
{
    /// <summary>Default timeout for Monitor API calls when <c>CRONITOR_TIMEOUT</c> is unset.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Timeout applied to telemetry pings.</summary>
    public static readonly TimeSpan PingTimeout = TimeSpan.FromSeconds(5);

    /// <summary>Default base URL of the telemetry ping API.</summary>
    public const string DefaultPingBaseUrl = "https://cronitor.link/p";

    /// <summary>Default base URL of the Monitor API.</summary>
    public const string DefaultMonitorApiBaseUrl = "https://cronitor.io/api/monitors";

    /// <summary>Creates options populated from the <c>CRONITOR_*</c> environment variables.</summary>
    public CronitorOptions()
    {
        ApiKey = Env("CRONITOR_API_KEY");
        ApiVersion = Env("CRONITOR_API_VERSION");
        Environment = Env("CRONITOR_ENVIRONMENT");
        ConfigPath = Env("CRONITOR_CONFIG");
        Timeout = ParseTimeout(Env("CRONITOR_TIMEOUT")) ?? DefaultTimeout;
    }

    /// <summary>API key, from <c>CRONITOR_API_KEY</c>. Find yours at https://cronitor.io/settings/api.</summary>
    public string? ApiKey { get; set; }

    /// <summary>API version, from <c>CRONITOR_API_VERSION</c>. Sent as the <c>Cronitor-Version</c> header when set.</summary>
    public string? ApiVersion { get; set; }

    /// <summary>Environment name, from <c>CRONITOR_ENVIRONMENT</c>. Sent as the <c>env</c> ping parameter when set.</summary>
    public string? Environment { get; set; }

    /// <summary>Timeout for Monitor API calls, from <c>CRONITOR_TIMEOUT</c> (seconds). Defaults to 10 seconds.</summary>
    public TimeSpan Timeout { get; set; }

    /// <summary>Path to the <c>cronitor.yaml</c> config file, from <c>CRONITOR_CONFIG</c>.</summary>
    public string? ConfigPath { get; set; }

    /// <summary>Base URL for telemetry pings. Overridable so tests can target a local server.</summary>
    public string PingBaseUrl { get; set; } = DefaultPingBaseUrl;

    /// <summary>Base URL for the Monitor API. Overridable so tests can target a local server.</summary>
    public string MonitorApiBaseUrl { get; set; } = DefaultMonitorApiBaseUrl;

    /// <summary>Number of retries on connection errors and 5xx responses.</summary>
    public int Retries { get; set; } = 3;

    /// <summary>Base delay for exponential backoff between retries.</summary>
    public TimeSpan RetryBackoff { get; set; } = TimeSpan.FromMilliseconds(300);

    private static string? Env(string name)
    {
        var value = System.Environment.GetEnvironmentVariable(name);
        return string.IsNullOrEmpty(value) ? null : value;
    }

    private static TimeSpan? ParseTimeout(string? raw)
    {
        if (raw is null)
        {
            return null;
        }

        if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) && seconds > 0)
        {
            return TimeSpan.FromSeconds(seconds);
        }

        throw new FormatException($"CRONITOR_TIMEOUT must be a positive number of seconds, got '{raw}'.");
    }
}
