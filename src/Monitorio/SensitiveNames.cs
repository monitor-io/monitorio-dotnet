using System;
using System.Collections.Generic;
using System.Linq;

namespace Monitorio;

/// <summary>
/// The names whose values are credentials or payment data: keys of a query string, of a request
/// body, of <see cref="Exception.Data"/>, of a structured log entry, and the <c>name=value</c>
/// pairs found in free text. One list for the whole SDK, so that a name filtered in one place is
/// filtered in every place.
/// </summary>
internal static class SensitiveNames
{
    /// <summary>What a filtered value is replaced with.</summary>
    public const string Filtered = "[Filtered]";

    // Matched anywhere in a name. Only words that do not occur inside everyday words belong here;
    // a word that does ("sso" in "lesson", "ssn" in "className", "key" in "monkey") is matched
    // as a whole segment instead, see Segments.
    private static readonly string[] Substrings =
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

    private static readonly HashSet<string> Segments = new(StringComparer.OrdinalIgnoreCase)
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

    // Outside a request "key" alone names a cache key, a sort key or a dictionary key. There it is
    // a credential only on its own or after a word that says what it unlocks (api_key, x-api-key,
    // private_key), see IsKeyName.
    private static readonly HashSet<string> NameSegments = new(
        Segments.Where(segment => !segment.Equals("key", StringComparison.OrdinalIgnoreCase)
            && !segment.Equals("keys", StringComparison.OrdinalIgnoreCase)),
        StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> KeyQualifiers = new(StringComparer.OrdinalIgnoreCase)
    {
        "api",
        "access",
        "private",
        "secret",
        "auth",
        "client",
        "signing",
        "encryption",
        "master",
        "license",
        "shared",
        "session",
        "recovery",
        "consumer",
        "hmac",
        "ssh",
        "pass",
        "app",
        "subscription",
        "ingest",
    };

    // OAuth parameters with everyday names. They are credentials in a URL (the state value
    // protects the redirect, "refresh" carries a refresh token), and ordinary fields elsewhere.
    private static readonly HashSet<string> QueryOnlyNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "state",
        "refresh",
    };

    // What makes a name that ends in "code" a one-time code: verification_code, otpCode.
    private static readonly HashSet<string> CodePrefixes = new(StringComparer.OrdinalIgnoreCase)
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

    /// <summary>
    /// Whether the value stored under <paramref name="name"/> is a credential: a key of
    /// <see cref="Exception.Data"/>, a property of a structured log entry, a name in free text.
    /// A bare <c>code</c> is not: outside a request it is an error or status code.
    /// </summary>
    public static bool IsSensitive(string? name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return false;
        }

        var folded = FoldFullWidth(name!);
        if (EndsWithSegment(folded, "count"))
        {
            return false;
        }

        return ContainsAny(folded, Substrings)
            || HasSegment(folded, NameSegments, checkCodePrefix: true)
            || IsKeyName(folded);
    }

    /// <summary>
    /// Whether <paramref name="name"/> is a credential as a key of a request: a query-string key,
    /// a body field, a baggage key or a header name. In a request a bare <c>code</c> is a one-time
    /// or authorization code.
    /// </summary>
    /// <param name="name">The decoded name.</param>
    /// <param name="inQuery">
    /// Whether the name is a key of a URL query. A few names are credentials only there
    /// (<c>state</c>, <c>refresh</c>).
    /// </param>
    public static bool IsSensitiveRequestParameter(string? name, bool inQuery = false)
    {
        if (string.IsNullOrEmpty(name))
        {
            return false;
        }

        var folded = FoldFullWidth(name!);
        if (inQuery && QueryOnlyNames.Contains(folded))
        {
            return true;
        }

        if (EndsWithSegment(folded, "count"))
        {
            // sessionCount, signature_count: a count is a number, whatever it counts.
            return false;
        }

        return IsCodeName(folded) || IsCredentialName(folded);
    }

    /// <summary>
    /// Whether one of the words of <paramref name="text"/> is in <paramref name="segments"/>.
    /// Words are split at every character that is not a letter or a digit and at camel-case
    /// boundaries (<c>apiKey</c>, <c>AWSSecret</c>).
    /// </summary>
    public static bool HasSegment(string text, HashSet<string> segments, bool checkCodePrefix = false)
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

        if (!checkCodePrefix
            || previousSegment is null
            || !string.Equals(lastSegment, "code", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return CodePrefixes.Contains(previousSegment)
            || (beforePreviousSegment is not null
                && CodePrefixes.Contains(beforePreviousSegment + previousSegment));
    }

    // "key" or "keys" as the whole name, or as the last word after a word of KeyQualifiers.
    private static bool IsKeyName(string name)
    {
        var words = Words(name);
        if (words.Count == 0)
        {
            return false;
        }

        var last = words[words.Count - 1];
        if (!last.Equals("key", StringComparison.OrdinalIgnoreCase) && !last.Equals("keys", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return words.Count == 1 || KeyQualifiers.Contains(words[words.Count - 2]);
    }

    // The words of a name, split as HasSegment splits them.
    private static List<string> Words(string text)
    {
        var words = new List<string>();
        var start = -1;
        for (var i = 0; i <= text.Length; i++)
        {
            var isAlnum = i < text.Length && char.IsLetterOrDigit(text[i]);
            if (!isAlnum)
            {
                if (start >= 0)
                {
                    words.Add(text.Substring(start, i - start));
                    start = -1;
                }

                continue;
            }

            if (start < 0)
            {
                start = i;
                continue;
            }

            var ch = text[i];
            if (char.IsUpper(ch)
                && (char.IsLower(text[i - 1])
                    || (char.IsUpper(text[i - 1]) && i + 1 < text.Length && char.IsLower(text[i + 1]))))
            {
                words.Add(text.Substring(start, i - start));
                start = i;
            }
        }

        return words;
    }

    private static bool IsCredentialName(string folded) =>
        ContainsAny(folded, Substrings) || HasSegment(folded, Segments, checkCodePrefix: true);

    private static bool IsCodeName(string name) =>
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

    // Full-width Latin letters and digits ("ｐassword") read as their ASCII forms and are
    // accepted as such by some frameworks. This maps U+FF01..U+FF5E to U+0021..U+007E.
    private static string FoldFullWidth(string name)
    {
        var first = -1;
        for (var i = 0; i < name.Length; i++)
        {
            if (name[i] >= '！' && name[i] <= '～')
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
            if (chars[i] >= '！' && chars[i] <= '～')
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
}
