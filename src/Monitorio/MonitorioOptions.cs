using System;
using System.Collections.Generic;
using System.Globalization;

namespace Monitorio;

/// <summary>
/// Package configuration. Every setting defaults to its <c>MONITORIO_*</c> environment
/// variable (falling back to <c>CRONITOR_*</c>) when one is set, and can be overridden in code.
/// </summary>
public sealed class MonitorioOptions
{
    /// <summary>Default timeout for Monitor API calls when <c>MONITORIO_TIMEOUT</c> / <c>CRONITOR_TIMEOUT</c> is unset.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Default of <see cref="IngestTimeout"/> when <c>MONITORIO_INGEST_TIMEOUT</c> / <c>CRONITOR_INGEST_TIMEOUT</c> is unset.</summary>
    public static readonly TimeSpan DefaultIngestTimeout = TimeSpan.FromSeconds(5);

    /// <summary>Default of <see cref="IngestUrl"/>: the host of telemetry pings and error events.</summary>
    public const string DefaultIngestUrl = "https://ingest.monitor.io";

    /// <summary>Default base URL of the Monitor API.</summary>
    public const string DefaultMonitorApiBaseUrl = "https://monitor.io/api/monitors";

    /// <summary>Default of <see cref="MaxBreadcrumbs"/>.</summary>
    public const int DefaultMaxBreadcrumbs = 100;

    // The longest delay a CancellationTokenSource accepts on every target framework.
    private static readonly TimeSpan MaxTimeout = TimeSpan.FromMilliseconds(int.MaxValue);

    /// <summary>Creates options populated from the <c>MONITORIO_*</c> (or fallback <c>CRONITOR_*</c>) environment variables.</summary>
    public MonitorioOptions()
    {
        ApiKey = Env("MONITORIO_API_KEY", "CRONITOR_API_KEY");
        ApiVersion = Env("MONITORIO_API_VERSION", "CRONITOR_API_VERSION");
        Environment = Env("MONITORIO_ENVIRONMENT", "CRONITOR_ENVIRONMENT");
        ConfigPath = Env("MONITORIO_CONFIG", "CRONITOR_CONFIG");
        Timeout = ParseSeconds(Env("MONITORIO_TIMEOUT", "CRONITOR_TIMEOUT"), DefaultTimeout);
        IngestKey = Env("MONITORIO_INGEST_KEY", "CRONITOR_INGEST_KEY");
        IngestUrl = Env("MONITORIO_INGEST_URL", "CRONITOR_INGEST_URL") ?? DefaultIngestUrl;
        IngestTimeout = ParseSeconds(Env("MONITORIO_INGEST_TIMEOUT", "CRONITOR_INGEST_TIMEOUT"), DefaultIngestTimeout);
        Release = Env("MONITORIO_RELEASE", "CRONITOR_RELEASE");
    }

    /// <summary>
    /// API key, from <c>MONITORIO_API_KEY</c> (fallback <c>CRONITOR_API_KEY</c>). Find yours at https://monitor.io/settings/api.
    /// Monitor sync and every REST API call need it. Telemetry pings are sent with it when it
    /// is set, and with the <see cref="IngestKey"/> when it is not.
    /// </summary>
    public string? ApiKey { get; set; }

    /// <summary>API version, from <c>MONITORIO_API_VERSION</c> (fallback <c>CRONITOR_API_VERSION</c>). Sent as the <c>Cronitor-Version</c> header when set.</summary>
    public string? ApiVersion { get; set; }

    /// <summary>Environment name, from <c>MONITORIO_ENVIRONMENT</c> (fallback <c>CRONITOR_ENVIRONMENT</c>). Sent as the <c>env</c> ping parameter when set.</summary>
    public string? Environment { get; set; }

    /// <summary>
    /// Timeout for Monitor API calls, from <c>MONITORIO_TIMEOUT</c> (fallback <c>CRONITOR_TIMEOUT</c>, seconds). Defaults to 10 seconds,
    /// which is also used when the variable is not a positive number.
    /// </summary>
    public TimeSpan Timeout { get; set; }

    /// <summary>Path to the <c>monitorio.yaml</c> config file, from <c>MONITORIO_CONFIG</c> (fallback <c>CRONITOR_CONFIG</c>).</summary>
    public string? ConfigPath { get; set; }

    /// <summary>
    /// Ingest key of an Error App, from <c>MONITORIO_INGEST_KEY</c> (fallback <c>CRONITOR_INGEST_KEY</c>). Exceptions and messages are
    /// captured only when it is set. It is a bare token: a URL or a DSN is not accepted.
    /// Without an <see cref="ApiKey"/> it is also the key telemetry pings are sent with, so
    /// an ingest key alone sends both error events and job pings.
    /// </summary>
    public string? IngestKey { get; set; }

