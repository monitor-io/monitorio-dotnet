using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Monitorio;

/// <summary>
/// Turns a log parameter or scope value into something that is safe to send: strings, numbers,
/// booleans, dates and collections of those are kept, and any other object is replaced by its
/// <see cref="object.ToString"/> text, the same text the log message shows. No property of an
/// application object is read, so a field that is not in the log line is not in the event.
/// </summary>
internal static class LogValues
{
    private const int MaxItems = ExtraSanitizer.MaxValues + 1;

    public static object? Convert(object? value)
    {
        if (IsSimple(value))
        {
            return value;
        }

        try
        {
            return value switch
            {
                IDictionary map => Entries(map),
                IEnumerable sequence when IsMaterialized(value!) => Items(sequence),
                _ => Text(value!),
            };
        }
        catch (Exception ex)
        {
            return Unreadable(ex);
        }
    }

    /// <summary>Text of a converted value for a breadcrumb, with list items joined like the log message.</summary>
    public static string? Format(object? converted)
    {
        try
        {
            return converted switch
            {
                null => null,
                string text => text,
                List<object?> items => string.Join(", ", items.ConvertAll(Format)),
                _ => System.Convert.ToString(converted, CultureInfo.InvariantCulture),
            };
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// A converted value with the text it holds filtered by <see cref="FilterText"/>: a string,
    /// and the strings in a list or a map. Returns the same instance when nothing changed.
    /// </summary>
    public static object? Filter(object? converted, bool sendDefaultPii)
    {
        switch (converted)
        {
            case string text:
                return FilterText(text, sendDefaultPii);
            case List<object?> items:
                {
                    List<object?>? result = null;
                    for (var i = 0; i < items.Count; i++)
                    {
                        var filtered = Filter(items[i], sendDefaultPii);
                        if (!ReferenceEquals(filtered, items[i]))
                        {
                            result ??= new List<object?>(items);
                            result[i] = filtered;
                        }
                    }

                    return result ?? items;
                }

            case Dictionary<string, object?> map:
                {
                    Dictionary<string, object?>? result = null;
                    foreach (var entry in map)
                    {
                        var filtered = FilterNamed(entry.Key, entry.Value, sendDefaultPii);
                        if (!ReferenceEquals(filtered, entry.Value))
                        {
                            result ??= new Dictionary<string, object?>(map);
                            result[entry.Key] = filtered;
                        }
                    }

                    return result ?? map;
                }

            default:
                return converted;
        }
    }

    /// <summary>
    /// <see cref="Filter"/> for a value stored under <paramref name="name"/>: a template
    /// parameter, a scope value or a map entry. The value of a credential-like name
    /// (<see cref="SensitiveNames.IsSensitive"/>) becomes <c>[Filtered]</c>.
    /// </summary>
    public static object? FilterNamed(string? name, object? converted, bool sendDefaultPii) =>
        converted is not null && SensitiveNames.IsSensitive(name)
            ? SensitiveNames.Filtered
            : Filter(converted, sendDefaultPii);

    /// <summary>
    /// The message of a <c>Microsoft.Extensions.Logging</c> template with
    /// <paramref name="values"/> in its holes, in order, formatted as the logging framework
    /// formats them (invariant culture, <c>(null)</c>, list items joined with <c>", "</c>,
    /// alignment and format after the name). Null when the template cannot be read.
    /// </summary>
    public static string? Render(string template, IReadOnlyList<object?> values)
    {
        try
        {
            var sb = new StringBuilder(template.Length);
            var hole = 0;
            var i = 0;
            while (i < template.Length)
            {
                var ch = template[i];
                if ((ch == '{' || ch == '}') && i + 1 < template.Length && template[i + 1] == ch)
                {
                    sb.Append(ch);
                    i += 2;
                    continue;
                }

                if (ch != '{')
                {
                    sb.Append(ch);
                    i++;
                    continue;
                }

                var close = template.IndexOf('}', i + 1);
                if (close < 0 || hole >= values.Count)
                {
                    return null;
                }

                var colon = template.IndexOf(':', i + 1, close - i - 1);
                var comma = template.IndexOf(',', i + 1, (colon < 0 ? close : colon) - i - 1);
                var suffixStart = comma >= 0 ? comma : colon >= 0 ? colon : close;
                var format = "{0" + template.Substring(suffixStart, close - suffixStart) + "}";
                sb.Append(string.Format(CultureInfo.InvariantCulture, format, Display(values[hole])));
                hole++;
                i = close + 1;
            }

            return sb.ToString();
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static object Display(object? value) => value switch
    {
        null => "(null)",
        string text => text,
        IEnumerable items => string.Join(", ", items.Cast<object?>().Select(item => item ?? "(null)")),
        _ => value,
    };

    /// <summary>
    /// Log text as it may leave the machine: the URLs in it lose their user and password, and
    /// their query values as <see cref="UrlFilter"/> says for <paramref name="sendDefaultPii"/>.
    /// An <c>HttpClient</c> logs the URL of each request it sends. Without
    /// <paramref name="sendDefaultPii"/>, e-mail and IP addresses become <c>[Filtered]</c>.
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

    private static bool IsSimple(object? value)
    {
        if (value is null or string or decimal or DateTime or DateTimeOffset or byte[] or Exception or Type)
        {
            return true;
        }

        var type = value.GetType();
        return type.IsPrimitive || type.IsEnum;
    }

    // A collection that already holds its items. A lazy sequence is not enumerated: that would
    // run application code a second time, after the logging framework formatted the message.
    private static bool IsMaterialized(object value) =>
        value is ICollection
        || value.GetType().Namespace?.StartsWith("System.Collections", StringComparison.Ordinal) == true;

    private static object? Item(object? value) => IsSimple(value) ? value : Text(value!);

    private static List<object?> Items(IEnumerable sequence)
    {
        var result = new List<object?>();
        try
        {
            foreach (var item in sequence)
            {
                if (result.Count >= MaxItems)
                {
                    break;
                }

                result.Add(Item(item));
            }
        }
        catch (Exception ex)
        {
            result.Add(Unreadable(ex));
        }

        return result;
    }

    private static Dictionary<string, object?> Entries(IDictionary map)
    {
        var result = new Dictionary<string, object?>();
        try
        {
            foreach (DictionaryEntry entry in map)
            {
                if (result.Count >= MaxItems)
                {
                    break;
                }

                result[entry.Key as string ?? Text(entry.Key)] = Item(entry.Value);
            }
        }
        catch (Exception ex)
        {
            result[Unreadable(ex)] = true;
        }

        return result;
    }

    private static string Text(object value)
    {
        try
        {
            return value is IFormattable formattable
                ? formattable.ToString(null, CultureInfo.InvariantCulture) ?? string.Empty
                : value.ToString() ?? string.Empty;
        }
        catch (Exception ex)
        {
            return Unreadable(ex);
        }
    }

    private static string Unreadable(Exception exception) => $"<unreadable: {exception.GetType().Name}>";
}
