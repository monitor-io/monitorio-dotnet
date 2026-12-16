# Changelog

All notable changes to this project are documented in this file.

## Unreleased

## 2.3.0

- Send `User-Agent: monitorio-dotnet/<version> (dotnet/<runtime-version>; <os>/<arch>)` with every request, including error envelopes.

## 2.2.1

- Update repository URLs to `monitor-io/monitorio-dotnet` and clean up docs/fixtures.

## 2.2.0 (Monitorio.Sdk)

Initial release of the Monitor.io .NET SDK (`Monitorio.Sdk`, `Monitorio.Sdk.AspNetCore`, and
`Monitorio.Sdk.Serilog`) at version 2.2.0, matching and succeeding `Cronitor.Sdk` 2.2.0.

### Changed

- Renamed NuGet packages and assemblies to `Monitorio.Sdk`, `Monitorio.Sdk.AspNetCore`, and
  `Monitorio.Sdk.Serilog`, and C# namespaces to `Monitorio`, `Monitorio.AspNetCore`, and
  `Monitorio.Serilog`.
- Renamed public SDK types and extension methods to Monitor.io naming (`MonitorioClient`,
  `MonitorioOptions`, `MonitorioEvent`, `MonitorioScope`, `MonitorioBreadcrumb`, `MonitorioUser`,
  `MonitorioRequest`, `MonitorioLogEntry`, `MonitorioException`, `MonitorioApiException`,
  `MonitorioLoggerProvider`, `MonitorioLoggingOptions`, `MonitorioAspNetCoreOptions`,
  `MonitorioSink`, `UseMonitorio`, `AddMonitorio`, `AddMonitorioAspNetCore`, and
  `WriteTo.Monitorio`).
- Updated SDK identifier and `User-Agent` to `monitorio-dotnet`.
- Updated default YAML config path to `./monitorio.yaml` with `./cronitor.yaml` fallback when
  reading an implicit config file.
- Updated configuration section name to `"Monitorio"` (with `"Cronitor"` fallback) and logging
  provider alias to `[ProviderAlias("Monitorio")]`.

### Added

- Support for `MONITORIO_*` environment variables (`MONITORIO_API_KEY`, `MONITORIO_API_VERSION`,
  `MONITORIO_ENVIRONMENT`, `MONITORIO_TIMEOUT`, `MONITORIO_CONFIG`, `MONITORIO_INGEST_KEY`,
  `MONITORIO_INGEST_URL`, `MONITORIO_INGEST_TIMEOUT`, `MONITORIO_RELEASE`) with automatic
  fallback to `CRONITOR_*`.

---

*Previous releases below were published under `Cronitor.Sdk`.*

## 2.2.0

### Added

- An `IngestKey` alone sends job pings as well as error events: `PingAsync`, `JobAsync` and `Job`
  put it in the ping URL when no `ApiKey` is set. With both set, pings use the `ApiKey`, and a
  monitor's own `apiKey` still wins. Monitor sync and the REST API still need an `ApiKey`.
- Host fallback for pings and error events. When a Cronitor ingest host gives no HTTP response
  (DNS, connection or TLS failure, or a timeout), the request goes at once to the next host of
  the same region: `https://ingest.monitor.io`, `https://cronitor.link`, then
  `https://monitor.io`, and in the EU `https://eu.ingest.monitor.io`, then
  `https://eu.cronitor.link`. Pings and error events use the same hosts. A fallback host that
  answered is tried first for the next 5 minutes. Any other `IngestUrl`, `https://monitor.io`
  included, is used alone.

### Changed

- `CronitorOptions.DefaultIngestUrl`, the default of `IngestUrl` (`CRONITOR_INGEST_URL`), is
  `https://ingest.monitor.io`. EU accounts set `https://eu.ingest.monitor.io`;
  `https://eu.cronitor.link` still works and is treated the same. An `IngestUrl` of
  `https://cronitor.link` also starts at `https://ingest.monitor.io`.
