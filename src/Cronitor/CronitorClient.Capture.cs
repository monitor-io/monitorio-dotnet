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

#if !NET8_0_OR_GREATER
    private static readonly object RngLock = new();
    private static readonly Random Rng = new();
#endif

    // Exceptions already seen by this client so the same instance is captured at most once.
    private readonly ConditionalWeakTable<Exception, CaptureClaim> _captured = new();
    private readonly AsyncLocal<JobContext?> _currentJob = new();
    private readonly AsyncLocal<ScopeNode?> _currentScope = new();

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

    private CronitorScope ActiveScope => _currentScope.Value?.Scope ?? _rootScope;

    /// <summary>
    /// Configures the active <see cref="CronitorScope"/>. Without an active
    /// <see cref="PushScope"/>, this edits the client's process-wide root scope; with a pushed
    /// scope active in the current async flow, it edits only that flow's scope.
    /// </summary>
    public void ConfigureScope(Action<CronitorScope> configure)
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
    public void WithScope(Action<CronitorScope> action)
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
    public T WithScope<T>(Func<CronitorScope, T> func)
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
    public void SetUser(CronitorUser? user) => ActiveScope.User = user;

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
    public void AddBreadcrumb(CronitorBreadcrumb breadcrumb) => ActiveScope.AddBreadcrumb(breadcrumb);

    /// <summary>
    /// Sends an exception to Cronitor error tracking, with its inner exceptions and stack trace.
    /// The event is sent in the background. Returns the event id, or <c>null</c> when nothing
    /// was queued, for example without <see cref="CronitorOptions.IngestKey"/>, when the same
    /// exception instance was already captured, when sampled out, or when dropped by
    /// <see cref="CronitorOptions.BeforeSend"/>. Never throws.
    /// </summary>
    public string? CaptureException(Exception? exception, CaptureOptions? options = null) =>
        SendException(exception, options, monitor: null, environment: null, ManualMechanism, handled: true);

    /// <summary>
    /// Sends a message to Cronitor error tracking. The event is sent in the background. Returns
    /// the event id, or <c>null</c> when nothing was queued, for example without
    /// <see cref="CronitorOptions.IngestKey"/>, when sampled out, or when dropped by
    /// <see cref="CronitorOptions.BeforeSend"/>. Never throws.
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
            SafeLog(() => Logger.LogWarning("Cronitor flush failed: {Error}.", ex.GetType().Name));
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
            SafeLog(() => Logger.LogWarning("Cronitor flush failed: {Error}.", ex.GetType().Name));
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

            var credentials = _transport.CheckCredentials();
            if (credentials is null)
            {
                return null;
            }

            var claim = _captured.GetValue(exception, static _ => new CaptureClaim());
            if (Interlocked.Exchange(ref claim.Claimed, 1) != 0)
            {
                return null;
            }

            if (exception is AggregateException aggregate && AllAggregateMembersCaptured(aggregate))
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
                exception: exception,
                exceptionValues: exceptionValues);

            return SubmitEvent(ev, credentials);
        }
        catch (Exception ex)
        {
            SafeLog(() => Logger.LogWarning("Cronitor could not capture an exception: {Error}.", ex.GetType().Name));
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
                message: message);

            return SubmitEvent(ev, credentials);
        }
        catch (Exception ex)
        {
            SafeLog(() => Logger.LogWarning("Cronitor could not capture a message: {Error}.", ex.GetType().Name));
            return null;
        }
    }

    private string? SubmitEvent(CronitorEvent ev, IngestCredentials credentials)
    {
        var finalEvent = ApplyBeforeSend(ev);
        if (finalEvent is null)
        {
            return null;
        }

        var built = EventBuilder.ToWire(finalEvent);
        return _transport.Submit(built, finalEvent.EventId, credentials) ? finalEvent.EventId : null;
    }

    private CronitorEvent? ApplyBeforeSend(CronitorEvent ev)
    {
        var beforeSend = Options.BeforeSend;
        if (beforeSend is null)
        {
            return ev;
        }

        var candidate = ev.Clone();
        try
        {
            return beforeSend(candidate);
        }
        catch (Exception ex)
        {
            if (Interlocked.Exchange(ref _reportedBeforeSendFailure, 1) == 0)
            {
                SafeLog(() => Logger.LogWarning("CronitorOptions.BeforeSend threw {Error}; sending the event unchanged.", ex.GetType().Name));
            }

            return ev;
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
                SafeLog(() => Logger.LogWarning(
                    "CronitorOptions.SampleRate must be between 0.0 and 1.0; ignoring {SampleRate} and sending all events.",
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

    private bool AllAggregateMembersCaptured(AggregateException aggregate)
    {
        var stack = new Stack<Exception>();
        var visited = new List<Exception> { aggregate };
        var members = 0;

        for (var i = aggregate.InnerExceptions.Count - 1; i >= 0; i--)
        {
            var inner = aggregate.InnerExceptions[i];
            if (inner is not null)
            {
                stack.Push(inner);
            }
        }

        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (IsCaptured(current))
            {
                members++;
                continue;
            }

            if (current is AggregateException nested)
            {
                if (visited.Exists(seen => ReferenceEquals(seen, nested)))
                {
                    continue;
                }

                visited.Add(nested);
                for (var i = nested.InnerExceptions.Count - 1; i >= 0; i--)
                {
                    var inner = nested.InnerExceptions[i];
                    if (inner is not null)
                    {
                        stack.Push(inner);
                    }
                }

                continue;
            }

            return false;
        }

        return members > 0;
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
        public ScopeNode(CronitorScope scope, ScopeNode? previous)
        {
            Scope = scope;
            Previous = previous;
        }

        public CronitorScope Scope { get; }

        public ScopeNode? Previous { get; }
    }

    private sealed class ScopePop : IDisposable
    {
        private readonly CronitorClient _client;
        private readonly ScopeNode _node;

        public ScopePop(CronitorClient client, ScopeNode node)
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
