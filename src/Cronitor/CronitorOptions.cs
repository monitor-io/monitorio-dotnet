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

    /// <summary>Default of <see cref="IngestTimeout"/> when <c>CRONITOR_INGEST_TIMEOUT</c> is unset.</summary>
    public static readonly TimeSpan DefaultIngestTimeout = TimeSpan.FromSeconds(5);

    /// <summary>Has no effect. Pings use <see cref="IngestTimeout"/>.</summary>
    [Obsolete("Has no effect. Pings use CronitorOptions.IngestTimeout.")]
    public static readonly TimeSpan PingTimeout = DefaultIngestTimeout;

    /// <summary>Default of <see cref="IngestUrl"/>: the host of telemetry pings and error events.</summary>
    public const string DefaultIngestUrl = "https://cronitor.link";

    /// <summary>Base URL of telemetry pings under <see cref="DefaultIngestUrl"/>.</summary>
    public const string DefaultPingBaseUrl = "https://cronitor.link/p";

    /// <summary>Default base URL of the Monitor API.</summary>
    public const string DefaultMonitorApiBaseUrl = "https://cronitor.io/api/monitors";

    // The longest delay a CancellationTokenSource accepts on every target framework.
    private static readonly TimeSpan MaxIngestTimeout = TimeSpan.FromMilliseconds(int.MaxValue);

    private string? _pingBaseUrl;

    /// <summary>Creates options populated from the <c>CRONITOR_*</c> environment variables.</summary>
    public CronitorOptions()
    {
        ApiKey = Env("CRONITOR_API_KEY");
        ApiVersion = Env("CRONITOR_API_VERSION");
        Environment = Env("CRONITOR_ENVIRONMENT");
        ConfigPath = Env("CRONITOR_CONFIG");
        Timeout = ParseTimeout(Env("CRONITOR_TIMEOUT")) ?? DefaultTimeout;
        IngestKey = Env("CRONITOR_INGEST_KEY");
        IngestUrl = Env("CRONITOR_INGEST_URL") ?? DefaultIngestUrl;
        IngestTimeout = ParseIngestTimeout(Env("CRONITOR_INGEST_TIMEOUT"));
        Release = Env("CRONITOR_RELEASE");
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

    /// <summary>
    /// Ingest key of an Error App, from <c>CRONITOR_INGEST_KEY</c>. Exceptions and messages are
    /// captured only when it is set. It is a bare token: a URL or a DSN is not accepted.
    /// </summary>
    public string? IngestKey { get; set; }

    /// <summary>
    /// The one host that telemetry pings and error events are sent to, from
    /// <c>CRONITOR_INGEST_URL</c>. Defaults to <c>https://cronitor.link</c>; EU accounts set
    /// <c>https://eu.cronitor.link</c>. A value without a scheme gets <c>https://</c> and a path
    /// prefix is kept. Pings go to <c>/p/&lt;api key&gt;/&lt;monitor&gt;</c> and error events to
    /// <c>/e</c> under this URL.
    /// </summary>
    public string IngestUrl { get; set; }

    /// <summary>
    /// Time allowed for each telemetry ping and each error event request, from
    /// <c>CRONITOR_INGEST_TIMEOUT</c> (seconds). Defaults to 5 seconds, which is also used when
    /// the value is not a positive duration.
    /// </summary>
    public TimeSpan IngestTimeout { get; set; }

    /// <summary>Release of the application, from <c>CRONITOR_RELEASE</c>. Sent with captured events.</summary>
    public string? Release { get; set; }

    /// <summary>
    /// Whether the job wrapper sends an error event for an exception that fails a job. Defaults
    /// to <c>true</c>; <see cref="JobOptions.CaptureExceptions"/> overrides it for one job. Nothing
    /// is sent without an <see cref="IngestKey"/>.
    /// </summary>
    public bool CaptureExceptions { get; set; } = true;

    /// <summary>
    /// Base URL for telemetry pings. Deprecated: set <see cref="IngestUrl"/>. When this is
    /// left unset pings go to <c>/p</c> under <see cref="IngestUrl"/>; a value set here still
    /// decides where pings go.
    /// </summary>
    public string PingBaseUrl
    {
        get => _pingBaseUrl ?? IngestEndpoint.BaseUrl(IngestUrl) + "/p";
        set => _pingBaseUrl = value;
    }

    /// <summary>Base URL for the Monitor API. Overridable so tests can target a local server.</summary>
    public string MonitorApiBaseUrl { get; set; } = DefaultMonitorApiBaseUrl;

    /// <summary>Number of retries on connection errors and 5xx responses.</summary>
    public int Retries { get; set; } = 3;

    /// <summary>Base delay for exponential backoff between retries.</summary>
    public TimeSpan RetryBackoff { get; set; } = TimeSpan.FromMilliseconds(300);

    internal TimeSpan EffectiveIngestTimeout =>
        IngestTimeout > TimeSpan.Zero && IngestTimeout <= MaxIngestTimeout ? IngestTimeout : DefaultIngestTimeout;

    private static string? Env(string name)
    {
        var value = System.Environment.GetEnvironmentVariable(name);
        return string.IsNullOrEmpty(value) ? null : value;
    }

    private static TimeSpan ParseIngestTimeout(string? raw)
    {
        if (raw is not null
            && double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
            && seconds > 0
            && seconds <= MaxIngestTimeout.TotalSeconds)
        {
            return TimeSpan.FromSeconds(seconds);
        }

        return DefaultIngestTimeout;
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
