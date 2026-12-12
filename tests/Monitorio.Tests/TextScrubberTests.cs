using System.Diagnostics;

namespace Monitorio.Tests;

public class TextScrubberTests
{
    public static TheoryData<string, string> Samples => new()
    {
        // The user and password of a URL.
        { "GET https://alice:s3cret@db.example.com/x failed", "GET https://[Filtered]@db.example.com/x failed" },
        { "clone of ssh://git@github.com/acme/app failed", "clone of ssh://[Filtered]@github.com/acme/app failed" },
        { "postgres://app:p%40ss@10.0.0.5:5432/main", "postgres://[Filtered]@10.0.0.5:5432/main" },

        // The token after Bearer or Basic.
        { "sent Bearer abc.def-ghi_123 to the API", "sent Bearer [Filtered] to the API" },
        { "header was BASIC dXNlcjpwYXNz, rejected", "header was BASIC [Filtered], rejected" },
        { "Authorization: Bearer abc.def", "Authorization: [Filtered]" },
        { "Authorization: Digest username=\"bob\", nonce=\"abc\"\nnext line", "Authorization: [Filtered]\nnext line" },

        // name=value and name: value with a sensitive name.
        { "login failed: password=hunter2 user=bob", "login failed: password=[Filtered] user=bob" },
        { "api_key: abc123, retrying", "api_key: [Filtered], retrying" },
        { "{\"token\": \"abc\", \"id\": 5}", "{\"token\": \"[Filtered]\", \"id\": 5}" },
        { "secret='a b c' next", "secret='[Filtered]' next" },
        { "GET /x?access_token=abc&page=2 returned 500", "GET /x?access_token=[Filtered]&page=2 returned 500" },
        { "redirect=https://example.com/cb?client_secret=xyz#top", "redirect=https://example.com/cb?client_secret=[Filtered]#top" },
        { "otp=123456 was wrong", "otp=[Filtered] was wrong" },
        { "pin: 1234", "pin: [Filtered]" },
        { "verification_code = 998877", "verification_code = [Filtered]" },
        { "Password\t=\thunter2", "Password\t=\t[Filtered]" },
        { "pass%77ord=hunter2", "pass%77ord=[Filtered]" },
        { "password=\"cut in the middle\nnext line", "password=\"[Filtered]\nnext line" },
        { "password=\"cut\nnext line says \"hi\"", "password=\"[Filtered]\nnext line says \"hi\"" },
    };

    public static TheoryData<string> Untouched => new()
    {
        "",
        "plain text without any secret",
        "see https://example.com/a?b=1 or https://example.com:8443/c",
        "mail bob@example.com from 10.0.0.1 and fe80::1",
        "exit code=3, status code: 404",
        "at 12:34:56 Foo::Bar failed in ActiveRecord::Base",
        "page=2&sort=name",
        "password=",
        "password: ",
        "the password was wrong",
        "Bearertoken abc and rubberbasic x",
        "token=[Filtered] and Bearer [Filtered] at https://[Filtered]@host/",
    };

    [Theory]
    [MemberData(nameof(Samples))]
    public void The_three_shapes_are_replaced(string text, string expected)
    {
        Assert.Equal(expected, TextScrubber.Scrub(text));
    }

    [Theory]
    [MemberData(nameof(Samples))]
    public void Scrubbing_twice_changes_nothing_more(string text, string expected)
    {
        Assert.Equal(expected, TextScrubber.Scrub(TextScrubber.Scrub(text)));
    }

    [Theory]
    [MemberData(nameof(Untouched))]
    public void Other_text_is_left_as_it_is(string text)
    {
        Assert.Same(text, TextScrubber.Scrub(text));
    }

    [Fact]
    public void A_URL_cut_before_its_host_is_filtered_only_when_the_text_was_cut()
    {
        Assert.Equal("failed at https://[Filtered]", TextScrubber.Scrub("failed at https://alice:s3cr", truncated: true));
        Assert.Equal("failed at https://db.internal:5432", TextScrubber.Scrub("failed at https://db.internal:5432"));
        Assert.Equal("failed at https://db.internal/x", TextScrubber.Scrub("failed at https://db.internal/x", truncated: true));
    }

    [Fact]
    public void Text_longer_than_the_input_limit_is_cut_first()
    {
        var text = new string('a', TextScrubber.MaxInputLength - 4) + " password=hunter2";

        var scrubbed = TextScrubber.Scrub(text);

        Assert.Equal(TextScrubber.MaxInputLength, scrubbed.Length);
        Assert.DoesNotContain("hunter2", scrubbed);
    }

    [Fact]
    public void Redact_replaces_a_known_secret_and_its_URL_encoded_form()
    {
        Assert.Equal(
            "GET https://ingest.monitor.io/p/[Filtered]/nightly?state=run",
            TextScrubber.Redact("GET https://ingest.monitor.io/p/0123456789abcdef/nightly?state=run", "0123456789abcdef"));
        Assert.Equal("/p/[Filtered]/job", TextScrubber.Redact("/p/key%2Fwith%20space/job", "key/with space"));
        Assert.Equal("a short key stays", TextScrubber.Redact("a short key stays", "short"));
        Assert.Equal("nothing to do", TextScrubber.Redact("nothing to do", null));
    }

    public static TheoryData<string> HostileShapes => new()
    {
        "://",
        "a://b:c",
        "a@",
        "://a@",
        "bearer ",
        "Basic\t",
        "b",
        "password=",
        "password='",
        "password=\"",
        "password=\"\n",
        "token: ",
        "token:\t\t\t\t",
        "=",
        ":",
        "%41=",
        "a=b&",
        "'key'=",
        "\"",
        "'",
        " ",
        "authorization: x ",
        "authorization:",
        "p",
    };

    // Each scan is one pass, so 100 KB takes well under a millisecond per kilobyte. A scan that
    // went back over the text for every match would need minutes for the same input.
    [Theory]
    [MemberData(nameof(HostileShapes))]
    public void Hostile_text_of_100_KB_is_scrubbed_in_linear_time(string unit)
    {
        const int Size = 100_000;
        var repeated = string.Concat(Enumerable.Repeat(unit, (Size / unit.Length) + 1)).Substring(0, Size);
        var inputs = new[]
        {
            repeated,
            "password=\"" + repeated,
            "https://" + repeated,
            "Bearer " + repeated,
            repeated + "=x",
            new string('a', Size - unit.Length - 1) + "=" + unit,
        };
        TextScrubber.Scrub("warm up: password=x Bearer y https://a:b@c");

        foreach (var input in inputs)
        {
            var watch = Stopwatch.StartNew();
            var scrubbed = TextScrubber.Scrub(input);
            watch.Stop();

            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), $"{watch.Elapsed.TotalMilliseconds:0} ms for {input.Substring(0, 20)}...");
            Assert.True(scrubbed.Length <= input.Length * 12);
        }
    }
}
