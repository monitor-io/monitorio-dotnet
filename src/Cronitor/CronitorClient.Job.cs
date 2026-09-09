using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Cronitor;

public sealed partial class CronitorClient
{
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
        var start = Cronitor.Monitor.UnixNow();
        var series = FormatNumber(start);

        await monitor.PingAsync(new PingOptions { State = PingState.Run, Series = series }, cancellationToken).ConfigureAwait(false);

        T result;
        try
        {
            result = await job().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await monitor.PingAsync(new PingOptions
            {
                State = PingState.Fail,
                Message = ex.Message,
                Series = series,
                Metrics = Duration(start),
            }, cancellationToken).ConfigureAwait(false);
            throw;
        }

        await monitor.PingAsync(new PingOptions
        {
            State = PingState.Complete,
            Message = options.LogOutput ? result?.ToString() : null,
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

    private static Dictionary<string, double> Duration(double start) =>
        new() { ["duration"] = Math.Max(0, Cronitor.Monitor.UnixNow() - start) };
}
