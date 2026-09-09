using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cronitor;

/// <summary>
/// Entry point of the Cronitor library. Holds the package configuration and the HTTP
/// pipeline, and hands out <see cref="Monitor"/> instances.
/// </summary>
public sealed class CronitorClient : IDisposable
{
    /// <summary>User-Agent header sent with every request.</summary>
    public const string UserAgent = "cronitor-dotnet";

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;

    /// <summary>
    /// Creates a client. When <paramref name="handler"/> is omitted a default handler wrapped in
    /// <see cref="RetryingHttpMessageHandler"/> is used.
    /// </summary>
    public CronitorClient(CronitorOptions? options = null, HttpMessageHandler? handler = null, ILogger? logger = null)
        : this(BuildHttpClient(options ?? new CronitorOptions(), handler), true, options, logger)
    {
    }

    /// <summary>
    /// Creates a client around an existing <see cref="HttpClient"/>. Retries are only applied if the
    /// client's pipeline already contains a <see cref="RetryingHttpMessageHandler"/>.
    /// </summary>
    public CronitorClient(HttpClient httpClient, CronitorOptions? options = null, ILogger? logger = null)
        : this(httpClient ?? throw new ArgumentNullException(nameof(httpClient)), false, options, logger)
    {
    }

    private CronitorClient(HttpClient http, bool ownsHttp, CronitorOptions? options, ILogger? logger)
    {
        _http = http;
        _ownsHttp = ownsHttp;
        Options = options ?? new CronitorOptions();
        Logger = logger ?? NullLogger.Instance;
    }

    /// <summary>Package configuration. Settings may be changed after construction.</summary>
    public CronitorOptions Options { get; }

    /// <summary>Logger used for informational and error messages.</summary>
    public ILogger Logger { get; }

    /// <summary>Creates a <see cref="Monitor"/> handle with optional per-instance overrides.</summary>
    public Monitor Monitor(string key, string? apiKey = null, string? apiVersion = null, string? environment = null) =>
        new(this, key, apiKey, apiVersion, environment);

    /// <inheritdoc />
    public void Dispose()
    {
        if (_ownsHttp)
        {
            _http.Dispose();
        }
    }

    internal string MonitorApiUrl(string? key = null, string? suffix = null)
    {
        var url = Options.MonitorApiBaseUrl.TrimEnd('/');
        if (key is not null)
        {
            url += "/" + Uri.EscapeDataString(key);
        }

        return url + suffix;
    }

    internal string PingUrl(string apiKey, string key) =>
        $"{Options.PingBaseUrl.TrimEnd('/')}/{Uri.EscapeDataString(apiKey)}/{Uri.EscapeDataString(key)}";

    internal HttpRequestMessage Request(HttpMethod method, string url, string? apiKey, string? apiVersion, bool authenticated)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        if (authenticated)
        {
            var token = Convert.ToBase64String(Encoding.ASCII.GetBytes((apiKey ?? string.Empty) + ":"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", token);
        }

        if (!string.IsNullOrEmpty(apiVersion))
        {
            request.Headers.TryAddWithoutValidation("Cronitor-Version", apiVersion);
        }

        return request;
    }

    internal async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);
        try
        {
            return await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new HttpRequestException($"Request to {request.RequestUri} timed out after {timeout.TotalSeconds:0.##}s.");
        }
    }

    internal static async Task<CronitorApiException> UnexpectedAsync(HttpResponseMessage response, string prefix)
    {
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        var detail = string.IsNullOrWhiteSpace(body) ? response.ReasonPhrase : body;
        return new CronitorApiException($"{prefix}: HTTP {(int)response.StatusCode} {detail}", (int)response.StatusCode);
    }

    internal static string BuildQuery(IEnumerable<KeyValuePair<string, string>> parameters)
    {
        var sb = new StringBuilder();
        foreach (var kv in parameters)
        {
            sb.Append(sb.Length == 0 ? '?' : '&');
            sb.Append(Uri.EscapeDataString(kv.Key)).Append('=').Append(Uri.EscapeDataString(kv.Value));
        }

        return sb.ToString();
    }

    internal static string FormatNumber(double value) => value.ToString("R", CultureInfo.InvariantCulture);

    private static HttpClient BuildHttpClient(CronitorOptions options, HttpMessageHandler? handler)
    {
        var inner = handler ?? new HttpClientHandler();
        var retrying = new RetryingHttpMessageHandler(inner, options.Retries, options.RetryBackoff);
        return new HttpClient(retrying, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
    }
}
