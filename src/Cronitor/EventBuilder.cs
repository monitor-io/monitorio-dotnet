using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;

namespace Cronitor;

/// <summary>Builds the event of an exception or a message, with every field cut to its limit.</summary>
internal static class EventBuilder
{
    public const string SdkName = "cronitor-dotnet";
    public const string MonitorTag = "cronitor.monitor";
    public const string SeriesTag = "cronitor.series";

    public const int MaxValueLength = 4000;
    public const int MaxMessageLength = 4000;
    public const int MaxTags = 50;
    public const int MaxTagKeyLength = 64;
    public const int MaxTagValueLength = 400;
    public const int MaxFingerprintParts = 32;
    public const int MaxFingerprintPartLength = 1024;
    public const int MaxFieldLength = 255;
    public const int MaxTypeLength = 128;
    public const int MaxMechanismLength = 64;
    public const int MaxChainedExceptions = 10;

    public static readonly string SdkVersion = CronitorClient.UserAgent.Substring(SdkName.Length + 1);

    public static Dictionary<string, object?> SdkInfo() => new() { ["name"] = SdkName, ["version"] = SdkVersion };

    public static string FormatTimestamp(DateTimeOffset moment) =>
        moment.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'", CultureInfo.InvariantCulture);

    /// <summary>
    /// The fields shared by exception and message events. <paramref name="job"/> is the run the
    /// capture is made in: it supplies the monitor, series and environment the caller left out,
    /// unless the caller named another monitor.
    /// </summary>
    public static Dictionary<string, object?> BaseEvent(
        CaptureLevel level,
        CaptureOptions? options,
        string? monitor,
        string? environment,
        JobContext? job,
        CronitorOptions settings)
    {
        var userTags = ReadTags(options?.Tags);
        string? series = options?.Series;
        monitor ??= options?.Monitor ?? Find(userTags, MonitorTag);
        series ??= Find(userTags, SeriesTag);
        if (job is not null && (monitor is null || monitor == job.Monitor))
        {
            monitor = job.Monitor;
            series ??= job.Series;
            environment ??= job.Environment;
        }

        environment ??= settings.Environment;

        var tags = new Dictionary<string, object?>();
        if (monitor is not null)
        {
            tags[Cut(MonitorTag, MaxTagKeyLength)] = Cut(monitor, MaxTagValueLength);
        }

        if (series is not null)
        {
            tags[Cut(SeriesTag, MaxTagKeyLength)] = Cut(series, MaxTagValueLength);
        }

        foreach (var tag in userTags)
        {
            var key = Cut(tag.Key, MaxTagKeyLength);
            if (tags.Count < MaxTags && !tags.ContainsKey(key))
            {
                tags[key] = Cut(tag.Value, MaxTagValueLength);
            }
        }

        var built = new Dictionary<string, object?>
        {
            ["event_id"] = Guid.NewGuid().ToString("N"),
            ["timestamp"] = FormatTimestamp(DateTimeOffset.UtcNow),
            ["platform"] = "csharp",
            ["level"] = LevelName(level),
            ["server_name"] = Cut(MachineName(), MaxFieldLength),
            ["tags"] = tags,
            ["extra"] = ExtraSanitizer.Sanitize(options?.Extra),
            ["sdk"] = SdkInfo(),
        };

        var fingerprint = ReadFingerprint(options?.Fingerprint);
        if (fingerprint is not null)
        {
            built["fingerprint"] = fingerprint;
        }

        if (!string.IsNullOrEmpty(settings.Release))
        {
            built["release"] = Cut(settings.Release!, MaxFieldLength);
        }

        if (!string.IsNullOrEmpty(environment))
        {
            built["environment"] = Cut(environment!, MaxFieldLength);
        }

        return built;
    }

