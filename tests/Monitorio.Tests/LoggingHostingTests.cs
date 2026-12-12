using System.Collections;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Monitorio.Tests;

public class LoggingTests
{
    [Fact]
    public void ErrorLogWithExceptionCapturesILoggerEventWithTemplateParamsAndScope()
    {
        using var harness = new CaptureHarness();
        using var factory = LoggerFactory.Create(b => b.AddMonitorio(harness.Client));
        var logger = factory.CreateLogger("MyApp.Orders");

        Exception thrown;
        try
        {
            throw new InvalidOperationException("payment declined");
        }
        catch (Exception ex)
        {
            thrown = ex;
        }

        using (logger.BeginScope(new Dictionary<string, object?> { ["RequestId"] = "req-42" }))
        {
            logger.LogError(
                new EventId(101, "OrderFailed"),
                thrown,
                "Order {OrderId} failed for {Customer}",
                1001,
                "Ada");
        }

        // Duplicate exception instance through the logger is dropped.
        logger.LogCritical(thrown, "Same exception logged again");

        var envelope = Assert.Single(harness.Envelopes());
        var ev = envelope.Event;

        Assert.Equal("error", ev.GetProperty("level").GetString());
        Assert.Equal("MyApp.Orders", ev.GetProperty("logger").GetString());
        Assert.False(ev.TryGetProperty("message", out _));

        var logentry = ev.GetProperty("logentry");
        Assert.Equal("Order {OrderId} failed for {Customer}", logentry.GetProperty("message").GetString());
        Assert.Equal("Order 1001 failed for Ada", logentry.GetProperty("formatted").GetString());
        var parameters = logentry.GetProperty("params").EnumerateArray().ToList();
        Assert.Equal(2, parameters.Count);
        Assert.Equal(1001, parameters[0].GetInt32());
        Assert.Equal("Ada", parameters[1].GetString());

        var exValue = Assert.Single(envelope.Exceptions.EnumerateArray());
        Assert.Equal("System.InvalidOperationException", exValue.GetProperty("type").GetString());
        Assert.Equal("payment declined", exValue.GetProperty("value").GetString());
        Assert.Equal("ILogger", exValue.GetProperty("mechanism").GetProperty("type").GetString());
        Assert.True(exValue.GetProperty("mechanism").GetProperty("handled").GetBoolean());

        Assert.Equal("101", envelope.Tag("event_id"));
        Assert.Equal("OrderFailed", envelope.Tag("event_name"));

        var extra = ev.GetProperty("extra");
        Assert.Equal(1001, extra.GetProperty("OrderId").GetInt32());
        Assert.Equal("Ada", extra.GetProperty("Customer").GetString());
        Assert.Equal("req-42", extra.GetProperty("scope").GetProperty("RequestId").GetString());
    }

    [Fact]
    public void LogWithoutExceptionCapturesMessageEventAndRespectsOption()
    {
        using var harness = new CaptureHarness();
        using var factory = LoggerFactory.Create(b => b.AddMonitorio(harness.Client, o =>
        {
            o.MinimumEventLevel = LogLevel.Warning;
        }));
        var logger = factory.CreateLogger("MyApp.Storage");

        logger.LogWarning("Volume {Mount} at {Percent}%", "/var", 95);
        logger.LogCritical("Cluster quorum lost");
        logger.Log(LogLevel.Error, 0, "Plain non-template message", null, static (s, _) => s);

        var events = harness.Envelopes().Select(e => e.Event).ToList();
        Assert.Equal(3, events.Count);

        Assert.Equal("warning", events[0].GetProperty("level").GetString());
        Assert.False(events[0].TryGetProperty("exception", out _));
        Assert.Equal("MyApp.Storage", events[0].GetProperty("logger").GetString());
        Assert.Equal("Volume {Mount} at {Percent}%", events[0].GetProperty("logentry").GetProperty("message").GetString());
        Assert.Equal("Volume /var at 95%", events[0].GetProperty("logentry").GetProperty("formatted").GetString());
        Assert.Equal(2, events[0].GetProperty("logentry").GetProperty("params").GetArrayLength());

        Assert.Equal("fatal", events[1].GetProperty("level").GetString());
        Assert.Equal("Cluster quorum lost", events[1].GetProperty("logentry").GetProperty("message").GetString());
        Assert.False(events[1].GetProperty("logentry").TryGetProperty("params", out _));

        Assert.Equal("error", events[2].GetProperty("level").GetString());
        Assert.Equal("Plain non-template message", events[2].GetProperty("logentry").GetProperty("message").GetString());
        Assert.False(events[2].GetProperty("logentry").TryGetProperty("params", out _));

        using var suppressed = new CaptureHarness();
        using var suppressedFactory = LoggerFactory.Create(b => b.AddMonitorio(suppressed.Client, o =>
        {
            o.CaptureMessagesWithoutException = false;
        }));
        suppressedFactory.CreateLogger("MyApp.Storage").LogError("Not an event");
        Assert.Empty(suppressed.Envelopes());
    }

    [Fact]
    public void InformationLogsBecomeBreadcrumbsOnActiveScopeNotEvents()
    {
        using var harness = new CaptureHarness();
        using var factory = LoggerFactory.Create(b =>
        {
            b.SetMinimumLevel(LogLevel.Trace);
            b.AddMonitorio(harness.Client);
        });
        var logger = factory.CreateLogger("MyApp.Checkout");

        Assert.False(logger.IsEnabled(LogLevel.Debug));
        Assert.True(logger.IsEnabled(LogLevel.Information));

        logger.LogDebug("Ignored debug message");
        logger.LogInformation("Loaded cart {CartId}", 77);
        Assert.Empty(harness.Envelopes());

        using (harness.Client.PushScope())
        {
            logger.LogWarning("Retrying step {Step}", 2);
            harness.Client.CaptureException(new InvalidOperationException("checkout failed"));
        }

        harness.Client.CaptureMessage("root event");

        var events = harness.Envelopes().Select(e => e.Event).ToList();
        Assert.Equal(2, events.Count);

        var scopedCrumbs = events[0].GetProperty("breadcrumbs").GetProperty("values").EnumerateArray().ToList();
        Assert.Equal(2, scopedCrumbs.Count);
        Assert.Equal("MyApp.Checkout", scopedCrumbs[0].GetProperty("category").GetString());
        Assert.Equal("Loaded cart 77", scopedCrumbs[0].GetProperty("message").GetString());
        Assert.Equal("info", scopedCrumbs[0].GetProperty("level").GetString());
        Assert.Equal("default", scopedCrumbs[0].GetProperty("type").GetString());
        Assert.Equal("77", scopedCrumbs[0].GetProperty("data").GetProperty("CartId").GetString());

        Assert.Equal("Retrying step 2", scopedCrumbs[1].GetProperty("message").GetString());
        Assert.Equal("warning", scopedCrumbs[1].GetProperty("level").GetString());

        var rootCrumbs = events[1].GetProperty("breadcrumbs").GetProperty("values").EnumerateArray().ToList();
        Assert.Single(rootCrumbs);
        Assert.Equal("Loaded cart 77", rootCrumbs[0].GetProperty("message").GetString());
    }

