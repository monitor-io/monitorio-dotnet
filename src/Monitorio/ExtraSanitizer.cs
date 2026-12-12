using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Monitorio;

/// <summary>
/// Copies caller-supplied <c>extra</c> values into dictionaries, lists, strings, booleans and
/// numbers that <see cref="EventJson"/> can write. The copy is bounded in depth, in the number
/// of values and in text length, and a value that cannot be read is replaced by a marker, so
/// no input can throw, loop forever or produce an oversized event.
/// </summary>
internal sealed class ExtraSanitizer
{
    public const int MaxDepth = 10;
    public const int MaxValues = 5000;
    public const int MaxStringLength = 4000;
    public const int MaxKeyLength = 256;
    public const int MaxTotalLength = 500_000;
    public const int MaxExceptionDataLength = 64_000;
    public const int MaxContextsLength = 100_000;
    public const string Cycle = "<cycle>";
    public const string Trimmed = "<trimmed>";

    private readonly HashSet<object> _open = new(ReferenceComparer.Instance);
    private readonly bool _exceptionData;
    private int _values = MaxValues;
    private int _length;

    private ExtraSanitizer(int maxTotalLength = MaxTotalLength, bool exceptionData = false)
    {
        _length = maxTotalLength;
        _exceptionData = exceptionData;
    }

    private bool HasTextBudget => _length > 0;

    public static Dictionary<string, object?> Sanitize(IDictionary<string, object?>? extra)
    {
        var result = new Dictionary<string, object?>();
        if (extra is null)
        {
            return result;
        }

        var sanitizer = new ExtraSanitizer();
        try
        {
            foreach (var pair in extra)
            {
                if (!sanitizer.Take())
                {
                    break;
                }

                result[sanitizer.Key(pair.Key)] = sanitizer.Convert(pair.Value, 1);
            }
        }
        catch (Exception)
        {
            // The dictionary could not be enumerated to its end; the entries read so far are kept.
        }

        return result;
    }

    public static object? SanitizeValue(object? value) =>
        value is null ? null : new ExtraSanitizer().Convert(value, 1);

    public static List<object?> SanitizeList(IList<object?> source, int maxItems, int maxTotalLength = MaxTotalLength)
    {
        var result = new List<object?>();
        var sanitizer = new ExtraSanitizer(maxTotalLength);
        try
        {
            var count = 0;
            foreach (var item in source)
            {
                if (count++ >= maxItems || !sanitizer.Take())
                {
                    break;
                }

                result.Add(sanitizer.Convert(item, 1));
            }
        }
        catch (Exception)
        {
            // Keep entries read before enumeration failed.
        }

        return result;
    }

    /// <summary>
    /// The string-keyed entries of <see cref="Exception.Data"/>. Nobody chose these values for
    /// an error report, so less of them is sent than of <c>extra</c>: the value of a key that
    /// <see cref="SensitiveNames"/> lists is replaced, at any depth; text passes through
    /// <see cref="TextScrubber"/>; and an application object is sent as its
    /// <see cref="object.ToString"/> text, its properties are not read.
    /// </summary>
    public static Dictionary<string, object?>? SanitizeExceptionData(IDictionary? data)
    {
        if (data is null)
        {
            return null;
        }

        var result = new Dictionary<string, object?>();
        var sanitizer = new ExtraSanitizer(MaxExceptionDataLength, exceptionData: true);
        try
        {
            foreach (DictionaryEntry entry in data)
            {
                if (entry.Key is not string key || string.IsNullOrEmpty(key))
                {
                    continue;
                }

                if (!sanitizer.HasTextBudget || !sanitizer.Take())
                {
                    break;
                }

                result[sanitizer.Key(key)] = sanitizer.Entry(key, entry.Value, 1);
            }
        }
        catch (Exception)
        {
            // Keep entries read before enumeration failed.
        }

        return result.Count == 0 ? null : result;
    }

