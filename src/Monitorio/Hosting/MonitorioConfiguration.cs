using System.Globalization;
using Microsoft.Extensions.Configuration;

namespace Monitorio;

internal static class MonitorioConfiguration
{
    public const string SectionName = "Monitorio";

    public const string LegacySectionName = "Cronitor";

    public static void Apply(MonitorioOptions options, IConfiguration section)
    {
        ApplyString(section["ApiKey"], value => options.ApiKey = value);
        ApplyString(section["ApiVersion"], value => options.ApiVersion = value);
        ApplyString(section["Environment"], value => options.Environment = value);
        ApplyString(section["IngestKey"], value => options.IngestKey = value);
        ApplyString(section["IngestUrl"], value => options.IngestUrl = value);
        ApplyString(section["Release"], value => options.Release = value);

        var sampleRate = section["SampleRate"];
        if (sampleRate is not null
            && double.TryParse(sampleRate, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedRate)
            && !double.IsNaN(parsedRate)
            && parsedRate >= 0.0
            && parsedRate <= 1.0)
        {
            options.SampleRate = parsedRate;
        }

        var sendDefaultPii = section["SendDefaultPii"];
        if (sendDefaultPii is not null && bool.TryParse(sendDefaultPii, out var parsedPii))
        {
            options.SendDefaultPii = parsedPii;
        }

        var maxBreadcrumbs = section["MaxBreadcrumbs"];
        if (maxBreadcrumbs is not null
            && int.TryParse(maxBreadcrumbs, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedMax)
            && parsedMax >= 0)
        {
            options.MaxBreadcrumbs = parsedMax;
        }

        var captureUnhandled = section["CaptureUnhandledExceptions"];
        if (captureUnhandled is not null && bool.TryParse(captureUnhandled, out var parsedUnhandled))
        {
            options.CaptureUnhandledExceptions = parsedUnhandled;
        }

        var captureExceptions = section["CaptureExceptions"];
        if (captureExceptions is not null && bool.TryParse(captureExceptions, out var parsedExceptions))
        {
            options.CaptureExceptions = parsedExceptions;
        }
    }

    private static void ApplyString(string? raw, System.Action<string> assign)
    {
        if (!string.IsNullOrEmpty(raw))
        {
            assign(raw!);
        }
    }
}
