<p>
  <a href="https://monitor.io">
    <picture>
      <source media="(prefers-color-scheme: dark)" srcset="https://cdn.cronitor.io/static/img/monitorio-logo-dark.svg">
      <source media="(prefers-color-scheme: light)" srcset="https://cdn.cronitor.io/static/img/monitorio-logo-light.svg">
      <img alt="Monitor.io" src="https://cdn.cronitor.io/static/img/monitorio-logo-light.svg" width="222" height="28">
    </picture>
  </a>
</p>

# Monitor.io .NET Library
![Test](https://github.com/monitor-io/monitorio-dotnet/workflows/Test/badge.svg)

> Moved from `cronitorio/cronitor-dotnet` ([`Cronitor.Sdk`](https://www.nuget.org/packages/Cronitor.Sdk) on NuGet).

[Monitor.io](https://monitor.io/) is production monitoring for developers and their agents — error tracking, cron and background job monitoring, uptime checks, heartbeats, web analytics, and status pages in one tool. Use the .NET SDK to capture errors, monitor background jobs and scheduled tasks, send custom telemetry, and configure monitors via the API from C# and other .NET applications. See the [Monitor.io docs](https://monitor.io/docs) for full reference guides.

In this guide:

- [Installation](#installation)
- [Monitoring Background Jobs](#monitoring-background-jobs)
- [Sending Telemetry Events](#sending-telemetry-events)
- [Error Tracking](#error-tracking)
- [Logging and Hosting](#logging-and-hosting)
- [ASP.NET Core](#aspnet-core)
- [Serilog](#serilog)
- [Configuring Monitors](#configuring-monitors)
- [Package Configuration & Env Vars](#package-configuration)
- [Upgrading to 2.0](#upgrading-to-20)
- [Roadmap](#roadmap)
- [Contributing](#contributing)

## Installation

```
dotnet add package Monitorio.Sdk
```

The package id is `Monitorio.Sdk`; the namespace is `Monitorio`.

The package targets `netstandard2.0` and `net8.0`.

## Monitoring Background Jobs

The job wrapper is a lightweight way to monitor any background task regardless of how it is executed. It will send a telemetry event before calling your function and after it exits. If your function throws, a `fail` event will be sent (and the exception rethrown).

```csharp
using Monitorio;

// your api keys can found here - https://monitor.io/settings/api
var monitorio = new MonitorioClient(new MonitorioOptions { ApiKey = "apiKey123" });

// Wrap any function to monitor it.
// If no monitor matches the provided key, one will be created automatically.
var invoiceCount = await monitorio.JobAsync("send-invoices", async () =>
{
    return await SendInvoicesAsync();
});

// Synchronous code works too.
monitorio.Job("send-invoices", () => SendInvoices());
```

The job wrapper sends `run` when your function starts and `complete` (with the stringified return value as the message and the elapsed `duration` metric) when it returns. Pass `new JobOptions { LogOutput = false }` to omit the return value, or `new JobOptions { Environment = "staging" }` to tag the events with an environment. A failed job sends `fail` with the exception message. Both messages travel in the ping URL, so the wrapper first replaces the secrets it recognises with `[Filtered]`: the token after `Bearer` or `Basic`, the user and password of a URL, and the value of `name=value` or `name: value` with a credential-like name. A `Message` you pass to `PingAsync` yourself is sent as given.

With an ingest key configured, the exception that fails a job is also sent to [Error Tracking](#exceptions-inside-jobasync-and-job).

#### You can provide monitor attributes that will be synced when your app starts

To sync attributes, provide an API key with monitor:write privileges. Attributes are queued as jobs run and are sent to Monitor.io when you call `SyncMonitorsAsync` (for example at startup or on a schedule); no background thread is started.

```csharp
using Monitorio;

// Copy your SDK Integration key from https://monitor.io/app/settings/api
var monitorio = new MonitorioClient(new MonitorioOptions { ApiKey = "apiKey123" });

await monitorio.JobAsync("send-invoices", SendInvoicesAsync, new JobOptions
{
    Attributes = new Dictionary<string, object?>
    {
        ["schedule"] = "0 8 * * *",
        ["notify"] = new[] { "devops-alerts" },
    },
});

await monitorio.SyncMonitorsAsync(); // PUTs the queued attributes to the Monitor API
```

## Sending Telemetry Events

If you want to send heartbeat events, or want finer control over when/how [telemetry events](https://monitor.io/docs/telemetry-api) are sent for your jobs, you can create a monitor instance and call `PingAsync`.

```csharp
using Monitorio;

// your api keys can found here - https://monitor.io/settings/api
var monitorio = new MonitorioClient(new MonitorioOptions
{
    ApiKey = "apiKey123",
    Environment = "staging", // optional
});

var monitor = monitorio.Monitor("heartbeat-monitor");
await monitor.PingAsync(); // send a heartbeat event

// optional params can be passed through PingOptions.
// for a complete list see https://monitor.io/docs/telemetry-api#parameters
await monitor.PingAsync(new PingOptions
{
    State = PingState.Run, // Run|Complete|Fail used to measure lifecycle of a job, Ok used for manual reset only.
    Message = "", // message that will be displayed in alerts as well as monitor activity panel on your dashboard.
    Metrics = new Dictionary<string, double>
    {
        ["duration"] = 100, // how long the job ran (complete|fail only). Monitor.io will calculate this when not provided
        ["count"] = 4500, // if your job is processing a number of items you can report a count
        ["error_count"] = 10, // the number of errors that occurred while this job was running
        ["queue_depth"] = 12,
        ["quality_score"] = 0.97,
    },
});
```

`PingOptions.Metrics` accepts any metric name and value.

`PingAsync` never throws: it returns `true` when the ping was accepted and `false` (logging an error) when neither an API key nor an ingest key is configured or the ping could not be delivered after retries.

## Error Tracking

Monitor.io captures exceptions and messages natively, with no extra dependency. Events are sent from a background task, so your application is never slowed down or interrupted by the network: each request times out after `MonitorioOptions.IngestTimeout` (default 5 seconds), and nothing is ever thrown to your code. A send that fails is logged as a warning once; later failures are not logged until a send succeeds.

Set `MonitorioOptions.IngestKey` (or the `MONITORIO_INGEST_KEY` environment variable) to the ingest key of an Error App, created in the Monitor.io dashboard or with `CreateErrorAppAsync`. `IngestUrl` is optional and defaults to `https://ingest.monitor.io`. It is the host for both telemetry pings and error events, so setting it once moves both. EU accounts set it to `https://eu.ingest.monitor.io` (`https://eu.cronitor.link` still works and is treated the same):

```csharp
using Monitorio;

var monitorio = new MonitorioClient(new MonitorioOptions
{
    ApiKey = "apiKey123",
    IngestKey = "<ingest key>", // or MONITORIO_INGEST_KEY
    // IngestUrl = "https://eu.ingest.monitor.io", // EU accounts only, or MONITORIO_INGEST_URL
    Environment = "production", // optional, or MONITORIO_ENVIRONMENT
    Release = "2.4.1", // optional, or MONITORIO_RELEASE
});
```

#### Capturing exceptions and messages

```csharp
try
{
    ImportOrders();
}
catch (Exception ex)
{
    monitorio.CaptureException(ex, new CaptureOptions
    {
        Monitor = "import-orders",
        Level = CaptureLevel.Error,
        Tags = new Dictionary<string, string> { ["region"] = "us-east-1" },
        Extra = new Dictionary<string, object?> { ["batch"] = 42 },
        Fingerprint = new[] { "import-orders", "timeout" },
    });
}

monitorio.CaptureMessage("Disk 90% full", new CaptureOptions
{
    Level = CaptureLevel.Warning,
    Tags = new Dictionary<string, string> { ["host"] = "worker-1" },
    Extra = new Dictionary<string, object?> { ["mount"] = "/var" },
    Fingerprint = new[] { "disk-space-warning" },
});

// bound to a monitor and its environment
var monitor = monitorio.Monitor("import-orders");
monitor.CaptureException(ex);
monitor.CaptureMessage("Import finished with warnings", new CaptureOptions { Level = CaptureLevel.Warning });
```

`CaptureException` and `CaptureMessage` return the event id, or `null` if nothing was queued (for example when `IngestKey` is not set, when the same exception instance or an exception it contains was already captured, when sampled out, or when dropped by `BeforeSend`). The default level is `Error` for exceptions and `Info` for messages. Events include the inner exceptions and the members of an `AggregateException` (oldest cause first, at most 10), stack frames with five lines of source context when the source file is readable, `runtime`, `os` and `app` contexts, the machine name, release and environment. An exception that was never thrown gets the stack of the `CaptureException` call. `Extra` values are sent as structured data: dictionaries, sequences and the public properties of plain objects, ten levels deep. `Fingerprint` sets custom grouping; omit it to use Monitor.io's default grouping. Field sizes are capped (messages 4,000 characters, 50 tags), and an event over 200 KB of JSON is trimmed until it fits (dropping frame source context, `extra`, breadcrumbs, request details, exception data, `logentry` parameters, contexts, and finally older frames), because the server does not keep a larger event; `extra._trimmed` on the event names what was dropped.

When `Release` and `Environment` are not set explicitly, error events auto-detect them: `Release` falls back to `MONITORIO_RELEASE` and then `<entry assembly name>@<version>` (from `AssemblyInformationalVersionAttribute` or the assembly version), and `Environment` falls back to `MONITORIO_ENVIRONMENT`, `DOTNET_ENVIRONMENT`, `ASPNETCORE_ENVIRONMENT` (with `Production`, `Staging` and `Development` lowercased), and finally `"production"`. Auto-detection applies to error events only; telemetry pings and `JobAsync` pings are unchanged.

#### Scope, user and breadcrumbs

Attach ambient context to events with `ConfigureScope`, `PushScope` (or `WithScope`), and the convenience helpers on `MonitorioClient`. Without an active `PushScope`, changes apply to the client's thread-safe root scope; with `PushScope`, the scope is forked into an `AsyncLocal` so changes flow into `await`, `Task.Run` and child threads without leaking into other flows:

```csharp
monitorio.SetTag("service", "billing");

using (monitorio.PushScope())
{
    monitorio.SetUser(new MonitorioUser { Id = "42", Email = "ada@example.com" });
    monitorio.SetContext("order", new { Id = 1001, Total = 49.95 });
    monitorio.SetExtra("attempt", 2);
    monitorio.AddBreadcrumb("Validating payment", category: "billing", level: BreadcrumbLevel.Info);

    monitorio.ConfigureScope(scope =>
    {
        scope.Transaction = "POST /orders";
        scope.Request = new MonitorioRequest { Url = "https://api.example.com/orders", Method = "POST" };
    });

    monitorio.CaptureException(ex);
}
```

Per-call `CaptureOptions` override values from the scope. `Monitor.CaptureException`, `Monitor.CaptureMessage` and `JobAsync` captures read the active scope as well. Breadcrumbs are stored in a ring buffer capped by `MonitorioOptions.MaxBreadcrumbs` (default `100`).

#### BeforeSend, sampling and unhandled exceptions

- **`BeforeSend`**: set `MonitorioOptions.BeforeSend` (`Func<MonitorioEvent, MonitorioEvent?>`) to inspect or edit events (level, message, logger, `LogEntry`, tags, extra, contexts, user, request, transaction, fingerprint, release, environment, breadcrumbs, and read the original `Exception`) across every capture path, or return `null` to drop the event. If the callback throws, a warning is logged once and the event is sent unchanged.
- **`SampleRate`**: set `MonitorioOptions.SampleRate` (`0.0` to `1.0`, default `1.0`) to sample events before `BeforeSend`. Values outside `0.0..1.0` are ignored with a warning.
- **Unhandled exceptions**: when the client is constructed with an `IngestKey` and `MonitorioOptions.CaptureUnhandledExceptions` (default `true`), it installs `AppDomain.CurrentDomain.UnhandledException` (captured as `fatal` with a synchronous flush of up to 2 seconds) and `TaskScheduler.UnobservedTaskException` (captured as `error`, without calling `SetObserved`; the event is the exception the task threw, not the `AggregateException` the runtime wraps it in, and a wrapper that holds several sends one event for each, at most 10). Whether the hooks are installed is decided when the client is constructed from `IngestKey` and `CaptureUnhandledExceptions`. An event from these hooks, and the event `JobAsync` / `Job` send for the exception that fails a job, carries the scope that was active where the exception was thrown, also when `await` has left that `PushScope` by the time the crash is reported (as in `async Task Main`). For this the client that holds the hooks also handles `AppDomain.CurrentDomain.FirstChanceException`, where it only records the pushed scope of the throwing flow; it does nothing for an exception thrown outside a pushed scope. `CaptureException` calls you make yourself use the scope active at the call. Only one client per process holds the hooks; disposing it lets a later client install them. Keep that client alive until the process ends: a client declared with `using` in an `async Main` is disposed while the exception unwinds, before the hook runs.
- **In-app frames**: runtime and framework assemblies (`System.Private.CoreLib`, `mscorlib`, `netstandard`, `System`, `System.*`, `Microsoft.*`) are marked `in_app: false`. Use `MonitorioOptions.InAppInclude` and `InAppExclude` (namespace or type-name prefixes) to override this.
- **`SendDefaultPii`**: `MonitorioOptions.SendDefaultPii` (default `false`) tells framework integrations whether they may attach user details, IP addresses, request headers and cookies on their own. Of this package only the logging integration reads it (see [`Microsoft.Extensions.Logging` (`ILogger`)](#microsoftextensionslogging-ilogger) for what it filters in log text). Whatever its value, the package adds no user and no IP address by itself, sends the user and request you set on a scope (`SetUser`, `MonitorioScope.Request`) as given, and always sends the machine name as `server_name`. `BeforeSend` can remove or change the user and the request of an event; the machine name cannot be switched off.
- **Secrets in text**: before an event is queued, each exception message, the message and every breadcrumb message pass through a scrubber that replaces three shapes with `[Filtered]`: the token after `Bearer` or `Basic`, the user and password of a URL (`https://user:password@host`), and the value of `name=value` or `name: value` when the name is credential-like (`password`, `token`, `secret`, `api_key`, `otp`, `pin` and the like). The key your pings are sent with (`ApiKey`, or `IngestKey` without one) is replaced as well, there and in breadcrumb data, because every ping URL holds it and URLs end up in exception messages and HTTP client logs. The scrubber runs after `BeforeSend`. It does not remove e-mail addresses, IP addresses or other personal data from text (the logging integration does that for log text while `SendDefaultPii` is off), and it does not look at tags, `extra` or contexts: those are sent as you set them.

#### Local variables

.NET cannot capture frame local variables in-process; attach context with `exception.Data["key"] = value` instead. String-keyed entries from each exception in the chain are sanitized and sent in that exception's `mechanism.data`. Less of `Exception.Data` is sent than of `extra`, because libraries fill it too: the value of a key with a credential-like name (`password`, `token`, `apiKey`, `dsn`, ...) is replaced with `[Filtered]`, also inside nested dictionaries; text passes through the scrubber for [secrets in text](#beforesend-sampling-and-unhandled-exceptions); and a value that is not a string, number, boolean, date, list or dictionary is sent as its `ToString()` text, so no property of your objects is read.

Up to 1,000 events wait to be sent; more are dropped. Call `Flush` or `FlushAsync` to wait for queued events, for example before a process or a serverless handler ends. It waits at most the given time (2 seconds by default) and returns `false` if the events were not all sent by then. Disposing the client, and the end of the process, also wait up to 2 seconds.

```csharp
monitorio.Flush(TimeSpan.FromSeconds(2));
await monitorio.FlushAsync(TimeSpan.FromSeconds(2));
```

#### Exceptions inside `JobAsync` and `Job`

When a wrapped job throws, the `fail` ping is sent first (best effort), then an unhandled exception event with the full stack trace, bound to the same monitor and run series. The wrapper waits up to 2 seconds for that event to be sent, then rethrows the job's exception unchanged. Without an ingest key the wrapper sends and logs nothing new.

Auto-capture is on by default. Turn it off for every job or for one job:

```csharp
monitorio.Options.CaptureExceptions = false;

await monitorio.JobAsync("import-orders", ImportOrdersAsync, new JobOptions { CaptureExceptions = false });
```

An exception instance and the exceptions it contains (inner exceptions and `AggregateException` members) are captured at most once per client across manual captures, jobs and global hooks: capturing the same exception again, wrapping an already-captured exception, or letting it leave a job or reach a hook drops the duplicate and returns `null`.

Exceptions and messages captured while a job runs are bound to its monitor and run series when you name no other monitor. `monitorio.CurrentJob` returns the running job. The binding is an `AsyncLocal`: it follows `await`, `Task.Run`, `Parallel` and threads started inside the job. It does not reach threads, timers or hosted services that were started before the job, nor work queued with `ExecutionContext.SuppressFlow` or `ThreadPool.UnsafeQueueUserWorkItem`. Pass `Monitor` and `Series` in `CaptureOptions` for captures made there.

#### Managing Error Apps and Error Groups

Use `ErrorApp` and `ErrorGroup` with your REST API key (`MonitorioOptions.ApiKey`):

```csharp
using Monitorio;

var monitorio = new MonitorioClient(new MonitorioOptions { ApiKey = "apiKey123" });

// Create and manage Error Apps
var app = await monitorio.CreateErrorAppAsync("Billing API");
Console.WriteLine($"{app.Key} {app.IngestKey}");

var apps = await monitorio.ListErrorAppsAsync(new ErrorAppListOptions { Page = 1, PageSize = 50 });
await app.UpdateAsync(name: "Payments API");
await app.RotateKeyAsync(); // refreshes app.IngestKey; the old key stops working immediately
await app.DeleteAsync();

// Query and triage Error Groups
var groups = await monitorio.ListErrorGroupsAsync(new ErrorGroupListOptions
{
    App = "app_0123456789abcdef",
    Status = "open",
    Env = "production",
});
var group = monitorio.ErrorGroup("err_0123456789abcdef");
var data = await group.FetchAsync(); // also available afterwards as group.Data
Console.WriteLine(data.GetProperty("title").GetString());
await group.UpdateAsync("resolved", env: "production");

var events = await group.EventsAsync(env: "production", limit: 25);
var first = await group.EventAsync(events.GetProperty("data")[0].GetProperty("event_id").GetString()!);
```

`ListErrorAppsAsync` and `ListErrorGroupsAsync` return one page (`Page`, `PageSize`, default 50 rows). Set `AutoPaginate = true` to fetch every page. The API returns at most 200 rows in a page, so a larger `PageSize` is sent as 200.

## Logging and Hosting

`Monitorio.Sdk` integrates directly with `Microsoft.Extensions.Logging`, dependency injection, and the .NET Generic Host; there is no separate Monitor.io package to install. The integration is part of the core package, so the package depends on `Microsoft.Extensions.Logging` (the full package, which brings `Microsoft.Extensions.DependencyInjection` and `Microsoft.Extensions.Options`) and on `Microsoft.Extensions.Configuration.Abstractions`, `Microsoft.Extensions.DependencyInjection.Abstractions` and `Microsoft.Extensions.Hosting.Abstractions`, all 8.x. Every application that references `Monitorio.Sdk` gets them, also one that only sends pings.

### Worker Service and Generic Host

Call `UseMonitorio` on `IHostApplicationBuilder` (`Host.CreateApplicationBuilder`, `WebApplication.CreateBuilder`) or `IHostBuilder` (`Host.CreateDefaultBuilder`). It registers a singleton `MonitorioClient`, wires up `MonitorioLoggerProvider`, and registers an `IHostedService` that flushes queued events (up to 2 seconds) when the host stops. `Monitorio.Sdk` brings only `Microsoft.Extensions.Hosting.Abstractions`, so a console app (`Microsoft.NET.Sdk`, not `Microsoft.NET.Sdk.Worker` or `Microsoft.NET.Sdk.Web`) also needs the `Microsoft.Extensions.Hosting` package for `Host.CreateApplicationBuilder`:

```sh
dotnet add package Microsoft.Extensions.Hosting
```

```csharp
using Monitorio;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

var builder = Host.CreateApplicationBuilder(args);

// Reads the "Monitorio" section from configuration (appsettings.json) and MONITORIO_* (or legacy CRONITOR_*) env vars;
// the callback overrides both.
builder.UseMonitorio(options =>
{
    options.IngestKey = "<ingest key>";
});

builder.Services.AddHostedService<OrderWorker>();

using var host = builder.Build();
await host.RunAsync();

sealed class OrderWorker(ILogger<OrderWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("Worker started"); // recorded as a breadcrumb
        await ProcessOrdersAsync(stoppingToken);  // unhandled exceptions are captured and flushed on stop
    }
}
```

With `Host.CreateDefaultBuilder`:

```csharp
var host = Host.CreateDefaultBuilder(args)
    .UseMonitorio(options => options.IngestKey = "<ingest key>")
    .Build();
```

You can also register services directly on an `IServiceCollection` with `services.AddMonitorio(options => ...)` or `services.AddMonitorio(existingClient)`. Calling `AddMonitorio` more than once registers a single `MonitorioClient`, logger provider, and flush hosted service; passing an explicit `MonitorioClient` replaces any earlier client registration, and the host never disposes an app-supplied client.

When `MonitorioOptions.Environment` is not set explicitly, error events use `IHostEnvironment.EnvironmentName` (with `Production`, `Staging`, and `Development` lowercased, and custom names kept as-is) ahead of `DOTNET_ENVIRONMENT` / `ASPNETCORE_ENVIRONMENT`. For an app-supplied client (`services.AddMonitorio(existingClient)`), this applies from host start. This does not set `MonitorioOptions.Environment` and does not affect telemetry pings.

### Configuration via `appsettings.json`

For a DI-built client, options are applied in order: `MONITORIO_* (or legacy CRONITOR_*)` environment variables, then the `"Monitorio"` section of `IConfiguration`, then the `configure` callback:

```json
{
  "Monitorio": {
    "ApiKey": "apiKey123",
    "ApiVersion": "2020-10-01",
    "Environment": "production",
    "IngestKey": "<ingest key>",
    "IngestUrl": "https://ingest.monitor.io",
    "Release": "2.4.1",
    "SampleRate": 1.0,
    "SendDefaultPii": false,
    "MaxBreadcrumbs": 100,
    "CaptureUnhandledExceptions": true,
    "CaptureExceptions": true
  }
}
```

### `Microsoft.Extensions.Logging` (`ILogger`)

`MonitorioLoggerProvider` turns `ILogger` calls into breadcrumbs and error events:

- Entries at or above `MinimumEventLevel` (default `LogLevel.Error`) with an exception are captured as exception events (mechanism `ILogger`, `handled: true`; `handled: false` for the exception of a crashed `BackgroundService`, which the host logs because nothing caught it); entries without an exception are captured as message events when `CaptureMessagesWithoutException` is `true` (default).
- Events carry `logger` (category name) and `logentry` (`MonitorioEvent.LogEntry`) with the message template (`{OriginalFormat}`), formatted text, and template parameters so events group by template; `BeforeSend` can inspect, edit, or clear `LogEntry`. Structured values and key-value `BeginScope` entries are attached under `extra`, and non-zero `EventId` values are attached as `event_id` / `event_name` tags. A template parameter or scope value that is a string, number, boolean, date, or a collection of those is sent as it is; any other object is sent as its `ToString()` text, the text the log line itself shows. The properties of your objects are never read, so a field that is not in the log line is not in the event.
- Entries at or above `MinimumBreadcrumbLevel` (default `LogLevel.Information`) are added as breadcrumbs on the active scope.
- The provider follows the host's log filters and adds no rule of its own. An entry reaches it only when the minimum level configured for the entry's category lets it through (`Logging:LogLevel`, `SetMinimumLevel`, `AddFilter`); `MinimumEventLevel` and `MinimumBreadcrumbLevel` then decide what becomes an event or a breadcrumb. A category you hold at `Warning` (usually `Microsoft.AspNetCore`, `Microsoft.EntityFrameworkCore` and `System.Net.Http.HttpClient`) therefore adds no `Information` breadcrumbs, and a `MinimumBreadcrumbLevel` of `Debug` only has an effect where the host lets `Debug` through. `MonitorioLoggerProvider` carries `[ProviderAlias("Monitorio")]`: to give Monitor.io more or less than the other providers, use the `Logging:Monitorio:LogLevel` configuration section or `AddFilter<MonitorioLoggerProvider>(...)`.
- Breadcrumbs carry log text. The formatted message and the template parameters of every entry that passes these filters are kept as a breadcrumb and sent with the next error event. At `Information`, framework categories log request URLs with their query strings, SQL commands (with parameter values when sensitive data logging is on) and the URLs of outgoing HTTP calls. Keep those categories at `Warning` for Monitor.io, or raise `MinimumBreadcrumbLevel`, unless you want that text in your error events. Every absolute URL in that text, in the template parameters and in scope values is filtered before it is kept: the user and password become `[Filtered]` and the fragment is removed. With `SendDefaultPii` off every query value becomes `[Filtered]` and the names stay (`?page=[Filtered]&flag`); with it on, the values of credential-like names are filtered, and a query value that is itself a URL is filtered the same way. A template parameter, scope value or dictionary entry whose name is credential-like (`Password`, `ApiKey`, `Token`, `SessionId`, `Otp`, `Pin` and the like) is sent as `[Filtered]` in `logentry.params`, `extra` and breadcrumb data, and the formatted message is rendered again with `[Filtered]` in its place. With `SendDefaultPii` off, e-mail addresses and IP addresses in the formatted message, the template, the template parameters and scope values also become `[Filtered]` (times such as `12:34:56`, names such as `Foo::Bar` and versions such as `1.2.3` stay). The text of a logged exception is not masked: it is sent like an exception you capture yourself.
- SDK categories (`Monitorio` and `Monitorio.*`) and re-entrant log calls during capture are ignored. So is everything logged while Monitor.io sends an error event, a ping or a Monitor API call: if the `HttpClient` you give the client has a handler that logs (the `IHttpClientFactory` handlers, a resilience handler), its entries about Monitor.io's own requests become neither events nor breadcrumbs. A failed send cannot produce another event, and the ping URL, which holds your API key or ingest key, does not reach a breadcrumb.

Use `AddMonitorio` on `ILoggingBuilder` with an existing client or with the singleton client in DI (registering the default client and flush hosted service when needed; passing a client replaces any earlier client and provider registration):

```csharp
using Monitorio;
using Microsoft.Extensions.Logging;

var monitorio = new MonitorioClient(new MonitorioOptions { IngestKey = "<ingest key>" });

using var loggerFactory = LoggerFactory.Create(logging =>
{
    logging.AddMonitorio(monitorio, options =>
    {
        options.MinimumEventLevel = LogLevel.Error;
        options.MinimumBreadcrumbLevel = LogLevel.Information;
        options.CaptureMessagesWithoutException = true;
    });
});

var logger = loggerFactory.CreateLogger("MyApp.Orders");
logger.LogInformation("Loading order {OrderId}", 1001);
logger.LogError(ex, "Order {OrderId} failed", 1001);
```

## ASP.NET Core

Install the companion package `Monitorio.Sdk.AspNetCore` (targets `net8.0`, namespace `Monitorio.AspNetCore`):

```
dotnet add package Monitorio.Sdk.AspNetCore
```

Call `builder.UseMonitorio()` on `WebApplication.CreateBuilder()`. It registers `MonitorioClient`, `MonitorioLoggerProvider`, shutdown flushing, and an `IStartupFilter` that places the Monitor.io middleware first in the pipeline:

```csharp
var builder = WebApplication.CreateBuilder(args);

// Reads the "Monitorio" section from appsettings.json and MONITORIO_* (or legacy CRONITOR_*) env vars;
// callbacks override both.
builder.UseMonitorio(
    options =>
    {
        options.IngestKey = "<ingest key>";
    },
    aspNetCore =>
    {
        aspNetCore.CaptureRequestBody = false;
    });

var app = builder.Build();

app.MapGet("/orders/{id:int}/checkout", (int id) =>
{
    throw new InvalidOperationException($"Checkout failed for {id}");
});

app.Run();
```

`IWebHostBuilder.UseMonitorio(...)` (inside `ConfigureWebHostDefaults`), `IHostBuilder.UseMonitorio(...)` (0-argument or 2-argument overloads), and `services.AddMonitorioAspNetCore(...)` are available for classic hosting setups. Note that calling `UseMonitorio(Action<MonitorioOptions>)` on `IHostBuilder`, or calling `UseMonitorio(...)` on an `IHostApplicationBuilder`-typed reference, binds to the core `Monitorio.Sdk` overload and does not add the middleware; call `WebApplicationBuilder.UseMonitorio(...)`, `webBuilder.UseMonitorio(...)` inside `ConfigureWebHostDefaults`, or `services.AddMonitorioAspNetCore(...)` instead. The position of the middleware cannot be chosen: it is always first in the pipeline. Calling `app.UseMonitorio()` alongside `UseMonitorio()` or `AddMonitorioAspNetCore()` moves nothing; it is deduplicated per request so scope, breadcrumbs, and exception capture run once. Do not combine the core-only `services.AddMonitorio()` with `app.UseMonitorio()`: the log rules for the ASP.NET Core categories are then missing, and an exception that `UseExceptionHandler` handles is reported from the handler's log entry as `ILogger`, `handled: true`.

An exception is reported once, by whoever sees it first. If your code calls `logger.LogError(ex, ...)` and then rethrows, the one event comes from the log entry (mechanism `ILogger`, `handled: true`, with the log message), although the request ends with a 500. To get `handled: false`, rethrow without logging the exception, or log it below `MinimumEventLevel`.

For every request, the middleware:

- Isolates an `AsyncLocal` scope (`PushScope()`) so one request's user, tags, and breadcrumbs never leak into another.
- Captures unhandled exceptions with mechanism `AspNetCore.UnhandledException`, `handled: false`, and level `error`, then rethrows so ASP.NET Core's own error handling (500 response, developer exception page, or `UseExceptionHandler`) is unchanged. Errors handled by `UseExceptionHandler` (via `IExceptionHandlerFeature`) and the Development exception page (via `IDeveloperPageExceptionFilter`) are captured once with `handled: false` and deduplicated if already captured.
- Attaches HTTP request details (`url`, `method`, filtered `query_string`, filtered `headers`, and `env`), the matched route template as `transaction` (e.g. `GET /orders/{id:int}/checkout`, falling back to `METHOD /path`), MVC `route.controller` / `route.action` tags, and a request-start `http` breadcrumb. Request status codes are not captured as events. The completion line of Serilog's request logging (`app.UseSerilogRequestLogging()`, category `Serilog.AspNetCore.RequestLoggingMiddleware`) is recorded as a breadcrumb only: the exception it logs is reported once, by the middleware, as unhandled, and a 5xx status alone is not an event.

#### PII defaults

`MonitorioOptions.SendDefaultPii` is `false` by default:

- **With PII off**: `user`, `cookies`, `env.REMOTE_ADDR`, and client-address or user-identity proxy headers (`X-Forwarded-*`, `Forwarded*`, `*-Client-IP`, `*ClientIP`, `*-Real-IP`, `CF-Connecting-IP`, `Remote-*`, `X-Envoy-External-Address`, `*-User`, `X-MS-Client-Principal*`, `X-Amzn-Oidc-*`, `X-Goog-IAP-*`, `Cf-Access-*`) are omitted. Every query value is replaced with `[Filtered]`, keeping only the names, in `request.query_string`, in URL-valued headers such as `Referer` and `Origin`, and in the request-start `http` breadcrumb (`request.url` carries no query).
- **Always filtered**: exact credential headers (`Authorization`, `Cookie`, `Set-Cookie`, `Proxy-Authorization`, `X-Api-Key`, `X-Auth-Token`, `X-Csrf-Token`, `X-Xsrf-Token`), JWT/assertion headers (`jwt`, `assertion`, `oidc-data`, `client-principal` without `-name`/`-id`), and any header, query parameter, or captured body key matching the shared sensitive-name rules (substrings such as `password`, `passwd`, `pwd`, `secret`, `token`, `apikey`, `authorization`, `sessionid`, `jwt`, `bearer`, `credential`, `saml`, `creditcard`, `cardnumber`, `cvv`, `cvc`, `csrf`, `xsrf`; or whole segments such as `pass`, `auth`, `key`, `sig`, `signature`, `session`, `sso`, `ssn`, `ticket`, `sid`, `card`, where a segment is a part of the name between separators and capital letters, so `api_key` and `apiKey` match and `monkey`, `lesson` and `className` do not) have their values replaced with `[Filtered]`. Query parameters in `Referer` and `Origin` headers are run through the same query-string filter. In a query string, `state` and `refresh` are filtered too, and a value that is itself a URL (`ReturnUrl=%2Freset%3Ftoken%3D...`) has its own query filtered by the same rules. The full list of rules is in the [package README](src/Monitorio.AspNetCore/README.md).
- **With PII on (`SendDefaultPii = true`)**: `user` is populated from `HttpContext.User` claims (`NameIdentifier`, `Name`, `Email`) and `Connection.RemoteIpAddress`, `env.REMOTE_ADDR` and non-JWT forwarding/identity headers are included, and `cookies` are attached with session/auth/token/CSRF cookie values replaced with `[Filtered]`.

#### ASP.NET Core options (`MonitorioAspNetCoreOptions`)

- `CaptureRequestBody` (default `false`): when `true`, attaches `application/json` and form bodies with a known `Content-Length` up to 8 KB, replacing values of credential-like keys with `[Filtered]`. The SDK does not read or buffer the body itself: it copies the bytes while the application reads them (model binding, `ReadFormAsync`, `Request.Body`). The request stream stays non-seekable, and request size limits (`RequestSizeLimit`, `MaxRequestBodySize`) apply as without the SDK. A body the application did not read to its end is not attached, for example when the error happens before model binding. Nothing is copied when the option is `false` or when `Content-Length` is unknown (chunked) or over 8 KB.
- `FilterRequest` (`Func<HttpContext, bool>?`): return `true` to skip Monitor.io scoping, breadcrumbs, and unhandled exception capture for a request.
- `ExceptionFilters` (`IList<Func<Exception, HttpContext, bool>>`, plus `AddExceptionFilter(...)` / `AddExceptionFilter<T>()`): return `true` to ignore an exception. By default ignores `BadHttpRequestException` and what a client that went away leaves behind: `OperationCanceledException` and `IOException` when `HttpContext.RequestAborted` is cancelled, and `ConnectionResetException` and `ConnectionAbortedException` always (a client that drops the connection during an upload is not an application error). What Kestrel itself logs at Error about such a connection, including the request body it could not drain after the reset, is not an event either.
- `IncludeUserFromClaims` (`bool?`, default `null`): overrides whether `HttpContext.User` claims (and IP when `SendDefaultPii` is enabled) are attached; follows `MonitorioOptions.SendDefaultPii` when `null`.

## Serilog

Install the companion package `Monitorio.Sdk.Serilog` (targets `netstandard2.0` and `net8.0`; `WriteTo.Monitorio(...)` is in the `Serilog` namespace and `MonitorioSink` is in `Monitorio.Serilog`):

```
dotnet add package Monitorio.Sdk.Serilog
```

Wire the sink into `LoggerConfiguration` with `WriteTo.Monitorio(client)`:

```csharp
using Monitorio;
using Serilog;

var monitorio = new MonitorioClient(new MonitorioOptions { IngestKey = "<ingest key>" });

using var logger = new LoggerConfiguration()
    .WriteTo.Monitorio(monitorio)
    .CreateLogger();

logger.Information("Loading order {OrderId}", 1001); // recorded as a breadcrumb
logger.Error(ex, "Order {OrderId} failed", 1001);  // captured as an error event
```

In Generic Host and ASP.NET Core apps that use Serilog, `UseSerilog()` replaces `Microsoft.Extensions.Logging` providers, so `AddMonitorio()`'s `ILoggerProvider` is not invoked. Register Monitor.io as usual (`UseMonitorio` / `AddMonitorio`) and attach the Serilog sink to the DI-managed `MonitorioClient` with `AddSerilog`:

```csharp
builder.UseMonitorio(options => options.IngestKey = "<ingest key>");

builder.Services.AddSerilog((sp, lc) => lc
    .WriteTo.Monitorio(sp.GetRequiredService<MonitorioClient>()));
```

- Entries at or above `minimumEventLevel` (default `LogEventLevel.Error`) with an exception are captured as exception events (mechanism `Serilog`, `handled: true`); entries without an exception are captured as message events when `captureMessagesWithoutException` is `true` (default).
- Events carry `logger` (`SourceContext`), `logentry` (`message` template, `formatted`, and template `params` converted to plain data), and non-template properties (excluding `SourceContext`) in `extra`.
- Entries at or above `minimumBreadcrumbLevel` (default `LogEventLevel.Information`) are added as breadcrumbs on the active scope with `category` set to `SourceContext`.
- SDK categories (`Monitorio` and `Monitorio.*`) and re-entrant log calls are ignored, `Emit` never throws, and disposing the sink does not dispose the `MonitorioClient`.
- Do not wrap `WriteTo.Monitorio(...)` in `Serilog.Sinks.Async` (`WriteTo.Async`) or any sink that emits from another thread: `MonitorioClient` already sends events from a background queue and never blocks, and the sink relies on the logging thread's active scope and re-entrancy guard (scoped breadcrumbs and tags are taken from the emitting thread, and events written from a `BeforeSend` callback are only ignored on the calling thread). Do not log through the same logger at or above `minimumEventLevel` from inside `BeforeSend`.
- With `Monitorio.Sdk.AspNetCore`, the completion line of `app.UseSerilogRequestLogging()` (`Serilog.AspNetCore.RequestLoggingMiddleware`) is a breadcrumb only. An unhandled request exception is reported once, by the Monitor.io middleware (`AspNetCore.UnhandledException`, `handled: false`), and a 5xx status alone is not an event. This rule and the other ASP.NET Core log rules belong to the `MonitorioClient` from the service provider; a sink on a client you create yourself does not have them.
- Do not combine the sink with `writeToProviders: true`. `AddSerilog(..., writeToProviders: true)` also forwards every entry to the other logging providers, so `MonitorioLoggerProvider` and the sink both see it. An exception is still reported once, but an error without an exception is sent twice and every breadcrumb is recorded twice. Use one of the two: keep `writeToProviders` at its default (`false`), or leave out `WriteTo.Monitorio(...)`.

## Configuring Monitors

### YAML Configuration File

You can configure all of your monitors using a single YAML file. This can be version controlled and synced to Monitor.io as part of a deployment or build process. For details on all of the attributes that can be set, see the [Monitor API](https://monitor.io/docs/monitor-api) documentation.

```csharp
using Monitorio;

// your api keys can found here - https://monitor.io/settings/api
var monitorio = new MonitorioClient(new MonitorioOptions { ApiKey = "apiKey123" });

monitorio.ReadConfig("./monitorio.yaml"); // parse the yaml file of monitors

await monitorio.ValidateConfigAsync(); // send monitors to Monitor.io for configuration validation

await monitorio.ApplyConfigAsync(); // sync the monitors from the config file to Monitor.io

await monitorio.GenerateConfigAsync(); // generate a new config file from the Monitor.io API
```

The timeout value for `ValidateConfigAsync`, `ApplyConfigAsync` and `GenerateConfigAsync` is 10 seconds by default. The value can be rewritten by setting the environment variable `MONITORIO_TIMEOUT` (seconds). It can also be rewritten by assigning a value to `MonitorioOptions.Timeout`.

```csharp
monitorio.Options.Timeout = TimeSpan.FromSeconds(30);
await monitorio.ApplyConfigAsync();
```

The `monitorio.yaml` file supports four top level keys: `jobs`, `checks`, `heartbeats`, and `errors`. You can configure monitors under each key by defining [monitors](https://monitor.io/docs/monitor-api#attributes). Monitors under `errors` have `type: error`; their `error` object and `error.*` assertions are described in the [Errors API](https://monitor.io/docs/errors-api#error-alerting-typeerror-monitors) documentation.

```yaml
jobs:
    nightly-database-backup:
        schedule: 0 0 * * *
        notify:
            - devops-alert-pagerduty
        assertions:
            - metric.duration < 5 minutes

    send-welcome-email:
        schedule: every 10 minutes
        assertions:
            - metric.count > 0
            - metric.duration < 30 seconds

checks:
    monitorio-homepage:
        request:
            url: https://monitor.io
            regions:
                - us-east-1
                - eu-central-1
                - ap-northeast-1
        assertions:
            - response.code = 200
            - response.time < 2s

    monitorio-ping-api:
        request:
            url: https://ingest.monitor.io/ping
        assertions:
            - response.body contains ok
            - response.time < .25s

heartbeats:
    production-deploy:
        notify:
            alerts: ['deploys-slack']
            events: true # send alert when the event occurs

errors:
    billing-errors:
        error: # which error events this monitor watches
            apps:
                - app_0123456789abcdef
            level: [error, fatal]
        assertions: # when it alerts
            - error.new = 0
            - error.group_count < 25 over 5 minutes
        notify:
            - devops-alert-pagerduty

```
#### Async Uploads
If you are working with large YAML files (300+ monitors), you may hit timeouts when trying to sync monitors in a single http request. This workload to be processed asynchronously by adding the key `async: true` to the config file. The request will immediately return a `batch_key`. If a `webhook_url` parameter is included, Monitor.io will POST to that URL with the results of the background processing and will include the `batch_key` matching the one returned in the initial response.

### PutAsync

You can also create and update monitors by calling `PutAsync`. Monitors can be dictionaries or plain objects (property names are sent in `snake_case`). For details on all of the attributes that can be set see the Monitor API [documentation](https://monitor.io/docs/monitor-api#attributes).

```csharp
using Monitorio;

var monitors = await monitorio.PutAsync(new object[]
{
    new
    {
        Type = "job",
        Key = "send-customer-invoices",
        Schedule = "0 0 * * *",
        Assertions = new[] { "metric.duration < 5 min" },
        Notify = new[] { "devops-alerts-slack" },
    },
    new Dictionary<string, object?>
    {
        ["type"] = "check",
        ["key"] = "Monitor.io Homepage",
        ["schedule"] = "every 45 seconds",
        ["request"] = new Dictionary<string, object?> { ["url"] = "https://monitor.io" },
        ["assertions"] = new[] { "response.code = 200", "response.time < 600ms" },
    },
    new Dictionary<string, object?>
    {
        ["type"] = "error",
        ["key"] = "new-billing-errors",
        ["error"] = new Dictionary<string, object?> { ["apps"] = new[] { "app_0123456789abcdef" } },
        ["assertions"] = new[] { "error.new = 0" },
        ["notify"] = new[] { "devops-alerts-slack" },
    },
});
```

Pass `rollback: true` to validate the monitors without saving them. A `400` response raises `ApiValidationException`.

### Listing and Inspecting Monitors

You can fetch multiple monitors using `ListAsync` with optional filtering and pagination:

```csharp
using Monitorio;

// Fetch specific monitors by key
var monitors = await monitorio.ListAsync(new ListOptions { Keys = new[] { "backup-job", "health-check", "send-invoices" } });

// Fetch all monitors (first page, 100 results by default)
monitors = await monitorio.ListAsync();

// Fetch monitors with filters
monitors = await monitorio.ListAsync(new ListOptions { Type = "check", State = "failing" });

// Fetch a specific page
monitors = await monitorio.ListAsync(new ListOptions { Type = "job", Page = 2, PageSize = 50 });

// Fetch all pages automatically
monitors = await monitorio.ListAsync(new ListOptions { Type = "job", AutoPaginate = true });

// Search monitors
monitors = await monitorio.ListAsync(new ListOptions { Search = "backup" });
```

After fetching a monitor, access its data through `MonitorData`. Common fields have typed properties and nested values can be read by path:

```csharp
using Monitorio;

// Fetch an existing monitor
var monitor = monitorio.Monitor("send-invoices");
var data = await monitor.FetchAsync(); // also available afterwards as monitor.Data

// Access monitor attributes
Console.WriteLine(data.Name);
Console.WriteLine(data.Type);
Console.WriteLine(data.Schedule);

// Access nested data
Console.WriteLine(data.GetString("attributes", "code"));
if (data.Get("latest_event") is { } latest)
{
    Console.WriteLine(data.GetDouble("latest_event.stamp"));
    Console.WriteLine(data.GetString("latest_event.event"));
}

// The raw System.Text.Json document is available too
JsonElement raw = data.Raw;

// Pretty print the entire monitor as JSON
Console.WriteLine(data);
```

### Pausing, Resetting, and Deleting

```csharp
using Monitorio;

var monitor = monitorio.Monitor("heartbeat-monitor");

await monitor.PauseAsync(24); // pause alerting for 24 hours
await monitor.UnpauseAsync(); // alias for PauseAsync(0)
await monitor.OkAsync(); // manually reset to a passing state alias for monitor.PingAsync(new PingOptions { State = PingState.Ok })
await monitor.DeleteAsync(); // destroy the monitor
```

### Errors

All exceptions derive from `MonitorioException`:

| Exception | Raised when |
| --- | --- |
| `MonitorNotFoundException` | the Monitor API returns 404 for a key |
| `ErrorAppNotFoundException` | the API returns 404 for an Error App key |
| `ErrorGroupNotFoundException` | the API returns 404 for an error group key or event id |
| `ConfigValidationException` | no config path is set or the config file cannot be read |
| `ApiValidationException` | the API rejects a put or the attributes of an Error App or error group with 400 (or 422) |
| `AuthenticationException` | a call that needs an API key was made without one, or the error API rejected the key (401/403) |
| `MonitorioApiException` | any other unexpected API response (carries `StatusCode`) |

Capturing exceptions and messages never throws.

A call that cannot reach the API or times out throws `HttpRequestException`. So does a call whose answer is larger than 32 MB: responses are read into memory up to that size and no further. Of an error answer the first 64 KB are kept for the exception message. The body of a ping response and of the response to an error event is not read.

## Package Configuration

The package needs to be configured with your account's `API key`, which is available on the [account settings](https://monitor.io/settings) page. You can also optionally specify an `ApiVersion` and an `Environment`. If not provided, your account default is used. These can also be supplied using the environment variables `MONITORIO_API_KEY`, `MONITORIO_API_VERSION`, `MONITORIO_ENVIRONMENT`; `MonitorioOptions` reads them when constructed.

```csharp
using Monitorio;

// your api keys can found here - https://monitor.io/settings
var options = new MonitorioOptions
{
    ApiKey = "apiKey123",
    ApiVersion = "2020-10-01",
    Environment = "cluster_1_prod",
    Timeout = TimeSpan.FromSeconds(10), // MONITORIO_TIMEOUT
    ConfigPath = "./monitorio.yaml", // MONITORIO_CONFIG
    IngestKey = "<ingest key>", // MONITORIO_INGEST_KEY
    IngestUrl = "https://ingest.monitor.io", // MONITORIO_INGEST_URL
    IngestTimeout = TimeSpan.FromSeconds(5), // MONITORIO_INGEST_TIMEOUT
    Release = "2.4.1", // MONITORIO_RELEASE
    CaptureExceptions = true,
};

var monitorio = new MonitorioClient(options);
```

- `ApiKey` (`MONITORIO_API_KEY`): REST API key, used for the Monitor API and error API, and for telemetry pings when it is set.
- `Timeout` (`MONITORIO_TIMEOUT`, seconds): time allowed for calls to the REST API (default 10 seconds). A value that is not a positive number is ignored and 10 seconds is used. It does not apply to pings or error events.
- `IngestKey` (`MONITORIO_INGEST_KEY`): ingest key of an Error App, used to capture exceptions and messages, and for telemetry pings when no `ApiKey` is set. Nothing is captured without it. It is a bare key: a URL or a DSN is not accepted.
- `IngestUrl` (`MONITORIO_INGEST_URL`): the host that telemetry pings and error events are sent to (default `https://ingest.monitor.io`). EU accounts set it to `https://eu.ingest.monitor.io`; `https://eu.cronitor.link` still works and is treated the same. A value without a scheme gets `https://`, and a path in the URL is kept. Pings go to `/p/<key>/<monitor>` and error events to `/e` under this URL. The REST API (`https://monitor.io/api`, set by `MonitorApiBaseUrl`) is a single host and has no fallback.
- `IngestTimeout` (`MONITORIO_INGEST_TIMEOUT`, seconds): time allowed for each request to an ingest host, that is every telemetry ping and every error event on each host it is tried on (default 5 seconds). A value that is not a positive number is ignored and 5 seconds is used.
- `Release` (`MONITORIO_RELEASE`): your application's release, sent with each error event. When unset, error events default to `<entry assembly name>@<version>`.
- `CaptureExceptions`: whether the job wrapper sends the exception that fails a job (default `true`). `JobOptions.CaptureExceptions` overrides it for one job.
- `CaptureUnhandledExceptions`: whether to install `AppDomain.CurrentDomain.UnhandledException` and `TaskScheduler.UnobservedTaskException` handlers, and the `FirstChanceException` handler that records the scope an exception was thrown in, when the client is constructed with an `IngestKey` (default `true`; decided at client construction).
- `MaxBreadcrumbs`: maximum breadcrumbs kept per scope (default `100`).
- `BeforeSend`: callback to modify or drop error events before they are sent.
- `SampleRate`: fraction of error events to send, from `0.0` to `1.0` (default `1.0`).
- `InAppInclude` / `InAppExclude`: namespace or type-name prefixes that override assembly-based `in_app` frame classification.
- `SendDefaultPii`: whether framework integrations may attach user details, IP addresses, request headers and cookies on their own (default `false`). In this package only the logging integration reads it: off, it replaces the query values of URLs and the e-mail and IP addresses in log text with `[Filtered]`. It does not change what you set on a scope or the machine name sent as `server_name`.

An `IngestKey` alone sends both error events and job pings: `JobAsync`, `Job` and `PingAsync` use it when no `ApiKey` is set. Monitor sync (`SyncMonitorsAsync`, `PutAsync`, the YAML config calls) and every other REST API call need an `ApiKey`.

When a Monitor.io ingest host gives no HTTP response (DNS, connection or TLS failure, or a timeout), the request is sent at once to the next host of the same region. Pings and error events use the same hosts: in the US `https://ingest.monitor.io`, then `https://cronitor.link`, then `https://monitor.io`; in the EU `https://eu.ingest.monitor.io`, then `https://eu.cronitor.link`, and never a US host. Each host is tried once, without a retry on a connection failure, so a request to hosts that are all unreachable waits at most `IngestTimeout` for each of them. A fallback host that answered is tried first for the next 5 minutes. Any HTTP response ends the search, and any other `IngestUrl` (a proxy, a test server, `https://monitor.io` itself) is used alone.

Per-monitor overrides are available as well: `monitorio.Monitor("key", apiKey: "...", apiVersion: "...", environment: "...")`.

Requests are retried up to 3 times with exponential backoff (0.3s base) on connection errors and 5xx responses. Pings and error events sent to Monitor.io's own ingest hosts are the exception for connection errors: each host is tried once. Logging goes through an optional `Microsoft.Extensions.Logging.ILogger` passed to the client (`new MonitorioClient(options, logger: logger)`). For tests, pass your own `HttpMessageHandler` and override `IngestUrl` / `MonitorApiBaseUrl` on the options to point at a local server. A handler you pass also receives error events, without the retry handler. Error events are never sent to a redirect target: the default handler does not follow redirects, and if your handler follows one, error events stop and an error is logged.

#### Bring your own HttpClient

You can hand the client an existing `HttpClient`, for example one from `IHttpClientFactory`. In that case the client does not add its retry handler; retries only apply if your pipeline includes `RetryingHttpMessageHandler`:

```csharp
services.AddHttpClient("monitorio")
    .AddHttpMessageHandler(() => new RetryingHttpMessageHandler(retries: 3, backoff: TimeSpan.FromMilliseconds(300)));

var monitorio = new MonitorioClient(httpClientFactory.CreateClient("monitorio"), options);
```

The default constructor wires the retry handler in for you. Error events are posted through the `HttpClient` you pass, so give it a handler with `AllowAutoRedirect = false`.

## Upgrading to 2.0

Version 2.0 adds error tracking and changes these existing behaviors:

- **`MonitorioOptions.PingBaseUrl` and `MonitorioOptions.DefaultPingBaseUrl` are removed.** Telemetry pings and error events both go to `MonitorioOptions.IngestUrl` (`MONITORIO_INGEST_URL`), which defaults to `https://ingest.monitor.io`; pings go to `/p` under it. If you set `PingBaseUrl`, set `IngestUrl` to the same host without `/p` instead. EU accounts use `IngestUrl = "https://eu.ingest.monitor.io"`. Code that sets `PingBaseUrl` no longer compiles. A `MONITORIO_INGEST_URL` variable in the environment moves pings as well as error events.
- **The static `MonitorioOptions.PingTimeout` is removed.** Pings time out after `MonitorioOptions.IngestTimeout` (`MONITORIO_INGEST_TIMEOUT`, seconds), which defaults to 5 seconds and applies to pings and error events. Read `MonitorioOptions.DefaultIngestTimeout` for the default. `Timeout` (`MONITORIO_TIMEOUT`) is unchanged and applies to calls to the Monitor.io REST API. This includes `Monitor.PauseAsync` and `UnpauseAsync`, which used the 5 second ping timeout in 1.x. If you need EU pings with a longer timeout: `new MonitorioOptions { IngestUrl = "https://eu.ingest.monitor.io", IngestTimeout = TimeSpan.FromSeconds(10) }`.
- **A `MONITORIO_TIMEOUT` that is not a positive number falls back to 10 seconds.** In 1.x, `new MonitorioOptions()` (and so `new MonitorioClient()`) threw a `FormatException` for it. `MONITORIO_INGEST_TIMEOUT` falls back to 5 seconds the same way.
- **`Monitor.PingAsync` returns `false` for any ping it cannot send.** In 1.x, only connection failures and timeouts returned `false`; anything else, such as a ping URL that cannot be built from an `IngestUrl` like `"not a url"`, was thrown. Only the cancellation of the `CancellationToken` you pass throws.
- **`JobAsync` and `Job` keep the outcome of the job whatever happens to its pings.** They return the job's result, or rethrow the job's own exception. When the `CancellationToken` you pass is cancelled while the job runs, the `complete` or `fail` ping is not sent and no `OperationCanceledException` is thrown in place of the job's outcome. A token cancelled before the job starts still stops it from running.

Nothing else changes until you set `MonitorioOptions.IngestKey` (`MONITORIO_INGEST_KEY`): without it no error events are sent, and `JobAsync` and `Job` send the same pings as in 1.x.

## Roadmap

- Hangfire integration (automatic monitors and pings for recurring jobs).
- Quartz.NET integration (job listener sending run/complete/fail events).

## Contributing

Pull requests and features are happily considered! By participating in this project you agree to abide by the [Code of Conduct](http://contributor-covenant.org/version/2/0).

### To contribute

Fork, then clone the repo:

    git clone git@github.com:your-username/monitorio-dotnet.git

Set up your machine (requires the .NET 8 SDK):

    dotnet restore

Make sure the tests pass:

    dotnet test

**Optional:** Run integration tests against the real Monitor.io API:

    export MONITORIO_TEST_API_KEY=your_api_key_here
    dotnet test

Make your change. Add tests for your change. Make the tests pass:

    dotnet format --verify-no-changes
    dotnet test

Push to your fork and [submit a pull request](https://github.com/monitor-io/monitorio-dotnet/compare/)