- `CronitorOptions.DefaultMonitorApiBaseUrl`, the default of `MonitorApiBaseUrl`, is
  `https://monitor.io/api/monitors`: every REST API call (monitors, YAML config, Error Apps
  and error groups) goes to `https://monitor.io/api` in place of `https://cronitor.io/api`,
  with the same paths and authentication. A `MonitorApiBaseUrl` you set is used as before.
- A ping or an error event that gets no HTTP response from one of Cronitor's ingest hosts is
  not sent to that host again: each host of the region is tried once, so a request waits at most
  `IngestTimeout` for each of them. An `IngestUrl` that is used alone keeps its retries: 3 for a
  ping, 1 for an error event. Retries of 5xx responses are unchanged.
- A ping without an `ApiKey` and without an `IngestKey` logs "No API key or ingest key
  detected".
- The key that pings are sent with, the `IngestKey` when there is no `ApiKey`, is the one
  removed from the text of error events.

## 2.1.0

### Added

- Scoped error context: `CronitorScope`, `CronitorUser`, `CronitorRequest`, `CronitorBreadcrumb`,
  `BreadcrumbLevel`, plus `ConfigureScope`, `PushScope` (`AsyncLocal`), `WithScope`, `SetUser`,
  `SetTag`, `SetContext`, `SetExtra` and `AddBreadcrumb` on `CronitorClient`.
- Default `runtime`, `os` and `app` contexts on every error event.
- Global exception hooks (`AppDomain.CurrentDomain.UnhandledException` with a 2-second flush and
  `TaskScheduler.UnobservedTaskException`) controlled by `CronitorOptions.CaptureUnhandledExceptions`.
  An unobserved task exception is sent as the exception the task threw, one event for each when
  the runtime's `AggregateException` holds several (at most 10), so its title and culprit are
  those of the real error.
  Events from the hooks and from a failed `JobAsync` / `Job` carry the scope that was active
  where the exception was thrown, also after `await` has left that `PushScope`; the client that
  holds the hooks records it in an `AppDomain.FirstChanceException` handler.
- `CronitorOptions.BeforeSend` (`CronitorEvent`) to inspect, modify or drop events before delivery.
- `CronitorOptions.SampleRate` (`0.0`–`1.0`) applied per event before `BeforeSend`.
- `CronitorOptions.MaxBreadcrumbs`, `InAppInclude`, `InAppExclude` and `SendDefaultPii`.
  `SendDefaultPii` controls what the `ILogger` provider, `Cronitor.Sdk.AspNetCore` and
  `Cronitor.Sdk.Serilog` send; it is `false` by default.
- A symbol package (`.snupkg`) with SourceLink, and the source commit in the package metadata,
  so a debugger can step into the SDK's source.
- String-keyed `Exception.Data` entries sent in each exception's `mechanism.data`.
- Automatic `release` (`<entry assembly>@<version>`) and `environment` (`DOTNET_ENVIRONMENT`,
  `ASPNETCORE_ENVIRONMENT`, `"production"`) detection for error events only.
- `Microsoft.Extensions.Logging` integration: `CronitorLoggerProvider` (`[ProviderAlias("Cronitor")]`),
  `CronitorLoggingOptions`, `CronitorLogEntry` (`CronitorEvent.LogEntry`), and
  `ILoggingBuilder.AddCronitor(...)` with template-based `logentry`, `logger` category,
  structured `extra` and `BeginScope` capture, `EventId` tags, scope breadcrumbs, and recursion
  and SDK-category (`Cronitor` / `Cronitor.*`) suppression. The provider follows the host's log
  filters and adds no rule of its own: a category held at `Warning` adds no `Information`
  breadcrumbs, and `Logging:Cronitor:LogLevel` gives Cronitor more or less than other providers.
  A template parameter or scope value that is not a string, number, boolean, date or a collection
  of those is sent as its `ToString()` text; the properties of logged objects are never read.
  Entries logged while an error event, a ping or a Monitor API call is being sent (by a logging
  handler of the `HttpClient` given to the client) are ignored, so a failed send cannot produce
  another event and the API key in a ping URL does not reach a breadcrumb.
  Absolute URLs in log text, template parameters and scope values lose their user, password and
  fragment; their query values are `[Filtered]` (with `SendDefaultPii` on: only the values of
  credential-like names). The value of a template parameter, scope value or dictionary entry with a
  credential-like name is `[Filtered]` in `logentry.params`, `extra`, breadcrumb data and the
  formatted message. With `SendDefaultPii` off, e-mail and IP addresses in log text and log values
  are `[Filtered]`; the text of a logged exception is not changed.
