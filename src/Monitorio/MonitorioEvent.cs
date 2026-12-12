using System;
using System.Collections.Generic;
using System.Linq;

namespace Monitorio;

/// <summary>
/// Error or message event passed to <see cref="MonitorioOptions.BeforeSend"/> before delivery.
/// </summary>
public sealed class MonitorioEvent
{
    internal MonitorioEvent(
        string eventId,
        DateTimeOffset timestamp,
        CaptureLevel level,
        string? message,
        Dictionary<string, string> tags,
        Dictionary<string, object?> extra,
        Dictionary<string, object?> contexts,
        MonitorioUser? user,
        MonitorioRequest? request,
        string? transaction,
        List<string>? fingerprint,
        string? release,
        string? environment,
        List<MonitorioBreadcrumb> breadcrumbs,
        Exception? exception,
        List<object?>? exceptionValues,
        string? logger = null,
        MonitorioLogEntry? logEntry = null)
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
        Logger = logger;
        LogEntry = logEntry;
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
    public MonitorioUser? User { get; set; }

    /// <summary>HTTP request associated with the event, when set.</summary>
    public MonitorioRequest? Request { get; set; }

    /// <summary>Transaction or route name associated with the event, when set.</summary>
    public string? Transaction { get; set; }

    /// <summary>Custom grouping fingerprint parts, or <c>null</c> for default grouping.</summary>
    public IList<string>? Fingerprint { get; set; }

    /// <summary>Application release sent with the event.</summary>
    public string? Release { get; set; }

    /// <summary>Application environment sent with the event.</summary>
    public string? Environment { get; set; }

    /// <summary>Breadcrumbs recorded before the event, oldest first.</summary>
    public IList<MonitorioBreadcrumb> Breadcrumbs { get; set; }

    /// <summary>Logger category name when the event originated from a logger, or <c>null</c>.</summary>
    public string? Logger { get; set; }

    /// <summary>Structured log entry when the event originated from a logger, or <c>null</c>.</summary>
    public MonitorioLogEntry? LogEntry { get; set; }

    /// <summary>Original exception that was captured, or <c>null</c> for a message event.</summary>
    public Exception? Exception { get; }

    internal List<object?>? ExceptionValues { get; }

    internal MonitorioEvent Clone()
    {
        var request = Request?.Clone();
        if (request is not null && request.Data is not null)
        {
            request.Data = ExtraSanitizer.CloneValue(request.Data);
        }

        return new MonitorioEvent(
            EventId,
            Timestamp,
            Level,
            Message,
            Tags is null ? new Dictionary<string, string>() : new Dictionary<string, string>(Tags),
            ExtraSanitizer.CloneMap(Extra),
            ExtraSanitizer.CloneMap(Contexts, ExtraSanitizer.MaxContextsLength),
            User?.Clone(),
            request,
            Transaction,
            Fingerprint is null ? null : new List<string>(Fingerprint),
            Release,
            Environment,
            Breadcrumbs is null ? new List<MonitorioBreadcrumb>() : Breadcrumbs.Select(b => b.Clone()).ToList(),
            Exception,
            ExceptionValues,
            Logger,
            LogEntry?.Clone());
    }
}

/// <summary>Structured log entry attached to an event captured from a logger.</summary>
public sealed class MonitorioLogEntry
{
    /// <summary>Creates a log entry.</summary>
    public MonitorioLogEntry(string? message = null, string? formatted = null, IList<object?>? parameters = null)
    {
        Message = message;
        Formatted = formatted;
        Params = parameters;
    }

    /// <summary>Unformatted message template, when present.</summary>
    public string? Message { get; set; }

    /// <summary>Formatted log message, when present.</summary>
    public string? Formatted { get; set; }

    /// <summary>Template parameter values, when present.</summary>
    public IList<object?>? Params { get; set; }

    internal MonitorioLogEntry Clone() =>
        new(Message, Formatted, Params is null ? null : ExtraSanitizer.CloneList(Params));
}
