using System.Text.Json;

namespace Monitorio.Tests;

public class EventScrubbingTests
{
    [Fact]
    public void Secrets_in_exception_messages_are_filtered_for_every_exception_of_the_chain()
    {
        using var harness = new CaptureHarness();
        var inner = new InvalidOperationException("connect to postgres://app:hunter2@db.internal/main failed");
        var outer = new ApplicationException("call failed: token=abc123 with Bearer xyz.789", inner);

        harness.Client.CaptureException(outer);

        var ev = harness.Event();
        var values = ev.GetProperty("exception").GetProperty("values").EnumerateArray().ToList();
        Assert.Equal("connect to postgres://[Filtered]@db.internal/main failed", values[0].GetProperty("value").GetString());
        Assert.Equal("call failed: token=[Filtered] with Bearer [Filtered]", values[1].GetProperty("value").GetString());
        AssertNoneOf(ev, "hunter2", "abc123", "xyz.789");
    }

    [Fact]
    public void Secrets_in_a_captured_message_are_filtered()
    {
        using var harness = new CaptureHarness();

        harness.Client.CaptureMessage("sync failed: api_key=k-123456 at https://svc:pw@partner.example/x?page=2");

        var ev = harness.Event();
        Assert.Equal(
            "sync failed: api_key=[Filtered] at https://[Filtered]@partner.example/x?page=2",
            ev.GetProperty("message").GetProperty("formatted").GetString());
        AssertNoneOf(ev, "k-123456", "svc:pw");
    }

    [Fact]
    public void Secrets_in_breadcrumb_messages_are_filtered()
    {
        using var harness = new CaptureHarness();
        harness.Client.AddBreadcrumb("GET https://api.example/v1?access_token=tok-1&page=2", category: "http");
        harness.Client.AddBreadcrumb("login with password: hunter2");

        harness.Client.CaptureMessage("after the breadcrumbs");

        var ev = harness.Event();
        var crumbs = ev.GetProperty("breadcrumbs").GetProperty("values").EnumerateArray().ToList();
        Assert.Equal("GET https://api.example/v1?access_token=[Filtered]&page=2", crumbs[0].GetProperty("message").GetString());
        Assert.Equal("login with password: [Filtered]", crumbs[1].GetProperty("message").GetString());
        AssertNoneOf(ev, "tok-1", "hunter2");
    }

    [Fact]
    public void Text_written_by_BeforeSend_is_scrubbed_as_well()
    {
        using var harness = new CaptureHarness(o => o.BeforeSend = ev =>
        {
            ev.Message = "rewritten: secret=from-the-hook";
            return ev;
        });

        harness.Client.CaptureMessage("original");

        Assert.Equal("rewritten: secret=[Filtered]", harness.Event().GetProperty("message").GetProperty("formatted").GetString());
    }

    [Fact]
    public void Email_and_IP_addresses_in_text_the_application_sends_are_not_masked()
    {
        using var harness = new CaptureHarness();
        const string Text = "order for bob@example.com from 203.0.113.9 failed with code=E42";

        harness.Client.AddBreadcrumb(Text);
        harness.Client.CaptureException(new InvalidOperationException(Text));

        var ev = harness.Event();
        Assert.Equal(Text, ev.GetProperty("exception").GetProperty("values")[0].GetProperty("value").GetString());
        Assert.Equal(Text, ev.GetProperty("breadcrumbs").GetProperty("values")[0].GetProperty("message").GetString());
    }

    [Fact]
    public void A_URL_password_cut_off_by_the_length_limit_is_not_sent()
    {
        using var harness = new CaptureHarness();
        var text = new string('x', EventBuilder.MaxValueLength - 20) + " https://alice:s3cret-password@db.internal/x";

        harness.Client.CaptureException(new InvalidOperationException(text));
        harness.Client.CaptureMessage(text);

        var envelopes = harness.Envelopes();
        var value = envelopes[0].Exceptions[0].GetProperty("value").GetString()!;
        var message = envelopes[1].Event.GetProperty("message").GetProperty("formatted").GetString()!;
        Assert.EndsWith(" https://[Filtered]", value);
        Assert.EndsWith(" https://[Filtered]", message);
        Assert.True(value.Length <= EventBuilder.MaxValueLength);
        Assert.DoesNotContain("s3cr", WithoutStackTraces(envelopes[0].Event) + WithoutStackTraces(envelopes[1].Event));
    }

