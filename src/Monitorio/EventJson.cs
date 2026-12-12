using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Monitorio;

/// <summary>
/// Writes an event as UTF-8 JSON. An event is made of string-keyed dictionaries, lists,
/// strings, booleans and numbers; anything else is written as its text.
/// </summary>
internal static class EventJson
{
    private static readonly JsonWriterOptions WriterOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static byte[] Serialize(object? value)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, WriterOptions))
        {
            Write(writer, value);
        }

        return stream.ToArray();
    }

    /// <summary>The text with every surrogate that has no partner replaced by U+FFFD.</summary>
    public static string Clean(string text)
    {
        var index = 0;
        while (index < text.Length && !char.IsSurrogate(text[index]))
        {
            index++;
        }

        if (index == text.Length)
        {
            return text;
        }

        var cleaned = new StringBuilder(text.Length).Append(text, 0, index);
        for (; index < text.Length; index++)
        {
            var current = text[index];
            if (char.IsHighSurrogate(current) && index + 1 < text.Length && char.IsLowSurrogate(text[index + 1]))
            {
                cleaned.Append(current).Append(text[++index]);
            }
            else
            {
                cleaned.Append(char.IsSurrogate(current) ? '�' : current);
            }
        }

        return cleaned.ToString();
    }

    private static void Write(Utf8JsonWriter writer, object? value)
    {
        switch (value)
        {
            case null:
                writer.WriteNullValue();
                break;
            case string text:
                writer.WriteStringValue(Clean(text));
                break;
            case bool flag:
                writer.WriteBooleanValue(flag);
                break;
            case int number:
                writer.WriteNumberValue(number);
                break;
            case long number:
                writer.WriteNumberValue(number);
                break;
            case decimal number:
                writer.WriteNumberValue(number);
                break;
            case double number when !double.IsNaN(number) && !double.IsInfinity(number):
                writer.WriteNumberValue(number);
                break;
            case Dictionary<string, object?> map:
                writer.WriteStartObject();
                foreach (var pair in map)
                {
                    writer.WritePropertyName(Clean(pair.Key));
                    Write(writer, pair.Value);
                }

                writer.WriteEndObject();
                break;
            case List<object?> list:
                writer.WriteStartArray();
                foreach (var item in list)
                {
                    Write(writer, item);
                }

                writer.WriteEndArray();
                break;
            default:
                writer.WriteStringValue(Clean(Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty));
                break;
        }
    }
}
