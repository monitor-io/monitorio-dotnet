using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Cronitor;

/// <summary>
/// A handle on a single Cronitor monitor, identified by its key. Sends telemetry pings and
/// talks to the Monitor API for that monitor.
/// </summary>
public sealed class Monitor
{
    private readonly CronitorClient _client;
    private readonly string? _apiKey;
    private readonly string? _apiVersion;
    private readonly string? _environment;

    internal Monitor(CronitorClient client, string key, string? apiKey, string? apiVersion, string? environment)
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

    /// <summary>Effective API key: the per-instance override, else the client option.</summary>
    public string? ApiKey => _apiKey ?? _client.Options.ApiKey;

    /// <summary>Effective API version: the per-instance override, else the client option.</summary>
    public string? ApiVersion => _apiVersion ?? _client.Options.ApiVersion;

    /// <summary>Effective environment: the per-instance override, else the client option.</summary>
    public string? Environment => _environment ?? _client.Options.Environment;

    /// <summary>
    /// Sends a telemetry ping. Returns <c>true</c> when the ping API answered with a success
    /// status. If no API key is configured, logs an error and returns <c>false</c> without sending.
    /// Connection failures (after retries) also return <c>false</c> and are logged, never thrown.
    /// </summary>
    public async Task<bool> PingAsync(PingOptions? options = null, CancellationToken cancellationToken = default)
    {
        var apiKey = ApiKey;
        if (string.IsNullOrEmpty(apiKey))
        {
            _client.Logger.LogError("No API key detected. Set CronitorOptions.ApiKey or pass apiKey when creating the Monitor.");
            return false;
        }

        options ??= new PingOptions();
        var url = _client.PingUrl(apiKey!, Key) + CronitorClient.BuildQuery(BuildPingParameters(options));
        using var request = _client.Request(HttpMethod.Get, url, apiKey, ApiVersion, authenticated: false);
        try
        {
            using var response = await _client.SendAsync(request, CronitorOptions.PingTimeout, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                _client.Logger.LogError("Ping for monitor '{Key}' failed with HTTP {Status}.", Key, (int)response.StatusCode);
            }

            return response.IsSuccessStatusCode;
        }
        catch (HttpRequestException ex)
        {
            _client.Logger.LogError(ex, "Ping for monitor '{Key}' could not be delivered.", Key);
            return false;
        }
    }

    /// <summary>Sends a ping with <c>state=ok</c>, manually resetting the monitor to a passing state.</summary>
    public Task<bool> OkAsync(CancellationToken cancellationToken = default) =>
        PingAsync(new PingOptions { State = PingState.Ok }, cancellationToken);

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
                Add("metric", $"{metric.Key}:{CronitorClient.FormatNumber(metric.Value)}");
            }
        }

        Add("stamp", CronitorClient.FormatNumber(UnixNow()));
        Add("env", Environment);
        return parameters;
    }

    internal static double UnixNow() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
}
