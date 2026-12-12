using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Monitorio.Serilog;
using Monitorio.Tests;
using Serilog;
using Serilog.Events;
using Serilog.UserExtensions;
using ILogger = Serilog.ILogger;

namespace Monitorio.Serilog.Tests;

public class SerilogSinkTests
{
    [Fact]
    public void ErrorWithExceptionCapturesEventWithLogEntryLoggerAndExtra()
    {
        MonitorioEvent? observed = null;
        using var harness = new CaptureHarness(o => o.BeforeSend = ev =>
        {
            observed = ev;
            return ev;
        });

        using var logger = new LoggerConfiguration()
            .WriteTo.Monitorio(harness.Client)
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
            .WriteTo.Monitorio(harness.Client, minimumEventLevel: LogEventLevel.Warning)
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
            .WriteTo.Monitorio(suppressed.Client, captureMessagesWithoutException: false)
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
            .WriteTo.Monitorio(harness.Client)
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
    public void MonitorioSourceContextAndReentrantBeforeSendAreIgnored()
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
            .WriteTo.Monitorio(harness.Client)
            .CreateLogger();
        serilog = logger;

        logger.ForContext("SourceContext", "Monitorio").Error(new Exception("sdk root"), "SDK root error");
        logger.ForContext("SourceContext", "Monitorio.MonitorioClient").Error(new Exception("sdk child"), "SDK child error");
        logger.ForContext("SourceContext", "Monitorio.IngestTransport").Information("SDK breadcrumb ignored");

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
            .WriteTo.Monitorio(harness.Client)
            .CreateLogger())
        {
            logger.Information("Before logger dispose");
        }

        // Disposing the Serilog logger and sink leaves the MonitorioClient open.
        Assert.NotNull(harness.Client.CaptureMessage("after sink dispose"));
        var ev = harness.Event();
        Assert.Equal("after sink dispose", ev.GetProperty("message").GetProperty("formatted").GetString());

        // Emitting after the client is disposed never throws.
        var sink = new MonitorioSink(harness.Client);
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
        MonitorioEvent? observed = null;
        using var harness = new CaptureHarness(o => o.BeforeSend = ev =>
        {
            observed = ev;
            return ev;
        });

        using var logger = new LoggerConfiguration()
            .Destructure.AsScalar<Credentials>()
            .WriteTo.Monitorio(harness.Client)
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
            .WriteTo.Monitorio(harness.Client)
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
            .WriteTo.Monitorio(harness.Client)
            .CreateLogger();

        logger.Error(new InvalidOperationException("x"), "Failed");

        var ex = Assert.Single(harness.Envelopes()).Exceptions.EnumerateArray().Single();
        var frames = ex.GetProperty("stacktrace").GetProperty("frames").EnumerateArray().ToList();

        Assert.DoesNotContain(frames, f =>
            f.TryGetProperty("module", out var m)
            && m.GetString() is { } module
            && module.StartsWith("Monitorio.Serilog.", StringComparison.Ordinal)
            && !module.StartsWith("Monitorio.Serilog.Tests", StringComparison.Ordinal));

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
            .WriteTo.Monitorio(harness.Client)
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
            .WriteTo.Monitorio(harness.Client)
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

    [Fact]
    public async Task UseMonitorioAppliesAspNetCoreCategoryRulesInSerilogSink()
    {
        foreach (var environmentName in new[] { "Production", "Development" })
        {
            using var ingest = new LoopbackIngestServer();
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                EnvironmentName = environmentName,
            });
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.UseMonitorio(
                o =>
                {
                    o.IngestKey = CaptureHarness.IngestKey;
                    o.IngestUrl = ingest.Url;
                    o.CaptureUnhandledExceptions = false;
                },
                a =>
                {
                    a.FilterRequest = ctx => ctx.Request.Path.StartsWithSegments("/health");
                    a.AddExceptionFilter<NotSupportedException>();
                });

            builder.Logging.ClearProviders();
            builder.Logging.SetMinimumLevel(LogLevel.Information);
            builder.Services.AddSingleton<ILoggerProvider>(sp =>
                new SerilogBridgeLoggerProvider(sp.GetRequiredService<MonitorioClient>()));

