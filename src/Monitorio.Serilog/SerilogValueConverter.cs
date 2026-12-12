using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using Serilog.Events;

namespace Monitorio.Serilog;

internal sealed class SerilogValueConverter
{
    private readonly HashSet<object> _open = new(ReferenceComparer.Instance);
    private int _values = ExtraSanitizer.MaxValues;
    private int _length = ExtraSanitizer.MaxTotalLength;

    public bool Take() => _values-- > 0;

    public string Key(object? key)
    {
        try
        {
            return Text(
                key as string ?? System.Convert.ToString(key, CultureInfo.InvariantCulture) ?? string.Empty,
                ExtraSanitizer.MaxKeyLength);
        }
        catch (Exception ex)
        {
            return Unreadable(ex);
        }
    }

    public object? Convert(LogEventPropertyValue? value, int depth = 1)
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

    public static string? RenderCapped(LogEventPropertyValue value, int maxLength)
    {
        try
        {
            using var writer = new CappedStringWriter(maxLength);
            value.Render(writer, null, CultureInfo.InvariantCulture);
            return writer.ToString();
        }
        catch (Exception)
        {
            return null;
        }
    }

    private object? ConvertValue(LogEventPropertyValue? value, int depth)
    {
        switch (value)
        {
            case null:
                return null;
            case ScalarValue scalar:
                return ConvertScalar(scalar);
        }

        if (depth > ExtraSanitizer.MaxDepth)
        {
            return Text(RenderCapped(value, ExtraSanitizer.MaxStringLength));
        }

        if (!_open.Add(value))
        {
            return ExtraSanitizer.Cycle;
        }

        try
        {
            return value switch
            {
                StructureValue structure => ConvertStructure(structure, depth),
                SequenceValue sequence => ConvertSequence(sequence, depth),
                DictionaryValue dictionary => ConvertDictionary(dictionary, depth),
                _ => Text(RenderCapped(value, ExtraSanitizer.MaxStringLength)),
            };
        }
        finally
        {
            _open.Remove(value);
        }
    }

    private object? ConvertScalar(ScalarValue scalar) => scalar.Value switch
    {
        null => null,
        string text => Text(text),
        bool flag => flag,
        int number => number,
        long number => number,
        decimal number => number,
        byte or sbyte or short or ushort or uint => System.Convert.ToInt64(scalar.Value, CultureInfo.InvariantCulture),
        ulong number => number <= long.MaxValue ? (long)number : Text(number.ToString(CultureInfo.InvariantCulture)),
        double number => double.IsNaN(number) || double.IsInfinity(number)
            ? Text(number.ToString(CultureInfo.InvariantCulture))
            : number,
        float number => float.IsNaN(number) || float.IsInfinity(number)
            ? Text(number.ToString(CultureInfo.InvariantCulture))
            : double.Parse(number.ToString("R", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture),
        DateTime moment => Text(moment.ToString("O", CultureInfo.InvariantCulture)),
        DateTimeOffset moment => Text(moment.ToString("O", CultureInfo.InvariantCulture)),
        Guid guid => Text(guid.ToString()),
        TimeSpan span => Text(span.ToString("c", CultureInfo.InvariantCulture)),
        Uri uri => Text(uri.ToString()),
        char ch => Text(ch.ToString()),
        Enum enumValue => Text(enumValue.ToString()),
        byte[] bytes => Text($"<{bytes.Length} bytes>"),
        _ => RenderScalar(scalar),
    };

    private string RenderScalar(ScalarValue scalar)
    {
        using var writer = new CappedStringWriter(ExtraSanitizer.MaxStringLength);
        scalar.Render(writer, null, CultureInfo.InvariantCulture);
        return Text(writer.ToString());
    }

    private Dictionary<string, object?> ConvertStructure(StructureValue structure, int depth)
    {
        var result = new Dictionary<string, object?>();
        foreach (var property in structure.Properties)
        {
            if (!Take())
            {
                result[ExtraSanitizer.Trimmed] = true;
                break;
            }

            result[Key(property.Name)] = Convert(property.Value, depth + 1);
        }

        return result;
    }

    private List<object?> ConvertSequence(SequenceValue sequence, int depth)
    {
        var result = new List<object?>();
        foreach (var element in sequence.Elements)
        {
            if (!Take())
            {
                result.Add(ExtraSanitizer.Trimmed);
                break;
            }

            result.Add(Convert(element, depth + 1));
        }

        return result;
    }

    private Dictionary<string, object?> ConvertDictionary(DictionaryValue dictionary, int depth)
    {
        var result = new Dictionary<string, object?>();
        foreach (var entry in dictionary.Elements)
        {
            if (!Take())
            {
                result[ExtraSanitizer.Trimmed] = true;
                break;
            }

            result[Key(entry.Key?.Value)] = Convert(entry.Value, depth + 1);
        }

        return result;
    }

    private string Text(string? text, int limit = ExtraSanitizer.MaxStringLength)
    {
        text ??= string.Empty;
        var length = Math.Min(Math.Min(text.Length, limit), _length);
        _length -= length;
        return length == text.Length ? text : text.Substring(0, length);
    }

    private static string Unreadable(Exception exception) => $"<unreadable: {exception.GetType().Name}>";

    private sealed class ReferenceComparer : IEqualityComparer<object>
    {
        public static readonly ReferenceComparer Instance = new();

        public new bool Equals(object? x, object? y) => ReferenceEquals(x, y);

        public int GetHashCode(object obj) => RuntimeHelpers.GetHashCode(obj);
    }

    private sealed class CappedStringWriter : TextWriter
    {
        private readonly StringBuilder _builder;
        private readonly int _maxLength;

        public CappedStringWriter(int maxLength)
            : base(CultureInfo.InvariantCulture)
        {
            _maxLength = maxLength;
            _builder = new StringBuilder(Math.Min(maxLength, 256));
        }

        public override Encoding Encoding => Encoding.UTF8;

        public override void Write(char value)
        {
            if (_builder.Length < _maxLength)
            {
                _builder.Append(value);
            }
        }

        public override void Write(string? value)
        {
            if (string.IsNullOrEmpty(value) || _builder.Length >= _maxLength)
            {
                return;
            }

            var remaining = _maxLength - _builder.Length;
            if (value!.Length <= remaining)
            {
                _builder.Append(value);
            }
            else
            {
                _builder.Append(value, 0, remaining);
            }
        }

        public override void Write(char[] buffer, int index, int count)
        {
            if (buffer is null || count <= 0 || _builder.Length >= _maxLength)
            {
                return;
            }

            var remaining = _maxLength - _builder.Length;
            _builder.Append(buffer, index, Math.Min(count, remaining));
        }

        public override string ToString() => _builder.ToString();
    }
}
