using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;

namespace Cronitor.AspNetCore;

internal static class RequestDataFilter
{
    internal const string FilteredValue = "[Filtered]";

    private static readonly string[] PiiHeaderSubstrings =
    {
        "cf-connecting-ip",
        "forwarded",
        "client-ip",
        "clientip",
        "real-ip",
        "remote-",
        "envoy-external-address",
        "-user",
        "x-ms-client-principal",
        "x-amzn-oidc",
        "x-goog-iap",
        "cf-access",
        "x-forwarded",
    };

    private static readonly HashSet<string> ExactSensitiveHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Authorization",
        "Cookie",
        "Set-Cookie",
        "Proxy-Authorization",
        "X-Api-Key",
        "X-Auth-Token",
        "X-Csrf-Token",
        "X-Xsrf-Token",
    };

    private static readonly string[] JwtHeaderSubstrings =
    {
        "jwt",
        "assertion",
        "oidc-data",
    };

    private static readonly string[] SensitiveSubstrings =
    {
        "password",
        "passwd",
        "secret",
        "token",
        "apikey",
        "authorization",
        "signature",
        "session",
        "sessid",
        "jwt",
        "bearer",
        "credential",
        "saml",
        "sso",
        "creditcard",
        "cardnumber",
        "cvv",
        "cvc",
        "ssn",
        "csrf",
        "xsrf",
    };

    private static readonly HashSet<string> SensitiveSegments = new(StringComparer.OrdinalIgnoreCase)
    {
        "password",
        "passwd",
        "pwd",
        "pass",
        "secret",
        "token",
        "auth",
        "authorization",
        "key",
        "sig",
        "signature",
        "session",
        "sid",
        "card",
        "cvv",
        "cvc",
        "ssn",
        "csrf",
        "xsrf",
    };

    private static readonly string[] SensitiveCookieSubstrings =
    {
        "session",
        "sess",
        "auth",
        "token",
        "csrf",
        "xsrf",
        "jwt",
        "secret",
        "password",
        "passwd",
        "antiforgery",
        ".aspnetcore.cookies",
        ".aspnetcore.identity",
    };

    private static readonly HashSet<string> SensitiveCookieSegments = new(StringComparer.OrdinalIgnoreCase)
    {
        "sid",
        "key",
        "pwd",
    };

    public static string? FilterQueryString(string? rawQuery)
    {
        if (string.IsNullOrEmpty(rawQuery))
        {
            return null;
        }

        var query = rawQuery![0] == '?' ? rawQuery.Substring(1) : rawQuery;
        if (query.Length == 0)
        {
            return null;
        }

        var parts = query.Split('&');
        for (var i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            var eq = part.IndexOf('=');
            if (eq <= 0)
            {
                continue;
            }

            var rawKey = part.Substring(0, eq);
            var decodedKey = TryUrlDecode(rawKey);
            if (IsSensitiveParameterName(decodedKey))
            {
                parts[i] = rawKey + "=" + FilteredValue;
            }
        }

        return string.Join("&", parts);
    }

    public static Dictionary<string, string>? FilterHeaders(IHeaderDictionary headers, bool sendDefaultPii)
    {
        if (headers is null || headers.Count == 0)
        {
            return null;
        }

        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var header in headers)
        {
            var name = header.Key;
            if (string.IsNullOrEmpty(name))
            {
                continue;
            }

            if (!sendDefaultPii && IsPiiHeaderName(name))
            {
                continue;
            }

            if (IsSensitiveHeaderName(name))
            {
                result[name] = FilteredValue;
            }
            else if (name.Equals(HeaderNames.Referer, StringComparison.OrdinalIgnoreCase)
                     || name.Equals(HeaderNames.Origin, StringComparison.OrdinalIgnoreCase))
            {
                result[name] = FilterUrlQuery(header.Value.ToString());
            }
            else
            {
                result[name] = header.Value.ToString();
            }
        }

        return result.Count == 0 ? null : result;
    }

    public static string? FilterCookies(IHeaderDictionary headers, bool sendDefaultPii)
    {
        if (!sendDefaultPii || headers is null || !headers.TryGetValue(HeaderNames.Cookie, out var cookieValues) || cookieValues.Count == 0)
        {
            return null;
        }

        var filtered = new List<string>();
        for (var i = 0; i < cookieValues.Count; i++)
        {
            var header = cookieValues[i];
            if (string.IsNullOrWhiteSpace(header))
            {
                continue;
            }

            var pairs = header!.Split(';');
            for (var j = 0; j < pairs.Length; j++)
            {
                var segment = pairs[j].Trim();
                if (segment.Length == 0)
                {
                    continue;
                }

                var eq = segment.IndexOf('=');
                if (eq <= 0)
                {
                    filtered.Add(segment);
                    continue;
                }

                var name = segment.Substring(0, eq).Trim();
                var value = segment.Substring(eq + 1).Trim();
                filtered.Add(IsSensitiveCookieName(name)
                    ? $"{name}={FilteredValue}"
                    : $"{name}={value}");
            }
        }

        return filtered.Count == 0 ? null : string.Join("; ", filtered);
    }

    public static bool TryGetSupportedBodyMediaType(string? contentType, out MediaTypeHeaderValue? mediaType)
    {
        mediaType = null;
        if (string.IsNullOrWhiteSpace(contentType)
            || !MediaTypeHeaderValue.TryParse(contentType, out var parsed)
            || !parsed.MediaType.HasValue)
        {
            return false;
        }

        var type = parsed.MediaType.Value;
        if (IsJsonMediaType(type) || IsFormUrlEncodedMediaType(type) || IsMultipartFormMediaType(type))
        {
            mediaType = parsed;
            return true;
        }

        return false;
    }

    public static object? ParseAndFilterBody(byte[] bytes, MediaTypeHeaderValue mediaType)
    {
        if (bytes.Length == 0 || !mediaType.MediaType.HasValue)
        {
            return null;
        }

        var type = mediaType.MediaType.Value;
        try
        {
            if (IsJsonMediaType(type))
            {
                using var document = JsonDocument.Parse(bytes);
                return FilterJsonElement(document.RootElement);
            }

            if (IsFormUrlEncodedMediaType(type))
            {
                var text = GetEncoding(mediaType).GetString(bytes);
                return FilterFormUrlEncoded(text);
            }

            if (IsMultipartFormMediaType(type))
            {
                return FilterMultipartForm(bytes, mediaType);
            }
        }
        catch (Exception)
        {
            return null;
        }

        return null;
    }

    public static bool IsPiiHeaderName(string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return false;
        }

        for (var i = 0; i < PiiHeaderSubstrings.Length; i++)
        {
            if (name.IndexOf(PiiHeaderSubstrings[i], StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }
        }

        return false;
    }

    public static bool IsSensitiveHeaderName(string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return false;
        }

        if (ExactSensitiveHeaders.Contains(name) || IsJwtHeaderName(name))
        {
            return true;
        }

        return IsSensitiveParameterName(name);
    }

    public static bool IsSensitiveParameterName(string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return false;
        }

        if (name.EndsWith("key", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        for (var i = 0; i < SensitiveSubstrings.Length; i++)
        {
            if (name.IndexOf(SensitiveSubstrings[i], StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }
        }

        return HasSensitiveSegment(name, SensitiveSegments);
    }

    internal static string FilterUrlQuery(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return value;
        }

        var queryIndex = value.IndexOf('?');
        if (queryIndex < 0)
        {
            return value;
        }

        var fragmentIndex = value.IndexOf('#', queryIndex + 1);
        var rawQuery = fragmentIndex >= 0
            ? value.Substring(queryIndex + 1, fragmentIndex - queryIndex - 1)
            : value.Substring(queryIndex + 1);
        if (rawQuery.Length == 0)
        {
            return value;
        }

        var filtered = FilterQueryString(rawQuery) ?? string.Empty;
        var prefix = value.Substring(0, queryIndex + 1);
        var suffix = fragmentIndex >= 0 ? value.Substring(fragmentIndex) : string.Empty;
        return prefix + filtered + suffix;
    }

    private static bool IsJwtHeaderName(string name)
    {
        for (var i = 0; i < JwtHeaderSubstrings.Length; i++)
        {
            if (name.IndexOf(JwtHeaderSubstrings[i], StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }
        }

        return name.IndexOf("client-principal", StringComparison.OrdinalIgnoreCase) >= 0
            && name.IndexOf("-name", StringComparison.OrdinalIgnoreCase) < 0
            && name.IndexOf("-id", StringComparison.OrdinalIgnoreCase) < 0;
    }

    public static bool IsSensitiveCookieName(string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return false;
        }

        for (var i = 0; i < SensitiveCookieSubstrings.Length; i++)
        {
            if (name.IndexOf(SensitiveCookieSubstrings[i], StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }
        }

        return HasSensitiveSegment(name, SensitiveCookieSegments);
    }

    private static bool IsJsonMediaType(string? mediaType) =>
        mediaType is not null
        && (mediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase)
            || (mediaType.StartsWith("application/", StringComparison.OrdinalIgnoreCase)
                && mediaType.EndsWith("+json", StringComparison.OrdinalIgnoreCase)));

    private static bool IsFormUrlEncodedMediaType(string? mediaType) =>
        mediaType is not null
        && mediaType.Equals("application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase);

    private static bool IsMultipartFormMediaType(string? mediaType) =>
        mediaType is not null
        && mediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase);

    private static Encoding GetEncoding(MediaTypeHeaderValue mediaType)
    {
        try
        {
            return mediaType.Encoding ?? Encoding.UTF8;
        }
        catch (Exception)
        {
            return Encoding.UTF8;
        }
    }

    private static object? FilterJsonElement(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                var map = new Dictionary<string, object?>(StringComparer.Ordinal);
                foreach (var prop in element.EnumerateObject())
                {
                    map[prop.Name] = IsSensitiveParameterName(prop.Name)
                        ? FilteredValue
                        : FilterJsonElement(prop.Value);
                }

                return map;

            case JsonValueKind.Array:
                var list = new List<object?>();
                foreach (var item in element.EnumerateArray())
                {
                    list.Add(FilterJsonElement(item));
                }

                return list;

            case JsonValueKind.String:
                return element.GetString();

            case JsonValueKind.Number:
                if (element.TryGetInt64(out var int64Value))
                {
                    return int64Value;
                }

                return element.TryGetDouble(out var doubleValue) ? doubleValue : element.GetRawText();

            case JsonValueKind.True:
                return true;

            case JsonValueKind.False:
                return false;

            case JsonValueKind.Null:
            case JsonValueKind.Undefined:
            default:
                return null;
        }
    }

    private static Dictionary<string, object?>? FilterFormUrlEncoded(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        var parsed = QueryHelpers.ParseQuery(text);
        if (parsed.Count == 0)
        {
            return null;
        }

        var map = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var entry in parsed)
        {
            if (string.IsNullOrEmpty(entry.Key))
            {
                continue;
            }

            if (IsSensitiveParameterName(entry.Key))
            {
                map[entry.Key] = FilteredValue;
            }
            else if (entry.Value.Count == 1)
            {
                map[entry.Key] = entry.Value[0];
            }
            else
            {
                map[entry.Key] = entry.Value.ToArray();
            }
        }

        return map.Count == 0 ? null : map;
    }

    private static Dictionary<string, object?>? FilterMultipartForm(byte[] bytes, MediaTypeHeaderValue mediaType)
    {
        var boundary = HeaderUtilities.RemoveQuotes(mediaType.Boundary).Value;
        if (string.IsNullOrEmpty(boundary))
        {
            return null;
        }

        var encoding = GetEncoding(mediaType);
        var text = encoding.GetString(bytes);
        var marker = "--" + boundary;
        var map = new Dictionary<string, object?>(StringComparer.Ordinal);

        var pos = text.IndexOf(marker, StringComparison.Ordinal);
        while (pos >= 0)
        {
            var sectionStart = pos + marker.Length;
            if (sectionStart + 2 <= text.Length && text[sectionStart] == '-' && text[sectionStart + 1] == '-')
            {
                break;
            }

            if (sectionStart < text.Length && text[sectionStart] == '\r')
            {
                sectionStart++;
            }

            if (sectionStart < text.Length && text[sectionStart] == '\n')
            {
                sectionStart++;
            }

            var nextMarker = text.IndexOf(marker, sectionStart, StringComparison.Ordinal);
            if (nextMarker < 0)
            {
                break;
            }

            var sectionEnd = nextMarker;
            if (sectionEnd > sectionStart && text[sectionEnd - 1] == '\n')
            {
                sectionEnd--;
                if (sectionEnd > sectionStart && text[sectionEnd - 1] == '\r')
                {
                    sectionEnd--;
                }
            }

            ParseMultipartSection(text.Substring(sectionStart, sectionEnd - sectionStart), map);
            pos = nextMarker;
        }

        return map.Count == 0 ? null : map;
    }

    private static void ParseMultipartSection(string section, Dictionary<string, object?> map)
    {
        var headerEnd = section.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        var separatorLength = 4;
        if (headerEnd < 0)
        {
            headerEnd = section.IndexOf("\n\n", StringComparison.Ordinal);
            separatorLength = 2;
        }

        if (headerEnd < 0)
        {
            return;
        }

        var headerBlock = section.Substring(0, headerEnd);
        var body = section.Substring(headerEnd + separatorLength);
        var headerLines = headerBlock.Split('\n');
        string? dispositionHeader = null;
        for (var i = 0; i < headerLines.Length; i++)
        {
            var line = headerLines[i].TrimEnd('\r');
            var colon = line.IndexOf(':');
            if (colon > 0
                && line.Substring(0, colon).Trim().Equals(HeaderNames.ContentDisposition, StringComparison.OrdinalIgnoreCase))
            {
                dispositionHeader = line.Substring(colon + 1).Trim();
                break;
            }
        }

        if (dispositionHeader is null
            || !ContentDispositionHeaderValue.TryParse(dispositionHeader, out var disposition)
            || !disposition.IsFormDisposition())
        {
            return;
        }

        var name = HeaderUtilities.RemoveQuotes(disposition.Name).Value;
        if (string.IsNullOrEmpty(name))
        {
            return;
        }

        var value = IsSensitiveParameterName(name!) ? FilteredValue : body;
        if (!map.TryGetValue(name!, out var existing))
        {
            map[name!] = value;
        }
        else if (existing is List<string> list)
        {
            list.Add(value);
        }
        else if (existing is string single)
        {
            map[name!] = new List<string> { single, value };
        }
    }

    private static string TryUrlDecode(string raw)
    {
        try
        {
            return Uri.UnescapeDataString(raw.Replace('+', ' '));
        }
        catch (Exception)
        {
            return raw;
        }
    }

    private static bool HasSensitiveSegment(string text, HashSet<string> segments)
    {
        var start = -1;
        for (var i = 0; i <= text.Length; i++)
        {
            var atEnd = i == text.Length;
            var ch = atEnd ? '\0' : text[i];
            var isAlnum = !atEnd && char.IsLetterOrDigit(ch);

            if (!isAlnum)
            {
                if (start >= 0 && segments.Contains(text.Substring(start, i - start)))
                {
                    return true;
                }

                start = -1;
                continue;
            }

            if (start < 0)
            {
                start = i;
                continue;
            }

            // Split on camelCase transitions (e.g. apiKey -> api, Key).
            if (char.IsUpper(ch) && char.IsLower(text[i - 1]))
            {
                if (segments.Contains(text.Substring(start, i - start)))
                {
                    return true;
                }

                start = i;
            }
        }

        return false;
    }

    internal static string? FormatPort(HttpContext context)
    {
        var port = context.Connection.LocalPort;
        if (port > 0)
        {
            return port.ToString(CultureInfo.InvariantCulture);
        }

        if (context.Request.Host.Port is { } hostPort and > 0)
        {
            return hostPort.ToString(CultureInfo.InvariantCulture);
        }

        return null;
    }
}
