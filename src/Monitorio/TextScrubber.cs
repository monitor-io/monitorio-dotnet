using System;
using System.Text;

namespace Monitorio;

/// <summary>
/// Removes secrets from free text before it leaves the machine: exception messages, captured
/// messages, breadcrumb messages and the message of a job ping. Three shapes are replaced with
/// <c>[Filtered]</c>: the token after <c>Bearer</c> or <c>Basic</c>, the user and password of a
/// URL (<c>scheme://user:password@host</c>), and the value of <c>name=value</c> or
/// <c>name: value</c> when the name is one of <see cref="SensitiveNames"/>. E-mail and IP
/// addresses are not touched. Every scan reads the text once from left to right, so the time is
/// linear in its length whatever the text holds.
/// </summary>
internal static class TextScrubber
{
    /// <summary>Longer text is cut to this length before it is scanned.</summary>
    public const int MaxInputLength = 100_000;

    private const string Filtered = SensitiveNames.Filtered;
    private const int MinSecretLength = 8;

    /// <summary>
    /// The text with the three shapes replaced. <paramref name="truncated"/> says that the text
    /// may have been cut: a URL that runs into the end of the text and could hold a password
    /// (<c>https://user:pass</c>, the <c>@host</c> cut off) is then filtered as well.
    /// </summary>
    public static string Scrub(string text, bool truncated = false)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        if (text.Length > MaxInputLength)
        {
            text = text.Substring(0, MaxInputLength);
            truncated = true;
        }

