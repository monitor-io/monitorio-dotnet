using System.Diagnostics;
using System.Net;

namespace Monitorio.Tests;

public class JobCaptureTests
{
    private const string Key = "nightly-import";

    [Fact]
    public async Task A_failing_job_sends_the_fail_ping_then_one_unhandled_event_bound_to_the_run()
    {
        using var harness = new CaptureHarness(o => o.Environment = "production");
        var thrown = new InvalidOperationException("kaboom");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Client.JobAsync<int>(Key, () => throw thrown));

        Assert.Same(thrown, ex);
        var requests = harness.Http.Requests;
        Assert.Equal(new[] { "run", "fail" }, requests.Take(2).Select(r => r.QueryValue("state")));
        var envelope = SentEnvelope.Parse(requests[2]);
        Assert.Equal(3, requests.Count);
        Assert.Equal(Key, envelope.Tag("cronitor.monitor"));
        Assert.Equal(requests[0].QueryValue("series"), envelope.Tag("cronitor.series"));
        Assert.Equal("production", envelope.Event.GetProperty("environment").GetString());
        var value = Assert.Single(envelope.Exceptions.EnumerateArray());
        Assert.Equal("cronitor.job", value.GetProperty("mechanism").GetProperty("type").GetString());
        Assert.False(value.GetProperty("mechanism").GetProperty("handled").GetBoolean());
        Assert.Equal("error", envelope.Event.GetProperty("level").GetString());
    }

    [Fact]
    public void A_failing_sync_job_sends_one_event_without_the_wrappers_frames_and_rethrows_the_same_exception()
    {
        using var harness = new CaptureHarness();
        var thrown = new ApplicationException("sync failure");

        var ex = Assert.Throws<ApplicationException>(() => harness.Client.Job(Key, () => Fail(thrown)));

        Assert.Same(thrown, ex);
        var frames = Assert.Single(harness.Envelopes()).Exceptions[0].GetProperty("stacktrace").GetProperty("frames").EnumerateArray().ToList();
        Assert.Equal(nameof(Fail), frames[^1].GetProperty("function").GetString());
        Assert.DoesNotContain(frames, f => f.GetProperty("module").GetString()!.StartsWith("Monitorio.MonitorioClient", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_exception_captured_in_the_job_is_not_sent_again_by_the_wrapper()
    {
        using var harness = new CaptureHarness();
        string? manual = null;

        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Client.JobAsync(Key, () =>
        {
            var ex = new InvalidOperationException("seen by the app");
            manual = harness.Client.CaptureException(ex);
            throw ex;
        }));

        var envelope = Assert.Single(harness.Envelopes());
        Assert.Equal(manual, envelope.Event.GetProperty("event_id").GetString());
        Assert.True(envelope.Exceptions[0].GetProperty("mechanism").GetProperty("handled").GetBoolean());
    }

    [Fact]
    public void Capturing_the_same_exception_twice_sends_it_once()
    {
        using var harness = new CaptureHarness();
        var ex = new InvalidOperationException("twice");

        var first = harness.Client.CaptureException(ex);
        var second = harness.Client.CaptureException(ex);
        var viaMonitor = harness.Client.Monitor(Key).CaptureException(ex);

        Assert.NotNull(first);
        Assert.Null(second);
        Assert.Null(viaMonitor);
        Assert.Single(harness.Envelopes());
    }

    [Fact]
    public async Task Nested_jobs_send_one_event_bound_to_the_inner_job()
    {
        using var harness = new CaptureHarness();

        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Client.JobAsync("outer", () =>
            harness.Client.JobAsync<int>("inner", () => throw new InvalidOperationException("deep"))));

        Assert.Equal("inner", Assert.Single(harness.Envelopes()).Tag("cronitor.monitor"));
    }

    [Fact]
    public async Task Captures_in_a_running_job_are_bound_to_its_monitor_and_series_unless_another_monitor_is_named()
    {
        using var harness = new CaptureHarness();
        JobContext? during = null;

        await harness.Client.JobAsync(Key, async () =>
        {
            during = harness.Client.CurrentJob;
            harness.Client.CaptureMessage("direct");
            await Task.Run(() => harness.Client.CaptureMessage("from Task.Run"));
            harness.Client.CaptureMessage("elsewhere", new CaptureOptions { Monitor = "other" });
        });
        harness.Client.CaptureMessage("after");

        Assert.Null(harness.Client.CurrentJob);
        var series = harness.Http.Requests[0].QueryValue("series");
        Assert.Equal(Key, during!.Monitor);
        Assert.Equal(series, during.Series);
        var envelopes = harness.Envelopes();
        Assert.Equal(new[] { Key, Key, "other", null }, envelopes.Select(e => e.Tag("cronitor.monitor")));
        Assert.Equal(new[] { series, series, null, null }, envelopes.Select(e => e.Tag("cronitor.series")));
    }

    [Fact]
    public async Task Without_an_ingest_key_a_failing_job_sends_and_logs_nothing_new()
    {
        using var harness = new CaptureHarness(o => o.IngestKey = null);

        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Client.JobAsync<int>(Key, () => throw new InvalidOperationException("kaboom")));

        Assert.Equal(new[] { "run", "fail" }, harness.Http.Requests.Select(r => r.QueryValue("state")));
        Assert.Empty(harness.Log.Entries);
    }

    [Theory]
    [InlineData(true, null, true)]
    [InlineData(false, null, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, true)]
    public async Task CaptureExceptions_turns_the_wrappers_event_on_or_off(bool client, bool? job, bool sent)
    {
        using var harness = new CaptureHarness(o => o.CaptureExceptions = client);

        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Client.JobAsync<int>(
            Key, () => throw new InvalidOperationException("kaboom"), new JobOptions { CaptureExceptions = job }));

        Assert.Equal(sent ? 1 : 0, harness.Envelopes().Count);
    }

    [Fact]
    public async Task A_failing_job_waits_at_most_two_seconds_for_its_event()
    {
        var handler = new EnvelopeHandler(TimeSpan.FromMilliseconds(Timeout.Infinite));
        using var harness = new CaptureHarness(o => o.IngestTimeout = TimeSpan.FromSeconds(30), handler);
        harness.Client.Options.Retries = 0;

        var watch = Stopwatch.StartNew();
        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Client.JobAsync<int>(Key, () => throw new InvalidOperationException("kaboom")));

        Assert.InRange(watch.Elapsed, TimeSpan.FromSeconds(1.5), TimeSpan.FromSeconds(4));
        Assert.Equal(1, handler.Envelopes);
    }

    [Fact]
    public async Task A_failing_job_returns_once_its_event_is_sent()
    {
        var handler = new EnvelopeHandler(TimeSpan.FromMilliseconds(300));
        using var harness = new CaptureHarness(handler: handler);

        var watch = Stopwatch.StartNew();
        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Client.JobAsync<int>(Key, () => throw new InvalidOperationException("kaboom")));

        Assert.Equal(1, handler.Delivered);
        Assert.InRange(watch.Elapsed, TimeSpan.FromMilliseconds(250), TimeSpan.FromSeconds(1.9));
    }

    private static void Fail(Exception exception) => throw exception;

    /// <summary>Answers pings at once and envelopes after a delay.</summary>
    private sealed class EnvelopeHandler : HttpMessageHandler
    {
        private readonly TimeSpan _delay;
        private int _envelopes;
        private int _delivered;

        public EnvelopeHandler(TimeSpan delay) => _delay = delay;

        public int Envelopes => Volatile.Read(ref _envelopes);

        public int Delivered => Volatile.Read(ref _delivered);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Post)
            {
                Interlocked.Increment(ref _envelopes);
                await Task.Delay(_delay, cancellationToken);
                Interlocked.Increment(ref _delivered);
            }

            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }
}
