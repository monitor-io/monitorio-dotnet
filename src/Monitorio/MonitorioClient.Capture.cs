using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Monitorio;

public sealed partial class MonitorioClient
{
    internal const string ManualMechanism = "generic";
    internal const string JobMechanism = "cronitor.job";
    internal const string LoggerMechanism = "ILogger";

    private const int MaxDedupeDepth = EventBuilder.MaxChainedExceptions;
    private const int MaxDedupeExceptions = 100;

#if !NET8_0_OR_GREATER
    private static readonly object RngLock = new();
    private static readonly Random Rng = new();
#endif

    // Exceptions already seen by this client so the same instance is captured at most once.
    private readonly ConditionalWeakTable<Exception, CaptureClaim> _captured = new();
    private readonly object _dedupeLock = new();
    private readonly AsyncLocal<JobContext?> _currentJob = new();
    private readonly AsyncLocal<ScopeNode?> _currentScope = new();
    private readonly AsyncLocal<bool> _inBeforeSend = new();

    private int _reportedInvalidSampleRate;
    private int _reportedBeforeSendFailure;

    /// <summary>
    /// The job that is running in the current async flow, or <c>null</c>. Captures made while it
    /// runs are bound to its monitor and series. The value follows <c>await</c>, <c>Task.Run</c>,
    /// <c>Parallel</c> and threads started inside the job. It does not reach threads, timers and
    /// background services that were started before the job, nor work queued with
    /// <c>ExecutionContext.SuppressFlow</c> or <c>ThreadPool.UnsafeQueueUserWorkItem</c>.
    /// </summary>
    public JobContext? CurrentJob => _currentJob.Value;

    private MonitorioScope ActiveScope => _currentScope.Value?.Scope ?? _rootScope;

    /// <summary>
    /// Configures the active <see cref="MonitorioScope"/>. Without an active
    /// <see cref="PushScope"/>, this edits the client's process-wide root scope; with a pushed
    /// scope active in the current async flow, it edits only that flow's scope.
    /// </summary>
    public void ConfigureScope(Action<MonitorioScope> configure)
    {
        if (configure is null)
        {
            throw new ArgumentNullException(nameof(configure));
        }

        configure(ActiveScope);
    }

    /// <summary>
    /// Forks the active scope into an <see cref="AsyncLocal{T}"/> so changes made inside the
    /// returned lifetime flow into <c>await</c>, <c>Task.Run</c> and child threads without
    /// affecting other flows or the outer scope. Dispose the returned handle to restore the
    /// previous scope.
    /// </summary>
    public IDisposable PushScope()
    {
        var previous = _currentScope.Value;
        var node = new ScopeNode((previous?.Scope ?? _rootScope).Clone(), previous);
        _currentScope.Value = node;
        return new ScopePop(this, node);
    }

    /// <summary>Runs <paramref name="action"/> inside a pushed scope forked from the active scope.</summary>
    public void WithScope(Action<MonitorioScope> action)
    {
        if (action is null)
        {
            throw new ArgumentNullException(nameof(action));
        }

        using (PushScope())
        {
            action(ActiveScope);
        }
    }

    /// <summary>Runs <paramref name="func"/> inside a pushed scope forked from the active scope and returns its result.</summary>
    public T WithScope<T>(Func<MonitorioScope, T> func)
    {
        if (func is null)
        {
            throw new ArgumentNullException(nameof(func));
        }

        using (PushScope())
        {
            return func(ActiveScope);
        }
    }

    /// <summary>Sets the user on the active scope.</summary>
    public void SetUser(MonitorioUser? user) => ActiveScope.User = user;

    /// <summary>Sets a tag on the active scope.</summary>
    public void SetTag(string key, string value) => ActiveScope.SetTag(key, value);

    /// <summary>Sets a structured context entry on the active scope, or removes it when <paramref name="value"/> is <c>null</c>.</summary>
    public void SetContext(string name, object? value) => ActiveScope.SetContext(name, value);

    /// <summary>Sets an extra value on the active scope.</summary>
    public void SetExtra(string key, object? value) => ActiveScope.SetExtra(key, value);

    /// <summary>Appends a breadcrumb to the active scope.</summary>
    public void AddBreadcrumb(
        string message,
        string? category = null,
        BreadcrumbLevel level = BreadcrumbLevel.Info,
        IDictionary<string, string>? data = null,
        string? type = null) =>
        ActiveScope.AddBreadcrumb(message, category, level, data, type);

    /// <summary>Appends a breadcrumb to the active scope.</summary>
    public void AddBreadcrumb(MonitorioBreadcrumb breadcrumb) => ActiveScope.AddBreadcrumb(breadcrumb);

