using System;
using System.Collections.Generic;
using System.Linq;

namespace Cronitor;

/// <summary>
/// Error or message event passed to <see cref="CronitorOptions.BeforeSend"/> before delivery.
/// </summary>
public sealed class CronitorEvent
{
    internal CronitorEvent(
        string eventId,
        DateTimeOffset timestamp,
        CaptureLevel level,
        string? message,
        Dictionary<string, string> tags,
        Dictionary<string, object?> extra,
        Dictionary<string, object?> contexts,
        CronitorUser? user,
        CronitorRequest? request,
        string? transaction,
        List<string>? fingerprint,
        string? release,
        string? environment,
        List<CronitorBreadcrumb> breadcrumbs,
        Exception? exception,
        List<object?>? exceptionValues)
    {
        EventId = eventId;
        Timestamp = timestamp;
        Level = level;
        Message = message;
        Tags = tags;
        Extra = extra;
        Contexts = contexts;
        User = user;
        Request = request;
        Transaction = transaction;
        Fingerprint = fingerprint;
        Release = release;
        Environment = environment;
        Breadcrumbs = breadcrumbs;
        Exception = exception;
        ExceptionValues = exceptionValues;
    }

    /// <summary>Unique identifier of the event (32 lowercase hex characters).</summary>
    public string EventId { get; }

    /// <summary>UTC timestamp when the event was captured.</summary>
    public DateTimeOffset Timestamp { get; }

    /// <summary>Severity of the event.</summary>
    public CaptureLevel Level { get; set; }

    /// <summary>Formatted message of the event, when present.</summary>
    public string? Message { get; set; }

    /// <summary>Tags sent with the event.</summary>
    public IDictionary<string, string> Tags { get; set; }

    /// <summary>Additional structured data sent with the event.</summary>
    public IDictionary<string, object?> Extra { get; set; }

    /// <summary>Structured context objects sent with the event (including <c>runtime</c>, <c>os</c> and <c>app</c>).</summary>
    public IDictionary<string, object?> Contexts { get; set; }

    /// <summary>User associated with the event, when set.</summary>
    public CronitorUser? User { get; set; }

    /// <summary>HTTP request associated with the event, when set.</summary>
    public CronitorRequest? Request { get; set; }

    /// <summary>Transaction or route name associated with the event, when set.</summary>
    public string? Transaction { get; set; }

    /// <summary>Custom grouping fingerprint parts, or <c>null</c> for default grouping.</summary>
    public IList<string>? Fingerprint { get; set; }

    /// <summary>Application release sent with the event.</summary>
    public string? Release { get; set; }

    /// <summary>Application environment sent with the event.</summary>
    public string? Environment { get; set; }

    /// <summary>Breadcrumbs recorded before the event, oldest first.</summary>
    public IList<CronitorBreadcrumb> Breadcrumbs { get; set; }

    /// <summary>Original exception that was captured, or <c>null</c> for a message event.</summary>
    public Exception? Exception { get; }

    internal List<object?>? ExceptionValues { get; }

    internal CronitorEvent Clone()
    {
        var contexts = new Dictionary<string, object?>();
        if (Contexts is not null)
        {
            foreach (var entry in Contexts)
            {
                contexts[entry.Key] = entry.Value is Dictionary<string, object?> map
                    ? new Dictionary<string, object?>(map)
                    : entry.Value;
            }
        }

        return new CronitorEvent(
            EventId,
            Timestamp,
            Level,
            Message,
            Tags is null ? new Dictionary<string, string>() : new Dictionary<string, string>(Tags),
            Extra is null ? new Dictionary<string, object?>() : new Dictionary<string, object?>(Extra),
            contexts,
            User?.Clone(),
            Request?.Clone(),
            Transaction,
            Fingerprint is null ? null : new List<string>(Fingerprint),
            Release,
            Environment,
            Breadcrumbs is null ? new List<CronitorBreadcrumb>() : Breadcrumbs.Select(b => b.Clone()).ToList(),
            Exception,
            ExceptionValues);
    }
}
