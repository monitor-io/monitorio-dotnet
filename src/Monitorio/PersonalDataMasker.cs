using System;
using System.Text;

namespace Monitorio;

/// <summary>
/// Masks e-mail addresses and IP addresses in log text when personal data may not be sent:
/// each becomes <c>[Filtered]</c>. An IPv4 address is four dotted numbers of up to 255. An IPv6
/// address is the full form of eight groups, or a form with <c>::</c> that has a group with a
/// digit or at least three groups (<c>fe80::1</c>, <c>::1</c>); so <c>12:34:56</c>,
/// <c>Foo::Bar</c> and <c>Dead::Beef</c> stay. Every scan reads the text once from left to right.
/// </summary>
internal static class PersonalDataMasker
{
    private const string Filtered = SensitiveNames.Filtered;

    /// <summary>The text with its e-mail and IP addresses replaced; the same instance when it has none.</summary>
    public static string Mask(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        return MaskIpAddresses(MaskEmails(text));
    }

    private static string MaskEmails(string text)
    {
        var at = text.IndexOf('@');
        if (at < 0)
        {
            return text;
        }

        StringBuilder? sb = null;
        var last = 0;
        var previousAt = -1;
        while (at >= 0)
        {
            // The local part, back to the previous '@' at most, so no character is read twice.
            var start = at;
            while (start > last && start - 1 > previousAt && IsLocalChar(text[start - 1]))
            {
                start--;
            }

            while (start < at && text[start] == '.')
            {
                start++;
            }

            var end = at + 1;
            while (end < text.Length && IsDomainChar(text[end]))
            {
                end++;
            }

            // A dot that ends a sentence is not part of the domain.
            while (end > at + 1 && text[end - 1] == '.')
            {
                end--;
            }

            var lastDot = end > at + 1 ? text.LastIndexOf('.', end - 1, end - at - 1) : -1;

            if (start < at && lastDot > at + 1 && IsTopLevelDomain(text, lastDot + 1, end) && text[at + 1] != '-' && text[at + 1] != '.')
            {
                sb ??= new StringBuilder(text.Length);
                sb.Append(text, last, start - last).Append(Filtered);
                last = end;
            }

            previousAt = at;
            at = end < text.Length ? text.IndexOf('@', Math.Max(end, at + 1)) : -1;
        }

        if (sb is null)
        {
            return text;
        }

        sb.Append(text, last, text.Length - last);
        return sb.ToString();
    }

    private static string MaskIpAddresses(string text)
    {
        StringBuilder? sb = null;
        var last = 0;
        var i = 0;
        while (i < text.Length)
        {
            var ch = text[i];
            var atStart = i == 0 || (!IsWordChar(text[i - 1]) && text[i - 1] != ':' && text[i - 1] != '.');

            // An IPv4 address may follow a colon: ::ffff:192.0.2.1, host:10.0.0.1.
            if ((atStart || text[i - 1] == ':') && IsDigit(ch))
            {
                var end = i;
                while (end < text.Length && (IsDigit(text[end]) || text[end] == '.'))
                {
                    end++;
                }

                var runEnd = end;
                while (runEnd > i && text[runEnd - 1] == '.')
                {
                    runEnd--;
                }

                if ((end == text.Length || !IsWordChar(text[end])) && IsIPv4(text, i, runEnd))
                {
                    sb ??= new StringBuilder(text.Length);
                    sb.Append(text, last, i - last).Append(Filtered);
                    last = runEnd;
                    i = runEnd;
                    continue;
                }
            }

            if (atStart && (IsHex(ch) || ch == ':'))
            {
                var end = i;
                while (end < text.Length && (IsHex(text[end]) || text[end] == ':'))
                {
                    end++;
                }

                if ((end == text.Length || (!IsWordChar(text[end]) && text[end] != '.')) && IsIPv6(text, i, end))
                {
                    sb ??= new StringBuilder(text.Length);
                    sb.Append(text, last, i - last).Append(Filtered);
                    last = end;
                    i = end;
                    continue;
                }
            }

            // Skip the rest of a word, so that nothing inside it is taken for an address.
            if (IsWordChar(ch))
            {
                while (i < text.Length && IsWordChar(text[i]))
                {
                    i++;
                }

                continue;
            }

            i++;
        }

        if (sb is null)
        {
            return text;
        }

        sb.Append(text, last, text.Length - last);
        return sb.ToString();
    }

    // Four numbers of one to three digits, each at most 255, separated by single dots.
    private static bool IsIPv4(string text, int start, int end)
    {
        var groups = 0;
        var value = 0;
        var digits = 0;
        for (var i = start; i <= end; i++)
        {
            if (i == end || text[i] == '.')
            {
                if (digits == 0 || value > 255)
                {
                    return false;
                }

                groups++;
                value = 0;
                digits = 0;
                continue;
            }

            if (++digits > 3)
            {
                return false;
            }

            value = (value * 10) + (text[i] - '0');
        }

        return groups == 4;
    }

    // Eight groups of one to four hex digits, or groups around one "::" that hold a digit or
    // number at least three.
    private static bool IsIPv6(string text, int start, int end)
    {
        var doubleColon = -1;
        var groups = 0;
        var groupLength = 0;
        var hasDigit = false;
        for (var i = start; i < end; i++)
        {
            if (text[i] != ':')
            {
                if (++groupLength > 4)
                {
                    return false;
                }

                hasDigit |= IsDigit(text[i]);
                continue;
            }

            if (groupLength > 0)
            {
                groups++;
                groupLength = 0;
            }

            if (i + 1 < end && text[i + 1] == ':')
            {
                if (doubleColon >= 0 || (i + 2 < end && text[i + 2] == ':'))
                {
                    return false;
                }

                doubleColon = i;
                i++;
            }
            else if (i == start || i + 1 == end)
            {
                // A single colon at either end.
                return false;
            }
        }

        if (groupLength > 0)
        {
            groups++;
        }

        return doubleColon < 0
            ? groups == 8
            : groups <= 7 && groups > 0 && (hasDigit || groups >= 3);
    }

    private static bool IsTopLevelDomain(string text, int start, int end)
    {
        if (end - start < 2)
        {
            return false;
        }

        for (var i = start; i < end; i++)
        {
            if (!char.IsLetter(text[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsLocalChar(char ch) =>
        (ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z') || IsDigit(ch)
        || ch == '.' || ch == '_' || ch == '%' || ch == '+' || ch == '-';

    private static bool IsDomainChar(char ch) =>
        (ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z') || IsDigit(ch) || ch == '-' || ch == '.';

    private static bool IsDigit(char ch) => ch >= '0' && ch <= '9';

    private static bool IsHex(char ch) => IsDigit(ch) || (ch >= 'a' && ch <= 'f') || (ch >= 'A' && ch <= 'F');

    private static bool IsWordChar(char ch) => char.IsLetterOrDigit(ch) || ch == '_';
}
