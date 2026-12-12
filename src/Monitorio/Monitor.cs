using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Monitorio;

/// <summary>
/// A handle on a single Monitor.io monitor, identified by its key. Sends telemetry pings and
/// talks to the Monitor API for that monitor.
/// </summary>
public sealed class Monitor
{
    private readonly MonitorioClient _client;
    private readonly string? _apiKey;
    private readonly string? _apiVersion;
    private readonly string? _environment;

    internal Monitor(MonitorioClient client, string key, string? apiKey, string? apiVersion, string? environment)
    {
        if (string.IsNullOrEmpty(key))
        {
            throw new ArgumentException("A monitor key is required.", nameof(key));
        }

        _client = client;
        Key = key;
        _apiKey = apiKey;
        _apiVersion = apiVersion;
        _environment = environment;
    }

    /// <summary>The monitor key.</summary>
    public string Key { get; }

    /// <summary>
    /// The monitor document from the most recent <see cref="FetchAsync"/>, list or put call,
    /// or <c>null</c> if it has not been loaded yet.
    /// </summary>
    public MonitorData? Data { get; internal set; }

    /// <summary>Effective API key: the per-instance override, else the client option.</summary>
    public string? ApiKey => _apiKey ?? _client.Options.ApiKey;

    /// <summary>Effective API version: the per-instance override, else the client option.</summary>
    public string? ApiVersion => _apiVersion ?? _client.Options.ApiVersion;

    /// <summary>Effective environment: the per-instance override, else the client option.</summary>
    public string? Environment => _environment ?? _client.Options.Environment;

