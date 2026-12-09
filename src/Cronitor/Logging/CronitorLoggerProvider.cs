using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cronitor;

/// <summary>
/// <see cref="ILoggerProvider"/> that records breadcrumbs and captures error or message events
/// through a <see cref="CronitorClient"/>.
/// </summary>
public sealed class CronitorLoggerProvider : ILoggerProvider, ISupportExternalScope
{
    private const string OriginalFormatKey = "{OriginalFormat}";

    private readonly CronitorClient _client;
    private readonly CronitorLoggingOptions _options;
    private readonly ConcurrentDictionary<string, ILogger> _loggers = new(StringComparer.Ordinal);
    private readonly LoggerExternalScopeProvider _fallbackScopeProvider = new();

    private IExternalScopeProvider? _scopeProvider;
    private int _disposed;

    /// <summary>Creates a provider forwarding log entries to <paramref name="client"/>.</summary>
    public CronitorLoggerProvider(CronitorClient client, CronitorLoggingOptions? options = null)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _options = options ?? new CronitorLoggingOptions();
    }

    internal CronitorClient Client => _client;

    internal CronitorLoggingOptions Options => _options;

    internal IExternalScopeProvider ScopeProvider => Volatile.Read(ref _scopeProvider) ?? _fallbackScopeProvider;

    internal bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    /// <inheritdoc />
    public ILogger CreateLogger(string categoryName)
    {
        if (IsIgnoredCategory(categoryName))
        {
            return NullLogger.Instance;
        }

        return _loggers.GetOrAdd(categoryName ?? string.Empty, name => new CronitorLogger(this, name));
    }

    /// <inheritdoc />
    public void SetScopeProvider(IExternalScopeProvider scopeProvider) =>
        Volatile.Write(ref _scopeProvider, scopeProvider);

    /// <inheritdoc />
    public void Dispose()
    {
        Interlocked.Exchange(ref _disposed, 1);
        _loggers.Clear();
    }

    private static bool IsIgnoredCategory(string? categoryName) =>
        !string.IsNullOrEmpty(categoryName) && categoryName!.StartsWith("Cronitor", StringComparison.Ordinal);

    private sealed class CronitorLogger : ILogger
    {
        private readonly CronitorLoggerProvider _provider;
        private readonly string _categoryName;

        public CronitorLogger(CronitorLoggerProvider provider, string categoryName)
        {
            _provider = provider;
            _categoryName = categoryName;
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull =>
            _provider.ScopeProvider.Push(state);

        public bool IsEnabled(LogLevel logLevel)
        {
            if (_provider.IsDisposed || CronitorLoggingSuppression.IsSuppressed)
            {
                return false;
            }

            return ShouldCaptureEvent(logLevel) || ShouldAddBreadcrumb(logLevel);
        }

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (_provider.IsDisposed || CronitorLoggingSuppression.IsSuppressed)
            {
                return;
            }

            var captureEvent = ShouldCaptureEvent(logLevel);
            var addBreadcrumb = ShouldAddBreadcrumb(logLevel);
            if (!captureEvent && !addBreadcrumb)
            {
                return;
            }

            CronitorLoggingSuppression.Enter();
            try
            {
                var formatted = FormatMessage(state, exception, formatter);
                ExtractState(state, out var template, out var properties, out var paramValues);

                if (captureEvent)
                {
                    CaptureEvent(logLevel, eventId, exception, formatted, template, properties, paramValues);
                }

                if (addBreadcrumb)
                {
                    AddBreadcrumb(logLevel, formatted, exception, properties);
                }
            }
            catch (Exception)
            {
                // Logging integration never throws into the application.
            }
            finally
            {
                CronitorLoggingSuppression.Exit();
            }
        }

        private bool ShouldCaptureEvent(LogLevel logLevel)
        {
            var minimum = _provider.Options.MinimumEventLevel;
            return logLevel != LogLevel.None && minimum != LogLevel.None && logLevel >= minimum;
        }

        private bool ShouldAddBreadcrumb(LogLevel logLevel)
        {
            var minimum = _provider.Options.MinimumBreadcrumbLevel;
            return logLevel != LogLevel.None && minimum != LogLevel.None && logLevel >= minimum;
        }

        private void CaptureEvent(
            LogLevel logLevel,
            EventId eventId,
            Exception? exception,
            string? formatted,
            string? template,
            List<KeyValuePair<string, object?>>? properties,
            List<object?>? paramValues)
        {
            if (exception is null
                && (!_provider.Options.CaptureMessagesWithoutException
                    || (string.IsNullOrEmpty(formatted) && string.IsNullOrEmpty(template))))
            {
                return;
            }

            Dictionary<string, string>? tags = null;
            if (eventId.Id != 0)
            {
                tags ??= new Dictionary<string, string>();
                tags["event_id"] = eventId.Id.ToString(CultureInfo.InvariantCulture);
            }

            if (!string.IsNullOrEmpty(eventId.Name))
            {
                tags ??= new Dictionary<string, string>();
                tags["event_name"] = eventId.Name!;
            }

            Dictionary<string, object?>? extra = null;
            if (properties is { Count: > 0 })
            {
                extra = new Dictionary<string, object?>();
                foreach (var entry in properties)
                {
                    if (!string.IsNullOrEmpty(entry.Key))
                    {
                        extra[entry.Key] = entry.Value;
                    }
                }
            }

            var scopeData = ReadScopeProperties();
            if (scopeData is { Count: > 0 })
            {
                extra ??= new Dictionary<string, object?>();
                if (!extra.ContainsKey("scope"))
                {
                    extra["scope"] = scopeData;
                }
            }

            var captureOptions = new CaptureOptions
            {
                Level = MapCaptureLevel(logLevel),
                Tags = tags,
                Extra = extra,
            };

            CronitorLogEntry? logEntry = null;
            if (template is not null)
            {
                logEntry = new CronitorLogEntry(template, formatted, paramValues is { Count: > 0 } ? paramValues : null);
            }
            else if (!string.IsNullOrEmpty(formatted))
            {
                logEntry = new CronitorLogEntry(null, formatted, null);
            }

            if (exception is not null)
            {
                _provider.Client.SendException(
                    exception,
                    captureOptions,
                    monitor: null,
                    environment: null,
                    CronitorClient.LoggerMechanism,
                    handled: true,
                    logger: _categoryName,
                    logEntry: logEntry);
            }
            else
            {
                _provider.Client.SendMessage(
                    formatted ?? template,
                    captureOptions,
                    monitor: null,
                    environment: null,
                    logger: _categoryName,
                    logEntry: logEntry);
            }
        }

        private void AddBreadcrumb(
            LogLevel logLevel,
            string? formatted,
            Exception? exception,
            List<KeyValuePair<string, object?>>? properties)
        {
            Dictionary<string, string>? data = null;
            if (properties is { Count: > 0 })
            {
                foreach (var entry in properties)
                {
                    if (string.IsNullOrEmpty(entry.Key))
                    {
                        continue;
                    }

                    var text = FormatValue(entry.Value);
                    if (text is not null)
                    {
                        data ??= new Dictionary<string, string>();
                        data[entry.Key] = text;
                    }
                }
            }

            var message = !string.IsNullOrEmpty(formatted) ? formatted! : (exception?.Message ?? string.Empty);
            if (message.Length == 0 && (data is null || data.Count == 0))
            {
                return;
            }

            _provider.Client.AddBreadcrumb(
                message,
                category: _categoryName,
                level: MapBreadcrumbLevel(logLevel),
                data: data,
                type: "default");
        }

        private Dictionary<string, object?>? ReadScopeProperties()
        {
            Dictionary<string, object?>? scopeData = null;
            try
            {
                _provider.ScopeProvider.ForEachScope(
                    static (scope, state) =>
                    {
                        if (scope is not IEnumerable<KeyValuePair<string, object?>> pairs)
                        {
                            return;
                        }

                        foreach (var pair in pairs)
                        {
                            if (!string.IsNullOrEmpty(pair.Key) && pair.Key != OriginalFormatKey)
                            {
                                state.Data ??= new Dictionary<string, object?>();
                                state.Data[pair.Key] = pair.Value;
                            }
                        }
                    },
                    new ScopeCollector(out var holder));
                scopeData = holder.Data;
            }
            catch (Exception)
            {
                // Ignore scope providers or scope states that fail to enumerate.
            }

            return scopeData;
        }

        private static string? FormatMessage<TState>(
            TState state,
            Exception? exception,
            Func<TState, Exception?, string>? formatter)
        {
            try
            {
                if (formatter is not null)
                {
                    return formatter(state, exception);
                }

                return state?.ToString();
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static void ExtractState<TState>(
            TState state,
            out string? template,
            out List<KeyValuePair<string, object?>>? properties,
            out List<object?>? paramValues)
        {
            template = null;
            properties = null;
            paramValues = null;

            if (state is not IEnumerable<KeyValuePair<string, object?>> pairs)
            {
                return;
            }

            try
            {
                foreach (var pair in pairs)
                {
                    if (pair.Key == OriginalFormatKey)
                    {
                        if (pair.Value is string format && !string.IsNullOrEmpty(format))
                        {
                            template = format;
                        }

                        continue;
                    }

                    properties ??= new List<KeyValuePair<string, object?>>();
                    properties.Add(pair);
                    paramValues ??= new List<object?>();
                    paramValues.Add(pair.Value);
                }
            }
            catch (Exception)
            {
                // Keep structured values read before enumeration failed.
            }
        }

        private static string? FormatValue(object? value)
        {
            if (value is null)
            {
                return null;
            }

            if (value is string text)
            {
                return text;
            }

            try
            {
                return Convert.ToString(value, CultureInfo.InvariantCulture);
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static CaptureLevel MapCaptureLevel(LogLevel logLevel) => logLevel switch
        {
            LogLevel.Critical => CaptureLevel.Fatal,
            LogLevel.Error => CaptureLevel.Error,
            LogLevel.Warning => CaptureLevel.Warning,
            LogLevel.Information => CaptureLevel.Info,
            LogLevel.Debug => CaptureLevel.Debug,
            LogLevel.Trace => CaptureLevel.Debug,
            _ => CaptureLevel.Error,
        };

        private static BreadcrumbLevel MapBreadcrumbLevel(LogLevel logLevel) => logLevel switch
        {
            LogLevel.Critical => BreadcrumbLevel.Fatal,
            LogLevel.Error => BreadcrumbLevel.Error,
            LogLevel.Warning => BreadcrumbLevel.Warning,
            LogLevel.Debug => BreadcrumbLevel.Debug,
            LogLevel.Trace => BreadcrumbLevel.Debug,
            _ => BreadcrumbLevel.Info,
        };

        private sealed class ScopeCollector
        {
            public ScopeCollector(out ScopeCollector self) => self = this;

            public Dictionary<string, object?>? Data { get; set; }
        }
    }
}

/// <summary>
/// Thread-local suppression counter preventing SDK log output and re-entrant captures from
/// triggering nested <see cref="CronitorLoggerProvider"/> captures or breadcrumbs.
/// </summary>
internal static class CronitorLoggingSuppression
{
    [ThreadStatic]
    private static int _depth;

    public static bool IsSuppressed => _depth > 0;

    public static void Enter() => _depth++;

    public static void Exit()
    {
        if (_depth > 0)
        {
            _depth--;
        }
    }
}

/// <summary>
/// Wraps an application-supplied <see cref="ILogger"/> used for SDK diagnostics so its entries
/// never re-enter <see cref="CronitorLoggerProvider"/>, regardless of category name.
/// </summary>
internal sealed class SuppressedLogger : ILogger
{
    private readonly ILogger _inner;

    public SuppressedLogger(ILogger inner) => _inner = inner;

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => _inner.BeginScope(state);

    public bool IsEnabled(LogLevel logLevel)
    {
        CronitorLoggingSuppression.Enter();
        try
        {
            return _inner.IsEnabled(logLevel);
        }
        finally
        {
            CronitorLoggingSuppression.Exit();
        }
    }

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        CronitorLoggingSuppression.Enter();
        try
        {
            _inner.Log(logLevel, eventId, state, exception, formatter);
        }
        finally
        {
            CronitorLoggingSuppression.Exit();
        }
    }
}
