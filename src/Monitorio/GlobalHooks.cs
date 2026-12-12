using System;
using System.Runtime.ExceptionServices;
using System.Threading.Tasks;

namespace Monitorio;

/// <summary>
/// Process-wide handlers for <see cref="AppDomain.UnhandledException"/> and
/// <see cref="TaskScheduler.UnobservedTaskException"/>, and one for
/// <see cref="AppDomain.FirstChanceException"/> that records the pushed scope an exception was
/// thrown in. At most one client holds them at a time.
/// </summary>
internal sealed class GlobalHooks : IDisposable
{
    internal const string UnhandledExceptionMechanism = "AppDomain.UnhandledException";
    internal const string UnobservedTaskExceptionMechanism = "UnobservedTaskException";

    /// <summary>The most events sent for one unobserved <see cref="AggregateException"/>.</summary>
    internal const int MaxUnobservedExceptions = 10;

    private static readonly object RegistryLock = new();
    private static GlobalHooks? Active;

    [ThreadStatic]
    private static bool InFirstChance;

    private readonly MonitorioClient _client;
    private bool _disposed;

    internal GlobalHooks(MonitorioClient client) => _client = client;

    public static GlobalHooks? TryInstall(MonitorioClient client)
    {
        if (!client.Options.CaptureUnhandledExceptions || string.IsNullOrEmpty(client.Options.IngestKey))
        {
            return null;
        }

        lock (RegistryLock)
        {
            if (Active is not null)
            {
                return null;
            }

            var hooks = new GlobalHooks(client);
            AppDomain.CurrentDomain.UnhandledException += hooks.OnUnhandledException;
            TaskScheduler.UnobservedTaskException += hooks.OnUnobservedTaskException;
            AppDomain.CurrentDomain.FirstChanceException += hooks.OnFirstChanceException;
            Active = hooks;
            return hooks;
        }
    }

    public void Dispose()
    {
        lock (RegistryLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (ReferenceEquals(Active, this))
            {
                AppDomain.CurrentDomain.UnhandledException -= OnUnhandledException;
                TaskScheduler.UnobservedTaskException -= OnUnobservedTaskException;
                AppDomain.CurrentDomain.FirstChanceException -= OnFirstChanceException;
                Active = null;
            }
        }
    }

    /// <summary>
    /// Runs on the throwing thread for every exception thrown in the process, handled or not,
    /// before any handler is searched: the only moment at which the scope pushed around an
    /// <c>await</c> is still active for an exception that later crashes the process. It only
    /// records that scope. It must never throw, and an exception thrown inside it would raise
    /// the event again, hence the guard.
    /// </summary>
    internal void OnFirstChanceException(object? sender, FirstChanceExceptionEventArgs e)
    {
        if (InFirstChance)
        {
            return;
        }

        InFirstChance = true;
        try
        {
            if (_client.Options.CaptureUnhandledExceptions)
            {
                _client.RememberScopeAtThrow(e.Exception);
            }
        }
        catch (Exception)
        {
            // Never throw from a process-wide exception hook.
        }
        finally
        {
            InFirstChance = false;
        }
    }

    internal void OnUnhandledException(object? sender, UnhandledExceptionEventArgs e)
    {
        try
        {
            if (!_client.Options.CaptureUnhandledExceptions)
            {
                return;
            }

            var options = new CaptureOptions { Level = CaptureLevel.Fatal };
            if (e.ExceptionObject is Exception exception)
            {
                using (_client.EnterScopeAtThrow(exception))
                {
                    _client.SendException(exception, options, monitor: null, environment: null, UnhandledExceptionMechanism, handled: false);
                }
            }
            else if (e.ExceptionObject is not null)
            {
                _client.SendMessage(e.ExceptionObject.ToString(), options, monitor: null, environment: null);
            }
            else
            {
                return;
            }

            _client.Flush(IngestTransport.DefaultFlushTimeout);
        }
        catch (Exception)
        {
            // Never throw from a process-wide exception hook.
        }
    }

    internal void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        try
        {
            if (!_client.Options.CaptureUnhandledExceptions)
            {
                return;
            }

            // The runtime wraps what the task threw in an AggregateException that has the same
            // text for every task and no stack of its own. As the primary exception it gives all
            // these events one title and one culprit, so each exception it holds is sent instead.
            var sent = 0;
            foreach (var thrown in e.Exception.Flatten().InnerExceptions)
            {
                if (sent++ >= MaxUnobservedExceptions)
                {
                    break;
                }

                SendUnobserved(thrown);
            }

            if (sent == 0)
            {
                SendUnobserved(e.Exception);
            }
        }
        catch (Exception)
        {
            // Never throw from a process-wide exception hook.
        }
    }

    private void SendUnobserved(Exception exception)
    {
        using (_client.EnterScopeAtThrow(exception))
        {
            _client.SendException(
                exception,
                new CaptureOptions { Level = CaptureLevel.Error },
                monitor: null,
                environment: null,
                UnobservedTaskExceptionMechanism,
                handled: false);
        }
    }
}
