using System.Diagnostics;

namespace Monitorio.Tests;

public class PersonalDataMaskerTests
{
    public static TheoryData<string, string> Masked => new()
    {
        { "order for bob.smith+tag@example.co.uk failed", "order for [Filtered] failed" },
        { "mail to Bob@Example.COM.", "mail to [Filtered]." },
        { "from 203.0.113.9 to 10.0.0.1:8080", "from [Filtered] to [Filtered]:8080" },
        { "accepted: 120.0.0.0", "accepted: [Filtered]" },
        { "peer 2001:db8::8a2e:370:7334 left", "peer [Filtered] left" },
        { "link fe80::1 up", "link [Filtered] up" },
        { "bound to [::1]:5000", "bound to [[Filtered]]:5000" },
        { "full 2001:0db8:85a3:0000:0000:8a2e:0370:7334", "full [Filtered]" },
        { "mapped ::ffff:192.0.2.1", "mapped ::ffff:[Filtered]" },
        { "a@b.io,c@d.io", "[Filtered],[Filtered]" },
        { "user bob@example.com from 198.51.100.7", "user [Filtered] from [Filtered]" },
    };

    public static TheoryData<string> NotMasked => new()
    {
        "",
        "at 12:34:56 the job ran",
        "2026-12-10T12:34:56.789Z",
        "Foo::Bar failed in ActiveRecord::Base and Dead::Beef",
        "version 1.2.3 and 1.2.3.4.5",
        "user@ and @host alone",
        "bob@localhost",
        "MAC 00:1A:2B:3C:4D:5E",
        "a:b and dead:beef",
        "256.1.1.1 is not an address",
        "std::vector<int> and C::D",
        "guid 3f2504e0-4f89-11d3-9a0c-0305e82c3301",
        "[Filtered] stays",
    };

    [Theory]
    [MemberData(nameof(Masked))]
    public void Email_and_IP_addresses_are_masked(string text, string expected)
    {
        Assert.Equal(expected, PersonalDataMasker.Mask(text));
        Assert.Equal(expected, PersonalDataMasker.Mask(expected));
    }

    [Theory]
    [MemberData(nameof(NotMasked))]
    public void Times_code_names_versions_and_partial_addresses_are_left_as_they_are(string text)
    {
        Assert.Same(text, PersonalDataMasker.Mask(text));
    }

    public static TheoryData<string> HostileShapes => new()
    {
        "@",
        "a@",
        "a.@",
        "@a.",
        "a@b.",
        "1.",
        "1.1.1.1.",
        ":",
        "::",
        "a:",
        "1:",
        "f",
        "a.b",
        " ",
    };

    // Each scan reads the text once: 100 KB take a few milliseconds. A scan that went back over
    // the text for every '@' or ':' would need seconds.
    [Theory]
    [MemberData(nameof(HostileShapes))]
    public void Hostile_text_of_100_KB_is_masked_in_linear_time(string unit)
    {
        const int Size = 100_000;
        var repeated = string.Concat(Enumerable.Repeat(unit, (Size / unit.Length) + 1)).Substring(0, Size);
        PersonalDataMasker.Mask("warm up bob@example.com 10.0.0.1 fe80::1");

        foreach (var input in new[] { repeated, "a" + repeated + "@b.io", repeated + "@" + repeated, "1" + repeated })
        {
            var watch = Stopwatch.StartNew();
            PersonalDataMasker.Mask(input);
            watch.Stop();
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), $"{watch.Elapsed.TotalMilliseconds:0} ms for {input.Substring(0, 20)}...");
        }
    }
}
