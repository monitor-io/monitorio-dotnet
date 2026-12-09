using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Cronitor.Tests;

public class LoggingTests
{
    [Fact]
    public void ErrorLogWithExceptionCapturesILoggerEventWithTemplateParamsAndScope()
    {
        using var harness = new CaptureHarness();
        using var factory = LoggerFactory.Create(b => b.AddCronitor(harness.Client));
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
        using var factory = LoggerFactory.Create(b => b.AddCronitor(harness.Client, o =>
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
        using var suppressedFactory = LoggerFactory.Create(b => b.AddCronitor(suppressed.Client, o =>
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
            b.AddCronitor(harness.Client);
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

        var options = new CronitorOptions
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

        using var client = new CronitorClient(options, http);
        using var factory = LoggerFactory.Create(b =>
        {
            b.SetMinimumLevel(LogLevel.Trace);
            b.AddCronitor(client);
        });

        var cronitorLogger = factory.CreateLogger("Cronitor.CronitorClient");
        Assert.False(cronitorLogger.IsEnabled(LogLevel.Error));
        cronitorLogger.LogError(new Exception("sdk failure"), "SDK internal error");
        cronitorLogger.LogInformation("SDK internal info");

        // SDK logging through an app-provided logger with a non-Cronitor category from the same factory.
        using (var sameFactoryClient = new CronitorClient(
            new CronitorOptions
            {
                ApiKey = null,
                IngestKey = CaptureHarness.IngestKey,
                CaptureUnhandledExceptions = false,
                RetryBackoff = TimeSpan.Zero,
            },
            http,
            factory.CreateLogger("MyApp.NonCronitorCategory")))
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
}

[Collection("env")]
public class HostingTests
{
    [Fact]
    public void DiRegistrationIsIdempotentAndAppliesConfigPrecedence()
    {
        var saved = SaveEnv("CRONITOR_INGEST_KEY", "CRONITOR_API_KEY", "CRONITOR_RELEASE");
        try
        {
            Environment.SetEnvironmentVariable("CRONITOR_INGEST_KEY", "env-ingest-key");
            Environment.SetEnvironmentVariable("CRONITOR_API_KEY", "env-api-key");
            Environment.SetEnvironmentVariable("CRONITOR_RELEASE", "env-release");

            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Cronitor:IngestKey"] = "cfg-ingest-key",
                    ["Cronitor:ApiKey"] = "cfg-api-key",
                    ["Cronitor:ApiVersion"] = "2020-10-01",
                    ["Cronitor:Environment"] = "cfg-env",
                    ["Cronitor:IngestUrl"] = "https://eu.cronitor.link",
                    ["Cronitor:Release"] = "cfg-release",
                    ["Cronitor:SampleRate"] = "0.5",
                    ["Cronitor:SendDefaultPii"] = "true",
                    ["Cronitor:MaxBreadcrumbs"] = "25",
                    ["Cronitor:CaptureUnhandledExceptions"] = "false",
                    ["Cronitor:CaptureExceptions"] = "false",
                })
                .Build();

            var services = new ServiceCollection();
            services.AddSingleton<IConfiguration>(config);
            services.AddLogging();
            services.AddCronitor(o => o.Release = "callback-release");
            services.AddCronitor(o => o.ApiKey = "callback-api-key");

            Assert.Equal(1, services.Count(d => d.ServiceType == typeof(CronitorClient)));
            Assert.Equal(1, services.Count(d => d.ServiceType == typeof(IHostedService)));
            Assert.Equal(1, services.Count(d => d.ServiceType == typeof(ILoggerProvider) && IsCronitorProvider(d)));

            using var provider = services.BuildServiceProvider();
            var first = provider.GetRequiredService<CronitorClient>();
            var second = provider.GetRequiredService<CronitorClient>();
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
                    ["Cronitor:SampleRate"] = "not-a-number",
                    ["Cronitor:MaxBreadcrumbs"] = "-10",
                    ["Cronitor:SendDefaultPii"] = "maybe",
                    ["Cronitor:CaptureExceptions"] = "nah",
                })
                .Build();
            var badServices = new ServiceCollection();
            badServices.AddSingleton<IConfiguration>(badConfig);
            badServices.AddCronitor(o => o.CaptureUnhandledExceptions = false);
            using var badProvider = badServices.BuildServiceProvider();
            var badClient = badProvider.GetRequiredService<CronitorClient>();
            Assert.Equal(1.0, badClient.Options.SampleRate);
            Assert.Equal(CronitorOptions.DefaultMaxBreadcrumbs, badClient.Options.MaxBreadcrumbs);
            Assert.False(badClient.Options.SendDefaultPii);
            Assert.True(badClient.Options.CaptureExceptions);

            using var existingClient = new CronitorClient(new CronitorOptions { CaptureUnhandledExceptions = false }, new FakeHttpMessageHandler());
            var existingServices = new ServiceCollection();
            existingServices.AddCronitor(existingClient);
            existingServices.AddCronitor(existingClient);
            Assert.Equal(1, existingServices.Count(d => d.ServiceType == typeof(CronitorClient)));
            Assert.Equal(1, existingServices.Count(d => d.ServiceType == typeof(IHostedService)));
            Assert.Equal(1, existingServices.Count(d => d.ServiceType == typeof(ILoggerProvider) && IsCronitorProvider(d)));
            using var existingProvider = existingServices.BuildServiceProvider();
            Assert.Same(existingClient, existingProvider.GetRequiredService<CronitorClient>());
        }
        finally
        {
            RestoreEnv(saved);
        }
    }

    [Fact]
    public async Task HostEnvironmentAppliesToErrorEventsButNotTelemetryPings()
    {
        var saved = SaveEnv("CRONITOR_ENVIRONMENT", "DOTNET_ENVIRONMENT", "ASPNETCORE_ENVIRONMENT");
        try
        {
            Environment.SetEnvironmentVariable("CRONITOR_ENVIRONMENT", null);
            Environment.SetEnvironmentVariable("DOTNET_ENVIRONMENT", "Development");
            Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", null);

            using var server = new LoopbackIngestServer();

            var builder = Host.CreateApplicationBuilder();
            builder.Environment.EnvironmentName = "Staging";
            builder.UseCronitor(o =>
            {
                o.ApiKey = CaptureHarness.ApiKey;
                o.IngestKey = CaptureHarness.IngestKey;
                o.IngestUrl = server.Url;
                o.CaptureUnhandledExceptions = false;
                o.RetryBackoff = TimeSpan.Zero;
            });

            using var host = builder.Build();
            var client = host.Services.GetRequiredService<CronitorClient>();
            Assert.Null(client.Options.Environment);

            Assert.True(await client.Monitor("hb-test").PingAsync());
            var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("MyApp.Host");
            logger.LogError("Host error event");
            Assert.True(await client.FlushAsync(TimeSpan.FromSeconds(10)));

            var ping = Assert.Single(server.Pings);
            Assert.DoesNotContain("env=", ping.Query, StringComparison.Ordinal);

            var ev = Assert.Single(server.Envelopes).Event;
            Assert.Equal("staging", ev.GetProperty("environment").GetString());

            // Custom environment names are kept as-is and IHostBuilder.UseCronitor wires up the same way.
            using var customServer = new LoopbackIngestServer();
            using var defaultHost = Host.CreateDefaultBuilder()
                .UseEnvironment("QA-East")
                .UseCronitor(o =>
                {
                    o.IngestKey = CaptureHarness.IngestKey;
                    o.IngestUrl = customServer.Url;
                    o.CaptureUnhandledExceptions = false;
                })
                .Build();
            defaultHost.Services.GetRequiredService<ILoggerFactory>().CreateLogger("MyApp.Legacy").LogError("Legacy host error");
            Assert.True(await defaultHost.Services.GetRequiredService<CronitorClient>().FlushAsync(TimeSpan.FromSeconds(10)));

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
        builder.UseCronitor(o =>
        {
            o.IngestKey = CaptureHarness.IngestKey;
            o.IngestUrl = server.Url;
            o.CaptureUnhandledExceptions = true;
        });
        builder.Services.AddSingleton<IHostedService>(worker);

        using var host = builder.Build();
        var client = host.Services.GetRequiredService<CronitorClient>();
        var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
        var stopping = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var _ = lifetime.ApplicationStopping.Register(() => stopping.TrySetResult());

        await host.StartAsync();
        await stopping.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await host.StopAsync();

        // CronitorHostedService.StopAsync flushed before Dispose ran.
        var envelope = Assert.Single(server.Envelopes);
        var ev = envelope.Event;

        Assert.Equal("error", ev.GetProperty("level").GetString());
        Assert.Equal("BackgroundService failed", ev.GetProperty("logentry").GetProperty("message").GetString());

        var exValue = Assert.Single(envelope.Exceptions.EnumerateArray());
        Assert.Equal("System.InvalidOperationException", exValue.GetProperty("type").GetString());
        Assert.Equal("worker exploded", exValue.GetProperty("value").GetString());
        Assert.Equal("ILogger", exValue.GetProperty("mechanism").GetProperty("type").GetString());
        Assert.Contains(
            exValue.GetProperty("stacktrace").GetProperty("frames").EnumerateArray(),
            f => (f.GetProperty("module").GetString() ?? string.Empty).Contains(nameof(CrashingWorker), StringComparison.Ordinal)
                && f.GetProperty("function").GetString() == "ExecuteAsync");

        // Re-capturing the same exception instance (as the unhandled-exception hook would) sends no second event.
        new GlobalHooks(client).OnUnhandledException(null, new UnhandledExceptionEventArgs(worker.Thrown!, isTerminating: true));
        Assert.Single(server.Envelopes);
    }

    private static bool IsCronitorProvider(ServiceDescriptor descriptor) =>
        descriptor.ImplementationType == typeof(CronitorLoggerProvider)
        || descriptor.ImplementationInstance is CronitorLoggerProvider
        || descriptor.ImplementationFactory?.Method.ReturnType == typeof(CronitorLoggerProvider);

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
