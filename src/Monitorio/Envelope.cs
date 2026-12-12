using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;

namespace Monitorio;

/// <summary>Encodes an event as the body of a request to the ingest host.</summary>
internal static class Envelope
{
    /// <summary>
    /// An event over this many bytes of JSON is trimmed. The server puts the gzipped,
    /// base64-encoded event into one queue message of 240 KiB and drops what does not fit while
    /// still answering 200, and it stores at most 256 KiB of an event.
    /// </summary>
    public const int MaxEventBytes = 200 * 1024;

    public const int TrimmedFrames = 20;

    private static readonly byte[] LineBreak = { (byte)'\n' };

    /// <summary>
    /// The event as JSON. An event over <see cref="MaxEventBytes"/> loses, until it fits: the
    /// source context of every frame, then <c>extra</c>, then <c>breadcrumbs</c>, then request
    /// data/cookies/headers/env, then exception mechanism data, then <c>logentry.params</c>, then
    /// custom contexts, then all contexts, then all but the last <see cref="TrimmedFrames"/>
    /// frames of each exception. <c>extra._trimmed</c> says what was dropped. The event passed in
    /// is changed.
    /// </summary>
    public static byte[] EventBytes(Dictionary<string, object?> built)
    {
        var payload = EventJson.Serialize(built);
        var dropped = new List<string>();
        foreach (var trim in Trims)
        {
            if (payload.Length <= MaxEventBytes)
            {
                break;
            }

            if (!trim.Apply(built))
            {
                continue;
            }

            dropped.Add(trim.Note);
            var extra = built.TryGetValue("extra", out var current) && current is Dictionary<string, object?> map
                ? map
                : new Dictionary<string, object?>();
            extra["_trimmed"] = $"{string.Join("; ", dropped)}: event over {MaxEventBytes / 1024} KB";
            built["extra"] = extra;
            payload = EventJson.Serialize(built);
        }

        return payload;
    }

    /// <summary>
    /// The envelope of one event: a header line, an item header line carrying the payload's
    /// byte length, and the payload.
    /// </summary>
    public static byte[] Build(byte[] payload, string eventId, string dsn, DateTimeOffset sentAt)
    {
        var header = EventJson.Serialize(new Dictionary<string, object?>
        {
            ["event_id"] = eventId,
            ["sent_at"] = EventBuilder.FormatTimestamp(sentAt),
            ["sdk"] = EventBuilder.SdkInfo(),
            ["dsn"] = dsn,
        });
        var item = EventJson.Serialize(new Dictionary<string, object?>
        {
            ["type"] = "event",
            ["content_type"] = "application/json",
            ["length"] = payload.Length,
        });

        using var envelope = new MemoryStream(header.Length + item.Length + payload.Length + 3);
        foreach (var part in new[] { header, item, payload })
        {
            envelope.Write(part, 0, part.Length);
            envelope.Write(LineBreak, 0, 1);
        }

        return envelope.ToArray();
    }

