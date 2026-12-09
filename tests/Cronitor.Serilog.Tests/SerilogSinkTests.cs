using System.Text.Json;
using Cronitor.Serilog;
using Cronitor.Tests;
using Serilog;
using Serilog.Events;
using Serilog.UserExtensions;

namespace Cronitor.Serilog.Tests;

public class SerilogSinkTests
{
    [Fact]
    public void ErrorWithExceptionCapturesEventWithLogEntryLoggerAndExtra()
    {
        CronitorEvent? observed = null;
        using var harness = new CaptureHarness(o => o.BeforeSend = ev =>
        {
            observed = ev;
            return ev;
        });

        using var logger = new LoggerConfiguration()
            .WriteTo.Cronitor(harness.Client)
            .CreateLogger();

        Exception thrown;
        try
        {
            throw new InvalidOperationException("payment declined");
        }
        catch (Exception ex)
        {
            thrown = ex;
        }

        var contextLogger = logger
            .ForContext("SourceContext", "MyApp.Orders")
            .ForContext("TenantId", "acme")
            .ForContext("Meta", new Dictionary<string, int> { ["retry"] = 2 }, destructureObjects: true);

        contextLogger.Error(
            thrown,
            "Order {OrderId} failed for {@Customer} with {Items}",
            1001,
            new { Name = "Ada", Tier = 3 },
            new[] { "sku-1", "sku-2" });

        // Duplicate exception instance is deduplicated by the client.
        contextLogger.Fatal(thrown, "Same exception logged again");

        var envelope = Assert.Single(harness.Envelopes());
        var ev = envelope.Event;

        Assert.Equal("error", ev.GetProperty("level").GetString());
        Assert.Equal("MyApp.Orders", ev.GetProperty("logger").GetString());
        Assert.False(ev.TryGetProperty("message", out _));

        var logentry = ev.GetProperty("logentry");
        Assert.Equal("Order {OrderId} failed for {@Customer} with {Items}", logentry.GetProperty("message").GetString());
        Assert.Contains("Order 1001 failed for", logentry.GetProperty("formatted").GetString(), StringComparison.Ordinal);

        var parameters = logentry.GetProperty("params").EnumerateArray().ToList();
        Assert.Equal(3, parameters.Count);
        Assert.Equal(1001, parameters[0].GetInt32());
        Assert.Equal("Ada", parameters[1].GetProperty("Name").GetString());
        Assert.Equal(3, parameters[1].GetProperty("Tier").GetInt32());
        Assert.Equal(new[] { "sku-1", "sku-2" }, parameters[2].EnumerateArray().Select(e => e.GetString()).ToArray());

        var exValue = Assert.Single(envelope.Exceptions.EnumerateArray());
        Assert.Equal("System.InvalidOperationException", exValue.GetProperty("type").GetString());
        Assert.Equal("payment declined", exValue.GetProperty("value").GetString());
        Assert.Equal("Serilog", exValue.GetProperty("mechanism").GetProperty("type").GetString());
        Assert.True(exValue.GetProperty("mechanism").GetProperty("handled").GetBoolean());

        var extra = ev.GetProperty("extra");
        Assert.Equal("acme", extra.GetProperty("TenantId").GetString());
        Assert.Equal(2, extra.GetProperty("Meta").GetProperty("retry").GetInt32());
        Assert.False(extra.TryGetProperty("OrderId", out _));
        Assert.False(extra.TryGetProperty("Customer", out _));
        Assert.False(extra.TryGetProperty("Items", out _));
        Assert.False(extra.TryGetProperty("SourceContext", out _));

        Assert.NotNull(observed);
        Assert.NotNull(observed!.LogEntry?.Params);
        Assert.IsType<Dictionary<string, object?>>(observed.LogEntry!.Params![1]);
        Assert.IsType<List<object?>>(observed.LogEntry.Params[2]);
        Assert.IsType<Dictionary<string, object?>>(observed.Extra["Meta"]);
    }