    /// <summary>
    /// The <c>exception.values</c> list: the oldest cause first and <paramref name="exception"/>
    /// last. <paramref name="callSite"/> is the stack recorded for an exception that has none
    /// because it was never thrown.
    /// </summary>
    public static List<object?> ExceptionValues(Exception exception, string mechanism, bool handled, StackTrace? callSite)
    {
        var chain = Chain(exception);
        var sources = new Dictionary<string, string[]?>();
        var values = new List<object?>(chain.Count);
        for (var i = chain.Count - 1; i >= 0; i--)
        {
            var current = chain[i];
            var type = current.GetType();
            var value = new Dictionary<string, object?>
            {
                ["type"] = Cut(type.ToString(), MaxTypeLength),
                ["value"] = Cut(Message(current), MaxValueLength),
            };
            if (!string.IsNullOrEmpty(type.Namespace))
            {
                value["module"] = Cut(type.Namespace!, MaxFieldLength);
            }

            value["mechanism"] = new Dictionary<string, object?>
            {
                ["type"] = Cut(mechanism, MaxMechanismLength),
                ["handled"] = handled,
            };

            var frames = StackFrames.From(Trace(current), sources);
            if (frames.Count == 0 && i == 0 && callSite is not null)
            {
                frames = StackFrames.From(callSite, sources);
            }

            if (frames.Count > 0)
            {
                value["stacktrace"] = new Dictionary<string, object?> { ["frames"] = frames };
            }

            values.Add(value);
        }

        return values;
    }

    public static bool HasStack(Exception exception) => (Trace(exception)?.FrameCount ?? 0) > 0;

    public static string Cut(string text, int length) =>
        text.Length <= length ? text : text.Substring(0, length);

    /// <summary>
    /// The exception, then what it wraps, newest first: the members of an
    /// <see cref="AggregateException"/> or else the inner exception, each followed by its own
    /// causes. Stops at <see cref="MaxChainedExceptions"/>.
    /// </summary>
    private static List<Exception> Chain(Exception exception)
    {
        var chain = new List<Exception>();
        var pending = new Stack<Exception>();
        pending.Push(exception);
        while (pending.Count > 0 && chain.Count < MaxChainedExceptions)
        {
            var current = pending.Pop();
            if (chain.Exists(seen => ReferenceEquals(seen, current)))
            {
                continue;
            }

            chain.Add(current);
            if (current is AggregateException aggregate)
            {
                for (var i = aggregate.InnerExceptions.Count - 1; i >= 0; i--)
                {
                    pending.Push(aggregate.InnerExceptions[i]);
                }
            }
            else if (current.InnerException is { } inner)
            {
                pending.Push(inner);
            }
        }

        return chain;
    }

    private static StackTrace? Trace(Exception exception)
    {
        try
        {
            return new StackTrace(exception, fNeedFileInfo: true);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string Message(Exception exception)
    {
        try
        {
            return exception.Message ?? string.Empty;
        }
        catch (Exception ex)
        {
            return $"<unreadable: {ex.GetType().Name}>";
        }
    }

    private static string MachineName()
    {
        try
        {
            return Environment.MachineName;
        }
        catch (Exception)
        {
            return string.Empty;
        }
    }

    private static string LevelName(CaptureLevel level) => level switch
    {
        CaptureLevel.Fatal => "fatal",
        CaptureLevel.Warning => "warning",
        CaptureLevel.Info => "info",
        CaptureLevel.Debug => "debug",
        _ => "error",
    };

    private static List<KeyValuePair<string, string>> ReadTags(IDictionary<string, string>? tags)
    {
        var read = new List<KeyValuePair<string, string>>();
        if (tags is null)
        {
            return read;
        }

        try
        {
            foreach (var tag in tags)
            {
                if (!string.IsNullOrEmpty(tag.Key) && tag.Value is not null)
                {
                    read.Add(tag);
                }

                // More than this many cannot be sent, whatever the monitor and series tags add.
                if (read.Count >= MaxTags + 2)
                {
                    break;
                }
            }
        }
        catch (Exception)
        {
            // The dictionary could not be enumerated to its end; the tags read so far are kept.
        }

        return read;
    }

    private static string? Find(List<KeyValuePair<string, string>> tags, string key)
    {
        foreach (var tag in tags)
        {
            if (tag.Key == key)
            {
                return tag.Value;
            }
        }

        return null;
    }

    private static List<object?>? ReadFingerprint(IEnumerable<string>? fingerprint)
    {
        if (fingerprint is null)
        {
            return null;
        }

        var parts = new List<object?>();
        try
        {
            foreach (var part in fingerprint)
            {
                if (parts.Count >= MaxFingerprintParts)
                {
                    break;
                }

                if (part is not null)
                {
                    parts.Add(Cut(part, MaxFingerprintPartLength));
                }
            }
        }
        catch (Exception)
        {
            // The sequence could not be enumerated to its end; the parts read so far are kept.
        }

        return parts.Count == 0 ? null : parts;
    }
}