            await using var app = builder.Build();
            if (environmentName == "Production")
            {
                app.UseExceptionHandler(b => b.Run(ctx =>
                {
                    ctx.Response.StatusCode = 500;
                    return Task.CompletedTask;
                }));
            }

            app.MapGet("/ok", () => "ok");
            app.MapGet("/health/throw", () => { throw new TimeoutException("filtered request boom"); });
            app.MapGet("/ignored", () => { throw new NotSupportedException("ignored exception boom"); });
            app.MapGet("/throw", () => { throw new InvalidOperationException($"{environmentName} boom"); });

            await app.StartAsync();

            var address = app.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!
                .Addresses.First();
            var client = app.Services.GetRequiredService<MonitorioClient>();
            using var http = new HttpClient { BaseAddress = new Uri(address) };

            using (var ok = await http.GetAsync("/ok?api_token=SECRET-OTHER-USER"))
            {
                Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
            }

            using (var skipped = await http.GetAsync("/health/throw"))
            {
                Assert.Equal(HttpStatusCode.InternalServerError, skipped.StatusCode);
            }

            using (var ignored = await http.GetAsync("/ignored"))
            {
                Assert.Equal(HttpStatusCode.InternalServerError, ignored.StatusCode);
            }

            Assert.True(client.Flush(TimeSpan.FromSeconds(5)));
            Assert.Empty(ingest.Envelopes);

            using (var boom = await http.GetAsync("/throw"))
            {
                Assert.Equal(HttpStatusCode.InternalServerError, boom.StatusCode);
            }

            Assert.True(client.Flush(TimeSpan.FromSeconds(5)));
            await app.StopAsync();

            var envelope = Assert.Single(ingest.Envelopes);
            var ev = envelope.Event;
            Assert.True(ev.TryGetProperty("request", out _));
            Assert.DoesNotContain("SECRET-OTHER-USER", ev.GetRawText(), StringComparison.Ordinal);

            var ex = Assert.Single(envelope.Exceptions.EnumerateArray());
            Assert.Equal("AspNetCore.UnhandledException", ex.GetProperty("mechanism").GetProperty("type").GetString());
            Assert.False(ex.GetProperty("mechanism").GetProperty("handled").GetBoolean());