    public static Dictionary<string, object?> SanitizeContexts(IDictionary<string, object?>? contexts)
    {
        var result = new Dictionary<string, object?>();
        if (contexts is null)
        {
            return result;
        }

        var sanitizer = new ExtraSanitizer(MaxContextsLength);
        try
        {
            foreach (var pair in contexts)
            {
                if (string.IsNullOrEmpty(pair.Key) || pair.Value is null)
                {
                    continue;
                }

                if (!sanitizer.HasTextBudget || !sanitizer.Take())
                {
                    break;
                }

                var key = sanitizer.Key(pair.Key);
                var sanitized = sanitizer.Convert(pair.Value, 1);
                if (sanitized is Dictionary<string, object?> map)
                {
                    if (map.Count > 0)
                    {
                        result[key] = map;
                    }
                }
                else if (sanitized is not null)
                {
                    result[key] = new Dictionary<string, object?> { ["value"] = sanitized };
                }
            }
        }
        catch (Exception)
        {
            // Keep entries read before enumeration failed.
        }

        return result;
    }

    public static Dictionary<string, object?> CloneMap(IDictionary<string, object?>? source, int maxTotalLength = MaxTotalLength)
    {
        var result = new Dictionary<string, object?>();
        if (source is null)
        {
            return result;
        }

        var sanitizer = new ExtraSanitizer(maxTotalLength);
        try
        {
            foreach (var pair in source)
            {
                if (!sanitizer.Take())
                {
                    break;
                }

                if (pair.Key is not null)
                {
                    result[pair.Key] = sanitizer.CloneEntry(pair.Value);
                }
            }
        }
        catch (Exception)
        {
            // Keep entries read before enumeration failed.
        }

        return result;
    }

    public static object? CloneValue(object? value) =>
        value is null ? null : new ExtraSanitizer().CloneEntry(value);

    public static List<object?> CloneList(IList<object?> source, int maxTotalLength = MaxTotalLength)
    {
        var result = new List<object?>();
        var sanitizer = new ExtraSanitizer(maxTotalLength);
        try
        {
            foreach (var item in source)
            {
                if (!sanitizer.Take())
                {
                    break;
                }

                result.Add(sanitizer.CloneEntry(item));
            }
        }
        catch (Exception)
        {
            // Keep entries read before enumeration failed.
        }

        return result;
    }

    private object? CloneEntry(object? value)
    {
        if (value is null)
        {
            return null;
        }

        if (value is Dictionary<string, string> stringMap
            && value.GetType() == typeof(Dictionary<string, string>)
            && stringMap.Count <= MaxValues)
        {
            try
            {
                return new Dictionary<string, string>(stringMap);
            }
            catch (Exception)
            {
                // Fall through to general conversion if concurrent mutation occurred.
            }
        }

        if (value is List<string> stringList
            && value.GetType() == typeof(List<string>)
            && stringList.Count <= MaxValues)
        {
            try
            {
                return new List<string>(stringList);
            }
            catch (Exception)
            {
                // Fall through to general conversion if concurrent mutation occurred.
            }
        }

        return Convert(value, 1);
    }

    private static string Unreadable(Exception exception)
    {
        var cause = exception is TargetInvocationException { InnerException: { } inner } ? inner : exception;
        return $"<unreadable: {cause.GetType().Name}>";
    }

    private static bool IsFrameworkType(Type type)
    {
        var name = type.Namespace;
        return name is not null
            && (name == "System" || name == "Microsoft"
                || name.StartsWith("System.", StringComparison.Ordinal)
                || name.StartsWith("Microsoft.", StringComparison.Ordinal));
    }

    private bool Take() => _values-- > 0;

    private string Key(object? key)
    {
        try
        {
            return Text(key as string ?? System.Convert.ToString(key, CultureInfo.InvariantCulture) ?? string.Empty, MaxKeyLength);
        }
        catch (Exception ex)
        {
            return Unreadable(ex);
        }
    }

    // The value stored under a key: of Exception.Data, a sensitive key hides its value.
    private object? Entry(object? key, object? value, int depth) =>
        _exceptionData && value is not null && key is string name && SensitiveNames.IsSensitive(name)
            ? SensitiveNames.Filtered
            : Convert(value, depth);

    private string Text(string? text, int limit = MaxStringLength)
    {
        text ??= string.Empty;
        if (_exceptionData)
        {
            text = TextScrubber.Scrub(text);
        }

        var length = Math.Min(Math.Min(text.Length, limit), _length);
        _length -= length;
        return length == text.Length ? text : text.Substring(0, length);
    }

    private object? Convert(object? value, int depth)
    {
        try
        {
            return ConvertValue(value, depth);
        }
        catch (Exception ex)
        {
            return Unreadable(ex);
        }
    }

