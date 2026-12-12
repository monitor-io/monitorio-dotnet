using System.Collections.Generic;

namespace Monitorio;

/// <summary>Severity of a captured exception or message.</summary>
public enum CaptureLevel
{
    /// <summary>The application cannot continue.</summary>
    Fatal,

    /// <summary>An operation failed. The default for exceptions.</summary>
    Error,

    /// <summary>Something unexpected that the application handled.</summary>
    Warning,

    /// <summary>Informational. The default for messages.</summary>
    Info,

    /// <summary>Diagnostic detail.</summary>
    Debug,
}

/// <summary>
/// Optional parameters of <see cref="MonitorioClient.CaptureException"/> and
/// <see cref="MonitorioClient.CaptureMessage"/>. Unset values are left out of the event.
/// </summary>
public sealed class CaptureOptions
{
    /// <summary>
    /// Key of the monitor the event belongs to. Defaults to the monitor of the job the capture
    /// is made in, when there is one.
    /// </summary>
    public string? Monitor { get; set; }

    /// <summary>
    /// Series of the run the event belongs to, as sent with the run's pings. Defaults to the
    /// series of the job the capture is made in, when there is one.
    /// </summary>
    public string? Series { get; set; }

    /// <summary>Severity. Defaults to <see cref="CaptureLevel.Error"/> for exceptions and <see cref="CaptureLevel.Info"/> for messages.</summary>
    public CaptureLevel? Level { get; set; }

    /// <summary>Tags to filter events by. At most 50 are sent; keys are cut to 64 characters and values to 400.</summary>
    public IDictionary<string, string>? Tags { get; set; }

    /// <summary>
    /// Additional data shown with the event. Dictionaries, sequences and the public properties
    /// of plain objects are sent as structured values, ten levels deep; strings are cut to
    /// 4,000 characters.
    /// </summary>
    public IDictionary<string, object?>? Extra { get; set; }

    /// <summary>
    /// Custom grouping: events with the same parts form one error group. At most 32 parts of
    /// 1,024 characters. Leave unset for Monitor.io's default grouping.
    /// </summary>
    public IEnumerable<string>? Fingerprint { get; set; }
}

/// <summary>The monitored run that captures are bound to while a job runs.</summary>
public sealed class JobContext
{
    internal JobContext(string monitor, string series, string? environment)
    {
        Monitor = monitor;
        Series = series;
        Environment = environment;
    }

    /// <summary>Key of the job's monitor.</summary>
    public string Monitor { get; }

    /// <summary>Series of the run, as sent with its pings.</summary>
    public string Series { get; }

    /// <summary>Environment of the run, when one is set.</summary>
    public string? Environment { get; }
}