- Dependency injection and Generic Host integration: `IServiceCollection.AddCronitor(...)`,
  `IHostApplicationBuilder.UseCronitor(...)`, `IHostBuilder.UseCronitor(...)`, `"Cronitor"`
  `IConfiguration` binding, `IHostEnvironment` detection for error events, and automatic flush
  on host shutdown. The logger provider asks the container for the client when the first entry
  needs it, so a client you register with a factory that uses `ILogger<CronitorClient>` or
  `IHttpClientFactory` works together with `Logging.AddCronitor()`. The exception of a crashed
  `BackgroundService` is reported once, as unhandled (`handled: false`).
- New `Cronitor.Sdk.AspNetCore` package (`Cronitor.AspNetCore`, `net8.0`, v2.1.0):
  `IServiceCollection.AddCronitorAspNetCore(...)`, `IApplicationBuilder.UseCronitor()`,
  `WebApplicationBuilder` / `IWebHostBuilder` / `IHostBuilder` `UseCronitor(...)` overloads,
  `CronitorAspNetCoreOptions`, per-request isolated scopes, unhandled exception and
  `IExceptionHandlerFeature` capture (`AspNetCore.UnhandledException`, `handled: false`),
  route-pattern `transaction` and MVC `route.controller`/`route.action` tags, lazy claims-based
  `user` (respecting `SendDefaultPii`), filtered request headers/query/cookies and opt-in 8 KB
  JSON/form body capture, and request-start `http` breadcrumbs. The user and password of a URL
  in a query value, a URL-valued header or a captured body value are `[Filtered]`. With
  `SendDefaultPii = false` every query value is `[Filtered]` (names are kept) in `query_string`,
  URL-valued headers and the `http` breadcrumb.
- New `Cronitor.Sdk.Serilog` package (`Cronitor.Serilog` / `Serilog.WriteTo.Cronitor`,
  `netstandard2.0` and `net8.0`, v2.1.0): `CronitorSink` (`ILogEventSink`) and
  `LoggerSinkConfiguration.Cronitor(...)` with exception (`Serilog`, `handled: true`) and message
  event capture, `SourceContext` `logger`, structured `logentry` (`message`, `formatted`, `params`)
  and `extra` conversion, active-scope breadcrumbs, and SDK-category / re-entrancy suppression.
  Absolute URLs in the message, template and property values lose their user, password and
  fragment; their query values are `[Filtered]` (with `SendDefaultPii` on: only the values of
  credential-like names). The value of a property, destructured member or dictionary key with a
  credential-like name is `[Filtered]` in `logentry.params`, `extra`, breadcrumb data and the
  rendered message. With `SendDefaultPii` off, e-mail and IP addresses in log text and property
  values are `[Filtered]`; the text of a logged exception is not changed.

### Changed

- Every error event now has an `environment`. Without `CronitorOptions.Environment` and
  `CRONITOR_ENVIRONMENT`, 2.0.0 sent none; this version sends `DOTNET_ENVIRONMENT` or
  `ASPNETCORE_ENVIRONMENT` when one is set and `production` otherwise. Events of an application
  that sets none of these move from "no environment" to `production`, which changes how they
  are filtered and counted per environment. Set `Environment` to choose another name.