            if (ev.TryGetProperty("breadcrumbs", out var breadcrumbs))
            {
                var crumbs = breadcrumbs.GetProperty("values").EnumerateArray().ToList();
                Assert.DoesNotContain(crumbs, c =>
                    c.TryGetProperty("category", out var cat)
                    && string.Equals(cat.GetString(), "Microsoft.AspNetCore.Hosting.Diagnostics", StringComparison.Ordinal));
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SerilogRequestLoggingDoesNotClaimRequestErrors(bool withExceptionHandler)
    {
        using var ingest = new LoopbackIngestServer();
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.UseMonitorio(o =>
        {
            o.IngestKey = CaptureHarness.IngestKey;
            o.IngestUrl = ingest.Url;
            o.CaptureUnhandledExceptions = false;
        });

        // The setup of the README: Serilog replaces the logging providers and writes to the sink.
        builder.Services.AddSerilog((sp, lc) => lc
            .MinimumLevel.Information()
            .WriteTo.Monitorio(sp.GetRequiredService<MonitorioClient>()));

        await using var app = builder.Build();
        if (withExceptionHandler)
        {
            app.UseExceptionHandler(b => b.Run(ctx =>
            {
                ctx.Response.StatusCode = 500;
                return Task.CompletedTask;
            }));
        }

        app.UseSerilogRequestLogging();
        app.MapGet("/ok", () => "ok");
        app.MapGet("/status500", () => Results.StatusCode(500));
        app.MapGet("/throw", () => { throw new InvalidOperationException("request boom"); });
        app.MapGet("/logged", (ILoggerFactory loggers) =>
        {
            loggers.CreateLogger("Shop.Orders").LogError(new TimeoutException("own log"), "Order {OrderId} failed", 5);
            return "logged";
        });

        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!
            .Addresses.First();
        var client = app.Services.GetRequiredService<MonitorioClient>();
        using var http = new HttpClient { BaseAddress = new Uri(address) };

        // Request logging writes a 5xx completion line at Error. A status code alone is not an event.
        using (var ok = await http.GetAsync("/ok"))
        {
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        }

        using (var status = await http.GetAsync("/status500"))
        {
            Assert.Equal(HttpStatusCode.InternalServerError, status.StatusCode);
        }

        Assert.True(client.Flush(TimeSpan.FromSeconds(5)));
        Assert.Empty(ingest.Envelopes);

        // Request logging logs the exception at Error and lets it continue. The middleware reports it.
        using (var boom = await http.GetAsync("/throw"))
        {
            Assert.Equal(HttpStatusCode.InternalServerError, boom.StatusCode);
        }

        Assert.True(client.Flush(TimeSpan.FromSeconds(5)));
        var envelope = Assert.Single(ingest.Envelopes);
        var ex = Assert.Single(envelope.Exceptions.EnumerateArray());
        Assert.Equal("request boom", ex.GetProperty("value").GetString());
        Assert.Equal("AspNetCore.UnhandledException", ex.GetProperty("mechanism").GetProperty("type").GetString());
        Assert.False(ex.GetProperty("mechanism").GetProperty("handled").GetBoolean());
        Assert.Equal("GET /throw", envelope.Event.GetProperty("transaction").GetString());
        Assert.False(envelope.Event.TryGetProperty("logentry", out _));

        // The completion line of the failed request is kept as a breadcrumb. Serilog puts quotes
        // around the string values when it renders the line.
        Assert.Contains(
            envelope.Event.GetProperty("breadcrumbs").GetProperty("values").EnumerateArray(),
            crumb => crumb.GetProperty("category").GetString() == "Serilog.AspNetCore.RequestLoggingMiddleware"
                && crumb.GetProperty("message").GetString()!.StartsWith("HTTP \"GET\" \"/throw\" responded 500", StringComparison.Ordinal));

        // An error the application logs itself is still an event of the sink.
        using (var logged = await http.GetAsync("/logged"))
        {
            Assert.Equal(HttpStatusCode.OK, logged.StatusCode);
        }

        Assert.True(client.Flush(TimeSpan.FromSeconds(5)));
        await app.StopAsync();

        var envelopes = ingest.Envelopes;
        Assert.Equal(2, envelopes.Count);
        var own = Assert.Single(envelopes[1].Exceptions.EnumerateArray());
        Assert.Equal("own log", own.GetProperty("value").GetString());
        Assert.Equal("Serilog", own.GetProperty("mechanism").GetProperty("type").GetString());
    }

    [Fact]
    public void PlainSinkWithoutCategoryRulesCapturesMiddlewareCategoriesUnchanged()
    {
        using var harness = new CaptureHarness();
        using var logger = new LoggerConfiguration()
            .MinimumLevel.Verbose()
            .WriteTo.Monitorio(harness.Client)
            .CreateLogger();

        logger.ForContext("SourceContext", "Microsoft.AspNetCore.Hosting.Diagnostics")
            .Information("Request starting GET /ok");

        logger.ForContext("SourceContext", "Microsoft.AspNetCore.Diagnostics.ExceptionHandlerMiddleware")
            .Error(new InvalidOperationException("plain handler"), "An unhandled exception has occurred");

        logger.ForContext("SourceContext", "Microsoft.AspNetCore.Diagnostics.DeveloperExceptionPageMiddleware")
            .ForContext("EventId", new { Id = 1, Name = "UnhandledException" }, destructureObjects: true)
            .Error(new InvalidOperationException("plain dev"), "Unhandled exception");

        var envelopes = harness.Envelopes();
        Assert.Equal(2, envelopes.Count);

        var first = envelopes[0];
        Assert.Equal("Microsoft.AspNetCore.Diagnostics.ExceptionHandlerMiddleware", first.Event.GetProperty("logger").GetString());
        var firstEx = Assert.Single(first.Exceptions.EnumerateArray());
        Assert.Equal("Serilog", firstEx.GetProperty("mechanism").GetProperty("type").GetString());
        Assert.True(firstEx.GetProperty("mechanism").GetProperty("handled").GetBoolean());

        var firstCrumbs = first.Event.GetProperty("breadcrumbs").GetProperty("values").EnumerateArray().ToList();
        Assert.Contains(firstCrumbs, c =>
            c.GetProperty("category").GetString() == "Microsoft.AspNetCore.Hosting.Diagnostics"
            && c.GetProperty("message").GetString() == "Request starting GET /ok");

        var second = envelopes[1];
        Assert.Equal("Microsoft.AspNetCore.Diagnostics.DeveloperExceptionPageMiddleware", second.Event.GetProperty("logger").GetString());
        var secondEx = Assert.Single(second.Exceptions.EnumerateArray());
        Assert.Equal("Serilog", secondEx.GetProperty("mechanism").GetProperty("type").GetString());
        Assert.True(secondEx.GetProperty("mechanism").GetProperty("handled").GetBoolean());
    }

    private sealed class Credentials
    {
        public string User { get; set; } = "ada";

        public string Password { get; set; } = "hunter2-secret";

        public override string ToString() => $"Credentials({User})";
    }

    private sealed class SerilogBridgeLoggerProvider : ILoggerProvider
    {
        private readonly global::Serilog.Core.Logger _logger;

        public SerilogBridgeLoggerProvider(MonitorioClient client)
        {
            _logger = new LoggerConfiguration()
                .MinimumLevel.Verbose()
                .WriteTo.Monitorio(client)
                .CreateLogger();
        }

        public Microsoft.Extensions.Logging.ILogger CreateLogger(string categoryName) =>
            new BridgeLogger(_logger.ForContext("SourceContext", categoryName));

        public void Dispose() => _logger.Dispose();

        private sealed class BridgeLogger : Microsoft.Extensions.Logging.ILogger
        {
            private readonly ILogger _logger;

            public BridgeLogger(ILogger logger) => _logger = logger;

            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                if (logLevel == LogLevel.None)
                {
                    return;
                }

                var target = _logger;
                if (eventId.Id != 0 || !string.IsNullOrEmpty(eventId.Name))
                {
                    target = target.ForContext("EventId", new { eventId.Id, eventId.Name }, destructureObjects: true);
                }

                var level = logLevel switch
                {
                    LogLevel.Trace => LogEventLevel.Verbose,
                    LogLevel.Debug => LogEventLevel.Debug,
                    LogLevel.Information => LogEventLevel.Information,
                    LogLevel.Warning => LogEventLevel.Warning,
                    LogLevel.Error => LogEventLevel.Error,
                    LogLevel.Critical => LogEventLevel.Fatal,
                    _ => LogEventLevel.Information,
                };

                var message = formatter(state, exception);
                target.Write(level, exception, "{Message:l}", message);
            }
        }
    }

