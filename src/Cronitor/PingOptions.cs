using System;
using System.Collections.Generic;

namespace Cronitor;

/// <summary>Lifecycle state reported with a telemetry ping.</summary>
public enum PingState
{
    /// <summary>The job started.</summary>
    Run,

    /// <summary>The job finished successfully.</summary>
    Complete,

    /// <summary>The job failed.</summary>
    Fail,

    /// <summary>Manually reset the monitor to a passing state.</summary>
    Ok,
}

/// <summary>Extension helpers for <see cref="PingState"/>.</summary>
public static class PingStateExtensions
{
    /// <summary>The wire value sent as the <c>state</c> parameter.</summary>
    public static string ToWireValue(this PingState state) => state switch
    {
        PingState.Run => "run",
        PingState.Complete => "complete",
        PingState.Fail => "fail",
        PingState.Ok => "ok",
        _ => throw new ArgumentOutOfRangeException(nameof(state)),
    };
}

/// <summary>
/// Optional parameters of a telemetry ping. See https://cronitor.io/docs/telemetry-api#parameters.
/// Unset values are omitted from the request.
/// </summary>
public sealed class PingOptions
{
    /// <summary>Lifecycle state: run, complete, fail or ok.</summary>
    public PingState? State { get; set; }

    /// <summary>Message shown in alerts and in the monitor activity panel.</summary>
    public string? Message { get; set; }

    /// <summary>Series identifier used to match run/complete/fail events of one execution.</summary>
    public string? Series { get; set; }

    /// <summary>Host name reporting the event. Defaults to the machine name.</summary>
    public string? Host { get; set; }

    /// <summary>Metrics such as <c>duration</c>, <c>count</c> and <c>error_count</c>, each sent as a <c>metric=name:value</c> parameter.</summary>
    public IDictionary<string, double>? Metrics { get; set; }
}
