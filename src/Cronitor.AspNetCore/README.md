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

For explicit middleware placement, call `app.UseCronitor()`. Calling `app.UseCronitor()` alongside `builder.UseCronitor(...)` or `AddCronitorAspNetCore()` is safe: execution is deduplicated per request so scope, breadcrumbs, and exception capture run once.

> **Note on host builder overloads**: Calling `UseCronitor(Action<CronitorOptions>)` on `IHostBuilder`, or calling `UseCronitor(...)` on an `IHostApplicationBuilder`-typed reference (for example in shared `ServiceDefaults` helpers), binds to the core `Cronitor.Sdk` overload and does not register the ASP.NET Core middleware. To include the ASP.NET Core middleware, use one of:
> - `WebApplicationBuilder.UseCronitor(...)` (on a concrete `WebApplicationBuilder`)
> - `webBuilder.UseCronitor(...)` inside `ConfigureWebHostDefaults(...)`
> - `services.AddCronitorAspNetCore(...)` (alongside `AddCronitor(...)` or `IHostApplicationBuilder.UseCronitor(...)`)

## What It Captures

- **Unhandled exceptions**: caught in middleware, via `IExceptionHandlerFeature` for `UseExceptionHandler` pipelines, and via `IDeveloperPageExceptionFilter` for the Development exception page, with mechanism `AspNetCore.UnhandledException` and `handled: false`, then rethrown so ASP.NET Core's own error handling is unchanged.
- **Per-request scope**: isolated per request via `PushScope()`, attaching HTTP request details (`url`, `method`, filtered `query_string`, filtered `headers`, `env`), routing transaction (`METHOD /route/pattern`), MVC `route.controller` / `route.action` tags, and a request-start `http` breadcrumb.
- **PII defaults**: `CronitorOptions.SendDefaultPii` defaults to `false`. With PII off, `user`, `cookies`, `REMOTE_ADDR`, and client-address or user-identity proxy headers (`X-Forwarded-*`, `Forwarded*`, `*-Client-IP`, `*ClientIP`, `*-Real-IP`, `CF-Connecting-IP`, `Remote-*`, `X-Envoy-External-Address`, `*-User`, `X-MS-Client-Principal*`, `X-Amzn-Oidc-*`, `X-Goog-IAP-*`, `Cf-Access-*`) are omitted. Exact credential headers (`Authorization`, `Cookie`, `Set-Cookie`, `Proxy-Authorization`, `X-Api-Key`, `X-Auth-Token`, `X-Csrf-Token`, `X-Xsrf-Token`), JWT/assertion headers (`jwt`, `assertion`, `oidc-data`, `client-principal` without `-name`/`-id`), and any header, query parameter, or captured body key matching the shared sensitive-name rules (substrings `password`, `passwd`, `secret`, `token`, `apikey`, `authorization`, `signature`, `session`, `sessid`, `jwt`, `bearer`, `credential`, `saml`, `sso`, `creditcard`, `cardnumber`, `cvv`, `cvc`, `ssn`, `csrf`, `xsrf`; segments `pwd`, `pass`, `auth`, `key`, `sig`, `sid`, `card`; or names ending with `key`) are always replaced with `[Filtered]`. Query parameters in `Referer` and `Origin` headers are run through the same query-string filter.
- **Options (`CronitorAspNetCoreOptions`)**: `CaptureRequestBody` (opt-in JSON/form body capture when `Content-Length` is known and up to 8 KB, with credential filtering), `FilterRequest`, `ExceptionFilters`, and `IncludeUserFromClaims`.
