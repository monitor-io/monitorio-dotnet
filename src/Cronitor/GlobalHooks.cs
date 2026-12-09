using System;
using System.Threading.Tasks;

namespace Cronitor;

/// <summary>
/// Process-wide handlers for <see cref="AppDomain.UnhandledException"/> and
/// <see cref="TaskScheduler.UnobservedTaskException"/>. At most one client holds them at a time.
/// </summary>
internal sealed class GlobalHooks : IDisposable
{
    internal const string UnhandledExceptionMechanism = "AppDomain.UnhandledException";
    internal const string UnobservedTaskExceptionMechanism = "UnobservedTaskException";

    private static readonly object RegistryLock = new();
    private static GlobalHooks? Active;

    private readonly CronitorClient _client;
    private bool _disposed;

    internal GlobalHooks(CronitorClient client) => _client = client;

    public static GlobalHooks? TryInstall(CronitorClient client)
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
                Active = null;
            }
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
                _client.SendException(exception, options, monitor: null, environment: null, UnhandledExceptionMechanism, handled: false);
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

            _client.SendException(
                e.Exception,
                new CaptureOptions { Level = CaptureLevel.Error },
                monitor: null,
                environment: null,
                UnobservedTaskExceptionMechanism,
                handled: false);
        }
        catch (Exception)
        {
            // Never throw from a process-wide exception hook.
        }
    }
}
