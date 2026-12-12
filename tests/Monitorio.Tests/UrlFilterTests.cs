using System.Diagnostics;

namespace Monitorio.Tests;

public class UrlFilterTests
{
    public static TheoryData<string, string> WithoutPii => new()
    {
        { "Sending HTTP request GET http://127.0.0.1:5000/outbound/x?token=t-1&q=1", "Sending HTTP request GET http://127.0.0.1:5000/outbound/x?token=[Filtered]&q=[Filtered]" },
        { "GET https://bob:pw@api.example/v1/orders failed", "GET https://[Filtered]@api.example/v1/orders failed" },
        { "https://api.example/cb?email=bob%40example.com&flag&empty=#access_token=abc", "https://api.example/cb?email=[Filtered]&flag&empty=" },
        { "a https://x.example/?a=1 and http://y.example/p?b=2.", "a https://x.example/?a=[Filtered] and http://y.example/p?b=[Filtered]" },
        { "/outbound/path?* (.NET 10 removes the query) http://h.example/p?*", "/outbound/path?* (.NET 10 removes the query) http://h.example/p?*" },
        { "\"https://h.example/?q=1\"", "\"https://h.example/?q=[Filtered]\"" },
    };

    public static TheoryData<string, string> WithPii => new()
    {
        { "GET http://127.0.0.1:5000/outbound/x?token=t-1&q=1", "GET http://127.0.0.1:5000/outbound/x?token=[Filtered]&q=1" },
        { "https://bob:pw@api.example/v1?code=123&page=2#frag", "https://[Filtered]@api.example/v1?code=[Filtered]&page=2" },
        { "https://a.example/login?next=https%3A%2F%2Fnx%3Apw-1%40b.example%2Fx%3Ftoken%3Dt-2%26page%3D3", "https://a.example/login?next=https%3A%2F%2F%5BFiltered%5D%40b.example%2Fx%3Ftoken%3D%5BFiltered%5D%26page%3D3" },
        { "https://a.example/?email=bob%40example.com&state=s-1", "https://a.example/?email=bob%40example.com&state=[Filtered]" },
    };

    public static TheoryData<string> Untouched => new()
    {
        "",
        "no URL here, token=abc stays for the text scrubber",
        "https://api.example/v1/orders/42",
        "see https://api.example/v1?flag and ftp://files.example/a",
        "a :// b",
        "https://[Filtered]@api.example/?q=[Filtered]",
    };

    [Theory]
    [MemberData(nameof(WithoutPii))]
    public void Without_personal_data_every_query_value_is_filtered(string text, string expected)
    {
        Assert.Equal(expected, UrlFilter.FilterText(text, sendDefaultPii: false));
        Assert.Equal(expected, UrlFilter.FilterText(expected, sendDefaultPii: false));
    }

    [Theory]
    [MemberData(nameof(WithPii))]
    public void With_personal_data_credential_values_and_nested_URLs_are_filtered(string text, string expected)
    {
        Assert.Equal(expected, UrlFilter.FilterText(text, sendDefaultPii: true));
        Assert.Equal(expected, UrlFilter.FilterText(expected, sendDefaultPii: true));
    }

    [Theory]
    [MemberData(nameof(Untouched))]
    public void Text_without_anything_to_filter_is_returned_as_it_is(string text)
    {
        Assert.Same(text, UrlFilter.FilterText(text, sendDefaultPii: false));
        Assert.Same(text, UrlFilter.FilterText(text, sendDefaultPii: true));
    }

    [Fact]
    public void A_query_string_on_its_own_keeps_its_names()
    {
        Assert.Equal("a=[Filtered]&b&c=", UrlFilter.FilterQuery("a=1&b&c=", sendDefaultPii: false));
        Assert.Equal("password=[Filtered]&page=2", UrlFilter.FilterQuery("password=x&page=2", sendDefaultPii: true));
    }

    public static TheoryData<string> HostileShapes => new()
    {
        "://",
        "a://",
        "a://b?",
        "a://b?c=d&",
        "a://@@@",
        "?&=",
        "a://b?n=https%3A%2F%2F",
        "a",
        "x://y?z=a://b?c=a://d",
    };

    // One pass per URL: 100 KB take a few milliseconds. A filter that went back over the text
    // for each URL would need seconds.
    [Theory]
    [MemberData(nameof(HostileShapes))]
    public void Hostile_text_of_100_KB_is_filtered_in_linear_time(string unit)
    {
        const int Size = 100_000;
        var repeated = string.Concat(Enumerable.Repeat(unit, (Size / unit.Length) + 1)).Substring(0, Size);
        UrlFilter.FilterText("warm up https://a:b@c/?d=e", sendDefaultPii: true);

        foreach (var input in new[] { repeated, "https://h/?q=" + repeated, "https://" + repeated, repeated + "://h/?q=1" })
        {
            foreach (var pii in new[] { false, true })
            {
                var watch = Stopwatch.StartNew();
                UrlFilter.FilterText(input, pii);
                watch.Stop();
                Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), $"{watch.Elapsed.TotalMilliseconds:0} ms for {input.Substring(0, 20)}...");
            }
        }
    }
}