    private object? ConvertValue(object? value, int depth)
    {
        switch (value)
        {
            case null:
                return null;
            case string text:
                return Text(text);
            case bool:
            case int:
            case long:
            case decimal:
                return value;
            case byte or sbyte or short or ushort or uint:
                return System.Convert.ToInt64(value, CultureInfo.InvariantCulture);
            case ulong number:
                return number <= long.MaxValue ? (long)number : Text(number.ToString(CultureInfo.InvariantCulture));
            case double number:
                return double.IsNaN(number) || double.IsInfinity(number) ? Text(number.ToString(CultureInfo.InvariantCulture)) : number;
            case float number:
                return float.IsNaN(number) || float.IsInfinity(number)
                    ? Text(number.ToString(CultureInfo.InvariantCulture))
                    : double.Parse(number.ToString("R", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
            case DateTime moment:
                return Text(moment.ToString("O", CultureInfo.InvariantCulture));
            case DateTimeOffset moment:
                return Text(moment.ToString("O", CultureInfo.InvariantCulture));
            case byte[] bytes:
                return Text($"<{bytes.Length} bytes>");
            case Exception exception:
                return Text($"{exception.GetType().FullName}: {exception.Message}");
            case Type type:
                return Text(type.ToString());
        }

        var valueType = value.GetType();
        if (valueType.IsPrimitive || valueType.IsEnum || depth > MaxDepth)
        {
            return Text(value.ToString());
        }

        if (!valueType.IsValueType && !_open.Add(value))
        {
            return Cycle;
        }

        try
        {
            return value switch
            {
                IDictionary map => Entries(map, depth),
                IEnumerable<KeyValuePair<string, object?>> map => Entries(map, depth),
                IEnumerable sequence => Items(sequence, depth),
                _ when IsFrameworkType(valueType) => Text(value.ToString()),
                _ => Properties(value, valueType, depth),
            };
        }
        finally
        {
            _open.Remove(value);
        }
    }

    private Dictionary<string, object?> Entries(IDictionary map, int depth)
    {
        var result = new Dictionary<string, object?>();
        try
        {
            foreach (DictionaryEntry entry in map)
            {
                if (!Take())
                {
                    result[Trimmed] = true;
                    break;
                }

                result[Key(entry.Key)] = Entry(entry.Key, entry.Value, depth + 1);
            }
        }
        catch (Exception ex)
        {
            result[Unreadable(ex)] = true;
        }

        return result;
    }

    private Dictionary<string, object?> Entries(IEnumerable<KeyValuePair<string, object?>> map, int depth)
    {
        var result = new Dictionary<string, object?>();
        try
        {
            foreach (var entry in map)
            {
                if (!Take())
                {
                    result[Trimmed] = true;
                    break;
                }

                result[Key(entry.Key)] = Entry(entry.Key, entry.Value, depth + 1);
            }
        }
        catch (Exception ex)
        {
            result[Unreadable(ex)] = true;
        }

        return result;
    }

    private List<object?> Items(IEnumerable sequence, int depth)
    {
        var result = new List<object?>();
        try
        {
            foreach (var item in sequence)
            {
                if (!Take())
                {
                    result.Add(Trimmed);
                    break;
                }

                result.Add(Convert(item, depth + 1));
            }
        }
        catch (Exception ex)
        {
            result.Add(Unreadable(ex));
        }

        return result;
    }

    private object? Properties(object value, Type type, int depth)
    {
        if (_exceptionData)
        {
            return Text(value.ToString());
        }

        var result = new Dictionary<string, object?>();
        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (!property.CanRead || property.GetIndexParameters().Length != 0)
            {
                continue;
            }

            if (!Take())
            {
                result[Trimmed] = true;
                break;
            }

            object? child;
            try
            {
                child = Convert(property.GetValue(value), depth + 1);
            }
            catch (Exception ex)
            {
                child = Unreadable(ex);
            }

            result[Key(property.Name)] = child;
        }

        return result.Count == 0 ? Text(value.ToString()) : result;
    }

    private sealed class ReferenceComparer : IEqualityComparer<object>
    {
        public static readonly ReferenceComparer Instance = new();

        public new bool Equals(object? x, object? y) => ReferenceEquals(x, y);

        public int GetHashCode(object obj) => RuntimeHelpers.GetHashCode(obj);
    }
}