    [Fact]
    public async Task SdkOwnCategoriesSharedLoggerAndReentrantBeforeSendNeverCaptureOrRecurse()
    {
        var http = new FakeHttpMessageHandler();
        ILogger? appLogger = null;
        var beforeSendCalls = 0;

        var options = new MonitorioOptions
        {
            ApiKey = null,
            IngestKey = CaptureHarness.IngestKey,
            CaptureUnhandledExceptions = false,
            RetryBackoff = TimeSpan.Zero,
            BeforeSend = ev =>
            {
                beforeSendCalls++;
                appLogger?.LogError("Logged from BeforeSend");
                return ev;
            },
        };

        using var client = new MonitorioClient(options, http);
        using var factory = LoggerFactory.Create(b =>
        {
            b.SetMinimumLevel(LogLevel.Trace);
            b.AddMonitorio(client);
        });

        var monitorioLogger = factory.CreateLogger("Monitorio.MonitorioClient");
        Assert.False(monitorioLogger.IsEnabled(LogLevel.Error));
        monitorioLogger.LogError(new Exception("sdk failure"), "SDK internal error");
        monitorioLogger.LogInformation("SDK internal info");

        // SDK logging through an app-provided logger with a non-Monitorio category from the same factory.
        using (var sameFactoryClient = new MonitorioClient(
            new MonitorioOptions
            {
                ApiKey = null,
                IngestKey = null,
                CaptureUnhandledExceptions = false,
                RetryBackoff = TimeSpan.Zero,
            },
            http,
            factory.CreateLogger("MyApp.NonMonitorioCategory")))
        {
            Assert.False(await sameFactoryClient.Monitor("hb").PingAsync());
        }

        // Trigger re-entrancy via BeforeSend logging through the same provider.
        appLogger = factory.CreateLogger("MyApp.App");
        appLogger.LogError("Outer failure");

        Assert.True(client.Flush(TimeSpan.FromSeconds(10)));
        Assert.Equal(1, beforeSendCalls);
        var envelopes = http.Requests
            .Where(r => r.Method == HttpMethod.Post && r.Path.EndsWith("/e", StringComparison.Ordinal))
            .Select(SentEnvelope.Parse)
            .ToList();
        var sent = Assert.Single(envelopes).Event;
        Assert.Equal("Outer failure", sent.GetProperty("logentry").GetProperty("message").GetString());
        Assert.False(sent.TryGetProperty("breadcrumbs", out _));
    }

    [Fact]
    public void BeforeSendCanEditOrClearLogEntryAndDeepCopyProtectsOnThrow()
    {
        using var scrubbed = new CaptureHarness(o => o.BeforeSend = ev =>
        {
            Assert.NotNull(ev.LogEntry);
            ev.LogEntry!.Formatted = "Login for [redacted]";
            ev.LogEntry.Params?.Clear();
            ev.Extra.Clear();
            return ev;
        });
        using (var factory = LoggerFactory.Create(b => b.AddMonitorio(scrubbed.Client)))
        {
            factory.CreateLogger("MyApp.Auth").LogError("Login for {Password}", "hunter2-secret");
        }

        var scrubbedEvent = scrubbed.Event();
        Assert.DoesNotContain("hunter2-secret", scrubbedEvent.GetRawText(), StringComparison.Ordinal);
        Assert.Equal("Login for [redacted]", scrubbedEvent.GetProperty("logentry").GetProperty("formatted").GetString());
        Assert.False(scrubbedEvent.GetProperty("logentry").TryGetProperty("params", out _));

        using var cleared = new CaptureHarness(o => o.BeforeSend = ev =>
        {
            ev.LogEntry = null;
            ev.Message = "[redacted]";
            ev.Extra.Clear();
            return ev;
        });
        using (var factory = LoggerFactory.Create(b => b.AddMonitorio(cleared.Client)))
        {
            factory.CreateLogger("MyApp.Auth").LogError("Token {Token}", "sk_live_secret");
        }

        var clearedEvent = cleared.Event();
        Assert.False(clearedEvent.TryGetProperty("logentry", out _));
        Assert.Equal("[redacted]", clearedEvent.GetProperty("message").GetProperty("formatted").GetString());
        Assert.DoesNotContain("sk_live_secret", clearedEvent.GetRawText(), StringComparison.Ordinal);

        using var throwing = new CaptureHarness(o => o.BeforeSend = ev =>
        {
            ev.LogEntry!.Formatted = "mutated";
            ev.LogEntry.Params![0] = "mutated";
            throw new InvalidOperationException("callback failed");
        });
        using (var factory = LoggerFactory.Create(b => b.AddMonitorio(throwing.Client)))
        {
            factory.CreateLogger("MyApp.Auth").LogError("Order {Id}", 42);
        }

        var originalEvent = throwing.Event();
        Assert.Equal("Order 42", originalEvent.GetProperty("logentry").GetProperty("formatted").GetString());
        Assert.Equal(42, originalEvent.GetProperty("logentry").GetProperty("params")[0].GetInt32());
    }

