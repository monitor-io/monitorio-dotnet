# Monitorio.Sdk.AspNetCore

Official Monitor.io ASP.NET Core integration for [Monitorio.Sdk](https://www.nuget.org/packages/Monitorio.Sdk).

## Installation

```
dotnet add package Monitorio.Sdk.AspNetCore
```

The package id is `Monitorio.Sdk.AspNetCore`; the namespace is `Monitorio.AspNetCore`. It targets `net8.0` and pulls in `Monitorio.Sdk`.

## Quick Start

```csharp
var builder = WebApplication.CreateBuilder(args);

builder.UseMonitorio(options =>
{
    options.IngestKey = "<ingest key>"; // or MONITORIO_INGEST_KEY / appsettings.json "Monitorio" section
});

var app = builder.Build();
app.MapGet("/orders/{id:int}/checkout", (int id) => throw new InvalidOperationException("boom"));
app.Run();
```

`builder.UseMonitorio(...)` registers `MonitorioClient`, `MonitorioLoggerProvider`, shutdown flushing, and an `IStartupFilter` that places the Monitor.io middleware first in the pipeline.

The position of the middleware cannot be chosen: with `builder.UseMonitorio(...)` or `AddMonitorioAspNetCore()` it is always first in the pipeline. Calling `app.UseMonitorio()` as well is safe but moves nothing: execution is deduplicated per request, so scope, breadcrumbs, and exception capture run once, at the front.

Do not combine the core-only `services.AddMonitorio()` with `app.UseMonitorio()`. The middleware then runs where you put it, but the log rules for the ASP.NET Core categories are not installed. Those rules come only from `builder.UseMonitorio(...)` and `AddMonitorioAspNetCore()`. Without them, an exception that `UseExceptionHandler` handles is reported from the handler's log entry, with mechanism `ILogger` and `handled: true`.

**Log and rethrow**: an exception is reported once, by whoever sees it first. If your code calls `logger.LogError(ex, ...)` and then rethrows, the event comes from the log entry: mechanism `ILogger`, `handled: true`, with the log message, although the request ends with a 500. The middleware then sees an exception that is already reported and sends nothing more. To get `handled: false`, rethrow without logging the exception, or log it below the event level (`MinimumEventLevel`, default `Error`).

> **Note on host builder overloads**: Calling `UseMonitorio(Action<MonitorioOptions>)` on `IHostBuilder`, or calling `UseMonitorio(...)` on an `IHostApplicationBuilder`-typed reference (for example in shared `ServiceDefaults` helpers), binds to the core `Monitorio.Sdk` overload and does not register the ASP.NET Core middleware. To include the ASP.NET Core middleware, use one of:
> - `WebApplicationBuilder.UseMonitorio(...)` (on a concrete `WebApplicationBuilder`)
> - `webBuilder.UseMonitorio(...)` inside `ConfigureWebHostDefaults(...)`
> - `services.AddMonitorioAspNetCore(...)` (alongside `AddMonitorio(...)` or `IHostApplicationBuilder.UseMonitorio(...)`)

## What It Captures

- **Unhandled exceptions**: caught in middleware, via `IExceptionHandlerFeature` for `UseExceptionHandler` pipelines, and for the Development exception page regardless of `IDeveloperPageExceptionFilter` registration order (when `MonitorioLoggerProvider` remains registered and is not removed by `ClearProviders()` after `UseMonitorio`/`AddMonitorio`), with mechanism `AspNetCore.UnhandledException` and `handled: false`, leaving ASP.NET Core's own error handling unchanged.
- **Serilog request logging**: the completion line that `app.UseSerilogRequestLogging()` writes for every request (category `Serilog.AspNetCore.RequestLoggingMiddleware`) is a breadcrumb only. The exception it logs is reported once, by the middleware, with `handled: false`. A 5xx status without an exception is not an event.
- **Per-request scope**: isolated per request via `PushScope()`, attaching HTTP request details (`url`, `method`, filtered `query_string`, filtered `headers`, `env`), routing transaction (`METHOD /route/pattern`), MVC `route.controller` / `route.action` tags, and a request-start `http` breadcrumb. Logs written outside the request's scope (for example inside `Response.OnCompleted` callbacks or background work) are recorded on the process-wide root scope and can appear as breadcrumbs on later requests; avoid logging sensitive data there.
- **PII defaults**: `MonitorioOptions.SendDefaultPii` defaults to `false`.
  - With `SendDefaultPii = false`, `user`, `cookies`, and `REMOTE_ADDR` are omitted, and only allowlisted request headers (`Host`, `User-Agent`, `Accept`, `Accept-*`, `Content-Type`, `Content-Length`, `Content-Encoding`, `Cache-Control`, `Pragma`, `Connection`, `DNT`, `Upgrade-Insecure-Requests`, `If-*`, `Range`, `TE`, `Sec-Fetch-Dest`, `Sec-Fetch-Mode`, `Sec-Fetch-Site`, `traceparent`, `X-Request-ID`, `X-Correlation-ID`, `Referer`, and `Origin`) are sent; all other headers (including `baggage` and `tracestate`) are omitted. Every query value becomes `[Filtered]` and only the parameter names are sent: in `query_string`, in URL-valued headers such as `Referer` and `Origin`, and in the `http` breadcrumb.
  - With `SendDefaultPii = true`, request headers use denylist filtering: client-address, user-identity, `tracestate`, `baggage` (with credential-like member values replaced with `[Filtered]`), and custom headers are included, while credential-like headers are always replaced with `[Filtered]`.
  - In every mode, exact credential headers (`Authorization`, `Cookie`, `Set-Cookie`, `Proxy-Authorization`, `X-Api-Key`, `X-Auth-Token`, `X-Csrf-Token`, `X-Xsrf-Token`), JWT/client-principal headers (`oidc-data`, `client-principal` without `-name`/`-id`), and any header name containing `token`, `secret`, `password`, `key`, `auth`, `session`, `sessid`, `jwt`, `bearer`, `credential`, `saml`, `signature`, `sso`, or `assertion` (case-insensitive substring) are replaced with `[Filtered]`.
  - URL-valued headers (`X-Original-URL`, `X-Rewrite-URL`, `X-Waws-Unencoded-Url`, `X-Envoy-Original-Path`, `X-Original-URI`, `X-Forwarded-Uri`, `Referer`, and `Origin`) always have their query strings filtered through the shared query filter across all header values (handling both `&` and `;` separators). So does any other header whose value holds an absolute URL (`://`), such as `X-Callback`.
  - Query parameters and captured body keys matching the sensitive-parameter rules are always replaced with `[Filtered]`. A name matches when it is exactly `code` or ends in `.code`; when it is a credential-prefixed `*code` name such as `verification_code`, `mfa_code`, `device_code`, and `user_code`; when it contains one of `password`, `passwd`, `pwd`, `secret`, `token`, `authorization`, `sessionid`, `sessid`, `jwt`, `bearer`, `credential`, `saml`, `passcode`, `passphrase`, `assertion`, `verifier`, `resetcode`, `twofactorcode`, `recoverycode`, `creditcard`, `cardnumber`, `cvv`, `cvc`, `csrf`, `xsrf`, `nonce`, `connectionstring`, or a joined key name such as `apikey`, `accesskey`, `privatekey`; or when one of its segments is `pass`, `auth`, `key`, `keys`, `pin`, `sig`, `signature`, `session`, `sso`, `ssn`, `ticket`, `recovery`, `sid`, `otp`, `totp`, `hotp`, `card`, `cc`, `dsn`. Segments are the parts of a name between separators and capital letters: `api_key`, `apiKey` and `sort_key` have the segment `key`; `monkey`, `lesson`, `className` and `possession` have no sensitive segment and are sent. A name whose last segment is `count` (`sessionCount`) is sent. Full-width letters in a name count as their ASCII forms.
  - In a query string, the OAuth parameters `state` and `refresh` are filtered as well (not in a body, where they are ordinary field names). A query value that is itself a URL with a query, such as `ReturnUrl=%2Freset%3Ftoken%3D...`, has that inner query filtered by the same rules, up to three levels deep; a value with nothing to filter is sent as it arrived. The user and password of a URL become `[Filtered]` (`https://[Filtered]@host/`) in a query value, in a URL-valued header and in a captured body value; a URL in a body value also has the values of its credential-like query names filtered.
- **Options (`MonitorioAspNetCoreOptions`)**: `CaptureRequestBody` (opt-in JSON/form body capture when `Content-Length` is known and up to 8 KB, with credential filtering; the SDK copies the bytes the application reads and never reads the body itself, so request size limits are unchanged and a body the application did not read to its end is not attached), `FilterRequest`, `ExceptionFilters`, and `IncludeUserFromClaims`.
