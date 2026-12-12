using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Monitorio;

/// <summary>
/// A handle on an error group, identified by its key (<c>err_...</c>): the events Monitor.io
/// grouped as one error. Calls use the REST API key.
/// </summary>
public sealed class ErrorGroup
{
    private readonly MonitorioClient _client;
    private readonly string? _apiKey;

    internal ErrorGroup(MonitorioClient client, string key, string? apiKey, JsonElement? data)
    {
        if (key is null)
        {
            throw new ArgumentNullException(nameof(key));
        }

        _client = client;
        Key = key;
        _apiKey = apiKey;
        Data = data;
    }

    /// <summary>The error group key.</summary>
    public string Key { get; }

    /// <summary>The group document from the most recent call, or <c>null</c> before one.</summary>
    public JsonElement? Data { get; private set; }

    /// <summary>Fetches the group.</summary>
    /// <exception cref="ErrorGroupNotFoundException">The group does not exist.</exception>
    /// <exception cref="AuthenticationException">No API key is configured, or the API rejected it.</exception>
    /// <exception cref="MonitorioApiException">The API returned an unexpected response.</exception>
    public async Task<JsonElement> FetchAsync(CancellationToken cancellationToken = default)
    {
        Data = await CallAsync(HttpMethod.Get, string.Empty, null, null, "fetching an error group", cancellationToken).ConfigureAwait(false);
        return Data.Value;
    }

    /// <summary>
    /// Sets the group's status, for example <c>resolved</c>, <c>ignored</c> or <c>open</c>, in
    /// one environment when <paramref name="env"/> is given, and returns this handle.
    /// </summary>
    /// <exception cref="ErrorGroupNotFoundException">The group does not exist.</exception>
    /// <exception cref="ApiValidationException">The API rejected the status.</exception>
    /// <exception cref="AuthenticationException">No API key is configured, or the API rejected it.</exception>
    /// <exception cref="MonitorioApiException">The API returned an unexpected response.</exception>
    public async Task<ErrorGroup> UpdateAsync(string status, string? env = null, CancellationToken cancellationToken = default)
    {
        var payload = new Dictionary<string, object?> { ["status"] = status };
        if (env is not null)
        {
            payload["env"] = env;
        }

        Data = await CallAsync(new HttpMethod("PATCH"), string.Empty, payload, null, "updating an error group", cancellationToken).ConfigureAwait(false);
        return this;
    }

    /// <summary>
    /// Lists the group's events, newest first, <paramref name="limit"/> at a time. Pass the
    /// cursor of the previous response to read the next events.
    /// </summary>
    /// <exception cref="ErrorGroupNotFoundException">The group does not exist.</exception>
    /// <exception cref="AuthenticationException">No API key is configured, or the API rejected it.</exception>
    /// <exception cref="MonitorioApiException">The API returned an unexpected response.</exception>
    public Task<JsonElement> EventsAsync(
        string? env = null,
        string? app = null,
        string? cursor = null,
        int limit = 50,
        CancellationToken cancellationToken = default)
    {
        var query = new List<KeyValuePair<string, string>> { new("limit", limit.ToString(CultureInfo.InvariantCulture)) };
        MonitorioClient.AddParameter(query, "env", env);
        MonitorioClient.AddParameter(query, "app", app);
        MonitorioClient.AddParameter(query, "cursor", cursor);
        return CallAsync(HttpMethod.Get, "/events", null, query, "listing error events", cancellationToken);
    }

    /// <summary>Fetches one event of the group by its event id.</summary>
    /// <exception cref="ErrorGroupNotFoundException">The group or the event does not exist.</exception>
    /// <exception cref="AuthenticationException">No API key is configured, or the API rejected it.</exception>
    /// <exception cref="MonitorioApiException">The API returned an unexpected response.</exception>
    public Task<JsonElement> EventAsync(string eventId, CancellationToken cancellationToken = default) =>
        CallAsync(HttpMethod.Get, "/events/" + Uri.EscapeDataString(eventId), null, null, "fetching an error event", cancellationToken, $"Error event '{eventId}' not found");

    private Task<JsonElement> CallAsync(
        HttpMethod method,
        string suffix,
        object? body,
        IEnumerable<KeyValuePair<string, string>>? query,
        string action,
        CancellationToken cancellationToken,
        string? notFoundMessage = null) =>
        _client.ErrorApiAsync(
            method,
            "/errors/" + Uri.EscapeDataString(Key) + suffix,
            _apiKey,
            body,
            query,
            () => new ErrorGroupNotFoundException(notFoundMessage ?? $"ErrorGroup '{Key}' not found"),
            action,
            cancellationToken);
}
