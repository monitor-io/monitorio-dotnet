namespace Cronitor.Tests;

public class JobCaptureTests
{
    private const string Key = "nightly-import";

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
}