    [Fact]
    public void OversizedLogEntryParamsStayUnderMaxEventBytes()
    {
        using var harness = new CaptureHarness();
        using var factory = LoggerFactory.Create(b => b.AddMonitorio(harness.Client));
        var logger = factory.CreateLogger("MyApp.Batch");

        var items = Enumerable.Range(0, 200).Select(i => new string('x', 3990) + i).ToList();
        logger.LogError("Batch failed; pending {Pending}, failed {Failed}, retried {Retried}", items, items, items);

        // Heavily escaped characters expand beyond MaxEventBytes even within the 500 KB char budget,
        // exercising the Envelope step that drops logentry.params while keeping message and formatted.
        var escaped = Enumerable.Range(0, 150).Select(_ => new string('\u0001', 3900)).ToList();
        logger.LogError("Escaped batch {A} {B}", escaped, escaped);

        var envelopes = harness.Envelopes();
        Assert.Equal(2, envelopes.Count);
        Assert.True(envelopes[0].PayloadBytes <= Envelope.MaxEventBytes);
        Assert.True(envelopes[1].PayloadBytes <= Envelope.MaxEventBytes);

        var trimmedLogEntry = envelopes[1].Event.GetProperty("logentry");
        Assert.Equal("Escaped batch {A} {B}", trimmedLogEntry.GetProperty("message").GetString());
        Assert.True(trimmedLogEntry.TryGetProperty("formatted", out _));
        Assert.False(trimmedLogEntry.TryGetProperty("params", out _));
        Assert.Contains("logentry params dropped", envelopes[1].Event.GetProperty("extra").GetProperty("_trimmed").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public void CategoryFilterIgnoresOnlyMonitorioSdkCategories()
    {
        using var harness = new CaptureHarness();
        using var factory = LoggerFactory.Create(b => b.AddMonitorio(harness.Client));

        Assert.False(factory.CreateLogger("Monitorio").IsEnabled(LogLevel.Error));
        Assert.False(factory.CreateLogger("Monitorio.MonitorioClient").IsEnabled(LogLevel.Error));
        factory.CreateLogger("Monitorio").LogError("ignored exact");
        factory.CreateLogger("Monitorio.Internal").LogError("ignored nested");
        factory.CreateLogger("MonitorioApp.Billing").LogError("billing error");
        factory.CreateLogger("MonitorioDemo").LogError("demo error");

        var loggers = harness.Envelopes().Select(e => e.Event.GetProperty("logger").GetString()).ToList();
        Assert.Equal(new[] { "MonitorioApp.Billing", "MonitorioDemo" }, loggers);
    }

    [Fact]
    public void IgnoredBreadcrumbCategoriesSkipBreadcrumbsButStillCaptureEvents()
    {
        using var harness = new CaptureHarness();
        var options = new MonitorioLoggingOptions();
        options.IgnoreBreadcrumbCategory("Microsoft.AspNetCore.Hosting.Diagnostics");
        options.IgnoreBreadcrumbCategory("Microsoft.AspNetCore.Server.Kestrel");

        using var provider = new MonitorioLoggerProvider(harness.Client, options);
        using var factory = LoggerFactory.Create(b => b.SetMinimumLevel(LogLevel.Trace).AddProvider(provider));

        var hostingLogger = factory.CreateLogger("Microsoft.AspNetCore.Hosting.Diagnostics");
        var kestrelLogger = factory.CreateLogger("Microsoft.AspNetCore.Server.Kestrel");
        var kestrelSubLogger = factory.CreateLogger("Microsoft.AspNetCore.Server.Kestrel.Connections");
        var otherKestrelLogger = factory.CreateLogger("Microsoft.AspNetCore.Server.KestrelCustom");

        Assert.False(hostingLogger.IsEnabled(LogLevel.Information));
        Assert.True(hostingLogger.IsEnabled(LogLevel.Error));
        Assert.False(kestrelLogger.IsEnabled(LogLevel.Information));
        Assert.True(kestrelSubLogger.IsEnabled(LogLevel.Error));
        Assert.True(otherKestrelLogger.IsEnabled(LogLevel.Information));

        hostingLogger.LogInformation("Request starting /alice?secret=123");
        kestrelLogger.LogError("Kestrel connection failure");
        kestrelSubLogger.LogError("Kestrel sub-category failure");
        otherKestrelLogger.LogInformation("Allowed custom breadcrumb");
        harness.Client.CaptureMessage("marker");

        var envelopes = harness.Envelopes();
        Assert.Equal(3, envelopes.Count);
        Assert.Equal("Microsoft.AspNetCore.Server.Kestrel", envelopes[0].Event.GetProperty("logger").GetString());
        Assert.Equal("Microsoft.AspNetCore.Server.Kestrel.Connections", envelopes[1].Event.GetProperty("logger").GetString());

        var markerCrumbs = envelopes[2].Event.GetProperty("breadcrumbs").GetProperty("values").EnumerateArray().ToList();
        var crumb = Assert.Single(markerCrumbs);
        Assert.Equal("Allowed custom breadcrumb", crumb.GetProperty("message").GetString());
    }

    [Fact]
    public void BeginScopeSupportsStringDictionariesAndSurvivesThrowingScopes()
    {
        using var harness = new CaptureHarness();
        using var factory = LoggerFactory.Create(b => b.AddMonitorio(harness.Client));
        var logger = factory.CreateLogger("MyApp.Scopes");

        using (logger.BeginScope(new Dictionary<string, string> { ["TenantId"] = "t-1" }))
        using (logger.BeginScope(new ThrowingScope()))
        using (logger.BeginScope(new Dictionary<string, object?> { ["Step"] = "charge" }))
        {
            logger.LogError("scope failure");
        }

        var scope = harness.Event().GetProperty("extra").GetProperty("scope");
        Assert.Equal("t-1", scope.GetProperty("TenantId").GetString());
        Assert.Equal(1, scope.GetProperty("Partial").GetInt32());
        Assert.Equal("charge", scope.GetProperty("Step").GetString());
    }

    [Fact]
    public void FormattingFailurePreservesTemplateForEventAndBreadcrumb()
    {
        using var harness = new CaptureHarness();
        using var factory = LoggerFactory.Create(b => b.AddMonitorio(harness.Client));
        var logger = factory.CreateLogger("MyApp.Formatting");

#pragma warning disable CA2017
        logger.LogError("Payment {OrderId} failed for {Customer}", 1001);
#pragma warning restore CA2017
        logger.LogError("Value {V}", new ThrowingToString());
        logger.Log(LogLevel.Error, new EventId(0), "custom-state", null, static (_, _) => throw new FormatException("bad"));
        harness.Client.CaptureMessage("marker");

        var events = harness.Envelopes().Select(e => e.Event).ToList();
        Assert.Equal(4, events.Count);
        Assert.Equal("Payment {OrderId} failed for {Customer}", events[0].GetProperty("logentry").GetProperty("message").GetString());
        Assert.Equal("Value {V}", events[1].GetProperty("logentry").GetProperty("message").GetString());
        Assert.Equal("custom-state", events[2].GetProperty("logentry").GetProperty("message").GetString());

        var crumbs = events[3].GetProperty("breadcrumbs").GetProperty("values").EnumerateArray().ToList();
        Assert.Equal(3, crumbs.Count);
        Assert.Equal("Payment {OrderId} failed for {Customer}", crumbs[0].GetProperty("message").GetString());
        Assert.Equal("Value {V}", crumbs[1].GetProperty("message").GetString());
        Assert.Equal("custom-state", crumbs[2].GetProperty("message").GetString());
    }

    [Fact]
    public void LogBreadcrumbsCapMessageAndDataOnCreation()
    {
        MonitorioBreadcrumb? captured = null;
        using var harness = new CaptureHarness(o => o.BeforeSend = ev =>
        {
            captured = Assert.Single(ev.Breadcrumbs);
            return ev;
        });
        using var factory = LoggerFactory.Create(b => b.AddMonitorio(harness.Client));
        var logger = factory.CreateLogger("MyApp.Http");

        var state = Enumerable.Range(0, 130)
            .Select(i => new KeyValuePair<string, object?>($"k{i}", new string('v', 10_000)))
            .Append(new KeyValuePair<string, object?>("{OriginalFormat}", "huge"))
            .ToList();
        logger.Log(LogLevel.Information, 0, state, null, static (_, _) => new string('m', 20_000));
        harness.Client.CaptureMessage("check");

        Assert.Single(harness.Envelopes());
        Assert.NotNull(captured);
        Assert.Equal(EventBuilder.MaxMessageLength, captured!.Message!.Length);
        Assert.NotNull(captured.Data);
        Assert.Equal(100, captured.Data!.Count);
        Assert.All(captured.Data.Values, v => Assert.Equal(EventBuilder.MaxValueLength, v.Length));
    }

    [Fact]
    public void IgnoredCategoriesAndCategoryInterceptorsBypassDefaultEventsAndBreadcrumbs()
    {
        using var harness = new CaptureHarness();
        var intercepted = new List<(LogLevel Level, EventId EventId, Exception? Exception)>();
        var options = new MonitorioLoggingOptions
        {
            MinimumEventLevel = LogLevel.Information,
            MinimumBreadcrumbLevel = LogLevel.Information,
        };
        options.IgnoreCategory("Ignored.All");
        options.IgnoreBreadcrumbCategory("Ignored.Crumbs");
        options.AddCategoryInterceptor("Intercepted.Category", (_, level, eventId, ex) => intercepted.Add((level, eventId, ex)));

        using var provider = new MonitorioLoggerProvider(harness.Client, options);

        var ignoredAll = provider.CreateLogger("Ignored.All.Sub");
        Assert.False(ignoredAll.IsEnabled(LogLevel.Error));
        ignoredAll.LogError(new InvalidOperationException("dropped"), "dropped");

        var ignoredCrumbs = provider.CreateLogger("Ignored.Crumbs.Sub");
        ignoredCrumbs.LogInformation("event-only");

        var boom = new InvalidOperationException("intercepted");
        var interceptedLogger = provider.CreateLogger("Intercepted.Category");
        Assert.True(interceptedLogger.IsEnabled(LogLevel.Error));
        interceptedLogger.LogError(new EventId(1, "UnhandledException"), boom, "intercepted");

        var single = Assert.Single(intercepted);
        Assert.Equal(LogLevel.Error, single.Level);
        Assert.Equal("UnhandledException", single.EventId.Name);
        Assert.Same(boom, single.Exception);

        var ev = Assert.Single(harness.Envelopes()).Event;
        Assert.Equal("Ignored.Crumbs.Sub", ev.GetProperty("logger").GetString());
        Assert.False(ev.TryGetProperty("breadcrumbs", out _));
    }

    [Fact]
    public void LogParametersAndScopeValuesAreSentAsTextWithoutReadingTheirProperties()
    {
        using var harness = new CaptureHarness();
        using var factory = LoggerFactory.Create(b => b.AddMonitorio(harness.Client));
        var logger = factory.CreateLogger("MyApp.Auth");

        var account = new Account("ada");
        var actor = new Account("grace");
        var listed = new Account("joan");
        var lazy = new LazySequence();

        using (logger.BeginScope(new Dictionary<string, object?> { ["Actor"] = actor, ["Attempt"] = 3 }))
        {
            logger.LogError(
                "Login failed for {Account} from {Addresses} after {Tries} tries, codes {Codes}, seen {Seen}, pending {Pending}",
                account,
                new List<string> { "10.0.0.1", "10.0.0.2" },
                3,
                new[] { 401, 403 },
                new object?[] { 1, listed, null },
                lazy);
        }

        var ev = harness.Event();
        var raw = ev.GetRawText();
        Assert.DoesNotContain("PasswordHash", raw);
        Assert.DoesNotContain("bcrypt", raw);

        // Nothing but ToString() ran on the objects, and it ran once for the event.
        Assert.All(new[] { account, actor, listed }, a => Assert.Equal(0, a.GetterCalls));
        Assert.Equal(1, actor.ToStringCalls);
        Assert.InRange(account.ToStringCalls, 1, 2); // the framework formats the message, the provider reads the value once
        Assert.Equal(1, lazy.Enumerations); // by the framework's formatter only

        // SendDefaultPii is off: the IP addresses in the list are masked, the list stays a list.
        var parameters = ev.GetProperty("logentry").GetProperty("params");
        Assert.Equal(
            """["Account(ada)",["[Filtered]","[Filtered]"],3,[401,403],[1,"Account(joan)",null],"LazySequence"]""",
            parameters.GetRawText());

        var extra = ev.GetProperty("extra");
        Assert.Equal("Account(ada)", extra.GetProperty("Account").GetString());
        Assert.Equal("""["[Filtered]","[Filtered]"]""", extra.GetProperty("Addresses").GetRawText());
        Assert.Equal(3, extra.GetProperty("Tries").GetInt32());
        Assert.Equal("[401,403]", extra.GetProperty("Codes").GetRawText());
        Assert.Equal("LazySequence", extra.GetProperty("Pending").GetString());
        Assert.Equal("Account(grace)", extra.GetProperty("scope").GetProperty("Actor").GetString());
        Assert.Equal(3, extra.GetProperty("scope").GetProperty("Attempt").GetInt32());
    }

    [Fact]
    public async Task AnHttpClientThatLogsItsFailuresDoesNotFeedFailedSendsBackIntoMonitorio()
    {
        // A port nothing listens on: every send is refused at once.
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        ILoggerFactory? factory = null;
        var handler = new ErrorLoggingHandler(() => factory) { InnerHandler = new SocketsHttpHandler() };
        using var http = new HttpClient(handler);
        using var client = new MonitorioClient(http, new MonitorioOptions
        {
            ApiKey = CaptureHarness.ApiKey,
            IngestKey = CaptureHarness.IngestKey,
            IngestUrl = $"http://127.0.0.1:{port}",
            CaptureUnhandledExceptions = false,
        });
        using var logging = factory = LoggerFactory.Create(b => b.AddMonitorio(client));

        Assert.NotNull(client.CaptureException(new InvalidOperationException("the only real error")));

        // Each flush would let one more generation of "send failed" events through.
        for (var i = 0; i < 5; i++)
        {
            Assert.True(await client.FlushAsync(TimeSpan.FromSeconds(10)));
        }

        // One event: the first attempt and the one retry of a refused connection.
        Assert.InRange(handler.Posts, 1, 2);
        Assert.Equal(handler.Posts, handler.Logged);
        client.ConfigureScope(scope => Assert.Empty(scope.Breadcrumbs));

        // The same handler logging outside a Monitor.io send is still captured.
        handler.Log("payment gateway unreachable");
        Assert.True(await client.FlushAsync(TimeSpan.FromSeconds(10)));
        Assert.InRange(handler.Posts, 2, 4);
    }

    private sealed class ErrorLoggingHandler : DelegatingHandler
    {
        private readonly Func<ILoggerFactory?> _factory;
        private int _posts;
        private int _logged;

        public ErrorLoggingHandler(Func<ILoggerFactory?> factory) => _factory = factory;

        public int Posts => Volatile.Read(ref _posts);

        public int Logged => Volatile.Read(ref _logged);

        public void Log(string message) =>
            _factory()?.CreateLogger("MyApp.Http").LogError(new HttpRequestException(message), "HTTP request failed: {Reason}", message);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _posts);
            try
            {
                return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            }
            catch (HttpRequestException ex)
            {
                Interlocked.Increment(ref _logged);
                _factory()?.CreateLogger("MyApp.Http").LogError(ex, "HTTP request to {Host} failed", request.RequestUri?.Host);
                throw;
            }
        }
    }

