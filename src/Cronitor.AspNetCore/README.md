# Cronitor.Sdk.AspNetCore

Official Cronitor ASP.NET Core integration for [Cronitor.Sdk](https://www.nuget.org/packages/Cronitor.Sdk).

## Installation

```
dotnet add package Cronitor.Sdk.AspNetCore
```

The package id is `Cronitor.Sdk.AspNetCore`; the namespace is `Cronitor.AspNetCore`. It targets `net8.0` and pulls in `Cronitor.Sdk`.

## Quick Start

```csharp
var builder = WebApplication.CreateBuilder(args);

builder.UseCronitor(options =>
{
    options.IngestKey = "<ingest key>"; // or CRONITOR_INGEST_KEY / appsettings.json "Cronitor" section
});

var app = builder.Build();
app.MapGet("/orders/{id:int}/checkout", (int id) => throw new InvalidOperationException("boom"));
app.Run();
```

`builder.UseCronitor(...)` registers `CronitorClient`, `CronitorLoggerProvider`, shutdown flushing, and an `IStartupFilter` that places the Cronitor middleware first in the pipeline.

For explicit middleware placement, call `app.UseCronitor()` (safe to call alongside `AddCronitorAspNetCore` or `UseCronitor` without double-registering).

## What It Captures

- **Unhandled exceptions**: caught in middleware (and via `IExceptionHandlerFeature` for `UseExceptionHandler` pipelines) with mechanism `AspNetCore.UnhandledException` and `handled: false`, then rethrown so ASP.NET Core's own error handling is unchanged.
- **Per-request scope**: isolated per request via `PushScope()`, attaching HTTP request details (`url`, `method`, filtered `query_string`, filtered `headers`, `env`), routing transaction (`METHOD /route/pattern`), MVC `route.controller` / `route.action` tags, and a request-start `http` breadcrumb.
- **PII defaults**: `CronitorOptions.SendDefaultPii` defaults to `false`. With PII off, `user`, `cookies`, `REMOTE_ADDR`, and client-IP forwarding headers (`X-Forwarded-For`, `Forwarded`, `X-Real-IP`, `CF-Connecting-IP`, `True-Client-IP`, `X-Client-IP`) are omitted, and credential-like headers and query parameters are replaced with `[Filtered]`.
- **Options (`CronitorAspNetCoreOptions`)**: `CaptureRequestBody` (opt-in JSON/form body capture up to 8 KB with credential filtering), `FilterRequest`, `ExceptionFilters`, and `IncludeUserFromClaims`.
