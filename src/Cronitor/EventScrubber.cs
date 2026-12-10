using System.Collections.Generic;

namespace Cronitor;

/// <summary>
/// The last step before an event is queued: passes the free text of the finished event through
/// <see cref="TextScrubber"/>. It runs after <see cref="CronitorOptions.BeforeSend"/>, so text
/// that the callback wrote is scrubbed too.
/// </summary>
internal static class EventScrubber
{
    /// <summary>
    /// Scrubs, in place, the exception values, the message, the log entry and the breadcrumb
    /// messages of <paramref name="built"/>, the event as <see cref="EventBuilder.ToWire"/> made it.
    /// </summary>
    public static void Scrub(Dictionary<string, object?> built)
    {
        if (Child(built, "exception") is { } exception && exception.TryGetValue("values", out var values) && values is List<object?> exceptions)
        {
            foreach (var item in exceptions)
            {
                if (item is Dictionary<string, object?> value)
                {
                    ScrubText(value, "value", EventBuilder.MaxValueLength);
                }
            }
        }

        if (Child(built, "message") is { } message)
        {
            ScrubText(message, "formatted", EventBuilder.MaxMessageLength);
        }

        if (Child(built, "logentry") is { } logEntry)
        {
            ScrubText(logEntry, "formatted", EventBuilder.MaxMessageLength);
            ScrubText(logEntry, "message", EventBuilder.MaxMessageLength);
        }

        if (Child(built, "breadcrumbs") is { } breadcrumbs && breadcrumbs.TryGetValue("values", out var crumbs) && crumbs is List<object?> items)
        {
            foreach (var item in items)
            {
                if (item is Dictionary<string, object?> crumb)
                {
                    ScrubText(crumb, "message", EventBuilder.MaxMessageLength);
                }
            }
        }
    }

    private static Dictionary<string, object?>? Child(Dictionary<string, object?> map, string key) =>
        map.TryGetValue(key, out var value) ? value as Dictionary<string, object?> : null;

    // The text was cut to maxLength when the event was built. A replacement can make it longer
    // again, so it is cut once more.
    private static void ScrubText(Dictionary<string, object?> map, string key, int maxLength)
    {
        if (map.TryGetValue(key, out var value) && value is string text && text.Length > 0)
        {
            var scrubbed = TextScrubber.Scrub(text, truncated: text.Length >= maxLength);
            if (!ReferenceEquals(scrubbed, text))
            {
                map[key] = EventBuilder.Cut(scrubbed, maxLength);
            }
        }
    }
}