    private sealed class Account
    {
        private readonly string _name;

        public Account(string name) => _name = name;

        public int GetterCalls { get; private set; }

        public int ToStringCalls { get; private set; }

        public string Name
        {
            get
            {
                GetterCalls++;
                return _name;
            }
        }

        public string PasswordHash
        {
            get
            {
                GetterCalls++;
                return "bcrypt$2b$12$abcdefghijklmnopqrstuv";
            }
        }

        public override string ToString()
        {
            ToStringCalls++;
            return $"Account({_name})";
        }
    }

    private sealed class LazySequence : IEnumerable<string>
    {
        public int Enumerations { get; private set; }

        public IEnumerator<string> GetEnumerator()
        {
            Enumerations++;
            yield return "o-1";
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        public override string ToString() => "LazySequence";
    }

    private sealed class ThrowingScope : IEnumerable<KeyValuePair<string, object?>>
    {
        public IEnumerator<KeyValuePair<string, object?>> GetEnumerator()
        {
            yield return new KeyValuePair<string, object?>("Partial", 1);
            throw new InvalidOperationException("enumerator failed");
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class ThrowingToString
    {
        public override string ToString() => throw new InvalidOperationException("ToString failed");
    }
}

[Collection("env")]
public class HostingTests
{
    [Fact]
    public void DiRegistrationIsIdempotentAndAppliesConfigPrecedence()
    {
        var saved = SaveEnv(
            "MONITORIO_INGEST_KEY",
            "MONITORIO_API_KEY",
            "MONITORIO_RELEASE",
            "CRONITOR_INGEST_KEY",
            "CRONITOR_API_KEY",
            "CRONITOR_RELEASE");
        try
        {
            Environment.SetEnvironmentVariable("MONITORIO_INGEST_KEY", "env-ingest-key");
            Environment.SetEnvironmentVariable("MONITORIO_API_KEY", "env-api-key");
            Environment.SetEnvironmentVariable("MONITORIO_RELEASE", "env-release");
            Environment.SetEnvironmentVariable("CRONITOR_INGEST_KEY", null);
            Environment.SetEnvironmentVariable("CRONITOR_API_KEY", null);
            Environment.SetEnvironmentVariable("CRONITOR_RELEASE", null);

            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Cronitor:IngestKey"] = "legacy-ingest-key",
                    ["Cronitor:ApiVersion"] = "2020-10-01",
                    ["Monitorio:IngestKey"] = "cfg-ingest-key",
                    ["Monitorio:ApiKey"] = "cfg-api-key",
                    ["Monitorio:Environment"] = "cfg-env",
                    ["Monitorio:IngestUrl"] = "https://eu.cronitor.link",
                    ["Monitorio:Release"] = "cfg-release",
                    ["Monitorio:SampleRate"] = "0.5",
                    ["Monitorio:SendDefaultPii"] = "true",
                    ["Monitorio:MaxBreadcrumbs"] = "25",
                    ["Monitorio:CaptureUnhandledExceptions"] = "false",
                    ["Monitorio:CaptureExceptions"] = "false",
                })
                .Build();