- A stack frame of a lambda is named `Method { <lambda_N> }` (it was `Method { <lambda> }`), where
  `N` is the number the compiler gives the lambda within its method. Cronitor groups errors by
  the module and function of the in-app frames, so with one name for every lambda the errors of
  all minimal-API handlers of one exception type landed in one group. Errors thrown in a lambda
  start a new group once after the upgrade. Adding or removing a lambda in a method renumbers
  the lambdas after it in that method.
- An error event over 200 KB of JSON is trimmed until it fits (it was 900 KB). The server answers
  200 for a larger event but does not keep it: the event has to fit one 240 KiB queue message
  after gzip and base64, and at most 256 KiB of it are stored.
- Duplicate `Exception` instances and the exceptions they contain (inner exceptions and
  `AggregateException` members) are dropped across all capture paths (manual, jobs and hooks).
- Stack frame `in_app` classification checks the declaring assembly rather than namespace so runtime
  frames such as `Interop.ThrowExceptionForIoErrno` are marked not in-app.
- Envelope trimming drops breadcrumbs, request details, exception data, and `logentry.params` before cutting stack frames.
- New package dependencies, for every consumer: `Microsoft.Extensions.Logging` 8.0.1 (the full
  package, not only the abstractions; it brings `Microsoft.Extensions.DependencyInjection` and
  `Microsoft.Extensions.Options`), `Microsoft.Extensions.Configuration.Abstractions` 8.0.0,
  `Microsoft.Extensions.DependencyInjection.Abstractions` 8.0.2 and
  `Microsoft.Extensions.Hosting.Abstractions` 8.0.1. 2.0.0 depended on
  `Microsoft.Extensions.Logging.Abstractions` and `YamlDotNet` only.
- Exception messages, captured messages and breadcrumb messages are scrubbed before an event is
  queued: the token after `Bearer` or `Basic`, the user and password of a URL and the value of
  `name=value` or `name: value` with a credential-like name become `[Filtered]`. The server
  removed these already; now they do not leave the machine.
- The API key is replaced with `[Filtered]` wherever it occurs in that text and in breadcrumb
  data. A ping URL holds the key, and such a URL can reach an event through an exception
  message or through the request log of an `IHttpClientFactory` client.
- `Exception.Data` in `mechanism.data` is filtered: the value of a key with a credential-like
  name becomes `[Filtered]` at any depth, text values are scrubbed like messages, and an object
  is sent as its `ToString()` text. Its public properties were sent before.
- The `message` of the `fail` and `complete` pings of `JobAsync` / `Job` (the exception message
  and the return value) is scrubbed like event text before it is put in the ping URL. A
  `PingOptions.Message` set by the application is sent as given.
- Responses are read with a size limit. The body of a ping response is not read, nor that of
  the response to an error event sent through an `HttpClient` you pass in. A Monitor API
  answer over 32 MB fails the call with `HttpRequestException`, and of an error answer the first
  64 KB are kept. Before, a server that answered with an endless body was read until memory ran
  out.

## 2.0.0

