using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Cronitor;

public sealed partial class CronitorClient
{
    internal const string ManualMechanism = "generic";
    internal const string JobMechanism = "cronitor.job";

    // Exceptions already sent by this client, each with the id of its event.
    private readonly ConditionalWeakTable<Exception, string> _captured = new();
    private readonly AsyncLocal<JobContext?> _currentJob = new();

    /// <summary>
    /// The job that is running in the current async flow, or <c>null</c>. Captures made while it
    /// runs are bound to its monitor and series. The value follows <c>await</c>, <c>Task.Run</c>,
    /// <c>Parallel</c> and threads started inside the job. It does not reach threads, timers and
    /// background services that were started before the job, nor work queued with
    /// <c>ExecutionContext.SuppressFlow</c> or <c>ThreadPool.UnsafeQueueUserWorkItem</c>.
    /// </summary>
    public JobContext? CurrentJob => _currentJob.Value;

    /// <summary>
    /// Sends an exception to Cronitor error tracking, with its inner exceptions and stack trace.
    /// The event is sent in the background. Returns the event id, or <c>null</c> when nothing
    /// was queued, for example without <see cref="CronitorOptions.IngestKey"/>. Never throws.
    /// </summary>
    public string? CaptureException(Exception? exception, CaptureOptions? options = null) =>
        SendException(exception, options, monitor: null, environment: null, ManualMechanism, handled: true);

    /// <summary>
    /// Sends a message to Cronitor error tracking. The event is sent in the background. Returns
    /// the event id, or <c>null</c> when nothing was queued, for example without
    /// <see cref="CronitorOptions.IngestKey"/>. Never throws.
    /// </summary>
    public string? CaptureMessage(string? message, CaptureOptions? options = null) =>
        SendMessage(message, options, monitor: null, environment: null);

    /// <summary>
    /// Waits until the events captured so far are sent, for at most <paramref name="timeout"/>
    /// (2 seconds when omitted). Returns <c>false</c> when the time ran out. Call it before a
    /// process or a serverless handler ends. Never throws.
    /// </summary>
    public async Task<bool> FlushAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        try
        {
            return await _transport.FlushAsync(timeout ?? IngestTransport.DefaultFlushTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.LogWarning("Cronitor flush failed: {Error}.", ex.GetType().Name);
            return false;
        }
    }

    /// <summary>Blocking variant of <see cref="FlushAsync"/>.</summary>
    public bool Flush(TimeSpan? timeout = null)
    {
        try
        {
            return _transport.Flush(timeout ?? IngestTransport.DefaultFlushTimeout);
        }
        catch (Exception ex)
        {
            Logger.LogWarning("Cronitor flush failed: {Error}.", ex.GetType().Name);
            return false;
        }
    }

    internal string? SendException(Exception? exception, CaptureOptions? options, string? monitor, string? environment, string mechanism, bool handled)
    {
        try
        {
            if (exception is null)
            {
                return null;
            }

            var built = EventBuilder.BaseEvent(options?.Level ?? CaptureLevel.Error, options, monitor, environment, _currentJob.Value, Options);
            var callSite = EventBuilder.HasStack(exception) ? null : new StackTrace(fNeedFileInfo: true);
            built["exception"] = new Dictionary<string, object?>
            {
                ["values"] = EventBuilder.ExceptionValues(exception, mechanism, handled, callSite),
            };

            var eventId = (string)built["event_id"]!;
            if (!_transport.Submit(built, eventId))
            {
                return null;
            }

            _captured.GetValue(exception, _ => eventId);
            return eventId;
        }
        catch (Exception ex)
        {
            Logger.LogWarning("Cronitor could not capture an exception: {Error}.", ex.GetType().Name);
            return null;
        }
    }

    internal string? SendMessage(string? message, CaptureOptions? options, string? monitor, string? environment)
    {
        try
        {
            if (message is null)
            {
                return null;
            }

            var built = EventBuilder.BaseEvent(options?.Level ?? CaptureLevel.Info, options, monitor, environment, _currentJob.Value, Options);
            built["message"] = new Dictionary<string, object?>
            {
                ["formatted"] = EventBuilder.Cut(message, EventBuilder.MaxMessageLength),
            };

            var eventId = (string)built["event_id"]!;
            return _transport.Submit(built, eventId) ? eventId : null;
        }
        catch (Exception ex)
        {
            Logger.LogWarning("Cronitor could not capture a message: {Error}.", ex.GetType().Name);
            return null;
        }
    }
}