    /// <summary>
    /// Sends a telemetry ping. Returns <c>true</c> when the ping API answered with a success
    /// status. The ping carries the API key, or the <see cref="MonitorioOptions.IngestKey"/> when
    /// no API key is configured; with neither, logs an error and returns <c>false</c> without sending.
    /// A ping that cannot be sent or delivered (after retries) also returns <c>false</c> and is
    /// logged, never thrown. Only the cancellation of <paramref name="cancellationToken"/> throws.
    /// </summary>
    public async Task<bool> PingAsync(PingOptions? options = null, CancellationToken cancellationToken = default)
    {
        var pingKey = _client.PingKey(ApiKey);
        if (string.IsNullOrEmpty(pingKey))
        {
            _client.SdkLogger.LogError("No API key or ingest key detected. Set MonitorioOptions.ApiKey or MonitorioOptions.IngestKey, or pass apiKey when creating the Monitor.");
            return false;
        }

        try
        {
            var query = MonitorioClient.BuildQuery(BuildPingParameters(options ?? new PingOptions()));
            var hosts = IngestHosts.For(_client.Options.IngestUrl, IngestEndpoint.BaseUrl(_client.Options.IngestUrl));
            using var response = await _client.Hosts.SendAsync(hosts, async host =>
            {
                using var request = _client.Request(HttpMethod.Get, MonitorioClient.PingUrl(host, pingKey!, Key) + query, pingKey, ApiVersion, authenticated: false);
                if (hosts.Length > 1)
                {
                    RetryingHttpMessageHandler.SkipConnectionRetries(request);
                }

                return await _client.SendAsync(request, _client.Options.EffectiveIngestTimeout, cancellationToken, readBody: false).ConfigureAwait(false);
            }).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                _client.SdkLogger.LogError("Ping for monitor '{Key}' failed with HTTP {Status}.", Key, (int)response.StatusCode);
            }

            return response.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // The exception is left out of the log entry: its text can hold the ping URL, and so the key.
            _client.SdkLogger.LogError("Ping for monitor '{Key}' could not be delivered: {Error}.", Key, ex.GetType().Name);
            return false;
        }
    }

    /// <summary>
    /// Sends an exception to Monitor.io error tracking, bound to this monitor and its environment.
    /// <see cref="CaptureOptions.Monitor"/> is ignored. See <see cref="MonitorioClient.CaptureException"/>.
    /// </summary>
    public string? CaptureException(Exception? exception, CaptureOptions? options = null) =>
        _client.SendException(exception, options, Key, Environment, MonitorioClient.ManualMechanism, handled: true);

    /// <summary>
    /// Sends a message to Monitor.io error tracking, bound to this monitor and its environment.
    /// <see cref="CaptureOptions.Monitor"/> is ignored. See <see cref="MonitorioClient.CaptureMessage"/>.
    /// </summary>
    public string? CaptureMessage(string? message, CaptureOptions? options = null) =>
        _client.SendMessage(message, options, Key, Environment);

    /// <summary>Sends a ping with <c>state=ok</c>, manually resetting the monitor to a passing state.</summary>
    public Task<bool> OkAsync(CancellationToken cancellationToken = default) =>
        PingAsync(new PingOptions { State = PingState.Ok }, cancellationToken);

    /// <summary>
    /// Pauses alerting for the given number of hours (0 resumes). Returns <c>true</c> on success.
    /// If no API key is configured, logs an error and returns <c>false</c> without sending.
    /// </summary>
    /// <exception cref="MonitorNotFoundException">The monitor does not exist.</exception>
    /// <exception cref="MonitorioApiException">The API returned an unexpected response.</exception>
    public async Task<bool> PauseAsync(int hours, CancellationToken cancellationToken = default)
    {
        if (hours < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(hours));
        }

        var apiKey = ApiKey;
        if (string.IsNullOrEmpty(apiKey))
        {
            _client.SdkLogger.LogError("No API key detected. Set MonitorioOptions.ApiKey or pass apiKey when creating the Monitor.");
            return false;
        }

        var url = _client.MonitorApiUrl(Key, $"/pause/{hours.ToString(CultureInfo.InvariantCulture)}");
        using var request = _client.Request(HttpMethod.Get, url, apiKey, ApiVersion, authenticated: true);
        using var response = await _client.SendAsync(request, _client.Options.Timeout, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            throw new MonitorNotFoundException($"Monitor '{Key}' not found");
        }

        if (!response.IsSuccessStatusCode)
        {
            throw await MonitorioClient.UnexpectedAsync(response, $"An unexpected error occurred when pausing '{Key}'").ConfigureAwait(false);
        }

        return true;
    }

    /// <summary>Resumes alerting; equivalent to <c>PauseAsync(0)</c>.</summary>
    public Task<bool> UnpauseAsync(CancellationToken cancellationToken = default) => PauseAsync(0, cancellationToken);

    /// <summary>Deletes the monitor.</summary>
    /// <exception cref="MonitorNotFoundException">The monitor does not exist.</exception>
    /// <exception cref="MonitorioApiException">The API returned an unexpected response.</exception>
    public async Task DeleteAsync(CancellationToken cancellationToken = default)
    {
        using var request = _client.Request(HttpMethod.Delete, _client.MonitorApiUrl(Key), ApiKey, ApiVersion, authenticated: true);
        using var response = await _client.SendAsync(request, _client.Options.Timeout, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NoContent || response.IsSuccessStatusCode)
        {
            return;
        }

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            throw new MonitorNotFoundException($"Monitor '{Key}' not found");
        }

        throw await MonitorioClient.UnexpectedAsync(response, $"An unexpected error occurred when deleting '{Key}'").ConfigureAwait(false);
    }

    /// <summary>Fetches the monitor's configuration and status from the Monitor API.</summary>
    /// <exception cref="AuthenticationException">No API key is configured.</exception>
    /// <exception cref="MonitorNotFoundException">The monitor does not exist.</exception>
    /// <exception cref="MonitorioApiException">The API returned an unexpected response.</exception>
    public async Task<MonitorData> FetchAsync(CancellationToken cancellationToken = default)
    {
        var apiKey = ApiKey;
        if (string.IsNullOrEmpty(apiKey))
        {
            throw new AuthenticationException("No API key detected. Set MonitorioOptions.ApiKey or pass apiKey when creating the Monitor.");
        }

        using var request = _client.Request(HttpMethod.Get, _client.MonitorApiUrl(Key), apiKey, ApiVersion, authenticated: true);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var response = await _client.SendAsync(request, _client.Options.Timeout, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            throw new MonitorNotFoundException($"Monitor '{Key}' not found");
        }

        if (!response.IsSuccessStatusCode)
        {
            throw await MonitorioClient.UnexpectedAsync(response, $"An unexpected error occurred when fetching '{Key}'").ConfigureAwait(false);
        }

        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Data = MonitorData.Parse(body);
        return Data;
    }

    internal List<KeyValuePair<string, string>> BuildPingParameters(PingOptions options)
    {
        var parameters = new List<KeyValuePair<string, string>>();
        void Add(string name, string? value)
        {
            if (!string.IsNullOrEmpty(value))
            {
                parameters.Add(new KeyValuePair<string, string>(name, value!));
            }
        }

        Add("state", options.State?.ToWireValue());
        Add("message", options.Message);
        Add("series", options.Series);
        Add("host", options.Host ?? System.Environment.MachineName);
        if (options.Metrics is not null)
        {
            foreach (var metric in options.Metrics)
            {
                Add("metric", $"{metric.Key}:{MonitorioClient.FormatNumber(metric.Value)}");
            }
        }

        Add("stamp", MonitorioClient.FormatNumber(UnixNow()));
        Add("env", Environment);
        return parameters;
    }

    internal static double UnixNow() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
}
