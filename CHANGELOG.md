# Changelog

All notable changes to this project are documented in this file.

## 1.1.0

- Error tracking: `CronitorClient.CaptureException` and `CaptureMessage`, and the same on
  `Monitor`, send events to an Error App set by `CronitorOptions.IngestKey`
  (`CRONITOR_INGEST_KEY`), from a background task with a queue of 1,000 events. Capture
  never throws. `Flush` / `FlushAsync` wait for queued events.
- `JobAsync` / `Job` send the exception that fails a job as an unhandled event bound to the
  monitor and run series, after the `fail` ping, and wait up to 2 seconds for it. An
  exception already captured is not sent again. Turn it off with
  `CronitorOptions.CaptureExceptions` or `JobOptions.CaptureExceptions`.
- Captures made while a job runs are bound to it (`CronitorClient.CurrentJob`).
- New settings: `IngestKey`, `IngestUrl` (`CRONITOR_INGEST_URL`, default
  `https://cronitor.link`), `IngestTimeout` (`CRONITOR_INGEST_TIMEOUT`, default 5 seconds),
  `Release` (`CRONITOR_RELEASE`) and `CaptureExceptions`.
- Pings go to `/p` under `IngestUrl` unless `PingBaseUrl` is set, and time out after
  `IngestTimeout`. `PingBaseUrl` and `PingTimeout` are deprecated.
- Error App and error group REST clients: `CreateErrorAppAsync`, `ListErrorAppsAsync`,
  `ErrorApp` (`FetchAsync`, `UpdateAsync`, `DeleteAsync`, `RotateKeyAsync`),
  `ListErrorGroupsAsync` and `ErrorGroup` (`FetchAsync`, `UpdateAsync`, `EventsAsync`,
  `EventAsync`).
- `ValidateConfigAsync` and `ApplyConfigAsync` count monitors under the `errors` key.
- A failing ping never changes the outcome of a job, and ping log lines leave out the
  API key.
- A `CRONITOR_TIMEOUT` that is not a positive number gives the 10 second default instead of
  throwing from `new CronitorOptions()`.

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
