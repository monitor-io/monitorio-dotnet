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
[ProviderAlias("Cronitor")]
public sealed class CronitorLoggerProvider : ILoggerProvider, ISupportExternalScope
{
    private const string OriginalFormatKey = "{OriginalFormat}";
    private const int MaxBreadcrumbDataEntries = 100;

    private readonly Func<CronitorClient>? _resolveClient;
    private readonly CronitorLoggingOptions _options;
    private readonly string[] _ignoredCategories;
    private readonly string[] _ignoredBreadcrumbCategories;
    private readonly CronitorLogCategoryEventFilter[] _categoryEventFilters;
    private readonly CronitorLogCategoryInterceptor[] _categoryInterceptors;
    private readonly ConcurrentDictionary<string, ILogger> _loggers = new(StringComparer.Ordinal);
    private readonly LoggerExternalScopeProvider _fallbackScopeProvider = new();

    private CronitorClient? _client;
    private IExternalScopeProvider? _scopeProvider;
    private int _disposed;

    /// <summary>Creates a provider forwarding log entries to <paramref name="client"/>.</summary>
    public CronitorLoggerProvider(CronitorClient client, CronitorLoggingOptions? options = null)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _options = options ?? new CronitorLoggingOptions();
        _ignoredCategories = CopyCategories(_options.IgnoredCategories);
        _ignoredBreadcrumbCategories = CopyCategories(_options.IgnoredBreadcrumbCategories);
        _categoryEventFilters = CopyEventFilters(_options.CategoryEventFilters);
        _categoryInterceptors = CopyInterceptors(_options.CategoryInterceptors);
    }

    /// <summary>
    /// Creates a provider that asks for its client when the first entry needs one. A client
    /// built by dependency injection may itself need the logger factory this provider is part
    /// of (for its logger, or through <c>IHttpClientFactory</c>), so it cannot be resolved
    /// while that factory is being built.
    /// </summary>
    internal CronitorLoggerProvider(Func<CronitorClient> resolveClient, CronitorLoggingOptions options)
    {
        _resolveClient = resolveClient;
        _options = options;
        _ignoredCategories = CopyCategories(_options.IgnoredCategories);
        _ignoredBreadcrumbCategories = CopyCategories(_options.IgnoredBreadcrumbCategories);
        _categoryEventFilters = CopyEventFilters(_options.CategoryEventFilters);
        _categoryInterceptors = CopyInterceptors(_options.CategoryInterceptors);
    }

    // No lock is held while the client is resolved: the container already makes it a singleton,
    // and a second lock here could wait on a thread that waits on the container.
    internal CronitorClient Client => Volatile.Read(ref _client) ?? ResolveClient();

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

        return _loggers.GetOrAdd(
            categoryName ?? string.Empty,
            name => new CronitorLogger(
                this,
                name,
                IsBreadcrumbIgnoredCategory(name),
                FindCategoryEventFilter(name),
                FindCategoryInterceptor(name)));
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

    private CronitorClient ResolveClient()
    {
        var client = _resolveClient!();
        Volatile.Write(ref _client, client);
        return client;
    }

    private static string[] CopyCategories(IReadOnlyList<string>? categories)
    {
        if (categories is null || categories.Count == 0)
        {
            return Array.Empty<string>();
        }

        var copy = new string[categories.Count];
        for (var i = 0; i < categories.Count; i++)
        {
            copy[i] = categories[i];
        }

        return copy;
    }

    private static CronitorLogCategoryEventFilter[] CopyEventFilters(
        IReadOnlyList<CronitorLogCategoryEventFilter>? filters)
    {
        if (filters is null || filters.Count == 0)
        {
            return Array.Empty<CronitorLogCategoryEventFilter>();
        }

        var copy = new CronitorLogCategoryEventFilter[filters.Count];
        for (var i = 0; i < filters.Count; i++)
        {
            copy[i] = filters[i];
        }

        return copy;
    }

    private static CronitorLogCategoryInterceptor[] CopyInterceptors(
        IReadOnlyList<CronitorLogCategoryInterceptor>? interceptors)
    {
        if (interceptors is null || interceptors.Count == 0)
        {
            return Array.Empty<CronitorLogCategoryInterceptor>();
        }

        var copy = new CronitorLogCategoryInterceptor[interceptors.Count];
        for (var i = 0; i < interceptors.Count; i++)
        {
            copy[i] = interceptors[i];
        }

        return copy;
    }

    private bool IsIgnoredCategory(string? categoryName)
    {
        if (MatchesCategoryPrefix(categoryName, "Cronitor"))
        {
            return true;
        }

        for (var i = 0; i < _ignoredCategories.Length; i++)
        {
            if (MatchesCategoryPrefix(categoryName, _ignoredCategories[i]))
            {
                return true;
            }
        }

        return false;
    }

    private bool IsBreadcrumbIgnoredCategory(string? categoryName)
    {
        if (string.IsNullOrEmpty(categoryName) || _ignoredBreadcrumbCategories.Length == 0)
        {
            return false;
        }

        for (var i = 0; i < _ignoredBreadcrumbCategories.Length; i++)
        {
            if (MatchesCategoryPrefix(categoryName, _ignoredBreadcrumbCategories[i]))
            {
                return true;
            }
        }

        return false;
    }

    private Func<LogLevel, Exception?, bool>? FindCategoryEventFilter(string? categoryName)
    {
        if (string.IsNullOrEmpty(categoryName) || _categoryEventFilters.Length == 0)
        {
            return null;
        }

        for (var i = 0; i < _categoryEventFilters.Length; i++)
        {
            if (MatchesCategoryPrefix(categoryName, _categoryEventFilters[i].CategoryPrefix))
            {
                return _categoryEventFilters[i].Predicate;
            }
        }

        return null;
    }

    private Action<CronitorClient, LogLevel, EventId, Exception?>? FindCategoryInterceptor(string? categoryName)
    {
        if (string.IsNullOrEmpty(categoryName) || _categoryInterceptors.Length == 0)
        {
            return null;
        }

        for (var i = 0; i < _categoryInterceptors.Length; i++)
        {
            if (MatchesCategoryPrefix(categoryName, _categoryInterceptors[i].CategoryPrefix))
            {
                return _categoryInterceptors[i].Handler;
            }
        }

        return null;
    }

    private static bool MatchesCategoryPrefix(string? categoryName, string prefix) =>
        !string.IsNullOrEmpty(categoryName)
        && (string.Equals(categoryName, prefix, StringComparison.Ordinal)
            || (categoryName!.Length > prefix.Length
                && categoryName.StartsWith(prefix, StringComparison.Ordinal)
                && categoryName[prefix.Length] == '.'));

    private sealed class CronitorLogger : ILogger
    {
        // The Generic Host's own category, and the ids of the two entries it writes when a
        // BackgroundService throws: "BackgroundService failed" and the notice that the host stops.
        private const string HostCategory = "Microsoft.Extensions.Hosting.Internal.Host";
        private const int BackgroundServiceFaulted = 9;
        private const int BackgroundServiceStoppingHost = 10;

        private readonly CronitorLoggerProvider _provider;
        private readonly string _categoryName;
        private readonly bool _ignoreBreadcrumbs;
        private readonly Func<LogLevel, Exception?, bool>? _categoryEventFilter;
        private readonly Action<CronitorClient, LogLevel, EventId, Exception?>? _categoryInterceptor;
        private readonly bool _isHostCategory;

        public CronitorLogger(
            CronitorLoggerProvider provider,
            string categoryName,
            bool ignoreBreadcrumbs,
            Func<LogLevel, Exception?, bool>? categoryEventFilter,
            Action<CronitorClient, LogLevel, EventId, Exception?>? categoryInterceptor)
        {
            _provider = provider;
            _categoryName = categoryName;
            _ignoreBreadcrumbs = ignoreBreadcrumbs;
            _categoryEventFilter = categoryEventFilter;
            _categoryInterceptor = categoryInterceptor;
            _isHostCategory = string.Equals(categoryName, HostCategory, StringComparison.Ordinal);
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull =>
            _provider.ScopeProvider.Push(state);

        public bool IsEnabled(LogLevel logLevel)
        {
            if (_provider.IsDisposed || CronitorLoggingSuppression.IsSuppressed)
            {
                return false;
            }

            if (_categoryInterceptor is not null)
            {
                return logLevel != LogLevel.None;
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

            if (_categoryInterceptor is not null)
            {
                if (logLevel == LogLevel.None)
                {
                    return;
                }

                CronitorLoggingSuppression.Enter();
                try
                {
                    _categoryInterceptor(_provider.Client, logLevel, eventId, exception);
                }
                catch (Exception)
                {
                }
                finally
                {
                    CronitorLoggingSuppression.Exit();
                }

                return;
            }

            var captureEvent = ShouldCaptureEvent(logLevel, exception);
            var addBreadcrumb = ShouldAddBreadcrumb(logLevel);
            if (!captureEvent && !addBreadcrumb)
            {
                return;
            }

            CronitorLoggingSuppression.Enter();
            try
            {
                var sendDefaultPii = _provider.Client.Options.SendDefaultPii;
                var formatted = LogValues.FilterText(FormatMessage(state, exception, formatter), sendDefaultPii);
                ExtractState(state, out var template, out var properties, out var paramValues);
                template = LogValues.FilterText(template, sendDefaultPii);
                if (FilterValues(properties, paramValues, sendDefaultPii) && template is not null && paramValues is not null)
                {
                    // The formatted text holds the value of a credential-like name. Render it
                    // again from the filtered values; when that fails, send the template.
                    formatted = LogValues.Render(template, paramValues) ?? template;
                }

                if (captureEvent)
                {
                    CaptureEvent(logLevel, eventId, exception, formatted, template, properties, paramValues, sendDefaultPii);
                }

                if (addBreadcrumb)
                {
                    AddBreadcrumb(logLevel, formatted, template, exception, properties, sendDefaultPii);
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

        // The values of the entry as they may leave the machine. properties and paramValues hold
        // the same values in the same order. Returns whether the value of a credential-like name
        // was filtered: the formatted text then holds it.
        private static bool FilterValues(
            List<KeyValuePair<string, object?>>? properties,
            List<object?>? paramValues,
            bool sendDefaultPii)
        {
            if (properties is null)
            {
                return false;
            }

            var sensitive = false;
            for (var i = 0; i < properties.Count; i++)
            {
                var value = LogValues.FilterNamed(properties[i].Key, properties[i].Value, sendDefaultPii);
                sensitive |= ReferenceEquals(value, SensitiveNames.Filtered) && properties[i].Value is not null
                    && !ReferenceEquals(properties[i].Value, SensitiveNames.Filtered);
                if (!ReferenceEquals(value, properties[i].Value))
                {
                    properties[i] = new KeyValuePair<string, object?>(properties[i].Key, value);
                    if (paramValues is not null && i < paramValues.Count)
                    {
                        paramValues[i] = value;
                    }
                }
            }

            return sensitive;
        }

        private bool ShouldCaptureEvent(LogLevel logLevel)
        {
            var minimum = _provider.Options.MinimumEventLevel;
            return logLevel != LogLevel.None && minimum != LogLevel.None && logLevel >= minimum;
        }

        private bool ShouldCaptureEvent(LogLevel logLevel, Exception? exception)
        {
            if (!ShouldCaptureEvent(logLevel))
            {
                return false;
            }

            return _categoryEventFilter is null || _categoryEventFilter(logLevel, exception);
        }

        // An exception the application logs was caught by the application. This one was caught by
        // nobody: the host logs it because a BackgroundService let it escape.
        private bool IsBackgroundServiceCrash(EventId eventId) =>
            _isHostCategory && eventId.Id is BackgroundServiceFaulted or BackgroundServiceStoppingHost;

        private bool ShouldAddBreadcrumb(LogLevel logLevel)
        {
            if (_ignoreBreadcrumbs)
            {
                return false;
            }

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
            List<object?>? paramValues,
            bool sendDefaultPii)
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

            var scopeData = LogValues.Filter(ReadScopeProperties(), sendDefaultPii) as Dictionary<string, object?>;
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
                    handled: !IsBackgroundServiceCrash(eventId),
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
            string? template,
            Exception? exception,
            List<KeyValuePair<string, object?>>? properties,
            bool sendDefaultPii)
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

                    var key = EventBuilder.Cut(entry.Key, EventBuilder.MaxValueLength);
                    if (data is not null && data.Count >= MaxBreadcrumbDataEntries && !data.ContainsKey(key))
                    {
                        break;
                    }

                    var text = LogValues.Format(entry.Value);
                    if (text is not null)
                    {
                        data ??= new Dictionary<string, string>();
                        data[key] = EventBuilder.Cut(text, EventBuilder.MaxValueLength);
                    }
                }
            }

            var message = !string.IsNullOrEmpty(formatted)
                ? formatted!
                : !string.IsNullOrEmpty(template)
                    ? template!
                    : (LogValues.FilterText(exception?.Message, sendDefaultPii) ?? string.Empty);
            if (message.Length == 0 && (data is null || data.Count == 0))
            {
                return;
            }

            _provider.Client.AddBreadcrumb(
                EventBuilder.Cut(message, EventBuilder.MaxMessageLength),
                category: _categoryName,
                level: MapBreadcrumbLevel(logLevel),
                data: data,
                type: "default");
        }

        private Dictionary<string, object?>? ReadScopeProperties()
        {
            var collector = new ScopeCollector();
            try
            {
                _provider.ScopeProvider.ForEachScope(
                    static (scope, state) =>
                    {
                        try
                        {
                            if (scope is IEnumerable<KeyValuePair<string, object?>> objectPairs)
                            {
                                foreach (var pair in objectPairs)
                                {
                                    if (!string.IsNullOrEmpty(pair.Key) && pair.Key != OriginalFormatKey)
                                    {
                                        state.Data ??= new Dictionary<string, object?>();
                                        state.Data[pair.Key] = LogValues.Convert(pair.Value);
                                    }
                                }
                            }
                            else if (scope is IEnumerable<KeyValuePair<string, string?>> stringPairs)
                            {
                                foreach (var pair in stringPairs)
                                {
                                    if (!string.IsNullOrEmpty(pair.Key) && pair.Key != OriginalFormatKey)
                                    {
                                        state.Data ??= new Dictionary<string, object?>();
                                        state.Data[pair.Key] = pair.Value;
                                    }
                                }
                            }
                        }
                        catch (Exception)
                        {
                            // Keep key/values collected from this and other scopes.
                        }
                    },
                    collector);
            }
            catch (Exception)
            {
                // Keep scope data read before the scope provider failed.
            }

            return collector.Data;
        }

        private static string? FormatMessage<TState>(
            TState state,
            Exception? exception,
            Func<TState, Exception?, string>? formatter)
        {
            if (formatter is not null)
            {
                try
                {
                    return formatter(state, exception);
                }
                catch (Exception)
                {
                    // Fall back to state string below when formatter fails.
                }
            }

            if (state is IEnumerable<KeyValuePair<string, object?>>
                || state is IEnumerable<KeyValuePair<string, string?>>)
            {
                return null;
            }

            try
            {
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

            if (state is IReadOnlyList<KeyValuePair<string, object?>> list)
            {
                int count;
                try
                {
                    count = list.Count;
                }
                catch (Exception)
                {
                    return;
                }

                var lastWasOriginalFormat = false;
                if (count > 0)
                {
                    try
                    {
                        var last = list[count - 1];
                        if (last.Key == OriginalFormatKey)
                        {
                            lastWasOriginalFormat = true;
                            if (last.Value is string format && !string.IsNullOrEmpty(format))
                            {
                                template = format;
                            }
                        }
                    }
                    catch (Exception)
                    {
                        // Continue reading remaining items.
                    }
                }

                var limit = lastWasOriginalFormat ? count - 1 : count;
                for (var i = 0; i < limit; i++)
                {
                    KeyValuePair<string, object?> pair;
                    try
                    {
                        pair = list[i];
                    }
                    catch (Exception)
                    {
                        continue;
                    }

                    if (pair.Key == OriginalFormatKey)
                    {
                        if (pair.Value is string format && !string.IsNullOrEmpty(format))
                        {
                            template = format;
                        }

                        continue;
                    }

                    var value = LogValues.Convert(pair.Value);
                    properties ??= new List<KeyValuePair<string, object?>>();
                    properties.Add(new KeyValuePair<string, object?>(pair.Key, value));
                    paramValues ??= new List<object?>();
                    paramValues.Add(value);
                }

                return;
            }

            if (state is IEnumerable<KeyValuePair<string, object?>> pairs)
            {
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

                        var value = LogValues.Convert(pair.Value);
                        properties ??= new List<KeyValuePair<string, object?>>();
                        properties.Add(new KeyValuePair<string, object?>(pair.Key, value));
                        paramValues ??= new List<object?>();
                        paramValues.Add(value);
                    }
                }
                catch (Exception)
                {
                    // Keep structured values read before enumeration failed.
                }
            }
            else if (state is IEnumerable<KeyValuePair<string, string?>> stringPairs)
            {
                try
                {
                    foreach (var pair in stringPairs)
                    {
                        if (pair.Key == OriginalFormatKey)
                        {
                            if (!string.IsNullOrEmpty(pair.Value))
                            {
                                template = pair.Value;
                            }

                            continue;
                        }

                        properties ??= new List<KeyValuePair<string, object?>>();
                        properties.Add(new KeyValuePair<string, object?>(pair.Key, pair.Value));
                        paramValues ??= new List<object?>();
                        paramValues.Add(pair.Value);
                    }
                }
                catch (Exception)
                {
                    // Keep structured values read before enumeration failed.
                }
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
            public Dictionary<string, object?>? Data { get; set; }
        }
    }
}

/// <summary>
/// Keeps SDK log output, re-entrant captures and anything logged while an error event, a ping or a
/// Monitor API call is being sent from triggering <see cref="CronitorLoggerProvider"/> captures or breadcrumbs.
/// </summary>
internal static class CronitorLoggingSuppression
{
    // Set for the transport worker's whole flow. It follows the send through await and into the
    // HttpClient's handlers, where a thread-local counter would be lost at the first await.
    private static readonly AsyncLocal<bool> SendingEvents = new();

    [ThreadStatic]
    private static int _depth;

    public static bool IsSuppressed => _depth > 0 || SendingEvents.Value;

    /// <summary>
    /// Marks the current async flow as one that sends error events, a ping or a Monitor API
    /// call. A handler of the application's HttpClient that logs a failed send would otherwise
    /// turn every failure into a new event, and every new event into another failed send; and
    /// the request line it logs for a ping holds the API key.
    /// </summary>
    public static void EnterSendFlow() => SendingEvents.Value = true;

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
