using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Monitorio;

/// <summary>
/// Entry point of the Monitor.io library. Holds the package configuration and the HTTP
/// pipeline, and hands out <see cref="Monitor"/> instances.
/// </summary>
public sealed partial class MonitorioClient : IDisposable
{
    internal static readonly string SdkToken = "monitorio-dotnet/" + PackageVersion();

    /// <summary>
    /// User-Agent header sent with every request:
    /// <c>monitorio-dotnet/&lt;version&gt; (dotnet/&lt;runtime-version&gt;; &lt;os&gt;/&lt;arch&gt;)</c>.
    /// </summary>
    public static readonly string UserAgent = SdkToken + " (" + RuntimeDescription() + ")";

    private static string RuntimeDescription()
    {
        var parts = new List<string> { "dotnet/" + Environment.Version.ToString(3) };
        var os = System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.Linux) ? "linux"
            : System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.OSX) ? "darwin"
            : System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.Windows) ? "windows"
            : null;
        var arch = System.Runtime.InteropServices.RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant();
        if (arch == "x64") arch = "x86_64";
        if (os != null) parts.Add(os + "/" + arch);
        return string.Join("; ", parts);
    }

    private static string PackageVersion()
    {
        var informational = typeof(MonitorioClient).Assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
            .FirstOrDefault()?.InformationalVersion;
        var version = informational ?? typeof(MonitorioClient).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
        var plus = version.IndexOf('+');
        return plus >= 0 ? version.Substring(0, plus) : version;
    }

    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>The most that is read of the body of an answer of the Monitor API.</summary>
    internal const int MaxResponseBytes = 32 * 1024 * 1024;

    /// <summary>The most that is read of the body of an error answer, for the exception message.</summary>
    internal const int MaxErrorResponseBytes = 64 * 1024;

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly IngestTransport _transport;
    private readonly MonitorioScope _rootScope;
    private readonly GlobalHooks? _globalHooks;
    private string? _hostEnvironment;
    private MonitorioLogCategoryRules? _logCategoryRules;

    /// <summary>
    /// Creates a client. When <paramref name="handler"/> is omitted a default handler wrapped in
    /// <see cref="RetryingHttpMessageHandler"/> is used, and error events are posted through a
    /// handler of their own that does not follow redirects. A <paramref name="handler"/> given
    /// here receives pings and API calls through the retry handler, and error events directly.
    /// </summary>
    public MonitorioClient(MonitorioOptions? options = null, HttpMessageHandler? handler = null, ILogger? logger = null)
        : this(BuildHttpClient(options ?? new MonitorioOptions(), handler), true, handler, options, logger)
    {
    }

    /// <summary>
    /// Creates a client around an existing <see cref="HttpClient"/>. Retries are only applied if the
    /// client's pipeline already contains a <see cref="RetryingHttpMessageHandler"/>. Error events
    /// are posted through the same client, which should not follow redirects.
    /// </summary>
    public MonitorioClient(HttpClient httpClient, MonitorioOptions? options = null, ILogger? logger = null)
        : this(httpClient ?? throw new ArgumentNullException(nameof(httpClient)), false, null, options, logger)
    {
    }

    private MonitorioClient(HttpClient http, bool ownsHttp, HttpMessageHandler? handler, MonitorioOptions? options, ILogger? logger)
    {
        _http = http;
        _ownsHttp = ownsHttp;
        Options = options ?? new MonitorioOptions();
        Logger = logger ?? NullLogger.Instance;
        SdkLogger = logger is null || ReferenceEquals(logger, NullLogger.Instance) ? NullLogger.Instance : new SuppressedLogger(logger);
        _transport = !ownsHttp ? new IngestTransport(Options, SdkLogger, Hosts, () => http, ownsHttp: false)
            : handler is not null ? new IngestTransport(Options, SdkLogger, Hosts, () => new HttpMessageInvoker(handler, disposeHandler: false), ownsHttp: true)
            : new IngestTransport(Options, SdkLogger, Hosts, () => new HttpMessageInvoker(new HttpClientHandler { AllowAutoRedirect = false }, disposeHandler: true), ownsHttp: true);
        _rootScope = new MonitorioScope(() => Options.MaxBreadcrumbs);
        _globalHooks = GlobalHooks.TryInstall(this);
    }

    internal bool OwnsGlobalHooks => _globalHooks is not null;

    internal string? HostEnvironment
    {
        get => Volatile.Read(ref _hostEnvironment);
        set => Volatile.Write(ref _hostEnvironment, value);
    }

    internal void TrySetHostEnvironment(string? environmentName)
    {
        if (!string.IsNullOrEmpty(environmentName))
        {
            Interlocked.CompareExchange(ref _hostEnvironment, environmentName, null);
        }
    }

    internal MonitorioLogCategoryRules? LogCategoryRules
    {
        get => Volatile.Read(ref _logCategoryRules);
        set => Volatile.Write(ref _logCategoryRules, value);
    }

    internal void TrySetLogCategoryRules(MonitorioLogCategoryRules? rules)
    {
        if (rules is not null && !rules.IsEmpty)
        {
            Interlocked.CompareExchange(ref _logCategoryRules, rules, null);
        }
    }

    internal void SkipExitFlush() => _transport.SkipExitFlush();

    internal ILogger SdkLogger { get; }

    /// <summary>The host fallback that pings and error events share.</summary>
    internal IngestHosts Hosts { get; } = new();

    /// <summary>Package configuration. Settings may be changed after construction.</summary>
    public MonitorioOptions Options { get; }

    /// <summary>Logger used for informational and error messages.</summary>
    public ILogger Logger { get; }

    /// <summary>Creates a <see cref="Monitor"/> handle with optional per-instance overrides.</summary>
    public Monitor Monitor(string key, string? apiKey = null, string? apiVersion = null, string? environment = null) =>
        new(this, key, apiKey, apiVersion, environment);

    /// <summary>
    /// Lists monitors. With <see cref="ListOptions.Keys"/> each monitor is fetched individually;
    /// otherwise the filters are sent to the Monitor API with paging.
    /// </summary>
    /// <exception cref="AuthenticationException">Keys were given and no API key is configured.</exception>
    /// <exception cref="MonitorNotFoundException">One of the given keys does not exist.</exception>
    /// <exception cref="MonitorioApiException">The API returned an unexpected response.</exception>
    public async Task<IReadOnlyList<Monitor>> ListAsync(ListOptions? options = null, CancellationToken cancellationToken = default)
    {
        options ??= new ListOptions();
        var monitors = new List<Monitor>();

        if (options.Keys is not null)
        {
            foreach (var key in options.Keys)
            {
                var monitor = Monitor(key);
                await monitor.FetchAsync(cancellationToken).ConfigureAwait(false);
                monitors.Add(monitor);
            }

            return monitors;
        }

        var page = options.Page;
        while (true)
        {
            var result = await FetchPageAsync(options, page, cancellationToken).ConfigureAwait(false);
            monitors.AddRange(result);
            if (!options.AutoPaginate || result.Count < options.PageSize)
            {
                break;
            }

            page++;
        }

        return monitors;
    }

    private async Task<List<Monitor>> FetchPageAsync(ListOptions options, int page, CancellationToken cancellationToken)
    {
        var parameters = new List<KeyValuePair<string, string>>();
        void Add(string name, string? value)
        {
            if (!string.IsNullOrEmpty(value))
            {
                parameters.Add(new KeyValuePair<string, string>(name, value!));
            }
        }

        Add("type", options.Type);
        Add("group", options.Group);
        Add("tag", options.Tag);
        Add("state", options.State);
        Add("env", options.Env);
        Add("search", options.Search);
        Add("sort", options.Sort);
        Add("page", page.ToString(CultureInfo.InvariantCulture));
        Add("pageSize", options.PageSize.ToString(CultureInfo.InvariantCulture));

        using var request = Request(HttpMethod.Get, MonitorApiUrl() + BuildQuery(parameters), Options.ApiKey, Options.ApiVersion, authenticated: true);
        using var response = await SendAsync(request, Options.Timeout, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw await UnexpectedAsync(response, "Unexpected error listing monitors").ConfigureAwait(false);
        }

        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        return WrapMonitors(body);
    }

    internal List<Monitor> WrapMonitors(string json)
    {
        var monitors = new List<Monitor>();
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("monitors", out var array))
        {
            return monitors;
        }

        foreach (var element in array.EnumerateArray())
        {
            var data = new MonitorData(element);
            monitors.Add(new Monitor(this, data.Key ?? string.Empty, null, null, null) { Data = data });
        }

        return monitors;
    }

    /// <summary>
    /// Creates or updates monitors. Each element is serialised to JSON (dictionaries as-is,
    /// object properties in snake_case) and sent as <c>{"monitors": [...]}</c>. With
    /// <paramref name="rollback"/> the API validates the monitors without saving them.
    /// </summary>
    /// <exception cref="ApiValidationException">The API rejected the monitors (HTTP 400).</exception>
    /// <exception cref="MonitorioApiException">The API returned an unexpected response.</exception>
    public async Task<IReadOnlyList<Monitor>> PutAsync(IEnumerable<object> monitors, bool rollback = false, CancellationToken cancellationToken = default)
    {
        if (monitors is null)
        {
            throw new ArgumentNullException(nameof(monitors));
        }

        var payload = new Dictionary<string, object?> { ["monitors"] = monitors };
        if (rollback)
        {
            payload["rollback"] = true;
        }

        var json = JsonSerializer.Serialize(payload, JsonOptions);
        var body = await PutRawAsync(MonitorApiUrl(), json, "application/json", cancellationToken).ConfigureAwait(false);
        return WrapMonitors(body);
    }

    /// <summary>
    /// Creates or updates monitors from a YAML-shaped document with top-level <c>jobs</c>,
    /// <c>checks</c>, <c>heartbeats</c> and <c>errors</c> keys, and returns the document the API
    /// sent back.
    /// </summary>
    /// <exception cref="ApiValidationException">The API rejected the monitors (HTTP 400).</exception>
    /// <exception cref="MonitorioApiException">The API returned an unexpected response.</exception>
    public async Task<Dictionary<string, object?>> PutYamlAsync(IDictionary<string, object?> config, bool rollback = false, CancellationToken cancellationToken = default)
    {
        if (config is null)
        {
            throw new ArgumentNullException(nameof(config));
        }

        var payload = new Dictionary<string, object?>(config);
        if (rollback)
        {
            payload["rollback"] = true;
        }

        var yaml = Yaml.Serialize(payload);
        var body = await PutRawAsync(MonitorApiUrl(suffix: ".yaml"), yaml, "application/yaml", cancellationToken).ConfigureAwait(false);
        return Yaml.ParseDocument(body);
    }

    /// <summary>Downloads every monitor of the account as a YAML document.</summary>
    /// <exception cref="MonitorioApiException">The API returned an unexpected response.</exception>
    public async Task<string> AsYamlAsync(CancellationToken cancellationToken = default)
    {
        using var request = Request(HttpMethod.Get, MonitorApiUrl(suffix: ".yaml"), Options.ApiKey, Options.ApiVersion, authenticated: true);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/yaml"));
        using var response = await SendAsync(request, Options.Timeout, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw await UnexpectedAsync(response, "Unexpected error fetching monitors as YAML").ConfigureAwait(false);
        }

        return await response.Content.ReadAsStringAsync().ConfigureAwait(false);
    }

    private async Task<string> PutRawAsync(string url, string content, string contentType, CancellationToken cancellationToken)
    {
        using var request = Request(HttpMethod.Put, url, Options.ApiKey, Options.ApiVersion, authenticated: true);
        request.Content = new StringContent(content, Encoding.UTF8, contentType);
        using var response = await SendAsync(request, Options.Timeout, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.BadRequest)
        {
            throw new ApiValidationException(body);
        }

        if (!response.IsSuccessStatusCode)
        {
            throw await UnexpectedAsync(response, "Unexpected error saving monitors").ConfigureAwait(false);
        }

        return body;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _globalHooks?.Dispose();
        _transport.Dispose();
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

    internal static string PingUrl(string host, string pingKey, string key) =>
        $"{host}/p/{Uri.EscapeDataString(pingKey)}/{Uri.EscapeDataString(key)}";

    /// <summary>The key of a ping URL: <paramref name="apiKey"/>, or the ingest key when that is blank.</summary>
    internal string? PingKey(string? apiKey) =>
        string.IsNullOrWhiteSpace(apiKey) ? Options.IngestKey?.Trim() : apiKey;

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

    /// <summary>
    /// Sends a request and reads the response into memory, at most <see cref="MaxResponseBytes"/>
    /// of it, so that a server that answers with an endless body cannot exhaust the memory of
    /// the application. A larger answer fails the call; of an error answer only the first
    /// <see cref="MaxErrorResponseBytes"/> are kept. With <paramref name="readBody"/> off the
    /// body is not read at all. The timeout covers the request and the reading of the body.
    /// </summary>
    internal async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, TimeSpan timeout, CancellationToken cancellationToken, bool readBody = true)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        // A ping URL holds the API key. What the handlers of an application's HttpClient log
        // about this request must not become a breadcrumb or an event. The mark ends with this
        // method: the caller's flow does not see it.
        MonitorioLoggingSuppression.EnterSendFlow();
        cts.CancelAfter(timeout);
        HttpResponseMessage? response = null;
        try
        {
            response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
            await BufferBodyAsync(response, request.RequestUri?.Host, readBody, cts.Token).ConfigureAwait(false);
            return response;
        }
        catch (Exception ex)
        {
            // A body read that the timeout or the caller ended fails with whatever its stream
            // throws once the response is disposed, not always with a cancellation.
            var cancelled = ex is OperationCanceledException || (response is not null && cts.IsCancellationRequested);
            response?.Dispose();
            if (!cancelled)
            {
                throw;
            }

            if (!cancellationToken.IsCancellationRequested)
            {
                // Only the host is named: a ping URL holds the API key.
                throw new HttpRequestException($"Request to {request.RequestUri?.Host} timed out after {timeout.TotalSeconds:0.##}s.");
            }

            if (ex is OperationCanceledException)
            {
                throw;
            }

            throw new OperationCanceledException(cancellationToken);
        }
    }

    private static async Task BufferBodyAsync(HttpResponseMessage response, string? host, bool readBody, CancellationToken cancellationToken)
    {
        var content = response.Content;
        if (content is null)
        {
            return;
        }

        var success = response.IsSuccessStatusCode;
        var limit = !readBody ? 0 : success ? MaxResponseBytes : MaxErrorResponseBytes;
        var body = new MemoryStream();
        if (limit > 0)
        {
            if (success && content.Headers.ContentLength > limit)
            {
                throw TooLarge(host);
            }

            // A read that does not watch the token ends when the response is disposed.
            using (cancellationToken.Register(static state => ((HttpResponseMessage)state!).Dispose(), response))
            using (var stream = await content.ReadAsStreamAsync().ConfigureAwait(false))
            {
                var chunk = new byte[16 * 1024];
                int read;
                while (body.Length < limit && (read = await stream.ReadAsync(chunk, 0, chunk.Length, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    var room = limit - (int)body.Length;
                    if (read > room && success)
                    {
                        throw TooLarge(host);
                    }

                    body.Write(chunk, 0, Math.Min(read, room));
                }

                if (success && body.Length == limit && await stream.ReadAsync(chunk, 0, 1, cancellationToken).ConfigureAwait(false) > 0)
                {
                    throw TooLarge(host);
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
        }

        var buffered = new ByteArrayContent(body.ToArray());
        foreach (var header in content.Headers)
        {
            if (!string.Equals(header.Key, "Content-Length", StringComparison.OrdinalIgnoreCase))
            {
                buffered.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
        }

        response.Content = buffered;
        content.Dispose();
    }

    private static HttpRequestException TooLarge(string? host) =>
        new($"The response from {host} is larger than {MaxResponseBytes} bytes.");

    internal static async Task<MonitorioApiException> UnexpectedAsync(HttpResponseMessage response, string prefix)
    {
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        var detail = string.IsNullOrWhiteSpace(body) ? response.ReasonPhrase : body;
        return new MonitorioApiException($"{prefix}: HTTP {(int)response.StatusCode} {detail}", (int)response.StatusCode);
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

    private static HttpClient BuildHttpClient(MonitorioOptions options, HttpMessageHandler? handler)
    {
        var inner = handler ?? new HttpClientHandler();
        var retrying = new RetryingHttpMessageHandler(inner, options.Retries, options.RetryBackoff);
        return new HttpClient(retrying, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
    }
}
