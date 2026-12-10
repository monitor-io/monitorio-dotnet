# Changelog

All notable changes to this project are documented in this file.

## Unreleased

### Added

- Scoped error context: `CronitorScope`, `CronitorUser`, `CronitorRequest`, `CronitorBreadcrumb`,
  `BreadcrumbLevel`, plus `ConfigureScope`, `PushScope` (`AsyncLocal`), `WithScope`, `SetUser`,
  `SetTag`, `SetContext`, `SetExtra` and `AddBreadcrumb` on `CronitorClient`.
- Default `runtime`, `os` and `app` contexts on every error event.
- Global exception hooks (`AppDomain.CurrentDomain.UnhandledException` with a 2-second flush and
  `TaskScheduler.UnobservedTaskException`) controlled by `CronitorOptions.CaptureUnhandledExceptions`.
- `CronitorOptions.BeforeSend` (`CronitorEvent`) to inspect, modify or drop events before delivery.
- `CronitorOptions.SampleRate` (`0.0`–`1.0`) applied per event before `BeforeSend`.
- `CronitorOptions.MaxBreadcrumbs`, `InAppInclude`, `InAppExclude` and `SendDefaultPii`.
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

### Changed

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