    /// <summary>
    /// The host that telemetry pings and error events are sent to, from
    /// <c>MONITORIO_INGEST_URL</c> (fallback <c>CRONITOR_INGEST_URL</c>). Defaults to <c>https://ingest.monitor.io</c>; EU accounts set
    /// <c>https://eu.ingest.monitor.io</c> (<c>https://eu.cronitor.link</c> is treated the same).
    /// A value without a scheme gets <c>https://</c> and a path prefix is kept. Pings go to
    /// <c>/p/&lt;key&gt;/&lt;monitor&gt;</c> and error events to <c>/e</c> under this URL.
    /// <para>
    /// When a Monitor.io host gives no HTTP response (DNS, connection, TLS or timeout), the request
    /// goes to the next host of the same region: <c>https://ingest.monitor.io</c>,
    /// <c>https://cronitor.link</c>, then <c>https://monitor.io</c>, and in the EU
    /// <c>https://eu.ingest.monitor.io</c>, then <c>https://eu.cronitor.link</c>. Pings and
    /// error events use the same hosts. Each host is tried once, so a request waits at most
    /// <see cref="IngestTimeout"/> for each of them. A later host that answered is tried first
    /// for the next 5 minutes. Any other URL, such as a proxy, is used alone.
    /// </para>
    /// </summary>
    public string IngestUrl { get; set; }

    /// <summary>
    /// Time allowed for each telemetry ping and each error event request, from
    /// <c>MONITORIO_INGEST_TIMEOUT</c> (fallback <c>CRONITOR_INGEST_TIMEOUT</c>, seconds). Defaults to 5 seconds, which is also used when
    /// the value is not a positive duration. It applies to each host that <see cref="IngestUrl"/>
    /// stands for.
    /// </summary>
    public TimeSpan IngestTimeout { get; set; }

    /// <summary>Release of the application, from <c>MONITORIO_RELEASE</c> (fallback <c>CRONITOR_RELEASE</c>). Sent with captured events.</summary>
    public string? Release { get; set; }

    /// <summary>
    /// Whether the job wrapper sends an error event for an exception that fails a job. Defaults
    /// to <c>true</c>; <see cref="JobOptions.CaptureExceptions"/> overrides it for one job. Nothing
    /// is sent without an <see cref="IngestKey"/>.
    /// </summary>
    public bool CaptureExceptions { get; set; } = true;

    /// <summary>
    /// Whether to install process-wide handlers for <see cref="AppDomain.UnhandledException"/>
    /// and <see cref="System.Threading.Tasks.TaskScheduler.UnobservedTaskException"/> when an
    /// <see cref="IngestKey"/> is configured. Defaults to <c>true</c>. The client that holds
    /// them also handles <see cref="AppDomain.FirstChanceException"/>, only to remember the
    /// pushed scope an exception was thrown in, so that an event for a crash reported after
    /// <c>await</c> left that scope still carries it.
    /// </summary>
    public bool CaptureUnhandledExceptions { get; set; } = true;

    /// <summary>Maximum number of breadcrumbs kept per scope. Defaults to 100.</summary>
    public int MaxBreadcrumbs { get; set; } = DefaultMaxBreadcrumbs;

    /// <summary>
    /// Callback invoked before an error event is sent. Return the modified event to send it, or
    /// <c>null</c> to drop it.
    /// </summary>
    public Func<MonitorioEvent, MonitorioEvent?>? BeforeSend { get; set; }

    /// <summary>
    /// Fraction of error events to send, from <c>0.0</c> to <c>1.0</c>. Defaults to <c>1.0</c>.
    /// Values outside that range are ignored with a warning.
    /// </summary>
    public double SampleRate { get; set; } = 1.0;

    /// <summary>
    /// Namespace or type-name prefixes whose stack frames are always marked as in-app, overriding
    /// framework-assembly detection and <see cref="InAppExclude"/>.
    /// </summary>
    public IList<string> InAppInclude { get; set; } = new List<string>();

    /// <summary>
    /// Namespace or type-name prefixes whose stack frames are marked as not in-app.
    /// </summary>
    public IList<string> InAppExclude { get; set; } = new List<string>();

    /// <summary>
    /// Whether framework integrations may attach potentially personally identifiable information
    /// on their own, such as user details, IP addresses, request headers and cookies. Defaults to
    /// <c>false</c>. Nothing in this package reads it: the package never adds a user or an IP
    /// address by itself, it sends the user and request you set on a scope as given whatever
    /// this value is, and it always sends the machine name as <c>server_name</c>.
    /// </summary>
    public bool SendDefaultPii { get; set; }

    /// <summary>Base URL for the Monitor API. Overridable so tests can target a local server.</summary>
    public string MonitorApiBaseUrl { get; set; } = DefaultMonitorApiBaseUrl;

    /// <summary>
    /// Number of retries on connection errors and 5xx responses. A ping to Monitor.io's own
    /// ingest hosts is not retried on a connection error: it goes to the next host.
    /// </summary>
    public int Retries { get; set; } = 3;

    /// <summary>Base delay for exponential backoff between retries.</summary>
    public TimeSpan RetryBackoff { get; set; } = TimeSpan.FromMilliseconds(300);

    internal TimeSpan EffectiveIngestTimeout =>
        IngestTimeout > TimeSpan.Zero && IngestTimeout <= MaxTimeout ? IngestTimeout : DefaultIngestTimeout;

    private static string? Env(string primary, string fallback) =>
        Env(primary) ?? Env(fallback);

    private static string? Env(string name)
    {
        var value = System.Environment.GetEnvironmentVariable(name);
        return string.IsNullOrEmpty(value) ? null : value;
    }

    /// <summary>A positive number of seconds as a duration; any other value gives <paramref name="fallback"/>.</summary>
    private static TimeSpan ParseSeconds(string? raw, TimeSpan fallback)
    {
        if (raw is not null
            && double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
            && seconds > 0
            && seconds <= MaxTimeout.TotalSeconds)
        {
            return TimeSpan.FromSeconds(seconds);
        }

        return fallback;
    }
}
