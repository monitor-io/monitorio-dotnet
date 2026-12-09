using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;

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
    public const int MaxRequestEntries = 200;
    public const int MaxLogEntryParams = 100;

    public static readonly string SdkVersion = CronitorClient.UserAgent.Substring(SdkName.Length + 1);

    private static readonly DateTimeOffset AppStartTime = ReadProcessStartTime();
    private static readonly string? EntryAssemblyName = ReadEntryAssemblyName();
    private static readonly string? EntryAssemblyVersion = ReadEntryAssemblyVersion();
    private static readonly string? DefaultRelease =
        !string.IsNullOrEmpty(EntryAssemblyName) && !string.IsNullOrEmpty(EntryAssemblyVersion)
            ? $"{EntryAssemblyName}@{EntryAssemblyVersion}"
            : null;

    private static readonly Dictionary<string, object?> RuntimeContextTemplate = BuildRuntimeContext();
    private static readonly Dictionary<string, object?> OsContextTemplate = BuildOsContext();
    private static readonly Dictionary<string, object?> AppContextTemplate = BuildAppContext();

    public static Dictionary<string, object?> SdkInfo() => new() { ["name"] = SdkName, ["version"] = SdkVersion };

    public static string FormatTimestamp(DateTimeOffset moment) =>
        moment.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'", CultureInfo.InvariantCulture);

    /// <summary>
    /// Builds a <see cref="CronitorEvent"/> by merging scope fields, per-call capture options,
    /// job binding, default contexts, and auto-detected release/environment.
    /// </summary>
    public static CronitorEvent BuildEvent(
        CaptureLevel defaultLevel,
        CaptureOptions? options,
        CronitorScope.ScopeSnapshot scope,
        string? monitor,
        string? environment,
        JobContext? job,
        CronitorOptions settings,
        string? message = null,
        Exception? exception = null,
        List<object?>? exceptionValues = null,
        string? hostEnvironment = null,
        string? logger = null,
        CronitorLogEntry? logEntry = null)
    {
        var callTags = ReadTags(options?.Tags);
        var series = options?.Series;
        monitor ??= options?.Monitor ?? Find(callTags, MonitorTag) ?? Find(scope.Tags, MonitorTag);
        series ??= Find(callTags, SeriesTag) ?? Find(scope.Tags, SeriesTag);
        if (job is not null && (monitor is null || monitor == job.Monitor))
        {
            monitor = job.Monitor;
            series ??= job.Series;
            environment ??= job.Environment;
        }

        var tags = new Dictionary<string, string>();
        if (monitor is not null)
        {
            tags[MonitorTag] = monitor;
        }

        if (series is not null)
        {
            tags[SeriesTag] = series;
        }

        foreach (var tag in callTags)
        {
            if (!tags.ContainsKey(tag.Key))
            {
                tags[tag.Key] = tag.Value;
            }
        }

        foreach (var tag in scope.Tags)
        {
            if (!tags.ContainsKey(tag.Key))
            {
                tags[tag.Key] = tag.Value;
            }
        }

        var extra = MergeExtra(scope.Extra, options?.Extra);
        var contexts = DefaultContexts();
        foreach (var entry in scope.Contexts)
        {
            contexts[entry.Key] = entry.Value;
        }

        var fingerprint = ReadFingerprintStrings(options?.Fingerprint) ?? ReadFingerprintStrings(scope.Fingerprint);
        var level = options?.Level ?? scope.Level ?? defaultLevel;

        return new CronitorEvent(
            Guid.NewGuid().ToString("N"),
            DateTimeOffset.UtcNow,
            level,
            message,
            tags,
            extra,
            contexts,
            scope.User,
            scope.Request,
            scope.Transaction,
            fingerprint,
            ResolveRelease(settings),
            ResolveEnvironment(environment, settings, hostEnvironment),
            scope.Breadcrumbs,
            exception,
            exceptionValues,
            logger,
            logEntry);
    }

    /// <summary>Serializes a <see cref="CronitorEvent"/> into the wire dictionary, applying all field caps.</summary>
    public static Dictionary<string, object?> ToWire(CronitorEvent ev)
    {
        var built = new Dictionary<string, object?>
        {
            ["event_id"] = ev.EventId,
            ["timestamp"] = FormatTimestamp(ev.Timestamp),
            ["platform"] = "csharp",
            ["level"] = LevelName(ev.Level),
            ["server_name"] = Cut(MachineName(), MaxFieldLength),
            ["tags"] = SerializeTags(ev.Tags),
            ["extra"] = ExtraSanitizer.Sanitize(ev.Extra),
            ["sdk"] = SdkInfo(),
        };

        var contexts = ExtraSanitizer.SanitizeContexts(ev.Contexts);
        if (contexts.Count > 0)
        {
            built["contexts"] = contexts;
        }

        var user = SerializeUser(ev.User);
        if (user is not null)
        {
            built["user"] = user;
        }

        var request = SerializeRequest(ev.Request);
        if (request is not null)
        {
            built["request"] = request;
        }

        if (!string.IsNullOrEmpty(ev.Transaction))
        {
            built["transaction"] = Cut(ev.Transaction!, MaxFieldLength);
        }

        var breadcrumbs = SerializeBreadcrumbs(ev.Breadcrumbs);
        if (breadcrumbs is not null)
        {
            built["breadcrumbs"] = breadcrumbs;
        }

        var fingerprint = ReadFingerprint(ev.Fingerprint);
        if (fingerprint is not null)
        {
            built["fingerprint"] = fingerprint;
        }

        if (!string.IsNullOrEmpty(ev.Release))
        {
            built["release"] = Cut(ev.Release!, MaxFieldLength);
        }

        if (!string.IsNullOrEmpty(ev.Environment))
        {
            built["environment"] = Cut(ev.Environment!, MaxFieldLength);
        }

        if (!string.IsNullOrEmpty(ev.Logger))
        {
            built["logger"] = Cut(ev.Logger!, MaxFieldLength);
        }

        if (ev.LogEntry is not null)
        {
            var logEntry = SerializeLogEntry(ev.LogEntry, ev.Message);
            if (logEntry is not null)
            {
                built["logentry"] = logEntry;
            }
        }
        else if (ev.Message is not null)
        {
            built["message"] = new Dictionary<string, object?>
            {
                ["formatted"] = Cut(ev.Message, MaxMessageLength),
            };
        }

        if (ev.ExceptionValues is not null)
        {
            built["exception"] = new Dictionary<string, object?>
            {
                ["values"] = ev.ExceptionValues,
            };
        }

        return built;
    }

    /// <summary>
    /// The <c>exception.values</c> list: the oldest cause first and <paramref name="exception"/>
    /// last. <paramref name="callSite"/> is the stack recorded for an exception that has none
    /// because it was never thrown.
    /// </summary>
    public static List<object?> ExceptionValues(
        Exception exception,
        string mechanism,
        bool handled,
        StackTrace? callSite,
        CronitorOptions settings)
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

            var mechanismMap = new Dictionary<string, object?>
            {
                ["type"] = Cut(mechanism, MaxMechanismLength),
                ["handled"] = handled,
            };
            var exceptionData = ExtraSanitizer.SanitizeExceptionData(ReadExceptionData(current));
            if (exceptionData is not null)
            {
                mechanismMap["data"] = exceptionData;
            }

            value["mechanism"] = mechanismMap;

            var frames = StackFrames.From(Trace(current), sources, settings.InAppInclude, settings.InAppExclude);
            if (frames.Count == 0 && i == 0 && callSite is not null)
            {
                frames = StackFrames.From(callSite, sources, settings.InAppInclude, settings.InAppExclude);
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

    internal static string? ResolveRelease(CronitorOptions settings)
    {
        if (!string.IsNullOrEmpty(settings.Release))
        {
            return settings.Release;
        }

        return Env("CRONITOR_RELEASE") ?? DefaultRelease;
    }

    internal static string ResolveEnvironment(string? explicitEnvironment, CronitorOptions settings, string? hostEnvironment = null)
    {
        if (!string.IsNullOrEmpty(explicitEnvironment))
        {
            return explicitEnvironment!;
        }

        if (!string.IsNullOrEmpty(settings.Environment))
        {
            return settings.Environment!;
        }

        var fromCronitor = Env("CRONITOR_ENVIRONMENT");
        if (fromCronitor is not null)
        {
            return fromCronitor;
        }

        if (!string.IsNullOrEmpty(hostEnvironment))
        {
            return NormalizeDotNetEnvironment(hostEnvironment!);
        }

        var fromDotNet = Env("DOTNET_ENVIRONMENT") ?? Env("ASPNETCORE_ENVIRONMENT");
        return fromDotNet is not null ? NormalizeDotNetEnvironment(fromDotNet) : "production";
    }

    private static Dictionary<string, object?>? SerializeLogEntry(CronitorLogEntry logEntry, string? eventMessage)
    {
        var result = new Dictionary<string, object?>();
        if (!string.IsNullOrEmpty(logEntry.Template))
        {
            if (eventMessage is null && logEntry.Formatted is not null)
            {
                return null;
            }

            result["message"] = Cut(logEntry.Template!, MaxMessageLength);
            var formatted = eventMessage ?? logEntry.Formatted;
            if (!string.IsNullOrEmpty(formatted))
            {
                result["formatted"] = Cut(formatted!, MaxMessageLength);
            }

            if (logEntry.Params is { Count: > 0 })
            {
                var count = Math.Min(logEntry.Params.Count, MaxLogEntryParams);
                var values = new List<object?>(count);
                for (var i = 0; i < count; i++)
                {
                    values.Add(ExtraSanitizer.SanitizeValue(logEntry.Params[i]));
                }

                result["params"] = values;
            }

            return result;
        }

        var text = eventMessage;
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        var cut = Cut(text!, MaxMessageLength);
        result["message"] = cut;
        result["formatted"] = cut;
        return result;
    }

    private static string NormalizeDotNetEnvironment(string value)
    {
        if (value.Equals("production", StringComparison.OrdinalIgnoreCase))
        {
            return "production";
        }

        if (value.Equals("staging", StringComparison.OrdinalIgnoreCase))
        {
            return "staging";
        }

        if (value.Equals("development", StringComparison.OrdinalIgnoreCase))
        {
            return "development";
        }

        return value;
    }

    private static string? Env(string name)
    {
        var value = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrEmpty(value) ? null : value;
    }

    private static Dictionary<string, object?> DefaultContexts() => new()
    {
        ["runtime"] = new Dictionary<string, object?>(RuntimeContextTemplate),
        ["os"] = new Dictionary<string, object?>(OsContextTemplate),
        ["app"] = new Dictionary<string, object?>(AppContextTemplate),
    };

    private static Dictionary<string, object?> BuildRuntimeContext() => new()
    {
        ["name"] = ".NET",
        ["version"] = Environment.Version.ToString(),
        ["raw_description"] = RuntimeInformation.FrameworkDescription,
    };

    private static Dictionary<string, object?> BuildOsContext()
    {
        string name;
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            name = "Windows";
        }
        else if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            name = "Linux";
        }
        else if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            name = "macOS";
        }
        else
        {
            name = Environment.OSVersion.Platform.ToString();
        }

        return new Dictionary<string, object?>
        {
            ["name"] = name,
            ["version"] = Environment.OSVersion.Version.ToString(),
            ["raw_description"] = RuntimeInformation.OSDescription,
        };
    }

    private static Dictionary<string, object?> BuildAppContext()
    {
        var app = new Dictionary<string, object?>
        {
            ["app_start_time"] = FormatTimestamp(AppStartTime),
        };
        if (!string.IsNullOrEmpty(EntryAssemblyName))
        {
            app["app_name"] = EntryAssemblyName;
        }

        if (!string.IsNullOrEmpty(EntryAssemblyVersion))
        {
            app["app_version"] = EntryAssemblyVersion;
        }

        return app;
    }

    private static DateTimeOffset ReadProcessStartTime()
    {
        try
        {
            using var process = Process.GetCurrentProcess();
            return new DateTimeOffset(process.StartTime.ToUniversalTime(), TimeSpan.Zero);
        }
        catch (Exception)
        {
            return DateTimeOffset.UtcNow;
        }
    }

    private static string? ReadEntryAssemblyName()
    {
        try
        {
            var name = Assembly.GetEntryAssembly()?.GetName().Name;
            return string.IsNullOrEmpty(name) ? null : name;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string? ReadEntryAssemblyVersion()
    {
        try
        {
            var assembly = Assembly.GetEntryAssembly();
            if (assembly is null)
            {
                return null;
            }

            var informational = assembly
                .GetCustomAttributes(typeof(AssemblyInformationalVersionAttribute), false)
                .OfType<AssemblyInformationalVersionAttribute>()
                .FirstOrDefault()?.InformationalVersion;
            if (!string.IsNullOrEmpty(informational))
            {
                return informational;
            }

            var version = assembly.GetName().Version?.ToString();
            return string.IsNullOrEmpty(version) ? null : version;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static Dictionary<string, object?> MergeExtra(
        Dictionary<string, object?> scopeExtra,
        IDictionary<string, object?>? callExtra)
    {
        var merged = new Dictionary<string, object?>(scopeExtra);
        if (callExtra is null)
        {
            return merged;
        }

        var count = 0;
        try
        {
            foreach (var entry in callExtra)
            {
                if (count++ >= ExtraSanitizer.MaxValues)
                {
                    break;
                }

                if (entry.Key is not null)
                {
                    merged[entry.Key] = entry.Value;
                }
            }
        }
        catch (Exception)
        {
            // Keep entries read before enumeration failed.
        }

        return merged;
    }

    private static Dictionary<string, object?> SerializeTags(IDictionary<string, string>? tags)
    {
        var result = new Dictionary<string, object?>();
        if (tags is null)
        {
            return result;
        }

        var read = ReadTags(tags);
        var monitor = Find(read, MonitorTag);
        if (monitor is not null)
        {
            result[Cut(MonitorTag, MaxTagKeyLength)] = Cut(monitor, MaxTagValueLength);
        }

        var series = Find(read, SeriesTag);
        if (series is not null)
        {
            result[Cut(SeriesTag, MaxTagKeyLength)] = Cut(series, MaxTagValueLength);
        }

        foreach (var tag in read)
        {
            var key = Cut(tag.Key, MaxTagKeyLength);
            if (result.Count < MaxTags && !result.ContainsKey(key))
            {
                result[key] = Cut(tag.Value, MaxTagValueLength);
            }
        }

        return result;
    }

    private static Dictionary<string, object?>? SerializeUser(CronitorUser? user)
    {
        if (user is null)
        {
            return null;
        }

        var map = new Dictionary<string, object?>();
        if (!string.IsNullOrEmpty(user.Id))
        {
            map["id"] = Cut(user.Id!, MaxFieldLength);
        }

        if (!string.IsNullOrEmpty(user.Username))
        {
            map["username"] = Cut(user.Username!, MaxFieldLength);
        }

        if (!string.IsNullOrEmpty(user.Email))
        {
            map["email"] = Cut(user.Email!, MaxFieldLength);
        }

        if (!string.IsNullOrEmpty(user.IpAddress))
        {
            map["ip_address"] = Cut(user.IpAddress!, MaxFieldLength);
        }

        var other = SerializeStringMap(user.OtherOrNull, MaxTags, MaxTagKeyLength, MaxTagValueLength);
        if (other is not null)
        {
            map["other"] = other;
        }

        return map.Count == 0 ? null : map;
    }

    private static Dictionary<string, object?>? SerializeRequest(CronitorRequest? request)
    {
        if (request is null)
        {
            return null;
        }

        var map = new Dictionary<string, object?>();
        if (!string.IsNullOrEmpty(request.Url))
        {
            map["url"] = Cut(request.Url!, MaxValueLength);
        }

        if (!string.IsNullOrEmpty(request.Method))
        {
            map["method"] = Cut(request.Method!, MaxFieldLength);
        }

        if (!string.IsNullOrEmpty(request.QueryString))
        {
            map["query_string"] = Cut(request.QueryString!, MaxValueLength);
        }

        var headers = SerializeStringMap(request.HeadersOrNull, MaxRequestEntries, MaxFieldLength, MaxValueLength);
        if (headers is not null)
        {
            map["headers"] = headers;
        }

        if (!string.IsNullOrEmpty(request.Cookies))
        {
            map["cookies"] = Cut(request.Cookies!, MaxValueLength);
        }

        if (request.Data is not null)
        {
            var data = ExtraSanitizer.SanitizeValue(request.Data);
            if (data is not null)
            {
                map["data"] = data;
            }
        }

        var env = SerializeStringMap(request.EnvOrNull, MaxRequestEntries, MaxFieldLength, MaxValueLength);
        if (env is not null)
        {
            map["env"] = env;
        }

        return map.Count == 0 ? null : map;
    }

    private static Dictionary<string, object?>? SerializeBreadcrumbs(IList<CronitorBreadcrumb>? breadcrumbs)
    {
        if (breadcrumbs is null || breadcrumbs.Count == 0)
        {
            return null;
        }

        var values = new List<object?>();
        try
        {
            foreach (var crumb in breadcrumbs)
            {
                if (crumb is null)
                {
                    continue;
                }

                var item = new Dictionary<string, object?>
                {
                    ["timestamp"] = FormatTimestamp(crumb.Timestamp),
                    ["level"] = BreadcrumbLevelName(crumb.Level),
                };
                if (!string.IsNullOrEmpty(crumb.Message))
                {
                    item["message"] = Cut(crumb.Message!, MaxMessageLength);
                }

                if (!string.IsNullOrEmpty(crumb.Category))
                {
                    item["category"] = Cut(crumb.Category!, MaxFieldLength);
                }

                if (!string.IsNullOrEmpty(crumb.Type))
                {
                    item["type"] = Cut(crumb.Type!, MaxFieldLength);
                }

                var data = SerializeStringMap(crumb.Data, MaxTags, MaxTagKeyLength, MaxTagValueLength);
                if (data is not null)
                {
                    item["data"] = data;
                }

                values.Add(item);
            }
        }
        catch (Exception)
        {
            // Keep breadcrumbs read before enumeration failed.
        }

        return values.Count == 0 ? null : new Dictionary<string, object?> { ["values"] = values };
    }

    private static Dictionary<string, object?>? SerializeStringMap(
        IDictionary<string, string>? source,
        int maxEntries,
        int maxKeyLength,
        int maxValueLength)
    {
        if (source is null)
        {
            return null;
        }

        var result = new Dictionary<string, object?>();
        try
        {
            foreach (var entry in source)
            {
                if (result.Count >= maxEntries)
                {
                    break;
                }

                if (!string.IsNullOrEmpty(entry.Key) && entry.Value is not null)
                {
                    result[Cut(entry.Key, maxKeyLength)] = Cut(entry.Value, maxValueLength);
                }
            }
        }
        catch (Exception)
        {
            // Keep entries read before enumeration failed.
        }

        return result.Count == 0 ? null : result;
    }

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

    private static IDictionary? ReadExceptionData(Exception exception)
    {
        try
        {
            return exception.Data;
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

    private static string BreadcrumbLevelName(BreadcrumbLevel level) => level switch
    {
        BreadcrumbLevel.Debug => "debug",
        BreadcrumbLevel.Warning => "warning",
        BreadcrumbLevel.Error => "error",
        BreadcrumbLevel.Fatal => "fatal",
        _ => "info",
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

    private static string? Find(Dictionary<string, string> tags, string key) =>
        tags.TryGetValue(key, out var value) ? value : null;

    private static List<string>? ReadFingerprintStrings(IEnumerable<string>? fingerprint)
    {
        if (fingerprint is null)
        {
            return null;
        }

        var parts = new List<string>();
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
                    parts.Add(part);
                }
            }
        }
        catch (Exception)
        {
            // The sequence could not be enumerated to its end; the parts read so far are kept.
        }

        return parts.Count == 0 ? null : parts;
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