        var result = ScrubUrlUserInfo(text, truncated);
        result = ScrubAuthSchemes(result);
        return ScrubPairs(result);
    }

    /// <summary>
    /// The text with every occurrence of <paramref name="secret"/> replaced: the API key, which
    /// is part of every ping URL. A secret shorter than 8 characters is not searched for.
    /// </summary>
    public static string Redact(string text, string? secret)
    {
        if (string.IsNullOrEmpty(text) || secret is null || secret.Length < MinSecretLength)
        {
            return text;
        }

        var result = text.IndexOf(secret, StringComparison.Ordinal) < 0 ? text : text.Replace(secret, Filtered);
        var escaped = Uri.EscapeDataString(secret);
        return escaped == secret || result.IndexOf(escaped, StringComparison.Ordinal) < 0
            ? result
            : result.Replace(escaped, Filtered);
    }

    // scheme://user:password@host becomes scheme://[Filtered]@host.
    private static string ScrubUrlUserInfo(string text, bool truncated)
    {
        var index = text.IndexOf("://", StringComparison.Ordinal);
        if (index < 0)
        {
            return text;
        }

        StringBuilder? sb = null;
        var last = 0;
        var length = text.Length;
        while (index >= 0)
        {
            var start = index + 3;
            var end = start;
            var at = -1;
            var colon = -1;
            while (end < length && !IsAuthorityEnd(text[end]))
            {
                if (text[end] == '@')
                {
                    at = end;
                }
                else if (text[end] == ':')
                {
                    colon = end;
                }

                end++;
            }

            if (at > start)
            {
                if (at - start != Filtered.Length || !IsFilteredAt(text, start))
                {
                    sb ??= new StringBuilder(length);
                    sb.Append(text, last, start - last).Append(Filtered);
                    last = at;
                }
            }
            else if (truncated && end == length && colon > start && at < 0)
            {
                // "https://user:pass" with the rest cut off cannot be told from "https://host:80".
                sb ??= new StringBuilder(length);
                sb.Append(text, last, start - last).Append(Filtered);
                last = length;
            }

            index = end < length ? text.IndexOf("://", end, StringComparison.Ordinal) : -1;
        }

        if (sb is null)
        {
            return text;
        }

        sb.Append(text, last, length - last);
        return sb.ToString();
    }

    // "Bearer <token>" and "Basic <token>", in any letter case, keep the word and lose the token.
    private static string ScrubAuthSchemes(string text)
    {
        StringBuilder? sb = null;
        var last = 0;
        var length = text.Length;
        var i = 0;
        while (i < length)
        {
            var ch = text[i];
            if ((ch != 'b' && ch != 'B') || (i > 0 && IsWordChar(text[i - 1])))
            {
                i++;
                continue;
            }

            var word = StartsWithWord(text, i, "bearer") ? 6 : StartsWithWord(text, i, "basic") ? 5 : 0;
            var valueStart = i + word;
            while (word > 0 && valueStart < length && IsBlank(text[valueStart]))
            {
                valueStart++;
            }

            if (word == 0 || valueStart == i + word)
            {
                i++;
                continue;
            }

            var valueEnd = valueStart;
            while (valueEnd < length && IsSchemeValueChar(text[valueEnd]))
            {
                valueEnd++;
            }

            if (valueEnd > valueStart && !IsFilteredAt(text, valueStart))
            {
                sb ??= new StringBuilder(length);
                sb.Append(text, last, valueStart - last).Append(Filtered);
                last = valueEnd;
            }

            i = Math.Max(valueEnd, i + 1);
        }

        if (sb is null)
        {
            return text;
        }

        sb.Append(text, last, length - last);
        return sb.ToString();
    }

    // name=value, name: value, "name": "value" and name='value' with a sensitive name lose the
    // value. Blanks around the separator are allowed; a line break is not.
    private static string ScrubPairs(string text)
    {
        if (text.IndexOf('=') < 0 && text.IndexOf(':') < 0)
        {
            return text;
        }

        StringBuilder? sb = null;
        var last = 0;
        var length = text.Length;
        var i = 0;
        while (i < length)
        {
            if (!IsNameChar(text[i]))
            {
                i++;
                continue;
            }

            var nameStart = i;
            while (i < length && IsNameChar(text[i]))
            {
                i++;
            }

            var nameEnd = i;
            var next = nameEnd;
            if (nameStart > 0 && next < length && IsQuote(text[next]) && text[nameStart - 1] == text[next])
            {
                // "name": the closing quote of a quoted name.
                next++;
            }

            while (next < length && IsBlank(text[next]))
            {
                next++;
            }

            if (next >= length || (text[next] != '=' && text[next] != ':'))
            {
                continue;
            }

            var separator = text[next];
            next++;
            while (next < length && IsBlank(text[next]))
            {
                next++;
            }

            if (next >= length || !IsSensitiveName(text.Substring(nameStart, nameEnd - nameStart)))
            {
                continue;
            }

            int valueStart;
            int valueEnd;
            int resume;
            if (IsQuote(text[next]))
            {
                // The closing quote on the same line. Without one (text that was cut, a quote in
                // the value) the value is the rest of the line. The search stops at the line end,
                // so that a line without a closing quote is read once and not once per pair.
                valueStart = next + 1;
                var quote = text[next];
                var close = valueStart;
                while (close < length && text[close] != quote && text[close] != '\n' && text[close] != '\r')
                {
                    close++;
                }

                valueEnd = close;
                resume = close < length && text[close] == quote ? close + 1 : close;
            }
            else
            {
                valueStart = next;
                valueEnd = separator == ':' && IsAuthorizationName(text, nameStart, nameEnd)
                    ? EndOfLine(text, valueStart)
                    : EndOfBareValue(text, valueStart);
                resume = valueEnd;
            }

            if (valueEnd > valueStart && !(valueEnd - valueStart == Filtered.Length && IsFilteredAt(text, valueStart)))
            {
                sb ??= new StringBuilder(length);
                sb.Append(text, last, valueStart - last).Append(Filtered);
                last = valueEnd;
            }

            i = Math.Max(i, resume);
        }

        if (sb is null)
        {
            return text;
        }

        sb.Append(text, last, length - last);
        return sb.ToString();
    }

    private static bool IsSensitiveName(string name)
    {
        if (SensitiveNames.IsSensitive(name))
        {
            return true;
        }

        if (name.IndexOf('%') < 0)
        {
            return false;
        }

        try
        {
            return SensitiveNames.IsSensitive(Uri.UnescapeDataString(name));
        }
        catch (Exception)
        {
            return false;
        }
    }

    // The value of an "Authorization:" header line is everything up to the end of the line,
    // whatever the scheme.
    private static bool IsAuthorizationName(string text, int start, int end)
    {
        const string Word = "authorization";
        return end - start >= Word.Length
            && string.Compare(text, end - Word.Length, Word, 0, Word.Length, StringComparison.OrdinalIgnoreCase) == 0;
    }

    private static int EndOfLine(string text, int start)
    {
        var end = start;
        while (end < text.Length && text[end] != '\n' && text[end] != '\r')
        {
            end++;
        }

        return end;
    }

    private static int EndOfBareValue(string text, int start)
    {
        var end = start;
        while (end < text.Length)
        {
            var ch = text[end];
            if (char.IsWhiteSpace(ch) || ch == '&' || ch == '\'' || ch == '"' || ch == '>' || ch == '#' || ch == ',' || ch == '}')
            {
                break;
            }

            end++;
        }

        return end;
    }

    private static bool StartsWithWord(string text, int index, string word) =>
        index + word.Length <= text.Length
        && string.Compare(text, index, word, 0, word.Length, StringComparison.OrdinalIgnoreCase) == 0;

    private static bool IsFilteredAt(string text, int index) =>
        string.CompareOrdinal(text, index, Filtered, 0, Filtered.Length) == 0;

    private static bool IsAuthorityEnd(char ch) =>
        ch == '/' || ch == '?' || ch == '#' || ch == '"' || ch == '\'' || ch == '<' || ch == '>' || char.IsWhiteSpace(ch);

    private static bool IsSchemeValueChar(char ch) =>
        !char.IsWhiteSpace(ch) && ch != '\'' && ch != '"' && ch != ',' && ch != ';' && ch != '}'
        && ch != ']' && ch != ')' && ch != '>' && ch != '&' && ch != '#';

    private static bool IsNameChar(char ch) =>
        char.IsLetterOrDigit(ch) || ch == '_' || ch == '.' || ch == '~' || ch == '%' || ch == '-';

    private static bool IsWordChar(char ch) => char.IsLetterOrDigit(ch) || ch == '_';

    private static bool IsQuote(char ch) => ch == '"' || ch == '\'';

    private static bool IsBlank(char ch) => ch == ' ' || ch == '\t';
}