    [Fact]
    public void MessageWithoutExceptionCapturesEventAndRespectsOption()
    {
        using var harness = new CaptureHarness();
        using var logger = new LoggerConfiguration()
            .MinimumLevel.Verbose()
            .WriteTo.Cronitor(harness.Client, minimumEventLevel: LogEventLevel.Warning)
            .CreateLogger();

        var storageLogger = logger.ForContext("SourceContext", "MyApp.Storage");
        storageLogger.Warning("Volume {Mount:l} at {Percent}%", "/var", 95);
        storageLogger.Fatal("Cluster quorum lost");

        var events = harness.Envelopes().Select(e => e.Event).ToList();
        Assert.Equal(2, events.Count);

        Assert.Equal("warning", events[0].GetProperty("level").GetString());
        Assert.False(events[0].TryGetProperty("exception", out _));
        Assert.Equal("MyApp.Storage", events[0].GetProperty("logger").GetString());
        Assert.Equal("Volume {Mount:l} at {Percent}%", events[0].GetProperty("logentry").GetProperty("message").GetString());
        Assert.Equal("Volume /var at 95%", events[0].GetProperty("logentry").GetProperty("formatted").GetString());
        var firstParams = events[0].GetProperty("logentry").GetProperty("params").EnumerateArray().ToList();
        Assert.Equal("/var", firstParams[0].GetString());
        Assert.Equal(95, firstParams[1].GetInt32());

        Assert.Equal("fatal", events[1].GetProperty("level").GetString());
        Assert.Equal("Cluster quorum lost", events[1].GetProperty("logentry").GetProperty("message").GetString());
        Assert.False(events[1].GetProperty("logentry").TryGetProperty("params", out _));

        using var suppressed = new CaptureHarness();
        using var suppressedLogger = new LoggerConfiguration()
            .WriteTo.Cronitor(suppressed.Client, captureMessagesWithoutException: false)
            .CreateLogger();

        suppressedLogger.Error("Not captured without exception");
        Assert.Empty(suppressed.Envelopes());
    }

    [Fact]
    public void InformationAndEventLogsBecomeBreadcrumbsOnActiveScope()
    {
        using var harness = new CaptureHarness();
        using var logger = new LoggerConfiguration()
            .MinimumLevel.Verbose()
            .WriteTo.Cronitor(harness.Client)
            .CreateLogger();

        var checkoutLogger = logger.ForContext("SourceContext", "MyApp.Checkout");
        checkoutLogger.Verbose("Ignored verbose");
        checkoutLogger.Debug("Ignored debug");
        checkoutLogger.Information("Loaded cart {CartId} for {User:l}", 77, "Ada");
        Assert.Empty(harness.Envelopes());

        using (harness.Client.PushScope())
        {
            checkoutLogger.Warning("Retrying step {Step}", 2);
            checkoutLogger.Error("Checkout timed out");
            harness.Client.CaptureException(new InvalidOperationException("checkout failed"));
        }

        harness.Client.CaptureMessage("root event");

        var events = harness.Envelopes().Select(e => e.Event).ToList();
        Assert.Equal(3, events.Count);

        // First event is the Error log itself; it sees prior breadcrumbs (Information + Warning).
        var errorEventCrumbs = events[0].GetProperty("breadcrumbs").GetProperty("values").EnumerateArray().ToList();
        Assert.Equal(2, errorEventCrumbs.Count);
        Assert.Equal("MyApp.Checkout", errorEventCrumbs[0].GetProperty("category").GetString());
        Assert.Equal("Loaded cart 77 for Ada", errorEventCrumbs[0].GetProperty("message").GetString());
        Assert.Equal("info", errorEventCrumbs[0].GetProperty("level").GetString());
        Assert.Equal("default", errorEventCrumbs[0].GetProperty("type").GetString());
        Assert.Equal("77", errorEventCrumbs[0].GetProperty("data").GetProperty("CartId").GetString());
        Assert.Equal("Ada", errorEventCrumbs[0].GetProperty("data").GetProperty("User").GetString());
        Assert.False(errorEventCrumbs[0].GetProperty("data").TryGetProperty("SourceContext", out _));

        Assert.Equal("Retrying step 2", errorEventCrumbs[1].GetProperty("message").GetString());
        Assert.Equal("warning", errorEventCrumbs[1].GetProperty("level").GetString());

        // Next event in the pushed scope also sees the Error log as a breadcrumb.
        var nextEventCrumbs = events[1].GetProperty("breadcrumbs").GetProperty("values").EnumerateArray().ToList();
        Assert.Equal(3, nextEventCrumbs.Count);
        Assert.Equal("Checkout timed out", nextEventCrumbs[2].GetProperty("message").GetString());
        Assert.Equal("error", nextEventCrumbs[2].GetProperty("level").GetString());

        // Root scope was not affected by the pushed scope.
        var rootCrumbs = events[2].GetProperty("breadcrumbs").GetProperty("values").EnumerateArray().ToList();
        Assert.Single(rootCrumbs);
        Assert.Equal("Loaded cart 77 for Ada", rootCrumbs[0].GetProperty("message").GetString());
    }

