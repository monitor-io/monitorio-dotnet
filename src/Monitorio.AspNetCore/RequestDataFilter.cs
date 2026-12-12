using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Primitives;
using Microsoft.Net.Http.Headers;

namespace Monitorio.AspNetCore;

internal static class RequestDataFilter
{
    internal const string FilteredValue = "[Filtered]";

    private static readonly char[] QuerySeparators = { '&', ';' };

    private static readonly char[] UrlHeaderPrefixStopChars = { '&', ';', '=', ' ' };

    private static readonly HashSet<string> AllowedHeadersWithoutPii = new(StringComparer.OrdinalIgnoreCase)
    {
        "Host",
        "User-Agent",
        "Accept",
        "Content-Type",
        "Content-Length",
        "Content-Encoding",
        "Cache-Control",
        "Pragma",
        "Connection",
        "DNT",
        "Upgrade-Insecure-Requests",
        "Range",
        "TE",
        "Sec-Fetch-Dest",
        "Sec-Fetch-Mode",
        "Sec-Fetch-Site",
        "traceparent",
        "X-Request-ID",
        "X-Correlation-ID",
        "Referer",
        "Origin",
    };

    private static readonly HashSet<string> UrlValuedHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "X-Original-URL",
        "X-Rewrite-URL",
        "X-Waws-Unencoded-Url",
        "X-Envoy-Original-Path",
        "X-Original-URI",
        "X-Forwarded-Uri",
        "Referer",
        "Origin",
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

    private static readonly string[] SensitiveHeaderSubstrings =
    {
        "token",
        "secret",
        "password",
        "key",
        "auth",
        "session",
        "sessid",
        "jwt",
        "bearer",
        "credential",
        "saml",
        "signature",
        "sso",
        "assertion",
        "oidc-data",
    };

    // Matched anywhere in a name. Only words that do not occur inside everyday words belong here;
    // a word that does ("sso" in "lesson", "ssn" in "className", "key" in "monkey") is matched
    // as a whole segment instead, see SensitiveSegments.
    private static readonly string[] SensitiveSubstrings =
    {
        "password",
        "passwd",
        "pwd",
        "nonce",
        "connectionstring",
        "connection_string",
        "secret",
        "token",
        "authorization",
        "sessionid",
        "sessid",
        "jwt",
        "bearer",
        "credential",
        "saml",
        "passcode",
        "passphrase",
        "assertion",
        "verifier",
        "resetcode",
        "twofactorcode",
        "recoverycode",
        "creditcard",
        "cardnumber",
        "cvv",
        "cvc",
        "csrf",
        "xsrf",

        // "key" written together with what it unlocks. With a separator or a capital letter
        // (api_key, apiKey) the segment rule finds it.
        "apikey",
        "accesskey",
        "privatekey",
        "authkey",
        "passkey",
        "sshkey",
        "signingkey",
        "encryptionkey",
        "masterkey",
        "licensekey",
        "sharedkey",
        "sessionkey",
        "recoverykey",
        "consumerkey",
        "clientkey",
        "hmackey",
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
        "keys",
        "pin",
        "sig",
        "signature",
        "session",
        "sso",
        "ticket",
        "recovery",
        "sid",
        "otp",
        "totp",
        "hotp",
        "card",
        "cvv",
        "cvc",
        "ssn",
        "csrf",
        "xsrf",
        "cc",
        "dsn",
    };

