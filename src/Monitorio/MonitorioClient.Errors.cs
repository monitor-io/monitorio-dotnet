using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Monitorio;

public sealed partial class MonitorioClient
{
    /// <summary>The most rows the error API returns in one page, whatever page size is asked for.</summary>
    public const int MaxErrorPageSize = 200;

    private static readonly string[] ErrorAppListKeys = { "error_apps", "apps", "data" };
    private static readonly string[] ErrorGroupListKeys = { "errors", "data", "groups" };

    /// <summary>Creates an <see cref="Monitorio.ErrorApp"/> handle for an existing Error App key.</summary>
    public ErrorApp ErrorApp(string key, string? apiKey = null) => new(this, key, apiKey, null);

    /// <summary>Creates an <see cref="Monitorio.ErrorGroup"/> handle for an existing error group key.</summary>
    public ErrorGroup ErrorGroup(string key, string? apiKey = null) => new(this, key, apiKey, null);

    /// <summary>
    /// Creates an Error App. <paramref name="attributes"/> are sent with the name, for example
    /// <c>filter_browser_extensions</c>. The returned app carries its ingest key in
    /// <see cref="Monitorio.ErrorApp.IngestKey"/>.
    /// </summary>
    /// <exception cref="AuthenticationException">No API key is configured, or the API rejected it.</exception>
    /// <exception cref="ApiValidationException">The API rejected the attributes.</exception>
    /// <exception cref="MonitorioApiException">The API returned an unexpected response.</exception>
    public async Task<ErrorApp> CreateErrorAppAsync(
        string name,
        IDictionary<string, object?>? attributes = null,
        string? apiKey = null,
        CancellationToken cancellationToken = default)
    {
        var payload = attributes is null ? new Dictionary<string, object?>() : new Dictionary<string, object?>(attributes);
        payload["name"] = name;
        var data = await ErrorApiAsync(HttpMethod.Post, "/error-apps", apiKey, payload, null, null, "creating an Error App", cancellationToken).ConfigureAwait(false);
        return new ErrorApp(this, KeyOf(data), apiKey, data);
    }

    /// <summary>
    /// Lists Error Apps: one page, or every page with <see cref="ErrorAppListOptions.AutoPaginate"/>.
    /// </summary>
    /// <exception cref="AuthenticationException">No API key is configured, or the API rejected it.</exception>
    /// <exception cref="MonitorioApiException">The API returned an unexpected response.</exception>
    public async Task<IReadOnlyList<ErrorApp>> ListErrorAppsAsync(ErrorAppListOptions? options = null, CancellationToken cancellationToken = default)
    {
        options ??= new ErrorAppListOptions();
        var rows = await ListErrorRowsAsync("/error-apps", new List<KeyValuePair<string, string>>(), options.Page, options.PageSize, options.AutoPaginate, options.ApiKey, ErrorAppListKeys, "listing Error Apps", cancellationToken).ConfigureAwait(false);
        return rows.ConvertAll(row => new ErrorApp(this, KeyOf(row), options.ApiKey, row));
    }

    /// <summary>
    /// Lists error groups that match the filters: one page, or every page with
    /// <see cref="ErrorGroupListOptions.AutoPaginate"/>.
    /// </summary>
    /// <exception cref="AuthenticationException">No API key is configured, or the API rejected it.</exception>
    /// <exception cref="ApiValidationException">The API rejected a filter.</exception>
    /// <exception cref="MonitorioApiException">The API returned an unexpected response.</exception>
    public async Task<IReadOnlyList<ErrorGroup>> ListErrorGroupsAsync(ErrorGroupListOptions? options = null, CancellationToken cancellationToken = default)
    {
        options ??= new ErrorGroupListOptions();
        var filters = new List<KeyValuePair<string, string>>();
        AddParameter(filters, "app", options.App);
        AddParameter(filters, "env", options.Env);
        AddParameter(filters, "status", options.Status);
        AddParameter(filters, "level", options.Level);
        AddParameter(filters, "start", options.Start);
        AddParameter(filters, "end", options.End);
        AddParameter(filters, "q", options.Q);
        AddParameter(filters, "orderBy", options.OrderBy);
        var rows = await ListErrorRowsAsync("/errors", filters, options.Page, options.PageSize, options.AutoPaginate, options.ApiKey, ErrorGroupListKeys, "listing error groups", cancellationToken).ConfigureAwait(false);
        return rows.ConvertAll(row => new ErrorGroup(this, KeyOf(row), options.ApiKey, row));
    }

