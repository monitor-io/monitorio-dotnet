using System;
using System.Collections.Generic;
using System.Linq;
using Serilog.Events;

namespace Monitorio.Serilog;

/// <summary>
/// Makes a Serilog event safe to send before the sink reads it: the value of a credential-like
/// name becomes <c>[Filtered]</c>, and the text of every other property value passes through
/// <see cref="FilterText"/>. Everything the sink sends (the rendered message,
/// <c>logentry.params</c>, <c>extra</c>, breadcrumb data) is made from the filtered event.
/// </summary>
internal static class SerilogPrivacyFilter
{
    private const int MaxDepth = 10;

    private static readonly ScalarValue FilteredValue = new(new FilteredText(SensitiveNames.Filtered));

    /// <summary>The event with its property values filtered; the same instance when nothing changed.</summary>
    public static LogEvent Apply(LogEvent logEvent, bool sendDefaultPii)
    {
        List<LogEventProperty>? changed = null;
        foreach (var property in logEvent.Properties)
        {
            var value = FilterNamed(property.Key, property.Value, sendDefaultPii, 0);
            if (!ReferenceEquals(value, property.Value))
            {
                changed ??= new List<LogEventProperty>();
                changed.Add(new LogEventProperty(property.Key, value));
            }
        }

        if (changed is null)
        {
            return logEvent;
        }

        var names = new HashSet<string>(changed.Select(p => p.Name), StringComparer.Ordinal);
        var properties = logEvent.Properties
            .Where(p => !names.Contains(p.Key))
            .Select(p => new LogEventProperty(p.Key, p.Value))
            .Concat(changed);
        return new LogEvent(logEvent.Timestamp, logEvent.Level, logEvent.Exception, logEvent.MessageTemplate, properties);
    }

    /// <summary>
    /// Log text as it may leave the machine: the URLs in it lose their user and password, and
    /// their query values as <see cref="UrlFilter"/> says for <paramref name="sendDefaultPii"/>.
    /// Without <paramref name="sendDefaultPii"/>, e-mail and IP addresses become <c>[Filtered]</c>.
    /// </summary>
    public static string? FilterText(string? text, bool sendDefaultPii)
    {
        if (text is null)
        {
            return null;
        }

        var filtered = UrlFilter.FilterText(text, sendDefaultPii);
        return sendDefaultPii ? filtered : PersonalDataMasker.Mask(filtered);
    }

    // The value stored under a property name, a structure member or a dictionary key: of a
    // credential-like name (SensitiveNames.IsSensitive) it becomes [Filtered], rendered without
    // quotes.
    private static LogEventPropertyValue FilterNamed(string? name, LogEventPropertyValue value, bool sendDefaultPii, int depth) =>
        value is not ScalarValue { Value: null } && SensitiveNames.IsSensitive(name)
            ? FilteredValue
            : FilterValue(value, sendDefaultPii, depth);

    private static LogEventPropertyValue FilterValue(LogEventPropertyValue value, bool sendDefaultPii, int depth)
    {
        if (depth > MaxDepth)
        {
            return value;
        }

        switch (value)
        {
            case ScalarValue { Value: string text }:
                {
                    var filtered = FilterText(text, sendDefaultPii)!;
                    return ReferenceEquals(filtered, text) ? value : new ScalarValue(filtered);
                }

            case ScalarValue { Value: Uri uri }:
                {
                    var text = uri.ToString();
                    var filtered = FilterText(text, sendDefaultPii)!;
                    return ReferenceEquals(filtered, text) ? value : new ScalarValue(new FilteredText(filtered));
                }

            case SequenceValue sequence:
                {
                    var elements = sequence.Elements.ToList();
                    var any = false;
                    for (var i = 0; i < elements.Count; i++)
                    {
                        var filtered = FilterValue(elements[i], sendDefaultPii, depth + 1);
                        any |= !ReferenceEquals(filtered, elements[i]);
                        elements[i] = filtered;
                    }

                    return any ? new SequenceValue(elements) : value;
                }

            case StructureValue structure:
                {
                    var properties = structure.Properties.ToList();
                    var any = false;
                    for (var i = 0; i < properties.Count; i++)
                    {
                        var filtered = FilterNamed(properties[i].Name, properties[i].Value, sendDefaultPii, depth + 1);
                        if (!ReferenceEquals(filtered, properties[i].Value))
                        {
                            any = true;
                            properties[i] = new LogEventProperty(properties[i].Name, filtered);
                        }
                    }

                    return any ? new StructureValue(properties, structure.TypeTag) : value;
                }

            case DictionaryValue dictionary:
                {
                    var elements = dictionary.Elements.ToList();
                    var any = false;
                    for (var i = 0; i < elements.Count; i++)
                    {
                        var filtered = FilterNamed(elements[i].Key.Value as string, elements[i].Value, sendDefaultPii, depth + 1);
                        if (!ReferenceEquals(filtered, elements[i].Value))
                        {
                            any = true;
                            elements[i] = new KeyValuePair<ScalarValue, LogEventPropertyValue>(elements[i].Key, filtered);
                        }
                    }

                    return any ? new DictionaryValue(elements) : value;
                }

            default:
                return value;
        }
    }

    /// <summary>
    /// Filtered text that Serilog renders as it is, without the quotes of a string: it takes the
    /// place of a value that was not a string, such as a <see cref="Uri"/>.
    /// </summary>
    internal sealed class FilteredText
    {
        private readonly string _text;

        public FilteredText(string text) => _text = text;

        public override string ToString() => _text;
    }
}