    /// <summary>
    /// Sends an exception to Monitor.io error tracking, with its inner exceptions and stack trace.
    /// The event is sent in the background. Returns the event id, or <c>null</c> when nothing
    /// was queued, for example without <see cref="MonitorioOptions.IngestKey"/>, when the same
    /// exception instance or an exception it contains was already captured, when sampled out, or
    /// when dropped by <see cref="MonitorioOptions.BeforeSend"/>. Never throws.
    /// </summary>
    public string? CaptureException(Exception? exception, CaptureOptions? options = null) =>
        SendException(exception, options, monitor: null, environment: null, ManualMechanism, handled: true);

    /// <summary>
    /// Sends a message to Monitor.io error tracking. The event is sent in the background. Returns
    /// the event id, or <c>null</c> when nothing was queued, for example without
    /// <see cref="MonitorioOptions.IngestKey"/>, when sampled out, or when dropped by
    /// <see cref="MonitorioOptions.BeforeSend"/>. Never throws.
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
            SafeLog(() => SdkLogger.LogWarning("Monitor.io flush failed: {Error}.", ex.GetType().Name));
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
            SafeLog(() => SdkLogger.LogWarning("Monitor.io flush failed: {Error}.", ex.GetType().Name));
            return false;
        }
    }

    internal string? SendException(
        Exception? exception,
        CaptureOptions? options,
        string? monitor,
        string? environment,
        string mechanism,
        bool handled,
        string? logger = null,
        MonitorioLogEntry? logEntry = null)
    {
        MonitorioLoggingSuppression.Enter();
        try
        {
            if (exception is null || _inBeforeSend.Value)
            {
                return null;
            }

            var credentials = _transport.CheckCredentials();
            if (credentials is null)
            {
                return null;
            }

            if (!TryClaimExceptionChain(exception))
            {
                return null;
            }

            if (!ShouldSample())
            {
                return null;
            }

            var callSite = EventBuilder.HasStack(exception) ? null : new StackTrace(fNeedFileInfo: true);
            var exceptionValues = EventBuilder.ExceptionValues(exception, mechanism, handled, callSite, Options);
            var ev = EventBuilder.BuildEvent(
                CaptureLevel.Error,
                options,
                ActiveScope.Snapshot(),
                monitor,
                environment,
                _currentJob.Value,
                Options,
                message: logEntry?.Formatted ?? logEntry?.Message,
                exception: exception,
                exceptionValues: exceptionValues,
                hostEnvironment: HostEnvironment,
                logger: logger,
                logEntry: logEntry);

            return SubmitEvent(ev, credentials);
        }
        catch (Exception ex)
        {
            SafeLog(() => SdkLogger.LogWarning("Monitor.io could not capture an exception: {Error}.", ex.GetType().Name));
            return null;
        }
        finally
        {
            MonitorioLoggingSuppression.Exit();
        }
    }

    internal string? SendMessage(
        string? message,
        CaptureOptions? options,
        string? monitor,
        string? environment,
        string? logger = null,
        MonitorioLogEntry? logEntry = null)
    {
        MonitorioLoggingSuppression.Enter();
        try
        {
            if ((message is null && logEntry is null) || _inBeforeSend.Value)
            {
                return null;
            }

            var credentials = _transport.CheckCredentials();
            if (credentials is null || !ShouldSample())
            {
                return null;
            }

            var ev = EventBuilder.BuildEvent(
                CaptureLevel.Info,
                options,
                ActiveScope.Snapshot(),
                monitor,
                environment,
                _currentJob.Value,
                Options,
                message: message,
                hostEnvironment: HostEnvironment,
                logger: logger,
                logEntry: logEntry);

            return SubmitEvent(ev, credentials);
        }
        catch (Exception ex)
        {
            SafeLog(() => SdkLogger.LogWarning("Monitor.io could not capture a message: {Error}.", ex.GetType().Name));
            return null;
        }
        finally
        {
            MonitorioLoggingSuppression.Exit();
        }
    }

    private string? SubmitEvent(MonitorioEvent ev, IngestCredentials credentials)
    {
        var finalEvent = ApplyBeforeSend(ev);
        if (finalEvent is null)
        {
            return null;
        }

        var built = EventBuilder.ToWire(finalEvent);
        EventScrubber.Scrub(built, PingKey(Options.ApiKey));
        return _transport.Submit(built, finalEvent.EventId, credentials) ? finalEvent.EventId : null;
    }

    private MonitorioEvent? ApplyBeforeSend(MonitorioEvent ev)
    {
        var beforeSend = Options.BeforeSend;
        if (beforeSend is null)
        {
            return ev;
        }

        var candidate = ev.Clone();
        var previous = _inBeforeSend.Value;
        _inBeforeSend.Value = true;
        try
        {
            return beforeSend(candidate);
        }
        catch (Exception ex)
        {
            if (Interlocked.Exchange(ref _reportedBeforeSendFailure, 1) == 0)
            {
                SafeLog(() => SdkLogger.LogWarning("MonitorioOptions.BeforeSend threw {Error}; sending the event unchanged.", ex.GetType().Name));
            }

            return ev;
        }
        finally
        {
            _inBeforeSend.Value = previous;
        }
    }

    private bool ShouldSample()
    {
        var rate = Options.SampleRate;
        if (rate == 1.0)
        {
            return true;
        }

        if (rate == 0.0)
        {
            return false;
        }

        if (double.IsNaN(rate) || rate < 0.0 || rate > 1.0)
        {
            if (Interlocked.Exchange(ref _reportedInvalidSampleRate, 1) == 0)
            {
                SafeLog(() => SdkLogger.LogWarning(
                    "MonitorioOptions.SampleRate must be between 0.0 and 1.0; ignoring {SampleRate} and sending all events.",
                    rate));
            }

            return true;
        }

        return NextSample() < rate;
    }

    internal static void SafeLog(Action log)
    {
        try
        {
            log();
        }
        catch (Exception)
        {
        }
    }

    internal void SuppressException(Exception exception)
    {
        if (exception is null)
        {
            return;
        }

        TryClaimExceptionChain(exception);
    }

    private bool TryClaimExceptionChain(Exception exception)
    {
        var chain = CollectExceptionChain(exception);
        lock (_dedupeLock)
        {
            for (var i = 0; i < chain.Count; i++)
            {
                if (IsCaptured(chain[i]))
                {
                    return false;
                }
            }

            var rootClaim = _captured.GetValue(chain[0], static _ => new CaptureClaim());
            if (Interlocked.Exchange(ref rootClaim.Claimed, 1) != 0)
            {
                return false;
            }

            for (var i = 1; i < chain.Count; i++)
            {
                var claim = _captured.GetValue(chain[i], static _ => new CaptureClaim());
                Interlocked.Exchange(ref claim.Claimed, 1);
            }

            return true;
        }
    }

    private static List<Exception> CollectExceptionChain(Exception root)
    {
        var collected = new List<Exception> { root };
        var queue = new Queue<(Exception Exception, int Depth)>();
        queue.Enqueue((root, 1));

        while (queue.Count > 0 && collected.Count < MaxDedupeExceptions)
        {
            var (current, depth) = queue.Dequeue();
            if (depth >= MaxDedupeDepth)
            {
                continue;
            }

            if (current is AggregateException aggregate)
            {
                var inners = aggregate.InnerExceptions;
                for (var i = 0; i < inners.Count && collected.Count < MaxDedupeExceptions; i++)
                {
                    EnqueueIfNew(inners[i], depth + 1, collected, queue);
                }

                if (collected.Count < MaxDedupeExceptions)
                {
                    EnqueueIfNew(aggregate.InnerException, depth + 1, collected, queue);
                }
            }
            else
            {
                EnqueueIfNew(current.InnerException, depth + 1, collected, queue);
            }
        }

        return collected;
    }

    private static void EnqueueIfNew(
        Exception? exception,
        int depth,
        List<Exception> collected,
        Queue<(Exception Exception, int Depth)> queue)
    {
        if (exception is null || ContainsReference(collected, exception))
        {
            return;
        }

        collected.Add(exception);
        queue.Enqueue((exception, depth));
    }

    private static bool ContainsReference(List<Exception> list, Exception target)
    {
        for (var i = 0; i < list.Count; i++)
        {
            if (ReferenceEquals(list[i], target))
            {
                return true;
            }
        }

        return false;
    }

    private bool IsCaptured(Exception exception) =>
        _captured.TryGetValue(exception, out var claim) && Volatile.Read(ref claim.Claimed) != 0;

    private static double NextSample()
    {
#if NET8_0_OR_GREATER
        return Random.Shared.NextDouble();
#else
        lock (RngLock)
        {
            return Rng.NextDouble();
        }
#endif
    }

    private sealed class CaptureClaim
    {
        public int Claimed;
    }

    private sealed class ScopeNode
    {
        public ScopeNode(MonitorioScope scope, ScopeNode? previous)
        {
            Scope = scope;
            Previous = previous;
        }

        public MonitorioScope Scope { get; }

        public ScopeNode? Previous { get; }
    }

    private sealed class ScopePop : IDisposable
    {
        private readonly MonitorioClient _client;
        private readonly ScopeNode _node;

        public ScopePop(MonitorioClient client, ScopeNode node)
        {
            _client = client;
            _node = node;
        }

        public void Dispose()
        {
            for (var current = _client._currentScope.Value; current is not null; current = current.Previous)
            {
                if (ReferenceEquals(current, _node))
                {
                    _client._currentScope.Value = _node.Previous;
                    return;
                }
            }
        }
    }
}