    [Fact]
    public void CronitorSourceContextAndReentrantBeforeSendAreIgnored()
    {
        ILogger? serilog = null;
        var beforeSendCalls = 0;

        using var harness = new CaptureHarness(o => o.BeforeSend = ev =>
        {
            beforeSendCalls++;
            serilog?.ForContext("SourceContext", "MyApp.App").Error("Logged inside BeforeSend");
            return ev;
        });

        using var logger = new LoggerConfiguration()
            .MinimumLevel.Verbose()
            .WriteTo.Cronitor(harness.Client)
            .CreateLogger();
        serilog = logger;

        logger.ForContext("SourceContext", "Cronitor").Error(new Exception("sdk root"), "SDK root error");
        logger.ForContext("SourceContext", "Cronitor.CronitorClient").Error(new Exception("sdk child"), "SDK child error");
        logger.ForContext("SourceContext", "Cronitor.IngestTransport").Information("SDK breadcrumb ignored");

        logger.ForContext("SourceContext", "MyApp.App").Error("Outer failure");

        var sent = harness.Event();
        Assert.Equal(1, beforeSendCalls);
        Assert.Equal("Outer failure", sent.GetProperty("logentry").GetProperty("message").GetString());
        Assert.False(sent.TryGetProperty("breadcrumbs", out _));
    }

    [Fact]
    public void SinkNeverThrowsWhenClientOrSinkDisposedAndDoesNotDisposeClient()
    {
        using var harness = new CaptureHarness();

        using (var logger = new LoggerConfiguration()
            .WriteTo.Cronitor(harness.Client)
            .CreateLogger())
        {
            logger.Information("Before logger dispose");
        }

        // Disposing the Serilog logger and sink leaves the CronitorClient open.
        Assert.NotNull(harness.Client.CaptureMessage("after sink dispose"));
        var ev = harness.Event();
        Assert.Equal("after sink dispose", ev.GetProperty("message").GetProperty("formatted").GetString());

        // Emitting after the client is disposed never throws.
        var sink = new CronitorSink(harness.Client);
        using var postDisposeLogger = new LoggerConfiguration()
            .WriteTo.Sink(sink)
            .CreateLogger();

        harness.Client.Dispose();

        postDisposeLogger.Information("Info after client dispose");
        postDisposeLogger.Error(new InvalidOperationException("boom"), "Error after client dispose");
        postDisposeLogger.Fatal("Message after client dispose");

        sink.Dispose();
        postDisposeLogger.Error("Error after sink dispose");
    }

    [Fact]
    public void AsScalarObjectUsesRenderedTextWithoutLeakingProperties()
    {
        CronitorEvent? observed = null;
        using var harness = new CaptureHarness(o => o.BeforeSend = ev =>
        {
            observed = ev;
            return ev;
        });

        using var logger = new LoggerConfiguration()
            .Destructure.AsScalar<Credentials>()
            .WriteTo.Cronitor(harness.Client)
            .CreateLogger();

        var credentials = new Credentials();
        logger.ForContext("Login", credentials)
            .Error(new InvalidOperationException("login failed"), "Login failed for {Creds}", credentials);

        var ev = harness.Event();
        var logentry = ev.GetProperty("logentry");
        var param = Assert.Single(logentry.GetProperty("params").EnumerateArray());
        Assert.Equal("Credentials(ada)", param.GetString());
        Assert.Equal("Credentials(ada)", ev.GetProperty("extra").GetProperty("Login").GetString());

        var serialized = logentry.GetRawText() + ev.GetProperty("extra").GetRawText();
        Assert.DoesNotContain("hunter2-secret", serialized, StringComparison.Ordinal);
        Assert.DoesNotContain("Password", serialized, StringComparison.Ordinal);

        Assert.NotNull(observed);
        Assert.Equal("Credentials(ada)", Assert.IsType<string>(observed!.LogEntry?.Params?[0]));
        Assert.Equal("Credentials(ada)", Assert.IsType<string>(observed.Extra["Login"]));
    }

    [Fact]
    public void TemplateParamsKeepArgumentOrderAndDeduplicateRepeatedNames()
    {
        using var harness = new CaptureHarness();
        using var logger = new LoggerConfiguration()
            .WriteTo.Cronitor(harness.Client)
            .CreateLogger();

        logger.Error("{1} before {0}", "first", "second");
        logger.Error("{User} logged in; welcome {User}", "ada");
        logger.Error("{Real} {0}", 1, 2);

        var events = harness.Envelopes().Select(e => e.Event).ToList();
        Assert.Equal(3, events.Count);

        var positional = events[0].GetProperty("logentry").GetProperty("params").EnumerateArray()
            .Select(p => p.GetString()).ToArray();
        Assert.Equal(new[] { "first", "second" }, positional);

        var repeated = events[1].GetProperty("logentry").GetProperty("params").EnumerateArray()
            .Select(p => p.GetString()).ToArray();
        Assert.Equal(new[] { "ada" }, repeated);

        var mixed = events[2].GetProperty("logentry").GetProperty("params").EnumerateArray()
            .Select(p => p.GetInt32()).ToArray();
        Assert.Equal(new[] { 1, 2 }, mixed);
    }