    private sealed class LoopbackIngestServer : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly Task _loop;
        private readonly ConcurrentQueue<byte[]> _bodies = new();

        public LoopbackIngestServer()
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();

            Url = $"http://127.0.0.1:{port}";
            _listener.Prefixes.Add(Url + "/");
            _listener.Start();
            _loop = Task.Run(ServeAsync);
        }

        public string Url { get; }

        public List<SentEnvelope> Envelopes =>
            _bodies.Select(body => SentEnvelope.Parse(
                new RecordedRequest(new HttpRequestMessage(HttpMethod.Post, Url + "/e"), null) { Bytes = body },
                body)).ToList();

        public void Dispose()
        {
            _listener.Stop();
            _listener.Close();
            try
            {
                _loop.Wait(TimeSpan.FromSeconds(2));
            }
            catch (Exception)
            {
            }
        }

        private async Task ServeAsync()
        {
            while (_listener.IsListening)
            {
                HttpListenerContext context;
                try
                {
                    context = await _listener.GetContextAsync().ConfigureAwait(false);
                }
                catch (Exception)
                {
                    break;
                }

                using var ms = new MemoryStream();
                await context.Request.InputStream.CopyToAsync(ms).ConfigureAwait(false);
                _bodies.Enqueue(ms.ToArray());

                context.Response.StatusCode = 200;
                context.Response.Close();
            }
        }
    }
}