    // OAuth parameters with everyday names. They are credentials in a URL (the state value
    // protects the redirect, "refresh" carries a refresh token), and ordinary fields in a body.
    private static readonly HashSet<string> SensitiveQueryOnlyNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "state",
        "refresh",
    };

    private const int MaxNestedUrlDepth = 3;

    private static readonly HashSet<string> SensitiveCodePrefixes = new(StringComparer.OrdinalIgnoreCase)
    {
        "verification",
        "confirmation",
        "mfa",
        "sms",
        "email",
        "2fa",
        "security",
        "otp",
        "auth",
        "reset",
        "recovery",
        "twofactor",
        "activation",
        "invite",
        "device",
        "user",
        "backup",
        "invitation",
        "confirm",
        "verify",
        "access",
        "login",
        "onetime",
        "magic",
        "signin",
        "phone",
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

    /// <summary>
    /// A query string as it may be sent. With <paramref name="sendDefaultPii"/> off every value
    /// becomes <c>[Filtered]</c> and the names stay (a name without a value stays as it is). With
    /// it on the values of credential-like names are filtered, and a value that is a URL is
    /// filtered as a URL.
    /// </summary>
    public static string? FilterQueryString(string? rawQuery, bool sendDefaultPii = true) =>
        FilterQueryString(rawQuery, depth: 0, sendDefaultPii);

    private static string? FilterQueryString(string? rawQuery, int depth, bool sendDefaultPii = true)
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

        var sb = new StringBuilder(query.Length);
        var start = 0;
        while (start <= query.Length)
        {
            var sep = query.IndexOfAny(QuerySeparators, start);
            var end = sep >= 0 ? sep : query.Length;
            var part = query.Substring(start, end - start);
            var eq = part.IndexOf('=');
            if (eq > 0)
            {
                var rawKey = part.Substring(0, eq);
                var decodedKey = TryUrlDecode(rawKey);
                if (!sendDefaultPii && eq < part.Length - 1)
                {
                    sb.Append(rawKey).Append('=').Append(FilteredValue);
                }
                else if (IsSensitiveParameterName(decodedKey, inQuery: true))
                {
                    sb.Append(rawKey).Append('=').Append(FilteredValue);
                }
                else if (FilterNestedUrl(part.Substring(eq + 1), depth) is { } filteredValue)
                {
                    sb.Append(rawKey).Append('=').Append(filteredValue);
                }
                else
                {
                    sb.Append(part);
                }
            }
            else
            {
                sb.Append(part);
            }

            if (sep < 0)
            {
                break;
            }

            sb.Append(query[sep]);
            start = sep + 1;
        }

        return sb.ToString();
    }

    // A value that is itself a URL with a query (ReturnUrl=%2Freset%3Ftoken%3D...): filters that
    // query too. Returns the value to send, encoded again, or null when there is nothing to filter,
    // so that an ordinary value is sent exactly as it arrived.
    private static string? FilterNestedUrl(string rawValue, int depth)
    {
        if (depth >= MaxNestedUrlDepth
            || (rawValue.IndexOf('?') < 0
                && rawValue.IndexOf("%3F", StringComparison.OrdinalIgnoreCase) < 0
                && rawValue.IndexOf('@') < 0
                && rawValue.IndexOf("%40", StringComparison.OrdinalIgnoreCase) < 0))
        {
            return null;
        }

        var decoded = TryUrlDecode(rawValue);

        // next=https://user:pass@host/: the user and password go first.
        var withoutUserInfo = RemoveUserInfo(decoded);
        var rebuilt = withoutUserInfo;
        var queryIndex = withoutUserInfo.IndexOf('?');
        if (queryIndex >= 0 && queryIndex < withoutUserInfo.Length - 1)
        {
            var fragmentIndex = withoutUserInfo.IndexOf('#', queryIndex + 1);
            var nestedQuery = fragmentIndex >= 0
                ? withoutUserInfo.Substring(queryIndex + 1, fragmentIndex - queryIndex - 1)
                : withoutUserInfo.Substring(queryIndex + 1);
            var filtered = FilterQueryString(nestedQuery, depth + 1, sendDefaultPii: true);
            if (filtered is not null && !string.Equals(filtered, nestedQuery, StringComparison.Ordinal))
            {
                rebuilt = withoutUserInfo.Substring(0, queryIndex + 1)
                    + filtered
                    + (fragmentIndex >= 0 ? withoutUserInfo.Substring(fragmentIndex) : string.Empty);
            }
        }

        if (ReferenceEquals(rebuilt, decoded))
        {
            return null;
        }

        try
        {
            return Uri.EscapeDataString(rebuilt);
        }
        catch (Exception)
        {
            return FilteredValue;
        }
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

            if (!sendDefaultPii && !IsAllowedHeaderWithoutPii(name))
            {
                continue;
            }

            if (IsSensitiveHeaderName(name))
            {
                result[name] = FilteredValue;
            }
            else if (IsUrlValuedHeaderName(name) || HoldsAbsoluteUrl(header.Value))
            {
                // A URL header is known by its value too: X-Callback, X-Return-To, ...
                result[name] = FilterUrlHeaderValues(header.Value, sendDefaultPii);
            }
            else if (IsBaggageHeaderName(name))
            {
                result[name] = FilterBaggageHeaderValues(header.Value);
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

    public static bool IsAllowedHeaderWithoutPii(string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return false;
        }

        return AllowedHeadersWithoutPii.Contains(name)
            || name.StartsWith("Accept-", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("If-", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsUrlValuedHeaderName(string name) =>
        !string.IsNullOrEmpty(name) && UrlValuedHeaders.Contains(name);

    private static bool IsBaggageHeaderName(string name) =>
        string.Equals(name, "baggage", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "Correlation-Context", StringComparison.OrdinalIgnoreCase);

    public static bool IsSensitiveHeaderName(string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return false;
        }

        if (ExactSensitiveHeaders.Contains(name)
            || ContainsAny(name, SensitiveHeaderSubstrings)
            || IsClientPrincipalBlobHeader(name))
        {
            return true;
        }

        return IsSensitiveParameterName(name);
    }

    /// <param name="name">A query-string key, a body key, a baggage key or a header name.</param>
    /// <param name="inQuery">
    /// Whether the name is a key of a URL query. A few names are credentials only there
    /// (<c>state</c>, <c>refresh</c>).
    /// </param>
    public static bool IsSensitiveParameterName(string name, bool inQuery = false)
    {
        if (string.IsNullOrEmpty(name))
        {
            return false;
        }

        name = FoldFullWidth(name);
        if (inQuery && SensitiveQueryOnlyNames.Contains(name))
        {
            return true;
        }

        if (EndsWithSegment(name, "count"))
        {
            // sessionCount, signature_count: a count is a number, whatever it counts.
            return false;
        }

        if (IsCodeParameterName(name) || ContainsAny(name, SensitiveSubstrings))
        {
            return true;
        }

        return HasSensitiveSegment(name, SensitiveSegments, checkSensitiveCodePrefix: true);
    }

    internal static string FilterUrlHeaderValues(StringValues values, bool sendDefaultPii = true)
    {
        if (values.Count == 0)
        {
            return string.Empty;
        }

        if (values.Count == 1)
        {
            return FilterUrlHeaderValue(values[0] ?? string.Empty, sendDefaultPii);
        }

        var parts = new string[values.Count];
        for (var i = 0; i < values.Count; i++)
        {
            parts[i] = FilterUrlHeaderValue(values[i] ?? string.Empty, sendDefaultPii);
        }

        return string.Join(", ", parts);
    }

    internal static string FilterUrlHeaderValue(string value, bool sendDefaultPii = true)
    {
        if (string.IsNullOrEmpty(value) || value.IndexOf(',') < 0)
        {
            return FilterUrlQuery(value, sendDefaultPii);
        }

        var sb = new StringBuilder(value.Length);
        var segmentStart = 0;
        var searchPos = 0;
        var scanner = new SegmentQueryScanner(0, sendDefaultPii);
        while (searchPos < value.Length)
        {
            var comma = value.IndexOf(',', searchPos);
            if (comma < 0)
            {
                break;
            }

            var nextStart = comma + 1;
            while (nextStart < value.Length && value[nextStart] == ' ')
            {
                nextStart++;
            }

            var nextComma = value.IndexOf(',', nextStart);
            var candidateEnd = nextComma >= 0 ? nextComma : value.Length;
            if (StartsUrlHeaderEntryWithQuery(value, nextStart, candidateEnd)
                && !scanner.IsCommaInSensitiveParameter(value, comma))
            {
                sb.Append(FilterUrlQuery(value.Substring(segmentStart, comma - segmentStart), sendDefaultPii));
                sb.Append(value, comma, nextStart - comma);
                segmentStart = nextStart;
                searchPos = nextStart;
                scanner = new SegmentQueryScanner(nextStart, sendDefaultPii);
            }
            else
            {
                searchPos = comma + 1;
            }
        }

        sb.Append(FilterUrlQuery(value.Substring(segmentStart), sendDefaultPii));
        return sb.ToString();
    }

    internal static string FilterBaggageHeaderValues(StringValues values)
    {
        if (values.Count == 0)
        {
            return string.Empty;
        }

        if (values.Count == 1)
        {
            return FilterBaggageValue(values[0] ?? string.Empty);
        }

        var parts = new string[values.Count];
        for (var i = 0; i < values.Count; i++)
        {
            parts[i] = FilterBaggageValue(values[i] ?? string.Empty);
        }

        return string.Join(", ", parts);
    }

    internal static string FilterBaggageValue(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return value;
        }

        var sb = new StringBuilder(value.Length);
        var start = 0;
        while (start <= value.Length)
        {
            var comma = value.IndexOf(',', start);
            var end = comma >= 0 ? comma : value.Length;
            AppendFilteredBaggageMember(sb, value.Substring(start, end - start));

            if (comma < 0)
            {
                break;
            }

            sb.Append(',');
            start = comma + 1;
        }

        return sb.ToString();
    }

    private static void AppendFilteredBaggageMember(StringBuilder sb, string member)
    {
        var start = 0;
        while (start <= member.Length)
        {
            var semi = member.IndexOf(';', start);
            var end = semi >= 0 ? semi : member.Length;
            var segment = member.Substring(start, end - start);
            var eq = segment.IndexOf('=');
            if (eq > 0)
            {
                var rawKey = segment.Substring(0, eq);
                var decodedKey = TryUrlDecode(rawKey.Trim());
                if (IsSensitiveParameterName(decodedKey))
                {
                    sb.Append(rawKey).Append('=').Append(FilteredValue);
                }
                else
                {
                    sb.Append(segment);
                }
            }
            else
            {
                sb.Append(segment);
            }

            if (semi < 0)
            {
                break;
            }

            sb.Append(';');
            start = semi + 1;
        }
    }

    private static bool StartsUrlHeaderEntryWithQuery(string value, int start, int end)
    {
        if (start >= end)
        {
            return false;
        }

        var queryIndex = value.IndexOf('?', start, end - start);
        if (queryIndex <= start)
        {
            return false;
        }

        var prefixLength = queryIndex - start;
        if (value.IndexOfAny(UrlHeaderPrefixStopChars, start, prefixLength) >= 0)
        {
            return false;
        }

        return value[start] == '/'
            || value.IndexOf("://", start, prefixLength, StringComparison.Ordinal) >= 0;
    }

    private struct SegmentQueryScanner
    {
        private readonly bool _everyValueFiltered;
        private int _scannedPos;
        private int _queryIndex;
        private bool _inFragment;
        private int _paramStart;
        private int _paramEqIndex;
        private bool _hasCheckedKey;
        private bool _isSensitiveKey;

        // Without SendDefaultPii every query value is filtered, so a comma inside any value
        // belongs to that value.
        public SegmentQueryScanner(int start, bool sendDefaultPii)
        {
            _everyValueFiltered = !sendDefaultPii;
            _scannedPos = start;
            _queryIndex = -1;
            _inFragment = false;
            _paramStart = -1;
            _paramEqIndex = -1;
            _hasCheckedKey = false;
            _isSensitiveKey = false;
        }

        public bool IsCommaInSensitiveParameter(string value, int comma)
        {
            while (_scannedPos < comma)
            {
                var ch = value[_scannedPos];
                if (_queryIndex < 0)
                {
                    if (ch == '?')
                    {
                        _queryIndex = _scannedPos;
                        _paramStart = _scannedPos + 1;
                    }
                }
                else if (!_inFragment)
                {
                    if (ch == '#')
                    {
                        _inFragment = true;
                    }
                    else if (ch == '&' || ch == ';')
                    {
                        _paramStart = _scannedPos + 1;
                        _paramEqIndex = -1;
                        _hasCheckedKey = false;
                        _isSensitiveKey = false;
                    }
                    else if (ch == '=' && _paramEqIndex < 0)
                    {
                        _paramEqIndex = _scannedPos;
                    }
                }

                _scannedPos++;
            }

            if (_queryIndex < 0 || _inFragment || _paramEqIndex <= _paramStart)
            {
                return false;
            }

            if (!_hasCheckedKey)
            {
                var rawKey = value.Substring(_paramStart, _paramEqIndex - _paramStart);
                _isSensitiveKey = _everyValueFiltered || IsSensitiveParameterName(TryUrlDecode(rawKey), inQuery: true);
                _hasCheckedKey = true;
            }

            return _isSensitiveKey;
        }
    }

    internal static string FilterUrlQuery(string value, bool sendDefaultPii = true)
    {
        if (string.IsNullOrEmpty(value))
        {
            return value;
        }

        value = RemoveUserInfo(value);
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

        var filtered = FilterQueryString(rawQuery, sendDefaultPii) ?? string.Empty;
        var prefix = value.Substring(0, queryIndex + 1);
        var suffix = fragmentIndex >= 0 ? value.Substring(fragmentIndex) : string.Empty;
        return prefix + filtered + suffix;
    }

    /// <summary>
    /// The text with the user and password of every URL in it replaced:
    /// <c>scheme://user:pass@host</c> becomes <c>scheme://[Filtered]@host</c>. One pass.
    /// </summary>
    internal static string RemoveUserInfo(string text)
    {
        var index = text.IndexOf("://", StringComparison.Ordinal);
        if (index < 0)
        {
            return text;
        }

        StringBuilder? sb = null;
        var last = 0;
        while (index >= 0)
        {
            var start = index + 3;
            var end = start;
            var at = -1;
            while (end < text.Length && !IsAuthorityEnd(text[end]))
            {
                if (text[end] == '@')
                {
                    at = end;
                }

                end++;
            }

            if (at > start && !(at - start == FilteredValue.Length && string.CompareOrdinal(text, start, FilteredValue, 0, FilteredValue.Length) == 0))
            {
                sb ??= new StringBuilder(text.Length);
                sb.Append(text, last, start - last).Append(FilteredValue);
                last = at;
            }

            index = end < text.Length ? text.IndexOf("://", end, StringComparison.Ordinal) : -1;
        }

        if (sb is null)
        {
            return text;
        }

        sb.Append(text, last, text.Length - last);
        return sb.ToString();
    }

    private static bool HoldsAbsoluteUrl(StringValues values)
    {
        for (var i = 0; i < values.Count; i++)
        {
            if (values[i]?.IndexOf("://", StringComparison.Ordinal) >= 0)
            {
                return true;
            }
        }

        return false;
    }

    // A text value of a request body that holds a URL: the user and password and the values of
    // credential names in its query are filtered. Any other text is returned as it is.
    private static string FilterBodyText(string text) =>
        text.IndexOf("://", StringComparison.Ordinal) < 0 ? text : FilterUrlQuery(text);

    private static bool IsAuthorityEnd(char ch) =>
        ch == '/' || ch == '?' || ch == '#' || ch == '"' || ch == '\'' || ch == '<' || ch == '>' || char.IsWhiteSpace(ch);

    // Full-width Latin letters and digits ("\uFF50assword") read as their ASCII forms and are
    // accepted as such by some frameworks. This maps U+FF01..U+FF5E to U+0021..U+007E.
    private static string FoldFullWidth(string name)
    {
        var first = -1;
        for (var i = 0; i < name.Length; i++)
        {
            if (name[i] >= '\uFF01' && name[i] <= '\uFF5E')
            {
                first = i;
                break;
            }
        }

        if (first < 0)
        {
            return name;
        }

        var chars = name.ToCharArray();
        for (var i = first; i < chars.Length; i++)
        {
            if (chars[i] >= '\uFF01' && chars[i] <= '\uFF5E')
            {
                chars[i] = (char)(chars[i] - 0xFEE0);
            }
        }

        return new string(chars);
    }

    // Whether the name ends with the word as a segment of its own: after a separator
    // (signature_count) or as a capitalized part (sessionCount), not as the tail of a longer
    // word (account).
    private static bool EndsWithSegment(string name, string word)
    {
        var start = name.Length - word.Length;
        if (start <= 0 || !name.EndsWith(word, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return !char.IsLetterOrDigit(name[start - 1])
            || (char.IsUpper(name[start]) && char.IsLower(name[start - 1]));
    }

    private static bool IsCodeParameterName(string name) =>
        name.Equals("code", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".code", StringComparison.OrdinalIgnoreCase);

    private static bool ContainsAny(string text, string[] substrings)
    {
        for (var i = 0; i < substrings.Length; i++)
        {
            if (text.IndexOf(substrings[i], StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsClientPrincipalBlobHeader(string name) =>
        name.IndexOf("client-principal", StringComparison.OrdinalIgnoreCase) >= 0
        && name.IndexOf("-name", StringComparison.OrdinalIgnoreCase) < 0
        && name.IndexOf("-id", StringComparison.OrdinalIgnoreCase) < 0;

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
                return element.GetString() is { } text ? FilterBodyText(text) : null;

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
                map[entry.Key] = entry.Value[0] is { } single ? FilterBodyText(single) : null;
            }
            else
            {
                map[entry.Key] = entry.Value.Select(v => v is null ? null : FilterBodyText(v)).ToArray();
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

        var value = IsSensitiveParameterName(name!) ? FilteredValue : FilterBodyText(body);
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

    private static bool HasSensitiveSegment(
        string text,
        HashSet<string> segments,
        bool checkSensitiveCodePrefix = false)
    {
        var start = -1;
        string? beforePreviousSegment = null;
        string? previousSegment = null;
        string? lastSegment = null;

        for (var i = 0; i <= text.Length; i++)
        {
            var atEnd = i == text.Length;
            var ch = atEnd ? '\0' : text[i];
            var isAlnum = !atEnd && char.IsLetterOrDigit(ch);

            if (!isAlnum)
            {
                if (start >= 0)
                {
                    var segment = text.Substring(start, i - start);
                    if (segments.Contains(segment))
                    {
                        return true;
                    }

                    beforePreviousSegment = previousSegment;
                    previousSegment = lastSegment;
                    lastSegment = segment;
                    start = -1;
                }

                continue;
            }

            if (start < 0)
            {
                start = i;
                continue;
            }

            var isCamelBoundary = char.IsUpper(ch)
                && (char.IsLower(text[i - 1])
                    || (char.IsUpper(text[i - 1]) && i + 1 < text.Length && char.IsLower(text[i + 1])));
            if (isCamelBoundary)
            {
                var segment = text.Substring(start, i - start);
                if (segments.Contains(segment))
                {
                    return true;
                }

                beforePreviousSegment = previousSegment;
                previousSegment = lastSegment;
                lastSegment = segment;
                start = i;
            }
        }

        if (!checkSensitiveCodePrefix
            || previousSegment is null
            || !string.Equals(lastSegment, "code", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return SensitiveCodePrefixes.Contains(previousSegment)
            || (beforePreviousSegment is not null
                && SensitiveCodePrefixes.Contains(beforePreviousSegment + previousSegment));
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
