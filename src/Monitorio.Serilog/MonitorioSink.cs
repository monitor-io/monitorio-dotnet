using System;
using System.Collections.Generic;
using System.Threading;
using Microsoft.Extensions.Logging;
using Serilog.Core;
using Serilog.Events;
using Serilog.Parsing;

namespace Monitorio.Serilog;

/// <summary>
/// Serilog <see cref="ILogEventSink"/> that captures error or message events and records scope
/// breadcrumbs through a <see cref="MonitorioClient"/>.
/// </summary>
public sealed class MonitorioSink : ILogEventSink, IDisposable
{
    internal const string Mechanism = "Serilog";

    private const string SourceContextPropertyName = Constants.SourceContextPropertyName;
    private const string EventIdPropertyName = "EventId";

    private readonly MonitorioClient _client;
    private readonly LogEventLevel _minimumEventLevel;
    private readonly LogEventLevel _minimumBreadcrumbLevel;
    private readonly bool _captureMessagesWithoutException;
    private int _disposed;

    /// <summary>Creates a sink forwarding Serilog events to <paramref name="client"/>.</summary>
    public MonitorioSink(
        MonitorioClient client,
        LogEventLevel minimumEventLevel = LogEventLevel.Error,
        LogEventLevel minimumBreadcrumbLevel = LogEventLevel.Information,
        bool captureMessagesWithoutException = true)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _minimumEventLevel = minimumEventLevel;
        _minimumBreadcrumbLevel = minimumBreadcrumbLevel;
        _captureMessagesWithoutException = captureMessagesWithoutException;
    }

    /// <inheritdoc />
    public void Emit(LogEvent logEvent)
    {
        if (logEvent is null || Volatile.Read(ref _disposed) != 0 || MonitorioLoggingSuppression.IsSuppressed)
        {
            return;
        }

        var rules = _client.LogCategoryRules;
        var captureEvent = logEvent.Level >= _minimumEventLevel;
        var addBreadcrumb = logEvent.Level >= _minimumBreadcrumbLevel;
        if (!captureEvent && !addBreadcrumb && (rules is null || !rules.HasCategoryInterceptors))
        {
            return;
        }

        MonitorioLoggingSuppression.Enter();
        try
        {
            var sourceContext = ExtractSourceContext(logEvent);
            if (MonitorioLogCategoryRules.IsSdkCategory(sourceContext))
            {
                return;
            }

            if (rules is not null)
            {
                if (rules.IsIgnoredCategory(sourceContext))
                {
                    return;
                }

                if (rules.FindCategoryInterceptor(sourceContext) is { } interceptor)
                {
                    var logLevel = MapLogLevel(logEvent.Level);
                    if (logLevel != LogLevel.None)
                    {
                        interceptor(_client, logLevel, ExtractEventId(logEvent), logEvent.Exception);
                    }

                    return;
                }

                if (captureEvent)
                {
                    captureEvent = rules.ShouldCaptureEvent(sourceContext, MapLogLevel(logEvent.Level), logEvent.Exception);
                }

                if (addBreadcrumb && rules.IsBreadcrumbIgnoredCategory(sourceContext))
                {
                    addBreadcrumb = false;
                }

                if (!captureEvent && !addBreadcrumb)
                {
                    return;
                }
            }

            // Everything sent below is read from the filtered event.
            var sendDefaultPii = _client.Options.SendDefaultPii;
            logEvent = SerilogPrivacyFilter.Apply(logEvent, sendDefaultPii);
            var template = SerilogPrivacyFilter.FilterText(logEvent.MessageTemplate?.Text, sendDefaultPii);
            var formatted = SerilogPrivacyFilter.FilterText(RenderMessage(logEvent), sendDefaultPii);

            if (captureEvent)
            {
                CaptureEvent(logEvent, sourceContext, template, formatted);
            }

            if (addBreadcrumb)
            {
                AddBreadcrumb(logEvent, sourceContext, template, formatted);
            }
        }
        catch (Exception)
        {
            // Sink never throws into application logging.
        }
        finally
        {
            MonitorioLoggingSuppression.Exit();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Interlocked.Exchange(ref _disposed, 1);
    }

    private void CaptureEvent(
        LogEvent logEvent,
        string? sourceContext,
        string? template,
        string? formatted)
    {
        var exception = logEvent.Exception;
        if (exception is null
            && (!_captureMessagesWithoutException
                || (string.IsNullOrEmpty(formatted) && string.IsNullOrEmpty(template))))
        {
            return;
        }

        ExtractEventData(logEvent, out var paramValues, out var extra);

        var captureOptions = new CaptureOptions
        {
            Level = MapCaptureLevel(logEvent.Level),
            Extra = extra,
        };

        MonitorioLogEntry? logEntry = null;
        if (!string.IsNullOrEmpty(template))
        {
            logEntry = new MonitorioLogEntry(template, formatted, paramValues is { Count: > 0 } ? paramValues : null);
        }
        else if (!string.IsNullOrEmpty(formatted))
        {
            logEntry = new MonitorioLogEntry(null, formatted, null);
        }

        if (exception is not null)
        {
            _client.SendException(
                exception,
                captureOptions,
                monitor: null,
                environment: null,
                Mechanism,
                handled: true,
                logger: sourceContext,
                logEntry: logEntry);
        }
        else
        {
            _client.SendMessage(
                formatted ?? template,
                captureOptions,
                monitor: null,
                environment: null,
                logger: sourceContext,
                logEntry: logEntry);
        }
    }

    private void AddBreadcrumb(
        LogEvent logEvent,
        string? sourceContext,
        string? template,
        string? formatted)
    {
        Dictionary<string, string>? data = null;
        var properties = logEvent.Properties;
        if (properties is { Count: > 0 })
        {
            foreach (var entry in properties)
            {
                if (string.IsNullOrEmpty(entry.Key)
                    || string.Equals(entry.Key, SourceContextPropertyName, StringComparison.Ordinal))
                {
                    continue;
                }

                var key = EventBuilder.Cut(entry.Key, EventBuilder.MaxValueLength);
                if (data is not null && data.Count >= MonitorioLoggerProvider.MaxBreadcrumbDataEntries && !data.ContainsKey(key))
                {
                    break;
                }

                var text = FormatBreadcrumbValue(entry.Value);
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
                : (SerilogPrivacyFilter.FilterText(logEvent.Exception?.Message, _client.Options.SendDefaultPii) ?? string.Empty);
        if (message.Length == 0 && (data is null || data.Count == 0))
        {
            return;
        }

        _client.AddBreadcrumb(
            EventBuilder.Cut(message, EventBuilder.MaxMessageLength),
            category: sourceContext,
            level: MapBreadcrumbLevel(logEvent.Level),
            data: data,
            type: "default");
    }

    private static string? ExtractSourceContext(LogEvent logEvent)
    {
        var properties = logEvent.Properties;
        if (properties is not null
            && properties.TryGetValue(SourceContextPropertyName, out var value)
            && value is ScalarValue { Value: string context }
            && !string.IsNullOrEmpty(context))
        {
            return context;
        }

        return null;
    }

    private static EventId ExtractEventId(LogEvent logEvent)
    {
        var properties = logEvent.Properties;
        if (properties is null || !properties.TryGetValue(EventIdPropertyName, out var value) || value is null)
        {
            return default;
        }

        if (value is StructureValue structure)
        {
            var id = 0;
            string? name = null;
            foreach (var prop in structure.Properties)
            {
                if (string.Equals(prop.Name, "Id", StringComparison.Ordinal))
                {
                    TryReadInt32(prop.Value, out id);
                }
                else if (string.Equals(prop.Name, "Name", StringComparison.Ordinal)
                    && prop.Value is ScalarValue { Value: string propName })
                {
                    name = propName;
                }
            }

            return new EventId(id, name);
        }

        if (value is DictionaryValue dictionary)
        {
            var id = 0;
            string? name = null;
            foreach (var entry in dictionary.Elements)
            {
                if (entry.Key?.Value is not string key)
                {
                    continue;
                }

                if (string.Equals(key, "Id", StringComparison.Ordinal))
                {
                    TryReadInt32(entry.Value, out id);
                }
                else if (string.Equals(key, "Name", StringComparison.Ordinal)
                    && entry.Value is ScalarValue { Value: string propName })
                {
                    name = propName;
                }
            }

            return new EventId(id, name);
        }

        if (value is ScalarValue scalar)
        {
            if (scalar.Value is EventId direct)
            {
                return direct;
            }

            if (scalar.Value is string text && !string.IsNullOrEmpty(text))
            {
                return new EventId(0, text);
            }

            if (TryReadInt32(scalar, out var id))
            {
                return new EventId(id);
            }
        }

        return default;
    }

    private static bool TryReadInt32(LogEventPropertyValue? value, out int result)
    {
        if (value is ScalarValue scalar)
        {
            switch (scalar.Value)
            {
                case int i:
                    result = i;
                    return true;
                case long l when l >= int.MinValue && l <= int.MaxValue:
                    result = (int)l;
                    return true;
                case short s:
                    result = s;
                    return true;
                case byte b:
                    result = b;
                    return true;
                case sbyte sb:
                    result = sb;
                    return true;
                case ushort us:
                    result = us;
                    return true;
                case uint ui when ui <= int.MaxValue:
                    result = (int)ui;
                    return true;
            }
        }

        result = 0;
        return false;
    }

    private static LogLevel MapLogLevel(LogEventLevel level) => level switch
    {
        LogEventLevel.Verbose => LogLevel.Trace,
        LogEventLevel.Debug => LogLevel.Debug,
        LogEventLevel.Information => LogLevel.Information,
        LogEventLevel.Warning => LogLevel.Warning,
        LogEventLevel.Error => LogLevel.Error,
        LogEventLevel.Fatal => LogLevel.Critical,
        _ => LogLevel.None,
    };

    private static string? RenderMessage(LogEvent logEvent)
    {
        try
        {
            return logEvent.RenderMessage();
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static void ExtractEventData(
        LogEvent logEvent,
        out List<object?>? paramValues,
        out Dictionary<string, object?>? extra)
    {
        paramValues = null;
        extra = null;

        var properties = logEvent.Properties;
        if (properties is null || properties.Count == 0)
        {
            return;
        }

        HashSet<string>? templateNames = null;
        var tokens = logEvent.MessageTemplate?.Tokens;
        if (tokens is not null)
        {
            List<(string Name, int Position, int Order)>? templateProperties = null;
            var allPositional = true;

            foreach (var token in tokens)
            {
                if (token is not PropertyToken propertyToken)
                {
                    continue;
                }

                var name = propertyToken.PropertyName;
                if (string.IsNullOrEmpty(name))
                {
                    continue;
                }

                var isPositional = propertyToken.TryGetPositionalValue(out var position) && position >= 0;
                if (!isPositional)
                {
                    allPositional = false;
                }

                templateNames ??= new HashSet<string>(StringComparer.Ordinal);
                if (templateNames.Add(name))
                {
                    templateProperties ??= new List<(string Name, int Position, int Order)>();
                    templateProperties.Add((name, isPositional ? position : -1, templateProperties.Count));
                }
            }

            if (templateProperties is not null)
            {
                var paramConverter = new SerilogValueConverter();
                if (allPositional)
                {
                    if (templateProperties.Count > 1)
                    {
                        templateProperties.Sort(static (left, right) =>
                        {
                            var comparison = left.Position.CompareTo(right.Position);
                            return comparison != 0 ? comparison : left.Order.CompareTo(right.Order);
                        });
                    }

                    var lastPosition = -1;
                    foreach (var entry in templateProperties)
                    {
                        if (entry.Position >= EventBuilder.MaxLogEntryParams)
                        {
                            break;
                        }

                        if (entry.Position == lastPosition)
                        {
                            continue;
                        }

                        if (properties.TryGetValue(entry.Name, out var propValue))
                        {
                            paramValues ??= new List<object?>();
                            while (paramValues.Count < entry.Position)
                            {
                                paramValues.Add(null);
                            }

                            paramValues.Add(paramConverter.Convert(propValue));
                            lastPosition = entry.Position;
                        }
                    }
                }
                else
                {
                    foreach (var entry in templateProperties)
                    {
                        if (properties.TryGetValue(entry.Name, out var propValue))
                        {
                            paramValues ??= new List<object?>();
                            paramValues.Add(paramConverter.Convert(propValue));
                            if (paramValues.Count >= EventBuilder.MaxLogEntryParams)
                            {
                                break;
                            }
                        }
                    }
                }
            }
        }

        var extraConverter = new SerilogValueConverter();
        foreach (var entry in properties)
        {
            if (string.IsNullOrEmpty(entry.Key)
                || string.Equals(entry.Key, SourceContextPropertyName, StringComparison.Ordinal)
                || (templateNames is not null && templateNames.Contains(entry.Key)))
            {
                continue;
            }

            if (!extraConverter.Take())
            {
                break;
            }

            extra ??= new Dictionary<string, object?>();
            extra[extraConverter.Key(entry.Key)] = extraConverter.Convert(entry.Value);
        }
    }

    private static string? FormatBreadcrumbValue(LogEventPropertyValue? value)
    {
        if (value is null)
        {
            return null;
        }

        if (value is ScalarValue scalar)
        {
            return MonitorioLoggerProvider.FormatValue(scalar.Value);
        }

        return SerilogValueConverter.RenderCapped(value, EventBuilder.MaxValueLength);
    }

    private static CaptureLevel MapCaptureLevel(LogEventLevel level) => level switch
    {
        LogEventLevel.Fatal => CaptureLevel.Fatal,
        LogEventLevel.Error => CaptureLevel.Error,
        LogEventLevel.Warning => CaptureLevel.Warning,
        LogEventLevel.Information => CaptureLevel.Info,
        LogEventLevel.Debug => CaptureLevel.Debug,
        LogEventLevel.Verbose => CaptureLevel.Debug,
        _ => CaptureLevel.Error,
    };

    private static BreadcrumbLevel MapBreadcrumbLevel(LogEventLevel level) => level switch
    {
        LogEventLevel.Fatal => BreadcrumbLevel.Fatal,
        LogEventLevel.Error => BreadcrumbLevel.Error,
        LogEventLevel.Warning => BreadcrumbLevel.Warning,
        LogEventLevel.Debug => BreadcrumbLevel.Debug,
        LogEventLevel.Verbose => BreadcrumbLevel.Debug,
        _ => BreadcrumbLevel.Info,
    };
}
