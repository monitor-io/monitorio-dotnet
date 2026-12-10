using System.Text.Json;
using Cronitor.Tests;
using Serilog;

namespace Cronitor.Serilog.Tests;

/// <summary>What the Serilog sink lets through of URLs, credentials and personal data.</summary>
public class SerilogPrivacyTests
{
    [Theory]
    [InlineData(false, "https://[Filtered]@partner.example/orders?token=[Filtered]&page=[Filtered]")]
    [InlineData(true, "https://[Filtered]@partner.example/orders?token=[Filtered]&page=2")]
    public void OutboundUrlsLoseTheirPasswordAndQueryValues(bool sendDefaultPii, string expected)
    {
        using var harness = new CaptureHarness(o => o.SendDefaultPii = sendDefaultPii);
        using var logger = new LoggerConfiguration().WriteTo.Cronitor(harness.Client).CreateLogger();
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