Adds error tracking. Read [Upgrading to 2.0](README.md#upgrading-to-20) before you upgrade
from 1.x.

### Breaking changes

- `CronitorOptions.PingBaseUrl` and `CronitorOptions.DefaultPingBaseUrl` are removed. Pings
  go to `/p` under `IngestUrl` (`CRONITOR_INGEST_URL`, default `https://cronitor.link`), the
  host of error events too. EU accounts set `IngestUrl = "https://eu.cronitor.link"`.
- The static `CronitorOptions.PingTimeout` is removed. Pings time out after
  `CronitorOptions.IngestTimeout` (`CRONITOR_INGEST_TIMEOUT`, default 5 seconds, held in
  `CronitorOptions.DefaultIngestTimeout`), which also applies to error events. `Timeout`
  (`CRONITOR_TIMEOUT`) applies to REST API calls.
- A `CRONITOR_TIMEOUT` that is not a positive number gives the 10 second default instead of
  throwing a `FormatException` from `new CronitorOptions()`.
- `Monitor.PauseAsync` and `UnpauseAsync` use `Timeout` (`CRONITOR_TIMEOUT`, default 10
  seconds), like every other REST API call. In 1.x they used the 5 second ping timeout.
- `Monitor.PingAsync` returns `false` for any ping it cannot send, for example to a URL that
  cannot be built, instead of throwing. Only the cancellation of its token throws.
- `JobAsync` / `Job` return the job's result, or rethrow the job's own exception, whatever
  happens to its pings. When the caller's token is cancelled while the job runs, the
  `complete` or `fail` ping is not sent and no `OperationCanceledException` replaces the
  outcome of the job.

### Added

- Error tracking: `CronitorClient.CaptureException` and `CaptureMessage`, and the same on
  `Monitor`, send events to an Error App set by `CronitorOptions.IngestKey`
  (`CRONITOR_INGEST_KEY`), from a background task with a queue of 1,000 events. Capture
  never throws. `Flush` / `FlushAsync` wait for queued events.
- With an `IngestKey`, `JobAsync` / `Job` send the exception that fails a job as an
  unhandled event bound to the monitor and run series, after the `fail` ping, and wait up to
  2 seconds for it. An exception already captured is not sent again. Turn it off with
  `CronitorOptions.CaptureExceptions` or `JobOptions.CaptureExceptions`.
- Captures made while a job runs are bound to it (`CronitorClient.CurrentJob`).
- New settings: `IngestKey`, `IngestUrl` (`CRONITOR_INGEST_URL`, default
  `https://cronitor.link`), `IngestTimeout` (`CRONITOR_INGEST_TIMEOUT`, default 5 seconds),
  `Release` (`CRONITOR_RELEASE`) and `CaptureExceptions`.
- Error App and error group REST clients: `CreateErrorAppAsync`, `ListErrorAppsAsync`,
  `ErrorApp` (`FetchAsync`, `UpdateAsync`, `DeleteAsync`, `RotateKeyAsync`),
  `ListErrorGroupsAsync` and `ErrorGroup` (`FetchAsync`, `UpdateAsync`, `EventsAsync`,
  `EventAsync`).
- `ValidateConfigAsync` and `ApplyConfigAsync` count monitors under the `errors` key.

### Changed

- Ping log lines leave out the API key.
- A job's `fail` or `complete` message is cut to the 2,000 characters the telemetry API
  accepts.

## 1.0.2

- README documents that `PingOptions.Metrics` accepts any metric name and value.

## 1.0.1

- The `User-Agent` header now includes the package version, for example `cronitor-dotnet/1.0.1`.
- `CronitorClient.UserAgent` is now a static readonly field rather than a const.
- Added a constructor overload on `RetryingHttpMessageHandler` for `IHttpClientFactory` pipelines.

## 1.0.0

Initial release.

- `CronitorClient` / `CronitorOptions` with `CRONITOR_API_KEY`, `CRONITOR_API_VERSION`,
  `CRONITOR_ENVIRONMENT`, `CRONITOR_TIMEOUT` and `CRONITOR_CONFIG` env-var defaults.
- Telemetry pings: `Monitor.PingAsync`, `OkAsync`, with state, message, series, host,
  metrics and env parameters.
- Monitor API: `FetchAsync`, `DeleteAsync`, `PauseAsync`, `UnpauseAsync`,
  `CronitorClient.ListAsync`, `PutAsync`, `PutYamlAsync`, `AsYamlAsync`.
- Job wrapper: `JobAsync` / `Job` sending run, complete and fail events with duration,
  plus queued monitor attributes synced by `SyncMonitorsAsync`.
- YAML config: `ReadConfig`, `ValidateConfigAsync`, `ApplyConfigAsync`, `GenerateConfigAsync`.
- Retries with exponential backoff on connection errors and 5xx responses.
