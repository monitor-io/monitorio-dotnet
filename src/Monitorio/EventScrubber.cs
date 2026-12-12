using System;
using System.Collections.Generic;

namespace Monitorio;

/// <summary>
/// The last step before an event is queued: passes the free text of the finished event through
/// <see cref="TextScrubber"/> and removes the key of ping URLs from it. It runs after
/// <see cref="MonitorioOptions.BeforeSend"/>, so text that the callback wrote is scrubbed too.
/// </summary>
internal static class EventScrubber
{
    private const int MinKeyPartLength = 8;

    /// <summary>
    /// Scrubs, in place, the exception values, the message, the log entry and the breadcrumb
    /// messages of <paramref name="built"/>, the event as <see cref="EventBuilder.ToWire"/> made it.
    /// <paramref name="pingKey"/> is replaced wherever it occurs in those and in breadcrumb data:
    /// every ping URL holds it, and a URL ends up in exception messages and in the log lines of
    /// an HTTP client.
    /// </summary>
    public static void Scrub(Dictionary<string, object?> built, string? pingKey = null)
    {
        if (Child(built, "exception") is { } exception && exception.TryGetValue("values", out var values) && values is List<object?> exceptions)
        {
            foreach (var item in exceptions)
            {
                if (item is Dictionary<string, object?> value)
                {
                    ScrubText(value, "value", EventBuilder.MaxValueLength, pingKey);
                }
            }
        }

        if (Child(built, "message") is { } message)
        {
            ScrubText(message, "formatted", EventBuilder.MaxMessageLength, pingKey);
        }

        if (Child(built, "logentry") is { } logEntry)
        {
            ScrubText(logEntry, "formatted", EventBuilder.MaxMessageLength, pingKey);
            ScrubText(logEntry, "message", EventBuilder.MaxMessageLength, pingKey);
        }

        if (Child(built, "breadcrumbs") is { } breadcrumbs && breadcrumbs.TryGetValue("values", out var crumbs) && crumbs is List<object?> items)
        {
            foreach (var item in items)
            {
                if (item is Dictionary<string, object?> crumb)
                {
                    ScrubText(crumb, "message", EventBuilder.MaxMessageLength, pingKey);
                    if (Child(crumb, "data") is { } data)
                    {
                        RedactValues(data, pingKey);
                    }
                }
            }
        }
    }

    private static Dictionary<string, object?>? Child(Dictionary<string, object?> map, string key) =>
        map.TryGetValue(key, out var value) ? value as Dictionary<string, object?> : null;

    // The text was cut to maxLength when the event was built. A replacement can make it longer
    // again, so it is cut once more.
    private static void ScrubText(Dictionary<string, object?> map, string key, int maxLength, string? pingKey)
    {
        if (map.TryGetValue(key, out var value) && value is string text && text.Length > 0)
        {
            var truncated = text.Length >= maxLength;
            var scrubbed = Redact(TextScrubber.Scrub(text, truncated), pingKey, truncated);
            if (!ReferenceEquals(scrubbed, text))
            {
                map[key] = EventBuilder.Cut(scrubbed, maxLength);
            }
        }
    }

    private static void RedactValues(Dictionary<string, object?> data, string? pingKey)
    {
        List<KeyValuePair<string, string>>? changed = null;
        foreach (var entry in data)
        {
            if (entry.Value is string text)
            {
                var redacted = Redact(text, pingKey, truncated: text.Length >= EventBuilder.MaxTagValueLength);
                if (!ReferenceEquals(redacted, text))
                {
                    changed ??= new List<KeyValuePair<string, string>>();
                    changed.Add(new KeyValuePair<string, string>(entry.Key, redacted));
                }
            }
        }

        if (changed is not null)
        {
            foreach (var entry in changed)
            {
                data[entry.Key] = entry.Value;
            }
        }
    }

    // Text that was cut can end in the first part of the key: that part goes too.
    private static string Redact(string text, string? pingKey, bool truncated)
    {
        var redacted = TextScrubber.Redact(text, pingKey);
        if (!truncated || pingKey is null)
        {
            return redacted;
        }

        for (var length = Math.Min(pingKey.Length - 1, redacted.Length); length >= MinKeyPartLength; length--)
        {
            if (string.CompareOrdinal(redacted, redacted.Length - length, pingKey, 0, length) == 0)
            {
                return redacted.Substring(0, redacted.Length - length) + SensitiveNames.Filtered;
            }
        }

        return redacted;
    }
}