            var services = new ServiceCollection();
            services.AddSingleton<IConfiguration>(config);
            services.AddLogging();
            services.AddMonitorio(o => o.Release = "callback-release");
            services.AddMonitorio(o => o.ApiKey = "callback-api-key");

            Assert.Equal(1, services.Count(d => d.ServiceType == typeof(MonitorioClient)));
            Assert.Equal(1, services.Count(d => d.ServiceType == typeof(IHostedService)));
            Assert.Equal(1, services.Count(d => d.ServiceType == typeof(ILoggerProvider) && IsMonitorioProvider(d)));

            using var provider = services.BuildServiceProvider();
            var first = provider.GetRequiredService<MonitorioClient>();
            var second = provider.GetRequiredService<MonitorioClient>();
            Assert.Same(first, second);

            Assert.Equal("cfg-ingest-key", first.Options.IngestKey);
            Assert.Equal("callback-api-key", first.Options.ApiKey);
            Assert.Equal("2020-10-01", first.Options.ApiVersion);
            Assert.Equal("cfg-env", first.Options.Environment);
            Assert.Equal("https://eu.cronitor.link", first.Options.IngestUrl);
            Assert.Equal("callback-release", first.Options.Release);
            Assert.Equal(0.5, first.Options.SampleRate);
            Assert.True(first.Options.SendDefaultPii);
            Assert.Equal(25, first.Options.MaxBreadcrumbs);
            Assert.False(first.Options.CaptureUnhandledExceptions);
            Assert.False(first.Options.CaptureExceptions);

            // Invalid configuration values are ignored.
            var badConfig = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Monitorio:SampleRate"] = "not-a-number",
                    ["Monitorio:MaxBreadcrumbs"] = "-10",
                    ["Monitorio:SendDefaultPii"] = "maybe",
                    ["Monitorio:CaptureExceptions"] = "nah",
                })
                .Build();
            var badServices = new ServiceCollection();
            badServices.AddSingleton<IConfiguration>(badConfig);
            badServices.AddMonitorio(o => o.CaptureUnhandledExceptions = false);
            using var badProvider = badServices.BuildServiceProvider();
            var badClient = badProvider.GetRequiredService<MonitorioClient>();
            Assert.Equal(1.0, badClient.Options.SampleRate);
            Assert.Equal(MonitorioOptions.DefaultMaxBreadcrumbs, badClient.Options.MaxBreadcrumbs);
            Assert.False(badClient.Options.SendDefaultPii);
            Assert.True(badClient.Options.CaptureExceptions);

