# Changelog

All notable changes to this project are documented in this file.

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
