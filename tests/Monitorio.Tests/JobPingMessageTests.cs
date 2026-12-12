namespace Monitorio.Tests;

public class JobPingMessageTests
{
    private const string Key = "nightly-import";

    [Fact]
    public async Task The_fail_ping_carries_the_exception_message_without_its_secrets()
    {
        using var harness = new CaptureHarness();
        var thrown = new InvalidOperationException(
            "import for bob@example.com failed: password=hunter2 at https://svc:pw@partner.example/x with Bearer tok.123");

        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Client.JobAsync<int>(Key, () => throw thrown));

        Assert.Equal(
            "import for bob@example.com failed: password=[Filtered] at https://[Filtered]@partner.example/x with Bearer [Filtered]",
            Ping(harness, "fail").QueryValue("message"));
    }

    [Fact]
    public void The_complete_ping_carries_the_return_value_without_its_secrets()
    {
        using var harness = new CaptureHarness();

        harness.Client.Job(Key, () => "synced with api_key=k-123456 for bob@example.com");

        Assert.Equal("synced with api_key=[Filtered] for bob@example.com", Ping(harness, "complete").QueryValue("message"));
    }

    [Fact]
    public void A_scrubbed_message_keeps_within_the_length_limit()
    {
        using var harness = new CaptureHarness();

        harness.Client.Job(Key, () => string.Concat(Enumerable.Repeat("pwd=x ", 500)));

        var message = Ping(harness, "complete").QueryValue("message")!;
        Assert.Equal(2000, message.Length);
        Assert.StartsWith("pwd=[Filtered] pwd=[Filtered] ", message);
        Assert.DoesNotContain("pwd=x", message);
    }

    [Fact]
    public async Task A_message_the_application_passes_to_PingAsync_is_sent_as_given()
    {
        using var harness = new CaptureHarness();

        await harness.Client.Monitor(Key).PingAsync(new PingOptions { State = PingState.Ok, Message = "rotated token=abc" });

        Assert.Equal("rotated token=abc", Ping(harness, "ok").QueryValue("message"));
    }

    private static RecordedRequest Ping(CaptureHarness harness, string state)
    {
        lock (harness.Http.Requests)
        {
            return harness.Http.Requests.Single(r => r.Method == HttpMethod.Get && r.QueryValue("state") == state);
        }
    }
}