            using var existingClient = new MonitorioClient(new MonitorioOptions { CaptureUnhandledExceptions = false }, new FakeHttpMessageHandler());
            var existingServices = new ServiceCollection();
            existingServices.AddMonitorio(existingClient);
            existingServices.AddMonitorio(existingClient);
            Assert.Equal(1, existingServices.Count(d => d.ServiceType == typeof(MonitorioClient)));
            Assert.Equal(1, existingServices.Count(d => d.ServiceType == typeof(IHostedService)));
            Assert.Equal(1, existingServices.Count(d => d.ServiceType == typeof(ILoggerProvider) && IsMonitorioProvider(d)));
            using var existingProvider = existingServices.BuildServiceProvider();
            Assert.Same(existingClient, existingProvider.GetRequiredService<MonitorioClient>());
        }
        finally
        {
            RestoreEnv(saved);
        }
    }

    [Fact]
    public async Task HostEnvironmentAppliesToErrorEventsButNotTelemetryPings()
    {
        var saved = SaveEnv("MONITORIO_ENVIRONMENT", "CRONITOR_ENVIRONMENT", "DOTNET_ENVIRONMENT", "ASPNETCORE_ENVIRONMENT");
        try
        {
            Environment.SetEnvironmentVariable("MONITORIO_ENVIRONMENT", null);
            Environment.SetEnvironmentVariable("CRONITOR_ENVIRONMENT", null);
            Environment.SetEnvironmentVariable("DOTNET_ENVIRONMENT", "Development");
            Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", null);

            using var server = new LoopbackIngestServer();

            var builder = Host.CreateApplicationBuilder();
            builder.Environment.EnvironmentName = "Staging";
            builder.UseMonitorio(o =>
            {
                o.ApiKey = CaptureHarness.ApiKey;
                o.IngestKey = CaptureHarness.IngestKey;
                o.IngestUrl = server.Url;
                o.CaptureUnhandledExceptions = false;
                o.RetryBackoff = TimeSpan.Zero;
            });

            using var host = builder.Build();
            var client = host.Services.GetRequiredService<MonitorioClient>();
            Assert.Null(client.Options.Environment);

            Assert.True(await client.Monitor("hb-test").PingAsync());
            var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("MyApp.Host");
            logger.LogError("Host error event");
            Assert.True(await client.FlushAsync(TimeSpan.FromSeconds(10)));

            var ping = Assert.Single(server.Pings);
            Assert.DoesNotContain("env=", ping.Query, StringComparison.Ordinal);

            var ev = Assert.Single(server.Envelopes).Event;
            Assert.Equal("staging", ev.GetProperty("environment").GetString());

            // Custom environment names are kept as-is and IHostBuilder.UseMonitorio wires up the same way.
            using var customServer = new LoopbackIngestServer();
            using var defaultHost = Host.CreateDefaultBuilder()
                .UseEnvironment("QA-East")
                .UseMonitorio(o =>
                {
                    o.IngestKey = CaptureHarness.IngestKey;
                    o.IngestUrl = customServer.Url;
                    o.CaptureUnhandledExceptions = false;
                })
                .Build();
            defaultHost.Services.GetRequiredService<ILoggerFactory>().CreateLogger("MyApp.Legacy").LogError("Legacy host error");
            Assert.True(await defaultHost.Services.GetRequiredService<MonitorioClient>().FlushAsync(TimeSpan.FromSeconds(10)));

            var customEvent = Assert.Single(customServer.Envelopes).Event;
            Assert.Equal("QA-East", customEvent.GetProperty("environment").GetString());
        }
        finally
        {
            RestoreEnv(saved);
        }
    }

    [Fact]
    public async Task BackgroundServiceCrashProducesExactlyOneEventFlushedOnHostStop()
    {
        using var server = new LoopbackIngestServer();

        var worker = new CrashingWorker();
        var builder = Host.CreateApplicationBuilder();
        builder.UseMonitorio(o =>
        {
            o.IngestKey = CaptureHarness.IngestKey;
            o.IngestUrl = server.Url;
            o.CaptureUnhandledExceptions = true;
        });
        builder.Services.AddSingleton<IHostedService>(worker);

        using var host = builder.Build();
        var client = host.Services.GetRequiredService<MonitorioClient>();
        var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
        var stopping = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var _ = lifetime.ApplicationStopping.Register(() => stopping.TrySetResult());

        await host.StartAsync();
        await stopping.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await host.StopAsync();

        // MonitorioHostedService.StopAsync flushed before Dispose ran.
        var envelope = Assert.Single(server.Envelopes);
        var ev = envelope.Event;

        Assert.Equal("error", ev.GetProperty("level").GetString());
        Assert.Equal("BackgroundService failed", ev.GetProperty("logentry").GetProperty("message").GetString());

        var exValue = Assert.Single(envelope.Exceptions.EnumerateArray());
        Assert.Equal("System.InvalidOperationException", exValue.GetProperty("type").GetString());
        Assert.Equal("worker exploded", exValue.GetProperty("value").GetString());
        Assert.Equal("ILogger", exValue.GetProperty("mechanism").GetProperty("type").GetString());

        // Nothing in the application handled it: the host logged it and is stopping because of it.
        Assert.False(exValue.GetProperty("mechanism").GetProperty("handled").GetBoolean());
        Assert.Contains(
            exValue.GetProperty("stacktrace").GetProperty("frames").EnumerateArray(),
            f => (f.GetProperty("module").GetString() ?? string.Empty).Contains(nameof(CrashingWorker), StringComparison.Ordinal)
                && f.GetProperty("function").GetString() == "ExecuteAsync");

        // Re-capturing the same exception instance (as the unhandled-exception hook would) sends no second event.
        new GlobalHooks(client).OnUnhandledException(null, new UnhandledExceptionEventArgs(worker.Thrown!, isTerminating: true));
        Assert.Single(server.Envelopes);
    }

    [Fact]
    public void DiRegistrationConsistencySharesSingleClientAndExplicitClientWins()
    {
        // services.AddMonitorio(options) followed by services.AddMonitorio(client) replaces the client.
        using (var harness = new CaptureHarness())
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddMonitorio(o => o.CaptureUnhandledExceptions = false);
            services.AddMonitorio(harness.Client);

            Assert.Equal(1, services.Count(d => d.ServiceType == typeof(MonitorioClient)));
            Assert.Equal(1, services.Count(d => d.ServiceType == typeof(IHostedService)));
            Assert.Equal(1, services.Count(d => d.ServiceType == typeof(ILoggerProvider) && IsMonitorioProvider(d)));

            var provider = services.BuildServiceProvider();
            Assert.Same(harness.Client, provider.GetRequiredService<MonitorioClient>());
            provider.GetRequiredService<ILoggerFactory>().CreateLogger("MyApp").LogError("via replaced client");
            provider.Dispose();

            // Host/DI disposal must not dispose an app-supplied client.
            harness.Client.CaptureMessage("after dispose");
            Assert.Equal(2, harness.Envelopes().Count);
        }

        // UseMonitorio followed by Logging.AddMonitorio(client, options) replaces both client and provider options.
        using (var harness = new CaptureHarness())
        {
            var builder = Host.CreateApplicationBuilder();
            builder.UseMonitorio(o => o.CaptureUnhandledExceptions = false);
            builder.Logging.AddMonitorio(harness.Client, o => o.MinimumEventLevel = LogLevel.Warning);

            using var host = builder.Build();
            var loggerProvider = Assert.Single(host.Services.GetServices<ILoggerProvider>().OfType<MonitorioLoggerProvider>());
            Assert.Same(harness.Client, host.Services.GetRequiredService<MonitorioClient>());
            Assert.Same(harness.Client, loggerProvider.Client);
            Assert.Equal(LogLevel.Warning, loggerProvider.Options.MinimumEventLevel);
            Assert.Single(host.Services.GetServices<IHostedService>().OfType<MonitorioHostedService>());

            host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("MyApp").LogWarning("disk {Pct}%", 95);
            Assert.Single(harness.Envelopes());
        }

        // Logging.AddMonitorio(client) followed by services.AddMonitorio() keeps the explicit client everywhere.
        using (var harness = new CaptureHarness())
        {
            var services = new ServiceCollection();
            services.AddLogging(b => b.AddMonitorio(harness.Client));
            services.AddMonitorio(o => o.CaptureUnhandledExceptions = false);

            using var provider = services.BuildServiceProvider();
            var diClient = provider.GetRequiredService<MonitorioClient>();
            var loggerProvider = Assert.Single(provider.GetServices<ILoggerProvider>().OfType<MonitorioLoggerProvider>());
            Assert.Same(harness.Client, diClient);
            Assert.Same(harness.Client, loggerProvider.Client);
            Assert.Single(provider.GetServices<IHostedService>().OfType<MonitorioHostedService>());
        }

        // Logging.AddMonitorio() without services.AddMonitorio() builds cleanly and registers client + hosted service.
        {
            var builder = Host.CreateApplicationBuilder();
            builder.Logging.AddMonitorio();

            using var host = builder.Build();
            var client = host.Services.GetRequiredService<MonitorioClient>();
            var loggerProvider = Assert.Single(host.Services.GetServices<ILoggerProvider>().OfType<MonitorioLoggerProvider>());
            Assert.Same(client, loggerProvider.Client);
            Assert.Single(host.Services.GetServices<IHostedService>().OfType<MonitorioHostedService>());
        }

        // Later Logging.AddMonitorio(client2) replaces client1 and its provider options.
        using (var h1 = new CaptureHarness())
        using (var h2 = new CaptureHarness())
        {
            var services = new ServiceCollection();
            services.AddLogging(b =>
            {
                b.AddMonitorio(h1.Client, o => o.MinimumEventLevel = LogLevel.Warning);
                b.AddMonitorio(h2.Client);
            });

            using var provider = services.BuildServiceProvider();
            var loggerProvider = Assert.Single(provider.GetServices<ILoggerProvider>().OfType<MonitorioLoggerProvider>());
            Assert.Same(h2.Client, provider.GetRequiredService<MonitorioClient>());
            Assert.Same(h2.Client, loggerProvider.Client);
            Assert.Equal(LogLevel.Error, loggerProvider.Options.MinimumEventLevel);
        }
    }

    [Fact]
    public async Task HostEnvironmentAppliesToAppSuppliedClientFromHostStart()
    {
        var saved = SaveEnv("MONITORIO_ENVIRONMENT", "CRONITOR_ENVIRONMENT", "DOTNET_ENVIRONMENT", "ASPNETCORE_ENVIRONMENT");
        try
        {
            Environment.SetEnvironmentVariable("MONITORIO_ENVIRONMENT", null);
            Environment.SetEnvironmentVariable("CRONITOR_ENVIRONMENT", null);
            Environment.SetEnvironmentVariable("DOTNET_ENVIRONMENT", null);
            Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", null);

            using var harness = new CaptureHarness();
            var builder = Host.CreateApplicationBuilder();
            builder.Environment.EnvironmentName = "Staging";
            builder.Services.AddMonitorio(harness.Client);

            using var host = builder.Build();
            await host.StartAsync();

            harness.Client.CaptureMessage("direct capture");
            await host.StopAsync();

            Assert.Null(harness.Client.Options.Environment);
            Assert.Equal("staging", harness.Event().GetProperty("environment").GetString());
        }
        finally
        {
            RestoreEnv(saved);
        }
    }

    [Fact]
    public void HostLogFiltersApplyToMonitorioAndTheMonitorioConfigSectionOverridesThem()
    {
        static JsonElement ErrorAfterInformation(CaptureHarness harness, Dictionary<string, string?> logging)
        {
            var builder = Host.CreateApplicationBuilder();
            builder.Configuration.AddInMemoryCollection(logging);
            builder.Services.AddMonitorio(harness.Client);

            using var host = builder.Build();
            var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("MyApp.Orders");
            logger.LogInformation("Loaded order {OrderId}", 1001);
            logger.LogError("Order failed");
            return harness.Event();
        }

        // The host's filter holds Information back, for Monitor.io as for every other provider.
        using (var harness = new CaptureHarness())
        {
            var ev = ErrorAfterInformation(harness, new Dictionary<string, string?>
            {
                ["Logging:LogLevel:Default"] = "Warning",
            });
            Assert.False(ev.TryGetProperty("breadcrumbs", out _));
        }

        // The Monitorio section gives Monitor.io more than the host default...
        using (var harness = new CaptureHarness())
        {
            var ev = ErrorAfterInformation(harness, new Dictionary<string, string?>
            {
                ["Logging:LogLevel:Default"] = "Warning",
                ["Logging:Monitorio:LogLevel:Default"] = "Information",
            });
            var crumb = Assert.Single(ev.GetProperty("breadcrumbs").GetProperty("values").EnumerateArray());
            Assert.Equal("Loaded order 1001", crumb.GetProperty("message").GetString());
        }

        // ...or less.
        using (var harness = new CaptureHarness())
        {
            var ev = ErrorAfterInformation(harness, new Dictionary<string, string?>
            {
                ["Logging:LogLevel:Default"] = "Information",
                ["Logging:Monitorio:LogLevel:Default"] = "Error",
            });
            Assert.False(ev.TryGetProperty("breadcrumbs", out _));
        }
    }

    [Fact]
    public void FrameworkCategoriesHeldAtWarningByTheHostAddNoBreadcrumbs()
    {
        using var harness = new CaptureHarness();
        var builder = Host.CreateApplicationBuilder();

        // The usual appsettings.json: the application at Information, the noisy framework categories at Warning.
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Logging:LogLevel:Default"] = "Information",
            ["Logging:LogLevel:Microsoft.AspNetCore"] = "Warning",
            ["Logging:LogLevel:Microsoft.EntityFrameworkCore"] = "Warning",
            ["Logging:LogLevel:System.Net.Http.HttpClient"] = "Warning",
        });
        builder.Services.AddMonitorio(harness.Client);

        using var host = builder.Build();
        var factory = host.Services.GetRequiredService<ILoggerFactory>();
        var requests = factory.CreateLogger("Microsoft.AspNetCore.Hosting.Diagnostics");
        var sql = factory.CreateLogger("Microsoft.EntityFrameworkCore.Database.Command");
        var http = factory.CreateLogger("System.Net.Http.HttpClient.payments.LogicalHandler");
        var app = factory.CreateLogger("MyApp.Orders");

        Assert.False(requests.IsEnabled(LogLevel.Information));
        Assert.False(sql.IsEnabled(LogLevel.Information));
        Assert.False(http.IsEnabled(LogLevel.Information));
        Assert.True(app.IsEnabled(LogLevel.Information));

        requests.LogInformation("Request starting HTTP/1.1 GET https://shop.example/pay?card=4111111111111111&session_token=s3cr3t");
        sql.LogInformation("Executed DbCommand (2ms) [Parameters=[@p0='ada@example.com'], CommandType='Text'] SELECT 1");
        http.LogInformation("Start processing HTTP request GET https://api.example/charge?api_key=sk_live_abc123");
        app.LogInformation("Loading order {OrderId}", 1001);
        http.LogWarning("Slow response from payments");
        app.LogError("Order failed");

        var crumbs = harness.Event().GetProperty("breadcrumbs").GetProperty("values").EnumerateArray()
            .Select(c => c.GetProperty("message").GetString())
            .ToList();
        Assert.Equal(new[] { "Loading order 1001", "Slow response from payments" }, crumbs);
    }

    [Fact]
    public async Task HostStopAgainstHungEndpointDoesNotWaitTwice()
    {
        using var hungServer = new HungHttpServer();
        var builder = Host.CreateApplicationBuilder();
        builder.UseMonitorio(o =>
        {
            o.IngestKey = CaptureHarness.IngestKey;
            o.IngestUrl = hungServer.Url;
            o.IngestTimeout = TimeSpan.FromSeconds(30);
            o.CaptureUnhandledExceptions = false;
        });

        var host = builder.Build();
        await host.StartAsync();
        host.Services.GetRequiredService<MonitorioClient>().CaptureMessage("hung event");
        await hungServer.FirstRequestReceived.WaitAsync(TimeSpan.FromSeconds(5));

        var total = Stopwatch.StartNew();
        await host.StopAsync();
        var disposeWatch = Stopwatch.StartNew();
        host.Dispose();
        disposeWatch.Stop();
        total.Stop();

        Assert.True(disposeWatch.Elapsed < TimeSpan.FromSeconds(1), $"host.Dispose waited {disposeWatch.ElapsedMilliseconds}ms");
        Assert.True(total.Elapsed < TimeSpan.FromSeconds(3), $"host stop + dispose took {total.ElapsedMilliseconds}ms");
    }

    [Fact]
    public async Task AClientRegistrationThatNeedsTheLoggerFactoryBuildsAndCaptures()
    {
        var http = new FakeHttpMessageHandler();
        var created = 0;
        var services = new ServiceCollection();

        // The client asks for a logger, the logger factory asks for the Monitor.io provider, and
        // the provider needs the client. IHttpClientFactory.CreateClient has the same shape.
        services.AddSingleton(sp =>
        {
            created++;
            return new MonitorioClient(
                new MonitorioOptions
                {
                    ApiKey = CaptureHarness.ApiKey,
                    IngestKey = CaptureHarness.IngestKey,
                    CaptureUnhandledExceptions = false,
                },
                http,
                sp.GetRequiredService<ILogger<MonitorioClient>>());
        });
        services.AddLogging(b => b.SetMinimumLevel(LogLevel.Debug).AddMonitorio());
        using var provider = services.BuildServiceProvider();

        // Resolved on another thread with a time limit: the cycle does not throw, it never returns.
        var resolving = Task.Run(() => provider.GetRequiredService<ILoggerFactory>());
        Assert.True(
            ReferenceEquals(resolving, await Task.WhenAny(resolving, Task.Delay(TimeSpan.FromSeconds(20)))),
            "building the logger factory did not finish");
        var logger = (await resolving).CreateLogger("MyApp.Orders");
        logger.LogDebug("below the breadcrumb level");
        Assert.Equal(0, created); // the provider asks for the client when it first has something for it

        logger.LogError(new InvalidOperationException("boom"), "Order {Id} failed", 7);
        Assert.Equal(1, created);

        var client = provider.GetRequiredService<MonitorioClient>();
        Assert.Same(client, provider.GetServices<ILoggerProvider>().OfType<MonitorioLoggerProvider>().Single().Client);
        Assert.True(await client.FlushAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(1, created);
        lock (http.Requests)
        {
            var post = Assert.Single(http.Requests, r => r.Method == HttpMethod.Post);
            Assert.Equal("Order {Id} failed", SentEnvelope.Parse(post).Event.GetProperty("logentry").GetProperty("message").GetString());
        }
    }

    private sealed class HungHttpServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _cts = new();
        private readonly ConcurrentBag<TcpClient> _clients = new();
        private readonly TaskCompletionSource _received = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Task _loop;

        public HungHttpServer()
        {
            _listener.Start();
            Url = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";
            _loop = Task.Run(AcceptAsync);
        }

        public string Url { get; }

        public Task FirstRequestReceived => _received.Task;

        public void Dispose()
        {
            _cts.Cancel();
            _listener.Stop();
            foreach (var client in _clients)
            {
                try
                {
                    client.Dispose();
                }
                catch (Exception)
                {
                }
            }

            try
            {
                _loop.Wait(TimeSpan.FromSeconds(2));
            }
            catch (Exception)
            {
            }

            _cts.Dispose();
        }

        private async Task AcceptAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    break;
                }

                _clients.Add(client);
                _received.TrySetResult();
            }
        }
    }

    private static bool IsMonitorioProvider(ServiceDescriptor descriptor) =>
        descriptor.ImplementationType == typeof(MonitorioLoggerProvider)
        || descriptor.ImplementationInstance is MonitorioLoggerProvider
        || descriptor.ImplementationFactory?.Method.ReturnType == typeof(MonitorioLoggerProvider);

    private static Dictionary<string, string?> SaveEnv(params string[] names) =>
        names.ToDictionary(n => n, Environment.GetEnvironmentVariable);

    private static void RestoreEnv(Dictionary<string, string?> saved)
    {
        foreach (var pair in saved)
        {
            Environment.SetEnvironmentVariable(pair.Key, pair.Value);
        }
    }

    private sealed class CrashingWorker : BackgroundService
    {
        public Exception? Thrown { get; private set; }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            await Task.Delay(25, stoppingToken);
            Thrown = new InvalidOperationException("worker exploded");
            throw Thrown;
        }
    }

    private sealed class LoopbackIngestServer : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly Task _loop;
        private readonly ConcurrentQueue<CapturedRequest> _requests = new();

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
            _requests.Where(r => r.Method == "POST" && r.Path.EndsWith("/e", StringComparison.Ordinal))
                .Select(r => SentEnvelope.Parse(
                    new RecordedRequest(new HttpRequestMessage(HttpMethod.Post, Url + r.Path + r.Query), null) { Bytes = r.Body },
                    r.Body))
                .ToList();

        public List<CapturedRequest> Pings =>
            _requests.Where(r => r.Method == "GET" && r.Path.StartsWith("/p/", StringComparison.Ordinal)).ToList();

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

                using var body = new MemoryStream();
                await context.Request.InputStream.CopyToAsync(body).ConfigureAwait(false);
                _requests.Enqueue(new CapturedRequest(
                    context.Request.HttpMethod,
                    context.Request.Url?.AbsolutePath ?? string.Empty,
                    context.Request.Url?.Query ?? string.Empty,
                    body.ToArray()));

                context.Response.StatusCode = 200;
                context.Response.Close();
            }
        }
    }

    private sealed record CapturedRequest(string Method, string Path, string Query, byte[] Body);
}
