using System;
using System.Collections.Generic;
using System.Threading;
using Serilog.Core;
using Serilog.Events;
using Serilog.Parsing;

namespace Cronitor.Serilog;

/// <summary>
/// Serilog <see cref="ILogEventSink"/> that captures error or message events and records scope
/// breadcrumbs through a <see cref="CronitorClient"/>.
/// </summary>
public sealed class CronitorSink : ILogEventSink, IDisposable
{
    internal const string Mechanism = "Serilog";

    private const string SourceContextPropertyName = Constants.SourceContextPropertyName;

    private readonly CronitorClient _client;
    private readonly LogEventLevel _minimumEventLevel;
    private readonly LogEventLevel _minimumBreadcrumbLevel;
    private readonly bool _captureMessagesWithoutException;
    private int _disposed;

    /// <summary>Creates a sink forwarding Serilog events to <paramref name="client"/>.</summary>
    public CronitorSink(
        CronitorClient client,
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
        if (logEvent is null || Volatile.Read(ref _disposed) != 0 || CronitorLoggingSuppression.IsSuppressed)
        {
            return;
        }

        var captureEvent = logEvent.Level >= _minimumEventLevel;
        var addBreadcrumb = logEvent.Level >= _minimumBreadcrumbLevel;
        if (!captureEvent && !addBreadcrumb)
        {
            return;
        }

        CronitorLoggingSuppression.Enter();
        try
        {
            var sourceContext = ExtractSourceContext(logEvent);
            if (CronitorLoggerProvider.IsSdkCategory(sourceContext))
            {
                return;
            }

            var template = logEvent.MessageTemplate?.Text;
            var formatted = RenderMessage(logEvent);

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
            CronitorLoggingSuppression.Exit();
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

        CronitorLogEntry? logEntry = null;
        if (!string.IsNullOrEmpty(template))
        {
            logEntry = new CronitorLogEntry(template, formatted, paramValues is { Count: > 0 } ? paramValues : null);
        }
        else if (!string.IsNullOrEmpty(formatted))
        {
            logEntry = new CronitorLogEntry(null, formatted, null);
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
                if (data is not null && data.Count >= CronitorLoggerProvider.MaxBreadcrumbDataEntries && !data.ContainsKey(key))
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
                : (logEvent.Exception?.Message ?? string.Empty);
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
            return CronitorLoggerProvider.FormatValue(scalar.Value);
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