    public static byte[] Gzip(byte[] body)
    {
        using var compressed = new MemoryStream();
        using (var gzip = new GZipStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
        {
            gzip.Write(body, 0, body.Length);
        }

        return compressed.ToArray();
    }

    private static readonly (string Note, Func<Dictionary<string, object?>, bool> Apply)[] Trims =
    {
        ("source context dropped", DropSourceContext),
        ("extra dropped", DropExtra),
        ("breadcrumbs dropped", DropBreadcrumbs),
        ("request details dropped", DropRequestDetails),
        ("exception data dropped", DropExceptionData),
        ("logentry params dropped", DropLogEntryParams),
        ("custom contexts dropped", DropCustomContexts),
        ("contexts dropped", DropContexts),
        ($"frames cut to the last {TrimmedFrames} per exception", KeepLastFrames),
    };

    private static IEnumerable<List<object?>> FrameLists(Dictionary<string, object?> built)
    {
        if (built.TryGetValue("exception", out var exception)
            && exception is Dictionary<string, object?> container
            && container.TryGetValue("values", out var values)
            && values is List<object?> list)
        {
            foreach (var value in list)
            {
                if (value is Dictionary<string, object?> entry
                    && entry.TryGetValue("stacktrace", out var stacktrace)
                    && stacktrace is Dictionary<string, object?> trace
                    && trace.TryGetValue("frames", out var frames)
                    && frames is List<object?> frameList)
                {
                    yield return frameList;
                }
            }
        }
    }

    private static bool DropSourceContext(Dictionary<string, object?> built)
    {
        var dropped = false;
        foreach (var frames in FrameLists(built))
        {
            foreach (var frame in frames)
            {
                if (frame is Dictionary<string, object?> fields)
                {
                    dropped |= fields.Remove("pre_context");
                    dropped |= fields.Remove("post_context");
                }
            }
        }

        return dropped;
    }

    private static bool DropExtra(Dictionary<string, object?> built)
    {
        if (!built.TryGetValue("extra", out var extra) || extra is not Dictionary<string, object?> map)
        {
            return false;
        }

        if (map.Count == 0 || (map.Count == 1 && map.ContainsKey("_trimmed")))
        {
            return false;
        }

        built["extra"] = new Dictionary<string, object?>();
        return true;
    }

    private static bool DropBreadcrumbs(Dictionary<string, object?> built) =>
        built.Remove("breadcrumbs");

    private static bool DropRequestDetails(Dictionary<string, object?> built)
    {
        if (!built.TryGetValue("request", out var request) || request is not Dictionary<string, object?> map)
        {
            return false;
        }

        var dropped = false;
        dropped |= map.Remove("data");
        dropped |= map.Remove("cookies");
        dropped |= map.Remove("headers");
        dropped |= map.Remove("env");
        if (map.Count == 0)
        {
            built.Remove("request");
        }

        return dropped;
    }

    private static bool DropExceptionData(Dictionary<string, object?> built)
    {
        var dropped = false;
        if (built.TryGetValue("exception", out var exception)
            && exception is Dictionary<string, object?> container
            && container.TryGetValue("values", out var values)
            && values is List<object?> list)
        {
            foreach (var value in list)
            {
                if (value is Dictionary<string, object?> entry
                    && entry.TryGetValue("mechanism", out var mechanism)
                    && mechanism is Dictionary<string, object?> mech)
                {
                    dropped |= mech.Remove("data");
                }
            }
        }

        return dropped;
    }

    private static bool DropLogEntryParams(Dictionary<string, object?> built)
    {
        if (!built.TryGetValue("logentry", out var logEntry) || logEntry is not Dictionary<string, object?> map)
        {
            return false;
        }

        return map.Remove("params");
    }

    private static bool DropCustomContexts(Dictionary<string, object?> built)
    {
        if (!built.TryGetValue("contexts", out var contexts) || contexts is not Dictionary<string, object?> map)
        {
            return false;
        }

        List<string>? toRemove = null;
        foreach (var key in map.Keys)
        {
            if (key != "runtime" && key != "os" && key != "app")
            {
                toRemove ??= new List<string>();
                toRemove.Add(key);
            }
        }

        if (toRemove is null)
        {
            return false;
        }

        foreach (var key in toRemove)
        {
            map.Remove(key);
        }

        if (map.Count == 0)
        {
            built.Remove("contexts");
        }

        return true;
    }

    private static bool DropContexts(Dictionary<string, object?> built) =>
        built.Remove("contexts");

    private static bool KeepLastFrames(Dictionary<string, object?> built)
    {
        var cut = false;
        foreach (var frames in FrameLists(built))
        {
            if (frames.Count > TrimmedFrames)
            {
                frames.RemoveRange(0, frames.Count - TrimmedFrames);
                cut = true;
            }
        }

        return cut;
    }
}
