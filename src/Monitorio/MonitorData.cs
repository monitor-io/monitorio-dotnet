using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;

namespace Monitorio;

/// <summary>
/// A monitor document as returned by the Monitor API. Exposes the raw JSON plus typed
/// accessors for common fields and dotted-path lookup of nested values.
/// </summary>
public sealed class MonitorData
{
    private static readonly JsonSerializerOptions PrettyPrint = new() { WriteIndented = true };

    /// <summary>Wraps a parsed JSON object.</summary>
    public MonitorData(JsonElement raw)
    {
        if (raw.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException("Monitor data must be a JSON object.", nameof(raw));
        }

        Raw = raw.Clone();
    }

    /// <summary>Parses a JSON document into <see cref="MonitorData"/>.</summary>
    public static MonitorData Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return new MonitorData(doc.RootElement);
    }

    /// <summary>The raw parsed document.</summary>
    public JsonElement Raw { get; }

    /// <summary>The monitor key.</summary>
    public string? Key => GetString("key");

    /// <summary>The monitor name.</summary>
    public string? Name => GetString("name");

    /// <summary>The monitor type: job, check, heartbeat or error.</summary>
    public string? Type => GetString("type");

    /// <summary>The monitor schedule.</summary>
    public string? Schedule => GetString("schedule");

    /// <summary>
    /// Looks up a nested value. Each segment may be a property name or, for arrays, an index.
    /// A single segment containing dots (e.g. <c>"latest_event.stamp"</c>) is split on the dots.
    /// Returns <c>null</c> when any part of the path is missing.
    /// </summary>
    public JsonElement? Get(params string[] path)
    {
        return TryGet(out var element, path) ? element : null;
    }

    /// <summary>Tries to look up a nested value; see <see cref="Get(string[])"/>.</summary>
    public bool TryGet(string path, out JsonElement element) => TryGet(out element, path);

    /// <summary>Tries to look up a nested value; see <see cref="Get(string[])"/>.</summary>
    public bool TryGet(out JsonElement element, params string[] path)
    {
        var current = Raw;
        foreach (var segment in Expand(path))
        {
            if (current.ValueKind == JsonValueKind.Object && current.TryGetProperty(segment, out var next))
            {
                current = next;
            }
            else if (current.ValueKind == JsonValueKind.Array
                && int.TryParse(segment, NumberStyles.None, CultureInfo.InvariantCulture, out var index)
                && index < current.GetArrayLength())
            {
                current = current[index];
            }
            else
            {
                element = default;
                return false;
            }
        }

        element = current;
        return true;
    }

    /// <summary>Nested string value, or <c>null</c> when missing or not a string.</summary>
    public string? GetString(params string[] path) =>
        TryGet(out var e, path) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;

    /// <summary>Nested numeric value, or <c>null</c> when missing or not a number.</summary>
    public double? GetDouble(params string[] path) =>
        TryGet(out var e, path) && e.ValueKind == JsonValueKind.Number ? e.GetDouble() : null;

    /// <summary>Nested boolean value, or <c>null</c> when missing or not a boolean.</summary>
    public bool? GetBoolean(params string[] path) =>
        TryGet(out var e, path) && (e.ValueKind == JsonValueKind.True || e.ValueKind == JsonValueKind.False) ? e.GetBoolean() : null;

    /// <summary>Pretty-printed JSON of the whole document.</summary>
    public override string ToString() => JsonSerializer.Serialize(Raw, PrettyPrint);

    private static IEnumerable<string> Expand(string[] path)
    {
        foreach (var segment in path)
        {
            if (segment.IndexOf('.') >= 0)
            {
                foreach (var part in segment.Split('.'))
                {
                    yield return part;
                }
            }
            else
            {
                yield return segment;
            }
        }
    }
}