    [Fact]
    public void UnthrownExceptionHasNoInAppFramesFromSinkOrSerilog()
    {
        using var harness = new CaptureHarness();
        using var logger = new LoggerConfiguration()
            .WriteTo.Cronitor(harness.Client)
            .CreateLogger();

        logger.Error(new InvalidOperationException("x"), "Failed");

        var ex = Assert.Single(harness.Envelopes()).Exceptions.EnumerateArray().Single();
        var frames = ex.GetProperty("stacktrace").GetProperty("frames").EnumerateArray().ToList();

        Assert.DoesNotContain(frames, f =>
            f.TryGetProperty("module", out var m)
            && m.GetString() is { } module
            && module.StartsWith("Cronitor.Serilog.", StringComparison.Ordinal)
            && !module.StartsWith("Cronitor.Serilog.Tests", StringComparison.Ordinal));

        Assert.DoesNotContain(frames, f =>
            f.TryGetProperty("module", out var m)
            && m.GetString() is { } module
            && (string.Equals(module, "Serilog", StringComparison.Ordinal)
                || module.StartsWith("Serilog.", StringComparison.Ordinal))
            && f.GetProperty("in_app").GetBoolean());

        Assert.Contains(frames, f =>
            f.TryGetProperty("module", out var m)
            && m.GetString() == typeof(SerilogSinkTests).FullName
            && f.GetProperty("function").GetString() == nameof(UnthrownExceptionHasNoInAppFramesFromSinkOrSerilog)
            && f.GetProperty("in_app").GetBoolean());
    }

    [Fact]
    public void PositionalParamsAreIndexAlignedWithNullGapsAndCap()
    {
        using var harness = new CaptureHarness();
        using var logger = new LoggerConfiguration()
            .WriteTo.Cronitor(harness.Client)
            .CreateLogger();

        logger.Error("{0} {2}", "a", "b", "c");
        logger.Error("{10} {2} {1}", "a", "b", "c", "d", "e", "f", "g", "h", "i", "j", "k");

        var manyArgs = Enumerable.Range(0, 105)
            .Select(i => (object)$"v{i}")
            .ToArray();
        logger.Error("{100} {2}", manyArgs);

        var events = harness.Envelopes().Select(e => e.Event).ToList();
        Assert.Equal(3, events.Count);

        var gapped = events[0].GetProperty("logentry").GetProperty("params").EnumerateArray()
            .Select(p => p.ValueKind == JsonValueKind.Null ? null : p.GetString()).ToArray();
        Assert.Equal(new string?[] { "a", null, "c" }, gapped);

        var sparse = events[1].GetProperty("logentry").GetProperty("params").EnumerateArray()
            .Select(p => p.ValueKind == JsonValueKind.Null ? null : p.GetString()).ToArray();
        Assert.Equal(11, sparse.Length);
        Assert.Null(sparse[0]);
        Assert.Equal("b", sparse[1]);
        Assert.Equal("c", sparse[2]);
        for (var i = 3; i < 10; i++)
        {
            Assert.Null(sparse[i]);
        }

        Assert.Equal("k", sparse[10]);

        var capped = events[2].GetProperty("logentry").GetProperty("params").EnumerateArray()
            .Select(p => p.ValueKind == JsonValueKind.Null ? null : p.GetString()).ToArray();
        Assert.Equal(new string?[] { null, null, "v2" }, capped);
    }

    [Fact]
    public void UserTypeInSerilogNamespaceStaysInAppWhileSerilogFramesAreNot()
    {
        using var harness = new CaptureHarness();
        using var logger = new LoggerConfiguration()
            .WriteTo.Cronitor(harness.Client)
            .CreateLogger();

        UserSerilogHelper.LogUnthrownError(logger);

        var ex = Assert.Single(harness.Envelopes()).Exceptions.EnumerateArray().Single();
        var frames = ex.GetProperty("stacktrace").GetProperty("frames").EnumerateArray().ToList();

        Assert.Contains(frames, f =>
            f.TryGetProperty("module", out var m)
            && m.GetString() == typeof(UserSerilogHelper).FullName
            && f.GetProperty("function").GetString() == nameof(UserSerilogHelper.LogUnthrownError)
            && f.GetProperty("in_app").GetBoolean());

        Assert.Contains(frames, f =>
            f.TryGetProperty("module", out var m)
            && m.GetString() is { } module
            && module.StartsWith("Serilog.Core.", StringComparison.Ordinal)
            && !f.GetProperty("in_app").GetBoolean());

        Assert.DoesNotContain(frames, f =>
            f.TryGetProperty("module", out var m)
            && m.GetString() is { } module
            && module.StartsWith("Serilog.Core.", StringComparison.Ordinal)
            && f.GetProperty("in_app").GetBoolean());
    }

    private sealed class Credentials
    {
        public string User { get; set; } = "ada";

        public string Password { get; set; } = "hunter2-secret";

        public override string ToString() => $"Credentials({User})";
    }
}
