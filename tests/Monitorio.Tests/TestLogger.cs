using Microsoft.Extensions.Logging;

namespace Monitorio.Tests;

public sealed class TestLogger : ILogger
{
    private readonly object _lock = new();
    private readonly List<string> _exceptions = new();

    public List<(LogLevel Level, string Message)> Entries { get; } = new();

    public IDisposable BeginScope<TState>(TState state)
        where TState : notnull => NullScope.Instance;

    public bool IsEnabled(LogLevel logLevel) => true;

    /// <summary>Everything a log sink could print: each message, and each attached exception in full.</summary>
    public string Text
    {
        get
        {
            lock (_lock)
            {
                return string.Join("\n", Entries.Select(e => e.Message).Concat(_exceptions));
            }
        }
    }

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        lock (_lock)
        {
            Entries.Add((logLevel, formatter(state, exception)));
            if (exception is not null)
            {
                _exceptions.Add(exception.ToString());
            }
        }
    }

    private sealed class NullScope : IDisposable
    {
        public static readonly NullScope Instance = new();

        public void Dispose()
        {
        }
    }
}