    internal static void AddParameter(List<KeyValuePair<string, string>> parameters, string name, string? value)
    {
        if (value is not null)
        {
            parameters.Add(new KeyValuePair<string, string>(name, value));
        }
    }

    /// <summary>
    /// Calls the error API under <c>/api</c> and returns the response document, or an empty
    /// object for an empty response.
    /// </summary>
    internal async Task<JsonElement> ErrorApiAsync(
        HttpMethod method,
        string path,
        string? apiKey,
        object? body,
        IEnumerable<KeyValuePair<string, string>>? query,
        Func<MonitorioException>? notFound,
        string action,
        CancellationToken cancellationToken)
    {
        var key = apiKey ?? Options.ApiKey;
        if (string.IsNullOrEmpty(key))
        {
            throw new AuthenticationException("No API key detected. Set MonitorioOptions.ApiKey or pass apiKey.");
        }

        var url = ApiBaseUrl() + path + (query is null ? string.Empty : BuildQuery(query));
        using var request = Request(method, url, key, Options.ApiVersion, authenticated: true);
        if (body is not null)
        {
            request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        }

        using var response = await SendAsync(request, Options.Timeout, cancellationToken).ConfigureAwait(false);
        var status = (int)response.StatusCode;
        if (status == 401 || status == 403)
        {
            throw new AuthenticationException(await response.Content.ReadAsStringAsync().ConfigureAwait(false));
        }

        if (status == 400 || status == 422)
        {
            throw new ApiValidationException(await response.Content.ReadAsStringAsync().ConfigureAwait(false));
        }

        if (status == 404 && notFound is not null)
        {
            throw notFound();
        }

        if (!response.IsSuccessStatusCode)
        {
            throw await UnexpectedAsync(response, "Unexpected error " + action).ConfigureAwait(false);
        }

        var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(text) ? "{}" : text);
        return document.RootElement.Clone();
    }

    private static string KeyOf(JsonElement row) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty("key", out var key) && key.ValueKind == JsonValueKind.String
            ? key.GetString()!
            : string.Empty;

    private async Task<List<JsonElement>> ListErrorRowsAsync(
        string path,
        List<KeyValuePair<string, string>> filters,
        int page,
        int pageSize,
        bool autoPaginate,
        string? apiKey,
        string[] listKeys,
        string action,
        CancellationToken cancellationToken)
    {
        pageSize = Math.Min(pageSize, MaxErrorPageSize);
        var rows = new List<JsonElement>();
        while (true)
        {
            var query = new List<KeyValuePair<string, string>>(filters)
            {
                new("page", page.ToString(CultureInfo.InvariantCulture)),
                new("pageSize", pageSize.ToString(CultureInfo.InvariantCulture)),
            };
            var document = await ErrorApiAsync(HttpMethod.Get, path, apiKey, null, query, null, action, cancellationToken).ConfigureAwait(false);
            var found = 0;
            foreach (var row in ListRows(document, listKeys))
            {
                rows.Add(row);
                found++;
            }

            if (!autoPaginate || found < pageSize || found == 0)
            {
                return rows;
            }

            page++;
        }
    }

    private static IEnumerable<JsonElement> ListRows(JsonElement document, string[] listKeys)
    {
        var list = document;
        if (document.ValueKind == JsonValueKind.Object)
        {
            list = default;
            foreach (var name in listKeys)
            {
                if (document.TryGetProperty(name, out var found))
                {
                    list = found;
                    break;
                }
            }
        }

        return list.ValueKind == JsonValueKind.Array ? list.EnumerateArray() : Array.Empty<JsonElement>();
    }

    /// <summary>The REST API root, from <see cref="MonitorioOptions.MonitorApiBaseUrl"/> without its <c>/monitors</c>.</summary>
    private string ApiBaseUrl()
    {
        var url = Options.MonitorApiBaseUrl.TrimEnd('/');
        return url.EndsWith("/monitors", StringComparison.Ordinal) ? url.Substring(0, url.Length - "/monitors".Length) : url;
    }
}
