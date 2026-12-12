using System.Collections.Generic;

namespace Monitorio;

/// <summary>Options for the job wrapper (<see cref="MonitorioClient.JobAsync{T}"/> and friends).</summary>
public sealed class JobOptions
{
    /// <summary>Environment override for the pings sent by this job.</summary>
    public string? Environment { get; set; }

    /// <summary>Send the stringified return value as the <c>complete</c> ping message. Defaults to <c>true</c>.</summary>
    public bool LogOutput { get; set; } = true;

    /// <summary>
    /// Monitor attributes (schedule, notify, ...) to queue for the monitor. They are sent with
    /// <see cref="MonitorioClient.SyncMonitorsAsync"/>; nothing is synced automatically.
    /// </summary>
    public IDictionary<string, object?>? Attributes { get; set; }

    /// <summary>
    /// Whether an exception that fails this job is sent as an error event. Defaults to
    /// <see cref="MonitorioOptions.CaptureExceptions"/> when unset.
    /// </summary>
    public bool? CaptureExceptions { get; set; }
}
