# Cronitor.Sdk.Serilog

Official Cronitor Serilog sink for [Cronitor.Sdk](https://www.nuget.org/packages/Cronitor.Sdk).

## Installation

```
dotnet add package Cronitor.Sdk.Serilog
```

The package id is `Cronitor.Sdk.Serilog`; the `WriteTo.Cronitor(...)` extension lives in the `Serilog` namespace and `CronitorSink` lives in `Cronitor.Serilog`. It targets `netstandard2.0` and `net8.0` and pulls in `Cronitor.Sdk`.

## Quick Start

```csharp
using Cronitor;
using Serilog;

var cronitor = new CronitorClient(new CronitorOptions
{
    IngestKey = "<ingest key>", // or CRONITOR_INGEST_KEY
});

using var logger = new LoggerConfiguration()
    .WriteTo.Cronitor(cronitor)
    .CreateLogger();

logger.Information("Loading order {OrderId}", 1001); // recorded as a breadcrumb
logger.Error(ex, "Order {OrderId} failed", 1001);  // captured as an error event
```

## Dependency Injection / Generic Host

`UseSerilog()` replaces `Microsoft.Extensions.Logging` providers, so `AddCronitor()`'s `ILoggerProvider` is not invoked when Serilog handles host logging. Wire the sink to the registered `CronitorClient` with `AddSerilog`:

```csharp
builder.UseCronitor(options => options.IngestKey = "<ingest key>");

builder.Services.AddSerilog((sp, lc) => lc
    .WriteTo.Cronitor(sp.GetRequiredService<CronitorClient>()));
```

## Behavior

- **Events**: entries at or above `minimumEventLevel` (default `LogEventLevel.Error`) with an exception are captured as exception events (`mechanism: "Serilog"`, `handled: true`); entries without an exception are captured as message events when `captureMessagesWithoutException` is `true` (default).
- **Structured data**: events carry `logger` (`SourceContext`), `logentry` (`message` template, `formatted`, and template `params`), and non-template properties (excluding `SourceContext`) in `extra`.
- **Breadcrumbs**: entries at or above `minimumBreadcrumbLevel` (default `LogEventLevel.Information`) are added to the active scope with `category` set to `SourceContext`.
- **URLs in log entries**: every absolute URL in the message, the template and the property values (a `Uri` included) is filtered before the sink reads the entry: the user and password become `[Filtered]` and the fragment is removed. With `SendDefaultPii` off every query value becomes `[Filtered]` and the names stay; with it on, the values of credential-like names are filtered, and a query value that is itself a URL is filtered the same way. This covers the request lines an `IHttpClientFactory` client logs.
- **Credential-like names**: a property, a member of a destructured object (`{@Login}`) or a dictionary key whose name is credential-like (`Password`, `ApiKey`, `Token`, `SessionId`, `Otp`, `Pin` and the like) has its value sent as `[Filtered]` in `logentry.params`, `extra`, breadcrumb data and the rendered message.
- **E-mail and IP addresses**: with `SendDefaultPii` off they become `[Filtered]` in the rendered message, the template and the property values (times such as `12:34:56`, names such as `Foo::Bar` and versions such as `1.2.3` stay). The text of a logged exception is not masked: it is sent like an exception you capture yourself.
- **Safety**: SDK logs (`Cronitor` / `Cronitor.*`) and re-entrant logs are ignored, `Emit` never throws, and disposing the sink does not dispose the `CronitorClient`.
- **Threading and `BeforeSend`**: do not wrap `WriteTo.Cronitor(...)` in `Serilog.Sinks.Async` (`WriteTo.Async`) or any sink that emits from another thread. `CronitorClient` already sends events from a background queue and never blocks the logging call, and the sink relies on the logging thread's active scope and re-entrancy guard: scoped breadcrumbs and tags are read from the emitting thread, and re-entrant logs written from a `BeforeSend` callback are only ignored on the calling thread. Do not log through the same logger at or above `minimumEventLevel` from inside `BeforeSend`.
- **ASP.NET Core request logging**: with `Cronitor.Sdk.AspNetCore`, the completion line of `app.UseSerilogRequestLogging()` (`Serilog.AspNetCore.RequestLoggingMiddleware`) is a breadcrumb only. An unhandled request exception is reported once, by the Cronitor middleware (`AspNetCore.UnhandledException`, `handled: false`), and a 5xx status alone is not an event. This rule and the other ASP.NET Core log rules belong to the `CronitorClient` from the service provider; a sink on a client you create yourself does not have them.
- **`writeToProviders: true`**: do not combine it with the sink. `AddSerilog(..., writeToProviders: true)` also forwards every entry to the other logging providers, so `CronitorLoggerProvider` and the sink both see it. An exception is still reported once, but an error without an exception is sent twice and every breadcrumb is recorded twice. Use one of the two: keep `writeToProviders` at its default (`false`), or leave out `WriteTo.Cronitor(...)`.
