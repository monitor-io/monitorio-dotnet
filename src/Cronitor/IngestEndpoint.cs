using System;

namespace Cronitor;

/// <summary>Where one error event is posted, and the key that authenticates it.</summary>
internal sealed class IngestCredentials
{
    public IngestCredentials(string ingestKey, string envelopeUrl, string dsn)
    {
        IngestKey = ingestKey;
        EnvelopeUrl = envelopeUrl;
        Dsn = dsn;
    }

    public string IngestKey { get; }

    public string EnvelopeUrl { get; }

    public string Dsn { get; }
}

/// <summary>Builds the ping and error event URLs from <see cref="CronitorOptions.IngestUrl"/>.</summary>
internal static class IngestEndpoint
{
    /// <summary>The ingest URL with a scheme and no trailing slash.</summary>
    public static string BaseUrl(string? ingestUrl)
    {
        var raw = (ingestUrl ?? string.Empty).Trim();
        if (raw.Length == 0)
        {
            raw = CronitorOptions.DefaultIngestUrl;
        }

        if (raw.IndexOf("://", StringComparison.Ordinal) < 0)
        {
            raw = "https://" + raw;
        }

        return raw.TrimEnd('/');
    }

    /// <summary>
    /// The envelope URL and DSN for an ingest key, or <c>null</c> when the key is not a bare
    /// token or the ingest URL is not an http(s) URL.
    /// </summary>
    public static IngestCredentials? Credentials(string? ingestKey, string? ingestUrl)
    {
        var key = (ingestKey ?? string.Empty).Trim();
        if (key.Length == 0 || key.IndexOf('/') >= 0 || key.IndexOf('@') >= 0)
        {
            return null;
        }

        if (!Uri.TryCreate(BaseUrl(ingestUrl), UriKind.Absolute, out var uri)
            || (uri.Scheme != "http" && uri.Scheme != "https")
            || string.IsNullOrEmpty(uri.Host))
        {
            return null;
        }

        var authority = uri.IsDefaultPort ? uri.Host : uri.Host + ":" + uri.Port;
        var path = uri.AbsolutePath.Trim('/');
        var prefix = path.Length == 0 ? string.Empty : "/" + path;
        return new IngestCredentials(
            key,
            $"{uri.Scheme}://{authority}{prefix}/e",
            $"{uri.Scheme}://{key}@{authority}{prefix}/1");
    }
}
