using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Monitorio;

public sealed partial class MonitorioClient
{
    // The telemetry API accepts a message of up to 2,000 characters.
    private const int MaxPingMessageLength = 2000;

    private readonly object _pendingLock = new();
    private readonly List<Dictionary<string, object?>> _pendingAttributes = new();

    /// <summary>Monitor attributes queued by job wrappers, waiting for <see cref="SyncMonitorsAsync"/>.</summary>
    public IReadOnlyList<IReadOnlyDictionary<string, object?>> PendingMonitorAttributes
    {
        get
        {
            lock (_pendingLock)
            {
                return _pendingAttributes.ToArray();
            }
        }
    }

    /// <summary>
    /// Runs <paramref name="job"/> as a monitored job: sends a <c>run</c> ping, calls the function,
    /// then sends <c>complete</c> (with the stringified result as message when
    /// <see cref="JobOptions.LogOutput"/> is on) or <c>fail</c> (with the exception message) and
    /// rethrows. The run's start time is used as the ping series and the elapsed time is reported
    /// as the <c>duration</c> metric.
    /// <para>
    /// With an <see cref="MonitorioOptions.IngestKey"/>, an exception that fails the job is also
    /// sent to error tracking after the <c>fail</c> ping, bound to the monitor and the run's
    /// series, unless it was captured already (see <see cref="MonitorioOptions.CaptureExceptions"/>).
    /// The wrapper then waits up to 2 seconds for that event to be sent before it rethrows the
    /// exception unchanged. Captures made while the job runs are bound to it; see
    /// <see cref="CurrentJob"/>.
    /// </para>
    /// </summary>
    public async Task<T> JobAsync<T>(string key, Func<Task<T>> job, JobOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (job is null)
        {
            throw new ArgumentNullException(nameof(job));
        }

        options ??= new JobOptions();
        QueueAttributes(key, options);
        var monitor = Monitor(key, environment: options.Environment);
        var start = Monitorio.Monitor.UnixNow();
        var series = FormatNumber(start);

        await JobPingAsync(monitor, new PingOptions { State = PingState.Run, Series = series }, cancellationToken, beforeJob: true).ConfigureAwait(false);

        T result;
        var previousJob = _currentJob.Value;
        _currentJob.Value = new JobContext(key, series, options.Environment);
        try
        {
            result = await job().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await JobPingAsync(monitor, new PingOptions
            {
                State = PingState.Fail,
                Message = PingMessage(ex, e => e.Message),
                Series = series,
                Metrics = Duration(start),
            }, cancellationToken).ConfigureAwait(false);
            await CaptureJobFailureAsync(ex, key, series, options).ConfigureAwait(false);
            throw;
        }
        finally
        {
            _currentJob.Value = previousJob;
        }

        await JobPingAsync(monitor, new PingOptions
        {
            State = PingState.Complete,
            Message = options.LogOutput ? PingMessage(result, r => r?.ToString()) : null,
            Series = series,
            Metrics = Duration(start),
        }, cancellationToken).ConfigureAwait(false);
        return result;
    }

    /// <summary>Runs a monitored job that returns nothing. See <see cref="JobAsync{T}"/>.</summary>
    public async Task JobAsync(string key, Func<Task> job, JobOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (job is null)
        {
            throw new ArgumentNullException(nameof(job));
        }

        await JobAsync<object?>(key, async () =>
        {
            await job().ConfigureAwait(false);
            return null;
        }, options, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Synchronous variant of <see cref="JobAsync{T}"/>.</summary>
    public T Job<T>(string key, Func<T> job, JobOptions? options = null)
    {
        if (job is null)
        {
            throw new ArgumentNullException(nameof(job));
        }

        return JobAsync(key, () => Task.FromResult(job()), options).GetAwaiter().GetResult();
    }

    /// <summary>Synchronous variant of <see cref="JobAsync(string, Func{Task}, JobOptions?, CancellationToken)"/>.</summary>
    public void Job(string key, Action job, JobOptions? options = null)
    {
        if (job is null)
        {
            throw new ArgumentNullException(nameof(job));
        }

        Job<object?>(key, () =>
        {
            job();
            return null;
        }, options);
    }

    /// <summary>
    /// Sends every queued monitor attribute set to the Monitor API with <see cref="PutAsync"/>
    /// and clears the queue. Returns the synced monitors (empty when nothing was queued).
    /// </summary>
    public async Task<IReadOnlyList<Monitor>> SyncMonitorsAsync(CancellationToken cancellationToken = default)
    {
        List<Dictionary<string, object?>> pending;
        lock (_pendingLock)
        {
            if (_pendingAttributes.Count == 0)
            {
                return Array.Empty<Monitor>();
            }

            pending = new List<Dictionary<string, object?>>(_pendingAttributes);
            _pendingAttributes.Clear();
        }

        return await PutAsync(pending, rollback: false, cancellationToken).ConfigureAwait(false);
    }

    private void QueueAttributes(string key, JobOptions options)
    {
        if (options.Attributes is null)
        {
            return;
        }

        var attributes = new Dictionary<string, object?>(options.Attributes) { ["key"] = key };
        lock (_pendingLock)
        {
            _pendingAttributes.Add(attributes);
        }
    }

    /// <summary>
    /// Sends a ping of the job wrapper. A ping that fails for any reason is logged and never
    /// changes the outcome of the job. Once the job has run, nothing is sent when the caller's
    /// token is cancelled; before it, that cancellation stops the job from starting.
    /// </summary>
    private async Task JobPingAsync(Monitor monitor, PingOptions ping, CancellationToken cancellationToken, bool beforeJob = false)
    {
        if (!beforeJob && cancellationToken.IsCancellationRequested)
        {
            return;
        }

        try
        {
            await monitor.PingAsync(ping, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (beforeJob && cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Only the exception type is logged: its text can hold the ping URL, and so the API key.
            SdkLogger.LogWarning(
                "Monitor.io could not send the {State} ping for monitor '{Key}': {Error}.",
                ping.State?.ToWireValue(),
                monitor.Key,
                ex.GetType().Name);
        }
    }

    /// <summary>
    /// Sends the exception that failed a job as an unhandled event bound to the run, unless this
    /// client sent it already, then waits up to <see cref="IngestTransport.DefaultFlushTimeout"/>
    /// for it to be delivered. Does nothing without an ingest key.
    /// </summary>
    private async Task CaptureJobFailureAsync(Exception exception, string key, string series, JobOptions options)
    {
        if (!(options.CaptureExceptions ?? Options.CaptureExceptions) || !_transport.Configured)
        {
            return;
        }

        var binding = new CaptureOptions { Series = series };
        using (EnterScopeAtThrow(exception))
        {
            SendException(exception, binding, key, options.Environment, JobMechanism, handled: false);
        }

        await FlushAsync(IngestTransport.DefaultFlushTimeout).ConfigureAwait(false);
    }

    private static string? PingMessage<TSource>(TSource source, Func<TSource, string?> read)
    {
        try
        {
            var message = read(source);
            if (message is null)
            {
                return null;
            }

            // The message is part of the ping URL, which proxies and access logs record.
            message = TextScrubber.Scrub(message);
            if (message.Length <= MaxPingMessageLength)
            {
                return message;
            }

            var length = char.IsHighSurrogate(message[MaxPingMessageLength - 1]) ? MaxPingMessageLength - 1 : MaxPingMessageLength;
            return message.Substring(0, length);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static Dictionary<string, double> Duration(double start) =>
        new() { ["duration"] = Math.Max(0, Monitorio.Monitor.UnixNow() - start) };
}
