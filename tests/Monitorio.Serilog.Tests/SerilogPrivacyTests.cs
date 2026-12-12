using System.Text.Json;
using Monitorio.Tests;
using Serilog;

namespace Monitorio.Serilog.Tests;

/// <summary>What the Serilog sink lets through of URLs, credentials and personal data.</summary>
public class SerilogPrivacyTests
{
    [Theory]
    [InlineData(false, "https://[Filtered]@partner.example/orders?token=[Filtered]&page=[Filtered]")]
    [InlineData(true, "https://[Filtered]@partner.example/orders?token=[Filtered]&page=2")]
    public void OutboundUrlsLoseTheirPasswordAndQueryValues(bool sendDefaultPii, string expected)
    {
        using var harness = new CaptureHarness(o => o.SendDefaultPii = sendDefaultPii);
        using var logger = new LoggerConfiguration().WriteTo.Monitorio(harness.Client).CreateLogger();
        var url = new Uri("https://svc:pw-1@partner.example/orders?token=t-1&page=2#section");

        // The request line an IHttpClientFactory client logs on .NET 8, through Serilog.
        logger.ForContext("SourceContext", "System.Net.Http.HttpClient.partner.ClientHandler")
            .Information("Sending HTTP request {HttpMethod} {Uri}", "GET", url);
        logger.Error("Request to {Uri} failed, callback {Callback}", url, "https://partner.example/cb?sig=s-1");

        var ev = harness.Event();
        var crumb = ev.GetProperty("breadcrumbs").GetProperty("values")[0];
        Assert.Equal("Sending HTTP request \"GET\" " + expected, crumb.GetProperty("message").GetString());
        Assert.Equal(expected, crumb.GetProperty("data").GetProperty("Uri").GetString());
        var logEntry = ev.GetProperty("logentry");
        Assert.StartsWith("Request to " + expected + " failed", logEntry.GetProperty("formatted").GetString());
        Assert.Equal(expected, logEntry.GetProperty("params")[0].GetString());
        Assert.Equal("https://partner.example/cb?sig=[Filtered]", logEntry.GetProperty("params")[1].GetString());
        var raw = Raw(ev);
        Assert.DoesNotContain("pw-1", raw);
        Assert.DoesNotContain("t-1", raw);
        Assert.DoesNotContain("s-1", raw);
        Assert.DoesNotContain("section", raw);
    }

    [Fact]
    public void AValueWithASensitiveNameIsFilteredEverywhere()
    {
        using var harness = new CaptureHarness();
        using var logger = new LoggerConfiguration().WriteTo.Monitorio(harness.Client).CreateLogger();

        logger.Information("login {User} with {Password}", "grace", "pw-crumb");
        logger.ForContext("SessionId", "s-ctx")
            .Error(
                "order {OrderId} failed for {Customer} pw {Password} key {ApiKey} login {@Login} headers {Headers}",
                42,
                "grace",
                "pw-event",
                "k-event",
                new { Name = "grace", Password = "pw-struct" },
                new Dictionary<string, string> { ["Authorization"] = "Bearer t-dict", ["Accept"] = "*/*" });

        var ev = harness.Event();
        var logEntry = ev.GetProperty("logentry");
        Assert.StartsWith("order 42 failed for \"grace\" pw [Filtered] key [Filtered] login", logEntry.GetProperty("formatted").GetString());
        var parameters = logEntry.GetProperty("params");
        Assert.Equal(42, parameters[0].GetInt32());
        Assert.Equal("grace", parameters[1].GetString());
        Assert.Equal("[Filtered]", parameters[2].GetString());
        Assert.Equal("[Filtered]", parameters[3].GetString());
        Assert.Equal("grace", parameters[4].GetProperty("Name").GetString());
        Assert.Equal("[Filtered]", parameters[4].GetProperty("Password").GetString());
        Assert.Equal("[Filtered]", parameters[5].GetProperty("Authorization").GetString());
        Assert.Equal("*/*", parameters[5].GetProperty("Accept").GetString());
        Assert.Equal("[Filtered]", ev.GetProperty("extra").GetProperty("SessionId").GetString());

        var crumb = ev.GetProperty("breadcrumbs").GetProperty("values")[0];
        Assert.Equal("login \"grace\" with [Filtered]", crumb.GetProperty("message").GetString());
        Assert.Equal("[Filtered]", crumb.GetProperty("data").GetProperty("Password").GetString());
        var raw = Raw(ev);
        Assert.DoesNotContain("pw-", raw);
        Assert.DoesNotContain("k-event", raw);
        Assert.DoesNotContain("t-dict", raw);
        Assert.DoesNotContain("s-ctx", raw);
    }

    [Fact]
    public void WithoutPersonalDataEmailAndIpAddressesAreMasked()
    {
        using var harness = new CaptureHarness();
        using var logger = new LoggerConfiguration().WriteTo.Monitorio(harness.Client).CreateLogger();

        logger.Information("login {User} from {Address} at 12:34:56", "bob@example.com", "203.0.113.9");
        logger.ForContext("Peer", "fe80::1")
            .Error(new InvalidOperationException("lookup of carol@example.com failed"), "sync for {User} from 10.0.0.1 failed", "dave@example.com");

        var ev = harness.Event();
        var crumb = ev.GetProperty("breadcrumbs").GetProperty("values")[0];
        Assert.Equal("login \"[Filtered]\" from \"[Filtered]\" at 12:34:56", crumb.GetProperty("message").GetString());
        Assert.Equal("[Filtered]", crumb.GetProperty("data").GetProperty("User").GetString());
        Assert.Equal("[Filtered]", crumb.GetProperty("data").GetProperty("Address").GetString());
        var logEntry = ev.GetProperty("logentry");
        Assert.Equal("sync for \"[Filtered]\" from [Filtered] failed", logEntry.GetProperty("formatted").GetString());
        Assert.Equal("sync for {User} from [Filtered] failed", logEntry.GetProperty("message").GetString());
        Assert.Equal("[Filtered]", logEntry.GetProperty("params")[0].GetString());
        Assert.Equal("[Filtered]", ev.GetProperty("extra").GetProperty("Peer").GetString());

        // The exception is the application's own text; it is not masked.
        Assert.Equal("lookup of carol@example.com failed", ev.GetProperty("exception").GetProperty("values")[0].GetProperty("value").GetString());
    }

    [Fact]
    public void WithPersonalDataEmailAndIpAddressesStay()
    {
        using var harness = new CaptureHarness(o => o.SendDefaultPii = true);
        using var logger = new LoggerConfiguration().WriteTo.Monitorio(harness.Client).CreateLogger();

        logger.Information("login {User} from {Address}", "bob@example.com", "203.0.113.9");
        logger.Error("sync from 10.0.0.1 failed");

        var ev = harness.Event();
        Assert.Equal("login \"bob@example.com\" from \"203.0.113.9\"", ev.GetProperty("breadcrumbs").GetProperty("values")[0].GetProperty("message").GetString());
        Assert.Equal("sync from 10.0.0.1 failed", ev.GetProperty("logentry").GetProperty("formatted").GetString());
    }

    /// <summary>The event without its stack traces: their source lines are the lines of this test.</summary>
    internal static string Raw(JsonElement ev)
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
}
