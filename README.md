# Cronitor .NET Library
![Test](https://github.com/cronitorio/cronitor-dotnet/workflows/Test/badge.svg)

[Cronitor](https://cronitor.io/) provides end-to-end monitoring for background jobs, websites, APIs, and anything else that can send or receive an HTTP request. This library provides convenient access to the Cronitor API from applications written in C# and other .NET languages. See our [API docs](https://cronitor.io/docs/api) for detailed references on configuring monitors and sending telemetry pings.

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
dotnet add package Cronitor.Sdk
```

The package id is `Cronitor.Sdk`; the namespace is `Cronitor`.

The package targets `netstandard2.0` and `net8.0`.

## Monitoring Background Jobs

The job wrapper is a lightweight way to monitor any background task regardless of how it is executed. It will send a telemetry event before calling your function and after it exits. If your function throws, a `fail` event will be sent (and the exception rethrown).

```csharp
using Cronitor;

// your api keys can found here - https://cronitor.io/settings/api
var cronitor = new CronitorClient(new CronitorOptions { ApiKey = "apiKey123" });

// Wrap any function to monitor it.
// If no monitor matches the provided key, one will be created automatically.
var invoiceCount = await cronitor.JobAsync("send-invoices", async () =>
{
    return await SendInvoicesAsync();
});

// Synchronous code works too.
cronitor.Job("send-invoices", () => SendInvoices());
```

The job wrapper sends `run` when your function starts and `complete` (with the stringified return value as the message and the elapsed `duration` metric) when it returns. Pass `new JobOptions { LogOutput = false }` to omit the return value, or `new JobOptions { Environment = "staging" }` to tag the events with an environment.

With an ingest key configured, the exception that fails a job is also sent to [Error Tracking](#exceptions-inside-jobasync-and-job).

#### You can provide monitor attributes that will be synced when your app starts

To sync attributes, provide an API key with monitor:write privileges. Attributes are queued as jobs run and are sent to Cronitor when you call `SyncMonitorsAsync` (for example at startup or on a schedule); no background thread is started.

```csharp
using Cronitor;

// Copy your SDK Integration key from https://cronitor.io/app/settings/api
var cronitor = new CronitorClient(new CronitorOptions { ApiKey = "apiKey123" });

await cronitor.JobAsync("send-invoices", SendInvoicesAsync, new JobOptions
{
    Attributes = new Dictionary<string, object?>
    {
        ["schedule"] = "0 8 * * *",
        ["notify"] = new[] { "devops-alerts" },
    },
});

await cronitor.SyncMonitorsAsync(); // PUTs the queued attributes to the Monitor API
```

## Sending Telemetry Events

If you want to send heartbeat events, or want finer control over when/how [telemetry events](https://cronitor.io/docs/telemetry-api) are sent for your jobs, you can create a monitor instance and call `PingAsync`.

```csharp
using Cronitor;

// your api keys can found here - https://cronitor.io/settings/api
var cronitor = new CronitorClient(new CronitorOptions
{
    ApiKey = "apiKey123",
    Environment = "staging", // optional
});

var monitor = cronitor.Monitor("heartbeat-monitor");
await monitor.PingAsync(); // send a heartbeat event

// optional params can be passed through PingOptions.
// for a complete list see https://cronitor.io/docs/telemetry-api#parameters
await monitor.PingAsync(new PingOptions
{
    State = PingState.Run, // Run|Complete|Fail used to measure lifecycle of a job, Ok used for manual reset only.
    Message = "", // message that will be displayed in alerts as well as monitor activity panel on your dashboard.
    Metrics = new Dictionary<string, double>
    {
        ["duration"] = 100, // how long the job ran (complete|fail only). cronitor will calculate this when not provided
        ["count"] = 4500, // if your job is processing a number of items you can report a count
        ["error_count"] = 10, // the number of errors that occurred while this job was running
        ["queue_depth"] = 12,
        ["quality_score"] = 0.97,
    },
});
```

`PingOptions.Metrics` accepts any metric name and value.

`PingAsync` never throws: it returns `true` when the ping was accepted and `false` (logging an error) when no API key is configured or the ping could not be delivered after retries.

## Error Tracking

Cronitor captures exceptions and messages natively, with no extra dependency. Events are sent from a background task, so your application is never slowed down or interrupted by the network: each request times out after `CronitorOptions.IngestTimeout` (default 5 seconds), and nothing is ever thrown to your code. A send that fails is logged as a warning once; later failures are not logged until a send succeeds.

Set `CronitorOptions.IngestKey` (or the `CRONITOR_INGEST_KEY` environment variable) to the ingest key of an Error App, created in the Cronitor dashboard or with `CreateErrorAppAsync`. `IngestUrl` is optional and defaults to `https://cronitor.link`. It is the host for both telemetry pings and error events, so setting it once moves both. EU accounts set it to `https://eu.cronitor.link`:

```csharp
using Cronitor;

var cronitor = new CronitorClient(new CronitorOptions
{
    ApiKey = "apiKey123",
    IngestKey = "<ingest key>", // or CRONITOR_INGEST_KEY
    // IngestUrl = "https://eu.cronitor.link", // EU accounts only, or CRONITOR_INGEST_URL
    Environment = "production", // optional, or CRONITOR_ENVIRONMENT
    Release = "2.4.1", // optional, or CRONITOR_RELEASE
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
    cronitor.CaptureException(ex, new CaptureOptions
    {
        Monitor = "import-orders",
        Level = CaptureLevel.Error,
        Tags = new Dictionary<string, string> { ["region"] = "us-east-1" },
        Extra = new Dictionary<string, object?> { ["batch"] = 42 },
        Fingerprint = new[] { "import-orders", "timeout" },
    });
}

cronitor.CaptureMessage("Disk 90% full", new CaptureOptions
{
    Level = CaptureLevel.Warning,
    Tags = new Dictionary<string, string> { ["host"] = "worker-1" },
    Extra = new Dictionary<string, object?> { ["mount"] = "/var" },
    Fingerprint = new[] { "disk-space-warning" },
});

// bound to a monitor and its environment
var monitor = cronitor.Monitor("import-orders");
monitor.CaptureException(ex);
monitor.CaptureMessage("Import finished with warnings", new CaptureOptions { Level = CaptureLevel.Warning });
```

`CaptureException` and `CaptureMessage` return the event id, or `null` if nothing was queued (for example when `IngestKey` is not set, when the same exception instance or an exception it contains was already captured, when sampled out, or when dropped by `BeforeSend`). The default level is `Error` for exceptions and `Info` for messages. Events include the inner exceptions and the members of an `AggregateException` (oldest cause first, at most 10), stack frames with five lines of source context when the source file is readable, `runtime`, `os` and `app` contexts, the machine name, release and environment. An exception that was never thrown gets the stack of the `CaptureException` call. `Extra` values are sent as structured data: dictionaries, sequences and the public properties of plain objects, ten levels deep. `Fingerprint` sets custom grouping; omit it to use Cronitor's default grouping. Field sizes are capped (messages 4,000 characters, 50 tags), and an event is trimmed to stay under 1 MB (dropping frame source context, `extra`, breadcrumbs, request details, exception data, `logentry` parameters, contexts, and finally older frames).

When `Release` and `Environment` are not set explicitly, error events auto-detect them: `Release` falls back to `CRONITOR_RELEASE` and then `<entry assembly name>@<version>` (from `AssemblyInformationalVersionAttribute` or the assembly version), and `Environment` falls back to `CRONITOR_ENVIRONMENT`, `DOTNET_ENVIRONMENT`, `ASPNETCORE_ENVIRONMENT` (with `Production`, `Staging` and `Development` lowercased), and finally `"production"`. Auto-detection applies to error events only; telemetry pings and `JobAsync` pings are unchanged.

#### Scope, user and breadcrumbs

Attach ambient context to events with `ConfigureScope`, `PushScope` (or `WithScope`), and the convenience helpers on `CronitorClient`. Without an active `PushScope`, changes apply to the client's thread-safe root scope; with `PushScope`, the scope is forked into an `AsyncLocal` so changes flow into `await`, `Task.Run` and child threads without leaking into other flows:

```csharp
cronitor.SetTag("service", "billing");

using (cronitor.PushScope())
{
    cronitor.SetUser(new CronitorUser { Id = "42", Email = "ada@example.com" });
    cronitor.SetContext("order", new { Id = 1001, Total = 49.95 });
    cronitor.SetExtra("attempt", 2);
    cronitor.AddBreadcrumb("Validating payment", category: "billing", level: BreadcrumbLevel.Info);

    cronitor.ConfigureScope(scope =>
    {
        scope.Transaction = "POST /orders";
        scope.Request = new CronitorRequest { Url = "https://api.example.com/orders", Method = "POST" };
    });

    cronitor.CaptureException(ex);
}
```

Per-call `CaptureOptions` override values from the scope. `Monitor.CaptureException`, `Monitor.CaptureMessage` and `JobAsync` captures read the active scope as well. Breadcrumbs are stored in a ring buffer capped by `CronitorOptions.MaxBreadcrumbs` (default `100`).

#### BeforeSend, sampling and unhandled exceptions

- **`BeforeSend`**: set `CronitorOptions.BeforeSend` (`Func<CronitorEvent, CronitorEvent?>`) to inspect or edit events (level, message, logger, `LogEntry`, tags, extra, contexts, user, request, transaction, fingerprint, release, environment, breadcrumbs, and read the original `Exception`) across every capture path, or return `null` to drop the event. If the callback throws, a warning is logged once and the event is sent unchanged.
- **`SampleRate`**: set `CronitorOptions.SampleRate` (`0.0` to `1.0`, default `1.0`) to sample events before `BeforeSend`. Values outside `0.0..1.0` are ignored with a warning.
- **Unhandled exceptions**: when the client is constructed with an `IngestKey` and `CronitorOptions.CaptureUnhandledExceptions` (default `true`), it installs `AppDomain.CurrentDomain.UnhandledException` (captured as `fatal` with a synchronous flush of up to 2 seconds) and `TaskScheduler.UnobservedTaskException` (captured as `error`, without calling `SetObserved`). Whether the hooks are installed is decided when the client is constructed from `IngestKey` and `CaptureUnhandledExceptions`. Only one client per process holds the hooks; disposing it lets a later client install them. Keep that client alive until the process ends: a client declared with `using` in an `async Main` is disposed while the exception unwinds, before the hook runs.
- **In-app frames**: runtime and framework assemblies (`System.Private.CoreLib`, `mscorlib`, `netstandard`, `System`, `System.*`, `Microsoft.*`) are marked `in_app: false`. Use `CronitorOptions.InAppInclude` and `InAppExclude` (namespace or type-name prefixes) to override this.
- **`SendDefaultPii`**: `CronitorOptions.SendDefaultPii` (default `false`) opts into PII collection for framework integrations.

#### Local variables

.NET cannot capture frame local variables in-process; attach context with `exception.Data["key"] = value` instead. String-keyed entries from each exception in the chain are sanitized and sent in that exception's `mechanism.data`.

Up to 1,000 events wait to be sent; more are dropped. Call `Flush` or `FlushAsync` to wait for queued events, for example before a process or a serverless handler ends. It waits at most the given time (2 seconds by default) and returns `false` if the events were not all sent by then. Disposing the client, and the end of the process, also wait up to 2 seconds.

```csharp
cronitor.Flush(TimeSpan.FromSeconds(2));
await cronitor.FlushAsync(TimeSpan.FromSeconds(2));
```

#### Exceptions inside `JobAsync` and `Job`

When a wrapped job throws, the `fail` ping is sent first (best effort), then an unhandled exception event with the full stack trace, bound to the same monitor and run series. The wrapper waits up to 2 seconds for that event to be sent, then rethrows the job's exception unchanged. Without an ingest key the wrapper sends and logs nothing new.

Auto-capture is on by default. Turn it off for every job or for one job:

```csharp
cronitor.Options.CaptureExceptions = false;

await cronitor.JobAsync("import-orders", ImportOrdersAsync, new JobOptions { CaptureExceptions = false });
```

An exception instance and the exceptions it contains (inner exceptions and `AggregateException` members) are captured at most once per client across manual captures, jobs and global hooks: capturing the same exception again, wrapping an already-captured exception, or letting it leave a job or reach a hook drops the duplicate and returns `null`.

Exceptions and messages captured while a job runs are bound to its monitor and run series when you name no other monitor. `cronitor.CurrentJob` returns the running job. The binding is an `AsyncLocal`: it follows `await`, `Task.Run`, `Parallel` and threads started inside the job. It does not reach threads, timers or hosted services that were started before the job, nor work queued with `ExecutionContext.SuppressFlow` or `ThreadPool.UnsafeQueueUserWorkItem`. Pass `Monitor` and `Series` in `CaptureOptions` for captures made there.

#### Managing Error Apps and Error Groups

Use `ErrorApp` and `ErrorGroup` with your REST API key (`CronitorOptions.ApiKey`):

```csharp
using Cronitor;

var cronitor = new CronitorClient(new CronitorOptions { ApiKey = "apiKey123" });

// Create and manage Error Apps
var app = await cronitor.CreateErrorAppAsync("Billing API");
Console.WriteLine($"{app.Key} {app.IngestKey}");

var apps = await cronitor.ListErrorAppsAsync(new ErrorAppListOptions { Page = 1, PageSize = 50 });
await app.UpdateAsync(name: "Payments API");
await app.RotateKeyAsync(); // refreshes app.IngestKey; the old key stops working immediately
await app.DeleteAsync();

// Query and triage Error Groups
var groups = await cronitor.ListErrorGroupsAsync(new ErrorGroupListOptions
{
    App = "app_0123456789abcdef",
    Status = "open",
    Env = "production",
});
var group = cronitor.ErrorGroup("err_0123456789abcdef");
var data = await group.FetchAsync(); // also available afterwards as group.Data
Console.WriteLine(data.GetProperty("title").GetString());
await group.UpdateAsync("resolved", env: "production");

var events = await group.EventsAsync(env: "production", limit: 25);
var first = await group.EventAsync(events.GetProperty("data")[0].GetProperty("event_id").GetString()!);
```

`ListErrorAppsAsync` and `ListErrorGroupsAsync` return one page (`Page`, `PageSize`, default 50 rows). Set `AutoPaginate = true` to fetch every page. The API returns at most 200 rows in a page, so a larger `PageSize` is sent as 200.

## Logging and Hosting

`Cronitor.Sdk` integrates directly with `Microsoft.Extensions.Logging`, dependency injection, and the .NET Generic Host without extra packages.

### Worker Service and Generic Host

Call `UseCronitor` on `IHostApplicationBuilder` (`Host.CreateApplicationBuilder`, `WebApplication.CreateBuilder`) or `IHostBuilder` (`Host.CreateDefaultBuilder`). It registers a singleton `CronitorClient`, wires up `CronitorLoggerProvider`, and registers an `IHostedService` that flushes queued events (up to 2 seconds) when the host stops:

```csharp
using Cronitor;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

var builder = Host.CreateApplicationBuilder(args);

// Reads the "Cronitor" section from configuration (appsettings.json) and CRONITOR_* env vars;
// the callback overrides both.
builder.UseCronitor(options =>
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
    .UseCronitor(options => options.IngestKey = "<ingest key>")
    .Build();
```

You can also register services directly on an `IServiceCollection` with `services.AddCronitor(options => ...)` or `services.AddCronitor(existingClient)`. Calling `AddCronitor` more than once registers a single `CronitorClient`, logger provider, and flush hosted service; passing an explicit `CronitorClient` replaces any earlier client registration, and the host never disposes an app-supplied client.

When `CronitorOptions.Environment` is not set explicitly, error events use `IHostEnvironment.EnvironmentName` (with `Production`, `Staging`, and `Development` lowercased, and custom names kept as-is) ahead of `DOTNET_ENVIRONMENT` / `ASPNETCORE_ENVIRONMENT`. For an app-supplied client (`services.AddCronitor(existingClient)`), this applies from host start. This does not set `CronitorOptions.Environment` and does not affect telemetry pings.

### Configuration via `appsettings.json`

For a DI-built client, options are applied in order: `CRONITOR_*` environment variables, then the `"Cronitor"` section of `IConfiguration`, then the `configure` callback:

```json
{
  "Cronitor": {
    "ApiKey": "apiKey123",
    "ApiVersion": "2020-10-01",
    "Environment": "production",
    "IngestKey": "<ingest key>",
    "IngestUrl": "https://cronitor.link",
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

`CronitorLoggerProvider` turns `ILogger` calls into breadcrumbs and error events:

- Entries at or above `MinimumEventLevel` (default `LogLevel.Error`) with an exception are captured as exception events (mechanism `ILogger`, `handled: true`); entries without an exception are captured as message events when `CaptureMessagesWithoutException` is `true` (default).
- Events carry `logger` (category name) and `logentry` (`CronitorEvent.LogEntry`) with the message template (`{OriginalFormat}`), formatted text, and template parameters so events group by template; `BeforeSend` can inspect, edit, or clear `LogEntry`. Structured values and key-value `BeginScope` entries are attached under `extra`, and non-zero `EventId` values are attached as `event_id` / `event_name` tags.
- Entries at or above `MinimumBreadcrumbLevel` (default `LogLevel.Information`) are added as breadcrumbs on the active scope.
- `CronitorLoggerProvider` carries `[ProviderAlias("Cronitor")]` and registers a default `LogLevel.Trace` filter so `MinimumEventLevel` and `MinimumBreadcrumbLevel` decide rather than a host-wide `Logging:LogLevel:Default`. Override per provider or category with the `Logging:Cronitor:LogLevel` configuration section or `AddFilter<CronitorLoggerProvider>(...)`.
- SDK categories (`Cronitor` and `Cronitor.*`) and re-entrant log calls during capture are ignored.

Use `AddCronitor` on `ILoggingBuilder` with an existing client or with the singleton client in DI (registering the default client and flush hosted service when needed; passing a client replaces any earlier client and provider registration):

```csharp
using Cronitor;
using Microsoft.Extensions.Logging;

var cronitor = new CronitorClient(new CronitorOptions { IngestKey = "<ingest key>" });

using var loggerFactory = LoggerFactory.Create(logging =>
{
    logging.AddCronitor(cronitor, options =>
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

Install the companion package `Cronitor.Sdk.AspNetCore` (targets `net8.0`, namespace `Cronitor.AspNetCore`):

```
dotnet add package Cronitor.Sdk.AspNetCore
```

Call `builder.UseCronitor()` on `WebApplication.CreateBuilder()`. It registers `CronitorClient`, `CronitorLoggerProvider`, shutdown flushing, and an `IStartupFilter` that places the Cronitor middleware first in the pipeline:

```csharp
var builder = WebApplication.CreateBuilder(args);

// Reads the "Cronitor" section from appsettings.json and CRONITOR_* env vars;
// callbacks override both.
builder.UseCronitor(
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

`IWebHostBuilder.UseCronitor(...)` (inside `ConfigureWebHostDefaults`), `IHostBuilder.UseCronitor(...)` (0-argument or 2-argument overloads), and `services.AddCronitorAspNetCore(...)` are available for classic hosting setups. Note that calling `UseCronitor(Action<CronitorOptions>)` on `IHostBuilder`, or calling `UseCronitor(...)` on an `IHostApplicationBuilder`-typed reference, binds to the core `Cronitor.Sdk` overload and does not add the middleware; call `WebApplicationBuilder.UseCronitor(...)`, `webBuilder.UseCronitor(...)` inside `ConfigureWebHostDefaults`, or `services.AddCronitorAspNetCore(...)` instead. For explicit middleware placement, call `app.UseCronitor()`; calling it alongside `UseCronitor()` or `AddCronitorAspNetCore()` is deduplicated per request so scope, breadcrumbs, and exception capture run once.

For every request, the middleware:

- Isolates an `AsyncLocal` scope (`PushScope()`) so one request's user, tags, and breadcrumbs never leak into another.
- Captures unhandled exceptions with mechanism `AspNetCore.UnhandledException`, `handled: false`, and level `error`, then rethrows so ASP.NET Core's own error handling (500 response, developer exception page, or `UseExceptionHandler`) is unchanged. Errors handled by `UseExceptionHandler` (via `IExceptionHandlerFeature`) and the Development exception page (via `IDeveloperPageExceptionFilter`) are captured once with `handled: false` and deduplicated if already captured.
- Attaches HTTP request details (`url`, `method`, filtered `query_string`, filtered `headers`, and `env`), the matched route template as `transaction` (e.g. `GET /orders/{id:int}/checkout`, falling back to `METHOD /path`), MVC `route.controller` / `route.action` tags, and a request-start `http` breadcrumb. Request status codes are not captured as events. The completion line of Serilog's request logging (`app.UseSerilogRequestLogging()`, category `Serilog.AspNetCore.RequestLoggingMiddleware`) is recorded as a breadcrumb only: the exception it logs is reported once, by the middleware, as unhandled, and a 5xx status alone is not an event.

#### PII defaults

`CronitorOptions.SendDefaultPii` is `false` by default:

- **With PII off**: `user`, `cookies`, `env.REMOTE_ADDR`, and client-address or user-identity proxy headers (`X-Forwarded-*`, `Forwarded*`, `*-Client-IP`, `*ClientIP`, `*-Real-IP`, `CF-Connecting-IP`, `Remote-*`, `X-Envoy-External-Address`, `*-User`, `X-MS-Client-Principal*`, `X-Amzn-Oidc-*`, `X-Goog-IAP-*`, `Cf-Access-*`) are omitted.
- **Always filtered**: exact credential headers (`Authorization`, `Cookie`, `Set-Cookie`, `Proxy-Authorization`, `X-Api-Key`, `X-Auth-Token`, `X-Csrf-Token`, `X-Xsrf-Token`), JWT/assertion headers (`jwt`, `assertion`, `oidc-data`, `client-principal` without `-name`/`-id`), and any header, query parameter, or captured body key matching the shared sensitive-name rules (substrings `password`, `passwd`, `secret`, `token`, `apikey`, `authorization`, `signature`, `session`, `sessid`, `jwt`, `bearer`, `credential`, `saml`, `sso`, `creditcard`, `cardnumber`, `cvv`, `cvc`, `ssn`, `csrf`, `xsrf`; segments `pwd`, `pass`, `auth`, `key`, `sig`, `sid`, `card`; or names ending with `key`) have their values replaced with `[Filtered]`. Query parameters in `Referer` and `Origin` headers are run through the same query-string filter.
- **With PII on (`SendDefaultPii = true`)**: `user` is populated from `HttpContext.User` claims (`NameIdentifier`, `Name`, `Email`) and `Connection.RemoteIpAddress`, `env.REMOTE_ADDR` and non-JWT forwarding/identity headers are included, and `cookies` are attached with session/auth/token/CSRF cookie values replaced with `[Filtered]`.

#### ASP.NET Core options (`CronitorAspNetCoreOptions`)

- `CaptureRequestBody` (default `false`): when `true`, buffers and rewinds (`EnableBuffering`) `application/json` and form bodies with a known `Content-Length` up to 8 KB, replacing values of credential-like keys with `[Filtered]`. Bodies are never read or buffered when `false` or when `Content-Length` is unknown (chunked) or over 8 KB.
- `FilterRequest` (`Func<HttpContext, bool>?`): return `true` to skip Cronitor scoping, breadcrumbs, and unhandled exception capture for a request.
- `ExceptionFilters` (`IList<Func<Exception, HttpContext, bool>>`, plus `AddExceptionFilter(...)` / `AddExceptionFilter<T>()`): return `true` to ignore an exception. By default ignores `OperationCanceledException` when `HttpContext.RequestAborted` is cancelled, and `BadHttpRequestException`.
- `IncludeUserFromClaims` (`bool?`, default `null`): overrides whether `HttpContext.User` claims (and IP when `SendDefaultPii` is enabled) are attached; follows `CronitorOptions.SendDefaultPii` when `null`.

## Serilog

Install the companion package `Cronitor.Sdk.Serilog` (targets `netstandard2.0` and `net8.0`; `WriteTo.Cronitor(...)` is in the `Serilog` namespace and `CronitorSink` is in `Cronitor.Serilog`):

```
dotnet add package Cronitor.Sdk.Serilog
```

Wire the sink into `LoggerConfiguration` with `WriteTo.Cronitor(client)`:

```csharp
using Cronitor;
using Serilog;

var cronitor = new CronitorClient(new CronitorOptions { IngestKey = "<ingest key>" });

using var logger = new LoggerConfiguration()
    .WriteTo.Cronitor(cronitor)
    .CreateLogger();

logger.Information("Loading order {OrderId}", 1001); // recorded as a breadcrumb
logger.Error(ex, "Order {OrderId} failed", 1001);  // captured as an error event
```

In Generic Host and ASP.NET Core apps that use Serilog, `UseSerilog()` replaces `Microsoft.Extensions.Logging` providers, so `AddCronitor()`'s `ILoggerProvider` is not invoked. Register Cronitor as usual (`UseCronitor` / `AddCronitor`) and attach the Serilog sink to the DI-managed `CronitorClient` with `AddSerilog`:

```csharp
builder.UseCronitor(options => options.IngestKey = "<ingest key>");

builder.Services.AddSerilog((sp, lc) => lc
    .WriteTo.Cronitor(sp.GetRequiredService<CronitorClient>()));
```

- Entries at or above `minimumEventLevel` (default `LogEventLevel.Error`) with an exception are captured as exception events (mechanism `Serilog`, `handled: true`); entries without an exception are captured as message events when `captureMessagesWithoutException` is `true` (default).
- Events carry `logger` (`SourceContext`), `logentry` (`message` template, `formatted`, and template `params` converted to plain data), and non-template properties (excluding `SourceContext`) in `extra`.
- Entries at or above `minimumBreadcrumbLevel` (default `LogEventLevel.Information`) are added as breadcrumbs on the active scope with `category` set to `SourceContext`.
- SDK categories (`Cronitor` and `Cronitor.*`) and re-entrant log calls are ignored, `Emit` never throws, and disposing the sink does not dispose the `CronitorClient`.
- Do not wrap `WriteTo.Cronitor(...)` in `Serilog.Sinks.Async` (`WriteTo.Async`) or any sink that emits from another thread: `CronitorClient` already sends events from a background queue and never blocks, and the sink relies on the logging thread's active scope and re-entrancy guard (scoped breadcrumbs and tags are taken from the emitting thread, and events written from a `BeforeSend` callback are only ignored on the calling thread). Do not log through the same logger at or above `minimumEventLevel` from inside `BeforeSend`.
- With `Cronitor.Sdk.AspNetCore`, the completion line of `app.UseSerilogRequestLogging()` (`Serilog.AspNetCore.RequestLoggingMiddleware`) is a breadcrumb only. An unhandled request exception is reported once, by the Cronitor middleware (`AspNetCore.UnhandledException`, `handled: false`), and a 5xx status alone is not an event. This rule and the other ASP.NET Core log rules belong to the `CronitorClient` from the service provider; a sink on a client you create yourself does not have them.
- Do not combine the sink with `writeToProviders: true`. `AddSerilog(..., writeToProviders: true)` also forwards every entry to the other logging providers, so `CronitorLoggerProvider` and the sink both see it. An exception is still reported once, but an error without an exception is sent twice and every breadcrumb is recorded twice. Use one of the two: keep `writeToProviders` at its default (`false`), or leave out `WriteTo.Cronitor(...)`.

## Configuring Monitors

### YAML Configuration File

You can configure all of your monitors using a single YAML file. This can be version controlled and synced to Cronitor as part of a deployment or build process. For details on all of the attributes that can be set, see the [Monitor API](https://cronitor.io/docs/monitor-api) documentation.

```csharp
using Cronitor;

// your api keys can found here - https://cronitor.io/settings/api
var cronitor = new CronitorClient(new CronitorOptions { ApiKey = "apiKey123" });

cronitor.ReadConfig("./cronitor.yaml"); // parse the yaml file of monitors

await cronitor.ValidateConfigAsync(); // send monitors to Cronitor for configuration validation

await cronitor.ApplyConfigAsync(); // sync the monitors from the config file to Cronitor

await cronitor.GenerateConfigAsync(); // generate a new config file from the Cronitor API
```

The timeout value for `ValidateConfigAsync`, `ApplyConfigAsync` and `GenerateConfigAsync` is 10 seconds by default. The value can be rewritten by setting the environment variable `CRONITOR_TIMEOUT` (seconds). It can also be rewritten by assigning a value to `CronitorOptions.Timeout`.

```csharp
cronitor.Options.Timeout = TimeSpan.FromSeconds(30);
await cronitor.ApplyConfigAsync();
```

The `cronitor.yaml` file supports four top level keys: `jobs`, `checks`, `heartbeats`, and `errors`. You can configure monitors under each key by defining [monitors](https://cronitor.io/docs/monitor-api#attributes). Monitors under `errors` have `type: error`; their `error` object and `error.*` assertions are described in the [Errors API](https://cronitor.io/docs/errors-api#error-alerting-typeerror-monitors) documentation.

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
    cronitor-homepage:
        request:
            url: https://cronitor.io
            regions:
                - us-east-1
                - eu-central-1
                - ap-northeast-1
        assertions:
            - response.code = 200
            - response.time < 2s

    cronitor-ping-api:
        request:
            url: https://cronitor.link/ping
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
If you are working with large YAML files (300+ monitors), you may hit timeouts when trying to sync monitors in a single http request. This workload to be processed asynchronously by adding the key `async: true` to the config file. The request will immediately return a `batch_key`. If a `webhook_url` parameter is included, Cronitor will POST to that URL with the results of the background processing and will include the `batch_key` matching the one returned in the initial response.

### PutAsync

You can also create and update monitors by calling `PutAsync`. Monitors can be dictionaries or plain objects (property names are sent in `snake_case`). For details on all of the attributes that can be set see the Monitor API [documentation](https://cronitor.io/docs/monitor-api#attributes).

```csharp
using Cronitor;

var monitors = await cronitor.PutAsync(new object[]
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
        ["key"] = "Cronitor Homepage",
        ["schedule"] = "every 45 seconds",
        ["request"] = new Dictionary<string, object?> { ["url"] = "https://cronitor.io" },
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
using Cronitor;

// Fetch specific monitors by key
var monitors = await cronitor.ListAsync(new ListOptions { Keys = new[] { "backup-job", "health-check", "send-invoices" } });

// Fetch all monitors (first page, 100 results by default)
monitors = await cronitor.ListAsync();

// Fetch monitors with filters
monitors = await cronitor.ListAsync(new ListOptions { Type = "check", State = "failing" });

// Fetch a specific page
monitors = await cronitor.ListAsync(new ListOptions { Type = "job", Page = 2, PageSize = 50 });

// Fetch all pages automatically
monitors = await cronitor.ListAsync(new ListOptions { Type = "job", AutoPaginate = true });

// Search monitors
monitors = await cronitor.ListAsync(new ListOptions { Search = "backup" });
```

After fetching a monitor, access its data through `MonitorData`. Common fields have typed properties and nested values can be read by path:

```csharp
using Cronitor;

// Fetch an existing monitor
var monitor = cronitor.Monitor("send-invoices");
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
using Cronitor;

var monitor = cronitor.Monitor("heartbeat-monitor");

await monitor.PauseAsync(24); // pause alerting for 24 hours
await monitor.UnpauseAsync(); // alias for PauseAsync(0)
await monitor.OkAsync(); // manually reset to a passing state alias for monitor.PingAsync(new PingOptions { State = PingState.Ok })
await monitor.DeleteAsync(); // destroy the monitor
```

### Errors

All exceptions derive from `CronitorException`:

| Exception | Raised when |
| --- | --- |
| `MonitorNotFoundException` | the Monitor API returns 404 for a key |
| `ErrorAppNotFoundException` | the API returns 404 for an Error App key |
| `ErrorGroupNotFoundException` | the API returns 404 for an error group key or event id |
| `ConfigValidationException` | no config path is set or the config file cannot be read |
| `ApiValidationException` | the API rejects a put or the attributes of an Error App or error group with 400 (or 422) |
| `AuthenticationException` | a call that needs an API key was made without one, or the error API rejected the key (401/403) |
| `CronitorApiException` | any other unexpected API response (carries `StatusCode`) |

Capturing exceptions and messages never throws.

## Package Configuration

The package needs to be configured with your account's `API key`, which is available on the [account settings](https://cronitor.io/settings) page. You can also optionally specify an `ApiVersion` and an `Environment`. If not provided, your account default is used. These can also be supplied using the environment variables `CRONITOR_API_KEY`, `CRONITOR_API_VERSION`, `CRONITOR_ENVIRONMENT`; `CronitorOptions` reads them when constructed.

```csharp
using Cronitor;

// your api keys can found here - https://cronitor.io/settings
var options = new CronitorOptions
{
    ApiKey = "apiKey123",
    ApiVersion = "2020-10-01",
    Environment = "cluster_1_prod",
    Timeout = TimeSpan.FromSeconds(10), // CRONITOR_TIMEOUT
    ConfigPath = "./cronitor.yaml", // CRONITOR_CONFIG
    IngestKey = "<ingest key>", // CRONITOR_INGEST_KEY
    IngestUrl = "https://cronitor.link", // CRONITOR_INGEST_URL
    IngestTimeout = TimeSpan.FromSeconds(5), // CRONITOR_INGEST_TIMEOUT
    Release = "2.4.1", // CRONITOR_RELEASE
    CaptureExceptions = true,
};

var cronitor = new CronitorClient(options);
```

- `ApiKey` (`CRONITOR_API_KEY`): REST API key, used for the Monitor API, error API and telemetry pings.
- `Timeout` (`CRONITOR_TIMEOUT`, seconds): time allowed for calls to the REST API (default 10 seconds). A value that is not a positive number is ignored and 10 seconds is used. It does not apply to pings or error events.
- `IngestKey` (`CRONITOR_INGEST_KEY`): ingest key of an Error App, used to capture exceptions and messages. Nothing is captured without it. It is a bare key: a URL or a DSN is not accepted.
- `IngestUrl` (`CRONITOR_INGEST_URL`): the one host that telemetry pings and error events are sent to (default `https://cronitor.link`). EU accounts set it to `https://eu.cronitor.link`. A value without a scheme gets `https://`, and a path in the URL is kept. Pings go to `/p/<api key>/<monitor>` and error events to `/e` under this URL. The REST API (`https://cronitor.io/api`) is not affected.
- `IngestTimeout` (`CRONITOR_INGEST_TIMEOUT`, seconds): time allowed for each request to the ingest host, that is every telemetry ping and every error event (default 5 seconds). A value that is not a positive number is ignored and 5 seconds is used.
- `Release` (`CRONITOR_RELEASE`): your application's release, sent with each error event. When unset, error events default to `<entry assembly name>@<version>`.
- `CaptureExceptions`: whether the job wrapper sends the exception that fails a job (default `true`). `JobOptions.CaptureExceptions` overrides it for one job.
- `CaptureUnhandledExceptions`: whether to install `AppDomain.CurrentDomain.UnhandledException` and `TaskScheduler.UnobservedTaskException` handlers when the client is constructed with an `IngestKey` (default `true`; decided at client construction).
- `MaxBreadcrumbs`: maximum breadcrumbs kept per scope (default `100`).
- `BeforeSend`: callback to modify or drop error events before they are sent.
- `SampleRate`: fraction of error events to send, from `0.0` to `1.0` (default `1.0`).
- `InAppInclude` / `InAppExclude`: namespace or type-name prefixes that override assembly-based `in_app` frame classification.
- `SendDefaultPii`: whether integrations may attach user details, IP addresses, request headers and cookies (default `false`).

Per-monitor overrides are available as well: `cronitor.Monitor("key", apiKey: "...", apiVersion: "...", environment: "...")`.

Requests are retried up to 3 times with exponential backoff (0.3s base) on connection errors and 5xx responses. Logging goes through an optional `Microsoft.Extensions.Logging.ILogger` passed to the client (`new CronitorClient(options, logger: logger)`). For tests, pass your own `HttpMessageHandler` and override `IngestUrl` / `MonitorApiBaseUrl` on the options to point at a local server. A handler you pass also receives error events, without the retry handler. Error events are never sent to a redirect target: the default handler does not follow redirects, and if your handler follows one, error events stop and an error is logged.

#### Bring your own HttpClient

You can hand the client an existing `HttpClient`, for example one from `IHttpClientFactory`. In that case the client does not add its retry handler; retries only apply if your pipeline includes `RetryingHttpMessageHandler`:

```csharp
services.AddHttpClient("cronitor")
    .AddHttpMessageHandler(() => new RetryingHttpMessageHandler(retries: 3, backoff: TimeSpan.FromMilliseconds(300)));

var cronitor = new CronitorClient(httpClientFactory.CreateClient("cronitor"), options);
```

The default constructor wires the retry handler in for you. Error events are posted through the `HttpClient` you pass, so give it a handler with `AllowAutoRedirect = false`.

## Upgrading to 2.0

Version 2.0 adds error tracking and changes these existing behaviors:

- **`CronitorOptions.PingBaseUrl` and `CronitorOptions.DefaultPingBaseUrl` are removed.** Telemetry pings and error events both go to `CronitorOptions.IngestUrl` (`CRONITOR_INGEST_URL`), which defaults to `https://cronitor.link`; pings go to `/p` under it. If you set `PingBaseUrl`, set `IngestUrl` to the same host without `/p` instead. EU accounts use `IngestUrl = "https://eu.cronitor.link"`. Code that sets `PingBaseUrl` no longer compiles. A `CRONITOR_INGEST_URL` variable in the environment moves pings as well as error events.
- **The static `CronitorOptions.PingTimeout` is removed.** Pings time out after `CronitorOptions.IngestTimeout` (`CRONITOR_INGEST_TIMEOUT`, seconds), which defaults to 5 seconds and applies to pings and error events. Read `CronitorOptions.DefaultIngestTimeout` for the default. `Timeout` (`CRONITOR_TIMEOUT`) is unchanged and applies to calls to the Cronitor REST API. This includes `Monitor.PauseAsync` and `UnpauseAsync`, which used the 5 second ping timeout in 1.x. If you need EU pings with a longer timeout: `new CronitorOptions { IngestUrl = "https://eu.cronitor.link", IngestTimeout = TimeSpan.FromSeconds(10) }`.
- **A `CRONITOR_TIMEOUT` that is not a positive number falls back to 10 seconds.** In 1.x, `new CronitorOptions()` (and so `new CronitorClient()`) threw a `FormatException` for it. `CRONITOR_INGEST_TIMEOUT` falls back to 5 seconds the same way.
- **`Monitor.PingAsync` returns `false` for any ping it cannot send.** In 1.x, only connection failures and timeouts returned `false`; anything else, such as a ping URL that cannot be built from an `IngestUrl` like `"not a url"`, was thrown. Only the cancellation of the `CancellationToken` you pass throws.
- **`JobAsync` and `Job` keep the outcome of the job whatever happens to its pings.** They return the job's result, or rethrow the job's own exception. When the `CancellationToken` you pass is cancelled while the job runs, the `complete` or `fail` ping is not sent and no `OperationCanceledException` is thrown in place of the job's outcome. A token cancelled before the job starts still stops it from running.

Nothing else changes until you set `CronitorOptions.IngestKey` (`CRONITOR_INGEST_KEY`): without it no error events are sent, and `JobAsync` and `Job` send the same pings as in 1.x.

## Roadmap

- Hangfire integration (automatic monitors and pings for recurring jobs).
- Quartz.NET integration (job listener sending run/complete/fail events).

## Contributing

Pull requests and features are happily considered! By participating in this project you agree to abide by the [Code of Conduct](http://contributor-covenant.org/version/2/0).

### To contribute

Fork, then clone the repo:

    git clone git@github.com:your-username/cronitor-dotnet.git

Set up your machine (requires the .NET 8 SDK):

    dotnet restore

Make sure the tests pass:

    dotnet test

**Optional:** Run integration tests against the real Cronitor API:

    export CRONITOR_TEST_API_KEY=your_api_key_here
    dotnet test

Make your change. Add tests for your change. Make the tests pass:

    dotnet format --verify-no-changes
    dotnet test

Push to your fork and [submit a pull request](https://github.com/cronitorio/cronitor-dotnet/compare/)
