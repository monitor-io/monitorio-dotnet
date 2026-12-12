using System;
using System.Text;

namespace Monitorio;

/// <summary>
/// Filters the absolute URLs in a text, for example the request line an <c>HttpClient</c> logs:
/// the user and password are replaced with <c>[Filtered]</c>, the fragment is removed, and of
/// the query only the names are kept when personal data may not be sent. When it may, the
/// values of credential names are filtered and a value that is itself a URL is filtered the same
/// way. Every URL is read once from left to right, so the time is linear in the length of the
/// text.
/// </summary>
internal static class UrlFilter
{
    private const string Filtered = SensitiveNames.Filtered;
    private const int MaxNesting = 3;

    /// <summary>
    /// The text with every absolute URL filtered. <paramref name="sendDefaultPii"/> is
    /// <see cref="MonitorioOptions.SendDefaultPii"/>: off, every query value is filtered and the
    /// names stay; on, only the values of credential names are.
    /// </summary>
    public static string FilterText(string text, bool sendDefaultPii) => FilterText(text, sendDefaultPii, 0);

    private static string FilterText(string text, bool sendDefaultPii, int depth)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        var index = text.IndexOf("://", StringComparison.Ordinal);
        if (index < 0)
        {
            return text;
        }

        StringBuilder? sb = null;
        var last = 0;
        while (index >= 0)
        {
            var start = index;
            while (start > last && IsSchemeChar(text[start - 1]))
            {
                start--;
            }

            var end = index + 3;
            while (end < text.Length && !IsUrlEnd(text[end]))
            {
                end++;
            }

            if (start < index && end > index + 3)
            {
                var url = text.Substring(start, end - start);
                var filtered = FilterUrl(url, sendDefaultPii, depth);
                if (!ReferenceEquals(filtered, url))
                {
                    sb ??= new StringBuilder(text.Length);
                    sb.Append(text, last, start - last).Append(filtered);
                    last = end;
                }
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

    // One URL, from its scheme to its end: scheme://[userinfo@]host[/path][?query][#fragment].
    private static string FilterUrl(string url, bool sendDefaultPii, int depth)
    {
        var authorityStart = url.IndexOf("://", StringComparison.Ordinal) + 3;
        var authorityEnd = authorityStart;
        var at = -1;
        while (authorityEnd < url.Length && url[authorityEnd] != '/' && url[authorityEnd] != '?' && url[authorityEnd] != '#')
        {
            if (url[authorityEnd] == '@')
            {
                at = authorityEnd;
            }

            authorityEnd++;
        }

        var fragment = url.IndexOf('#', authorityEnd);
        var queryStart = url.IndexOf('?', authorityEnd);
        if (fragment >= 0 && queryStart > fragment)
        {
            queryStart = -1;
        }

        var hasUserInfo = at >= 0 && !(at - authorityStart == Filtered.Length && string.CompareOrdinal(url, authorityStart, Filtered, 0, Filtered.Length) == 0);
        var pathEnd = queryStart >= 0 ? queryStart : fragment >= 0 ? fragment : url.Length;
        var queryEnd = fragment >= 0 ? fragment : url.Length;
        var query = queryStart >= 0 ? url.Substring(queryStart + 1, queryEnd - queryStart - 1) : null;
        var filteredQuery = query is null ? null : FilterQuery(query, sendDefaultPii, depth);
        if (!hasUserInfo && fragment < 0 && ReferenceEquals(filteredQuery, query))
        {
            return url;
        }

        var sb = new StringBuilder(url.Length);
        if (hasUserInfo)
        {
            sb.Append(url, 0, authorityStart).Append(Filtered).Append(url, at, pathEnd - at);
        }
        else
        {
            sb.Append(url, 0, pathEnd);
        }

        if (filteredQuery is not null)
        {
            sb.Append('?').Append(filteredQuery);
        }

        return sb.ToString();
    }

    /// <summary>
    /// A query string without its <c>?</c>, filtered: off, every value is replaced and the names
    /// stay (<c>a=[Filtered]&amp;flag</c>); on, the values of credential names are replaced and
    /// a value that is a URL is filtered as a URL.
    /// </summary>
    public static string FilterQuery(string query, bool sendDefaultPii) => FilterQuery(query, sendDefaultPii, 0);

    private static string FilterQuery(string query, bool sendDefaultPii, int depth)
    {
        StringBuilder? sb = null;
        var position = 0;
        while (true)
        {
            var next = query.IndexOf('&', position);
            var partEnd = next < 0 ? query.Length : next;
            var equals = query.IndexOf('=', position, partEnd - position);
            string? replacement = null;
            if (equals >= 0 && equals + 1 < partEnd)
            {
                var value = query.Substring(equals + 1, partEnd - equals - 1);
                var filtered = FilterValue(query.Substring(position, equals - position), value, sendDefaultPii, depth);
                if (!ReferenceEquals(filtered, value))
                {
                    replacement = filtered;
                }
            }

            if (replacement is not null)
            {
                sb ??= new StringBuilder(query.Length).Append(query, 0, position);
                sb.Append(query, position, equals + 1 - position).Append(replacement);
            }
            else
            {
                sb?.Append(query, position, partEnd - position);
            }

            if (next < 0)
            {
                break;
            }

            sb?.Append('&');
            position = next + 1;
        }

        return sb?.ToString() ?? query;
    }

    private static string FilterValue(string name, string value, bool sendDefaultPii, int depth)
    {
        if (value == Filtered)
        {
            return value;
        }

        if (!sendDefaultPii || SensitiveNames.IsSensitiveRequestParameter(Decode(name), inQuery: true))
        {
            return Filtered;
        }

        if (depth >= MaxNesting)
        {
            return value;
        }

        // A value that is a URL (next=https%3A%2F%2Fuser%3Apass%40host%2F%3Ftoken%3D...).
        var decoded = Decode(value);
        if (decoded.IndexOf("://", StringComparison.Ordinal) < 0)
        {
            return value;
        }

        var filtered = FilterText(decoded, sendDefaultPii, depth + 1);
        return ReferenceEquals(filtered, decoded) ? value : Uri.EscapeDataString(filtered);
    }

    private static string Decode(string text)
    {
        if (text.IndexOf('%') < 0 && text.IndexOf('+') < 0)
        {
            return text;
        }

        try
        {
            return Uri.UnescapeDataString(text.Replace('+', ' '));
        }
        catch (Exception)
        {
            return text;
        }
    }

    private static bool IsSchemeChar(char ch) =>
        (ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z') || (ch >= '0' && ch <= '9') || ch == '+' || ch == '.' || ch == '-';

    private static bool IsUrlEnd(char ch) =>
        char.IsWhiteSpace(ch) || ch == '"' || ch == '\'' || ch == '<' || ch == '>' || ch == '`';
}