    [Fact]
    public void The_scrubbed_text_keeps_within_the_length_limit()
    {
        using var harness = new CaptureHarness();
        var text = string.Concat(Enumerable.Repeat("pwd=x ", 1000));

        harness.Client.CaptureMessage(text);

        var formatted = harness.Event().GetProperty("message").GetProperty("formatted").GetString()!;
        Assert.Equal(EventBuilder.MaxMessageLength, formatted.Length);
        Assert.StartsWith("pwd=[Filtered] pwd=[Filtered] ", formatted);
    }

    [Fact]
    public void A_log_entry_on_the_event_is_scrubbed_like_a_message()
    {
        var built = new Dictionary<string, object?>
        {
            ["logentry"] = new Dictionary<string, object?>
            {
                ["message"] = "login {User} password=hunter2",
                ["formatted"] = "login bob password=hunter2",
            },
        };

        EventScrubber.Scrub(built);

        var logEntry = (Dictionary<string, object?>)built["logentry"]!;
        Assert.Equal("login {User} password=[Filtered]", logEntry["message"]);
        Assert.Equal("login bob password=[Filtered]", logEntry["formatted"]);
    }

    [Fact]
    public void The_API_key_is_removed_from_event_text_and_breadcrumb_data()
    {
        using var harness = new CaptureHarness();
        var pingUrl = $"https://ingest.monitor.io/p/{CaptureHarness.ApiKey}/nightly-import?state=run";
        harness.Client.AddBreadcrumb(
            "Sending HTTP request GET " + pingUrl,
            category: "System.Net.Http.HttpClient.monitorio.ClientHandler",
            data: new Dictionary<string, string> { ["Uri"] = pingUrl, ["HttpMethod"] = "GET" });

        harness.Client.CaptureException(new HttpRequestException("GET " + pingUrl + " failed"));

        var ev = harness.Event();
        const string Masked = "https://ingest.monitor.io/p/[Filtered]/nightly-import?state=run";
        Assert.Equal("GET " + Masked + " failed", ev.GetProperty("exception").GetProperty("values")[0].GetProperty("value").GetString());
        var crumb = ev.GetProperty("breadcrumbs").GetProperty("values")[0];
        Assert.Equal("Sending HTTP request GET " + Masked, crumb.GetProperty("message").GetString());
        Assert.Equal(Masked, crumb.GetProperty("data").GetProperty("Uri").GetString());
        Assert.Equal("GET", crumb.GetProperty("data").GetProperty("HttpMethod").GetString());
        Assert.DoesNotContain(CaptureHarness.ApiKey, ev.GetRawText());
    }

    [Fact]
    public void The_first_part_of_an_API_key_that_the_length_limit_cut_is_removed()
    {
        using var harness = new CaptureHarness();
        var text = new string('x', EventBuilder.MaxMessageLength - 12) + CaptureHarness.ApiKey;

        harness.Client.CaptureMessage(text);

        var formatted = harness.Event().GetProperty("message").GetProperty("formatted").GetString()!;
        Assert.EndsWith("x[Filtered]", formatted);
        Assert.DoesNotContain("harness-api", formatted);
    }

    [Fact]
    public void A_client_without_an_API_key_sends_text_as_it_is()
    {
        using var harness = new CaptureHarness(o => o.ApiKey = null);

        harness.Client.CaptureMessage("nothing to remove here");

        Assert.Equal("nothing to remove here", harness.Event().GetProperty("message").GetProperty("formatted").GetString());
    }

    /// <summary>
    /// The event as JSON without its stack traces. The source context of a frame in this file
    /// holds the literals of the test itself, the secrets included.
    /// </summary>
    internal static string WithoutStackTraces(JsonElement ev)
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(ev.GetRawText())!;
        Strip(node);
        return node.ToJsonString();

        static void Strip(System.Text.Json.Nodes.JsonNode? current)
        {
            if (current is System.Text.Json.Nodes.JsonObject map)
            {
                map.Remove("stacktrace");
                foreach (var entry in map)
                {
                    Strip(entry.Value);
                }
            }
            else if (current is System.Text.Json.Nodes.JsonArray list)
            {
                foreach (var item in list)
                {
                    Strip(item);
                }
            }
        }
    }

    private static void AssertNoneOf(JsonElement ev, params string[] secrets)
    {
        var raw = WithoutStackTraces(ev);
        foreach (var secret in secrets)
        {
            Assert.DoesNotContain(secret, raw);
        }
    }
}
