using System.Text.Json;

namespace Monitorio.Tests;

public class ExceptionDataFilterTests
{
    [Fact]
    public void Values_under_sensitive_keys_are_filtered_at_any_depth_and_text_is_scrubbed()
    {
        using var harness = new CaptureHarness();
        var inner = new ArgumentException("bad argument");
        inner.Data["dsn"] = "postgres://app:hunter2-dsn@db.internal/main";
        var outer = new InvalidOperationException("failed", inner);
        outer.Data["password"] = "hunter2-top";
        outer.Data["apiKey"] = 123456789;
        outer.Data["order_id"] = 42;
        outer.Data["code"] = "E1001";
        outer.Data["note"] = "retry with token=tok-note at https://svc:pw-note@partner.example/";
        outer.Data["request"] = new Dictionary<string, object?>
        {
            ["url"] = "https://partner.example/x",
            ["headers"] = new Dictionary<string, string> { ["Authorization"] = "Bearer tok-header", ["Accept"] = "*/*" },
            ["attempts"] = new List<object?> { 1, new Dictionary<string, object?> { ["session_id"] = "sess-nested" } },
        };

        harness.Client.CaptureException(outer);

        var ev = harness.Event();
        var values = ev.GetProperty("exception").GetProperty("values").EnumerateArray().ToList();
        Assert.Equal("[Filtered]", Data(values[0]).GetProperty("dsn").GetString());
        var data = Data(values[1]);
        Assert.Equal("[Filtered]", data.GetProperty("password").GetString());
        Assert.Equal("[Filtered]", data.GetProperty("apiKey").GetString());
        Assert.Equal(42, data.GetProperty("order_id").GetInt32());
        Assert.Equal("E1001", data.GetProperty("code").GetString());
        Assert.Equal("retry with token=[Filtered] at https://[Filtered]@partner.example/", data.GetProperty("note").GetString());
        var request = data.GetProperty("request");
        Assert.Equal("https://partner.example/x", request.GetProperty("url").GetString());
        Assert.Equal("[Filtered]", request.GetProperty("headers").GetProperty("Authorization").GetString());
        Assert.Equal("*/*", request.GetProperty("headers").GetProperty("Accept").GetString());
        Assert.Equal(1, request.GetProperty("attempts")[0].GetInt32());
        Assert.Equal("[Filtered]", request.GetProperty("attempts")[1].GetProperty("session_id").GetString());
        var raw = EventScrubbingTests.WithoutStackTraces(ev);
        Assert.DoesNotContain("hunter2", raw);
        Assert.DoesNotContain("tok-", raw);
        Assert.DoesNotContain("pw-note", raw);
        Assert.DoesNotContain("sess-nested", raw);
    }

    [Fact]
    public void An_object_is_sent_as_its_text_and_its_properties_are_not_read()
    {
        using var harness = new CaptureHarness();
        var account = new Account();
        var exception = new InvalidOperationException("failed");
        exception.Data["account"] = account;
        exception.Data["payment"] = new Payment("Bob", "tok-record");
        exception.Data["endpoint"] = new Uri("https://svc:pw-uri@partner.example/x");
        exception.Data["when"] = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);

        harness.Client.CaptureException(exception);

        var ev = harness.Event();
        var data = Data(ev.GetProperty("exception").GetProperty("values")[0]);
        Assert.Equal(typeof(Account).ToString(), data.GetProperty("account").GetString());
        Assert.Equal("Payment { Holder = Bob, Token = [Filtered] }", data.GetProperty("payment").GetString());
        Assert.Equal("https://[Filtered]@partner.example/x", data.GetProperty("endpoint").GetString());
        Assert.Equal("2026-01-02T03:04:05.0000000Z", data.GetProperty("when").GetString());
        Assert.Equal(0, account.Reads);
        var raw = EventScrubbingTests.WithoutStackTraces(ev);
        Assert.DoesNotContain("bob@example.com", raw);
        Assert.DoesNotContain("hunter2", raw);
        Assert.DoesNotContain("tok-record", raw);
        Assert.DoesNotContain("pw-uri", raw);
    }

    [Fact]
    public void Extra_values_are_still_sent_with_their_properties()
    {
        using var harness = new CaptureHarness();

        harness.Client.CaptureMessage("with extra", new CaptureOptions { Extra = new Dictionary<string, object?> { ["account"] = new Account() } });

        var account = harness.Event().GetProperty("extra").GetProperty("account");
        Assert.Equal("bob@example.com", account.GetProperty("Email").GetString());
    }

    private static JsonElement Data(JsonElement exceptionValue) =>
        exceptionValue.GetProperty("mechanism").GetProperty("data");

    private sealed class Account
    {
        private int _reads;

        public int Reads => _reads;

        public string Email
        {
            get
            {
                _reads++;
                return "bob@example.com";
            }
        }

        public string Password
        {
            get
            {
                _reads++;
                return "hunter2-object";
            }
        }
    }

    private sealed record Payment(string Holder, string Token);
}
