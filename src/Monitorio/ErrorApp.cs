using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Monitorio;

/// <summary>
/// A handle on an Error App, identified by its key (<c>app_...</c>). Error Apps own the ingest
/// key that <see cref="MonitorioOptions.IngestKey"/> is set to. Calls use the REST API key.
/// </summary>
public sealed class ErrorApp
{
    private readonly MonitorioClient _client;
    private readonly string? _apiKey;

    internal ErrorApp(MonitorioClient client, string key, string? apiKey, JsonElement? data)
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

    /// <summary>The Error App key.</summary>
    public string Key { get; }

    /// <summary>The app document from the most recent call, or <c>null</c> before one.</summary>
    public JsonElement? Data { get; private set; }

    /// <summary>The app's name, from <see cref="Data"/>.</summary>
    public string? Name => Field("name");

    /// <summary>The app's ingest key, from <see cref="Data"/>. Set it as <see cref="MonitorioOptions.IngestKey"/>.</summary>
    public string? IngestKey => Field("ingest_key");

    /// <summary>Fetches the app.</summary>
    /// <exception cref="ErrorAppNotFoundException">The app does not exist.</exception>
    /// <exception cref="AuthenticationException">No API key is configured, or the API rejected it.</exception>
    /// <exception cref="MonitorioApiException">The API returned an unexpected response.</exception>
    public async Task<JsonElement> FetchAsync(CancellationToken cancellationToken = default)
    {
        Data = await CallAsync(HttpMethod.Get, string.Empty, null, "fetching an Error App", cancellationToken).ConfigureAwait(false);
        return Data.Value;
    }

    /// <summary>
    /// Updates the app's name and any other <paramref name="attributes"/>, such as
    /// <c>filter_browser_extensions</c>, and returns this handle with the updated <see cref="Data"/>.
    /// </summary>
    /// <exception cref="ErrorAppNotFoundException">The app does not exist.</exception>
    /// <exception cref="ApiValidationException">The API rejected the attributes.</exception>
    /// <exception cref="AuthenticationException">No API key is configured, or the API rejected it.</exception>
    /// <exception cref="MonitorioApiException">The API returned an unexpected response.</exception>
    public async Task<ErrorApp> UpdateAsync(string? name = null, IDictionary<string, object?>? attributes = null, CancellationToken cancellationToken = default)
    {
        var payload = attributes is null ? new Dictionary<string, object?>() : new Dictionary<string, object?>(attributes);
        if (name is not null)
        {
            payload["name"] = name;
        }

        Data = await CallAsync(new HttpMethod("PATCH"), string.Empty, payload, "updating an Error App", cancellationToken).ConfigureAwait(false);
        return this;
    }

    /// <summary>Deletes the app.</summary>
    /// <exception cref="ErrorAppNotFoundException">The app does not exist.</exception>
    /// <exception cref="AuthenticationException">No API key is configured, or the API rejected it.</exception>
    /// <exception cref="MonitorioApiException">The API returned an unexpected response.</exception>
    public async Task DeleteAsync(CancellationToken cancellationToken = default) =>
        await CallAsync(HttpMethod.Delete, string.Empty, null, "deleting an Error App", cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// Replaces the app's ingest key and returns this handle; the new key is in
    /// <see cref="IngestKey"/>. Events sent with the old key are rejected from then on.
    /// </summary>
    /// <exception cref="ErrorAppNotFoundException">The app does not exist.</exception>
    /// <exception cref="AuthenticationException">No API key is configured, or the API rejected it.</exception>
    /// <exception cref="MonitorioApiException">The API returned an unexpected response.</exception>
    public async Task<ErrorApp> RotateKeyAsync(CancellationToken cancellationToken = default)
    {
        Data = await CallAsync(HttpMethod.Post, "/rotate-key", null, "rotating an ingest key", cancellationToken).ConfigureAwait(false);
        return this;
    }

    private Task<JsonElement> CallAsync(HttpMethod method, string suffix, object? body, string action, CancellationToken cancellationToken) =>
        _client.ErrorApiAsync(
            method,
            "/error-apps/" + Uri.EscapeDataString(Key) + suffix,
            _apiKey,
            body,
            null,
            () => new ErrorAppNotFoundException($"ErrorApp '{Key}' not found"),
            action,
            cancellationToken);

    private string? Field(string name) =>
        Data is { ValueKind: JsonValueKind.Object } data && data.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
