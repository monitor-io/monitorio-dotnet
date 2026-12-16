using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Monitorio;

/// <summary>
/// Sends error events to the ingest host from one background task with a bounded queue, so a
/// capture never waits for the network and never sees a transport error.
/// </summary>
internal sealed class IngestTransport : IDisposable
{
    public const int DefaultCapacity = 1000;
    public const int ConnectionRetries = 1;
    public static readonly TimeSpan MaxRetryAfter = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan DefaultFlushTimeout = TimeSpan.FromSeconds(2);

    private readonly MonitorioOptions _options;
    private readonly ILogger _logger;
    private readonly IngestHosts _hosts;
    private readonly Func<HttpMessageInvoker> _createHttp;
    private readonly bool _ownsHttp;
    private readonly int _capacity;
    private readonly ConcurrentQueue<Item> _queue = new();
    private readonly SemaphoreSlim _signal = new(0);
    private readonly CancellationTokenSource _shutdown = new();
    private readonly object _startLock = new();

    private HttpMessageInvoker? _http;
    private Task? _worker;
    private int _queued;
    private long _dropped;
    private long _rateLimitedUntil;
    private int _disposed;
    private int _skipExitFlush;
    private int _reportedMissingKey;
    private int _reportedInvalidKey;
    private bool _reportedRateLimit;
    private bool _reportedRejectedKey;
    private bool _reportedSendFailure;
    private bool _redirectFollowed;

    /// <param name="options">Settings read at every capture and every send.</param>
    /// <param name="logger">Where transport problems are reported.</param>
    /// <param name="hosts">Walks the hosts of an event until one answers.</param>
    /// <param name="createHttp">Builds the pipeline envelopes are posted through, on first use.</param>
    /// <param name="ownsHttp">Whether that pipeline is disposed with the transport.</param>
    /// <param name="capacity">Events held while waiting to be sent; more are dropped.</param>
    public IngestTransport(MonitorioOptions options, ILogger logger, IngestHosts hosts, Func<HttpMessageInvoker> createHttp, bool ownsHttp, int capacity = DefaultCapacity)
    {
        _options = options;
        _logger = logger;
        _hosts = hosts;
        _createHttp = createHttp;
        _ownsHttp = ownsHttp;
        _capacity = capacity;
    }

    /// <summary>True when an ingest key is set, valid or not.</summary>
    public bool Configured => !string.IsNullOrEmpty(_options.IngestKey);

    /// <summary>Events lost to a full queue, a rate limit or a pipeline that follows redirects.</summary>
    public long Dropped => Interlocked.Read(ref _dropped);

    /// <summary>How long disposal and process exit wait for queued events.</summary>
    public TimeSpan ExitFlushTimeout { get; set; } = DefaultFlushTimeout;

    /// <summary>Skips the synchronous exit flush on disposal.</summary>
    public void SkipExitFlush() => Volatile.Write(ref _skipExitFlush, 1);

    /// <summary>Returns valid credentials when the transport can accept events, or null otherwise.</summary>
    public IngestCredentials? CheckCredentials() =>
        Volatile.Read(ref _disposed) != 0 ? null : Credentials();

    /// <summary>Queues one event. Returns false when it was not queued.</summary>
    public bool Submit(Dictionary<string, object?> built, string eventId)
    {
        var credentials = CheckCredentials();
        return credentials is not null && Submit(built, eventId, credentials);
    }

    /// <summary>Queues one event using already-validated credentials. Returns false when it was not queued.</summary>
    public bool Submit(Dictionary<string, object?> built, string eventId, IngestCredentials credentials)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return false;
        }

        var payload = Envelope.EventBytes(built);
        if (Interlocked.Increment(ref _queued) > _capacity)
        {
            Interlocked.Decrement(ref _queued);
            var dropped = Interlocked.Increment(ref _dropped);
            if (dropped == 1 || dropped % 1000 == 0)
            {
                MonitorioClient.SafeLog(() => _logger.LogWarning("The Monitor.io error event queue is full; {Dropped} event(s) dropped so far.", dropped));
            }

            return false;
        }

        EnsureWorker();
        _queue.Enqueue(new Item(credentials, eventId, payload, null));
        _signal.Release();
        return true;
    }

    /// <summary>Waits up to <paramref name="timeout"/> for the events queued so far to be sent.</summary>
    public async Task<bool> FlushAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        var marker = QueueFlushMarker();
        if (marker is null)
        {
            return true;
        }

        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var finished = await Task.WhenAny(marker, Task.Delay(Clamp(timeout), waiting.Token)).ConfigureAwait(false);
        waiting.Cancel();
        return finished == marker && marker.Result;
    }

    /// <summary>Blocks up to <paramref name="timeout"/> while the events queued so far are sent.</summary>
    public bool Flush(TimeSpan timeout)
    {
        var marker = QueueFlushMarker();
        return marker is null || (marker.Wait(Clamp(timeout)) && marker.Result);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (Volatile.Read(ref _skipExitFlush) == 0)
        {
            try
            {
                Flush(ExitFlushTimeout);
            }
            catch (Exception)
            {
                // Disposal goes on without the queued events.
            }
        }

        lock (_startLock)
        {
            if (_worker is not null)
            {
                AppDomain.CurrentDomain.ProcessExit -= OnProcessExit;
            }

            _shutdown.Cancel();
        }

        if (_ownsHttp)
        {
            _http?.Dispose();
        }
    }

    /// <summary>
    /// Seconds to stop sending after a 429, at most <see cref="MaxRetryAfter"/>. The first field
    /// of the first <c>X-Sentry-Rate-Limits</c> entry wins over <c>Retry-After</c>; with neither,
    /// the maximum.
    /// </summary>
    internal static TimeSpan RetryAfter(HttpResponseHeaders headers)
    {
        double? seconds = null;
        if (headers.TryGetValues("X-Sentry-Rate-Limits", out var limits))
        {
            seconds = Seconds(string.Join(",", limits).Split(',')[0].Split(':')[0]);
        }

        if (seconds is null && headers.TryGetValues("Retry-After", out var retryAfter))
        {
            seconds = Seconds(retryAfter.FirstOrDefault());
        }

        return TimeSpan.FromSeconds(Math.Max(0, Math.Min(seconds ?? MaxRetryAfter.TotalSeconds, MaxRetryAfter.TotalSeconds)));
    }

    private static double? Seconds(string? raw) =>
        double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
        && !double.IsNaN(seconds) && !double.IsInfinity(seconds)
            ? seconds
            : null;

    private static TimeSpan Clamp(TimeSpan timeout) =>
        timeout < TimeSpan.Zero ? TimeSpan.Zero
        : timeout.TotalMilliseconds > int.MaxValue ? TimeSpan.FromMilliseconds(int.MaxValue)
        : timeout;

    private IngestCredentials? Credentials()
    {
        if (!Configured)
        {
            if (Interlocked.Exchange(ref _reportedMissingKey, 1) == 0)
            {
                MonitorioClient.SafeLog(() => _logger.LogError("No ingest key detected. Set MonitorioOptions.IngestKey to capture exceptions and messages."));
            }

            return null;
        }

        var credentials = IngestEndpoint.Credentials(_options.IngestKey, _options.IngestUrl);
        if (credentials is null && Interlocked.Exchange(ref _reportedInvalidKey, 1) == 0)
        {
            MonitorioClient.SafeLog(() => _logger.LogError(
                "MonitorioOptions.IngestKey or MonitorioOptions.IngestUrl is not valid. The ingest key is the bare key of an Error App, not a URL or a DSN."));
        }

        return credentials;
    }

    private Task<bool>? QueueFlushMarker()
    {
        if (_worker is null || _worker.IsCompleted)
        {
            return null;
        }

        var marker = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _queue.Enqueue(new Item(null, null, null, marker));
        _signal.Release();
        return marker.Task;
    }

    private void EnsureWorker()
    {
        if (_worker is not null)
        {
            return;
        }

        lock (_startLock)
        {
            if (_worker is not null || _shutdown.IsCancellationRequested)
            {
                return;
            }

            AppDomain.CurrentDomain.ProcessExit += OnProcessExit;

            // The worker outlives the capture that starts it, so it must not keep that caller's
            // AsyncLocal values, the job binding among them.
            if (ExecutionContext.IsFlowSuppressed())
            {
                _worker = Task.Run(RunAsync);
            }
            else
            {
                using (ExecutionContext.SuppressFlow())
                {
                    _worker = Task.Run(RunAsync);
                }
            }
        }
    }

    private void OnProcessExit(object? sender, EventArgs e)
    {
        try
        {
            Flush(ExitFlushTimeout);
        }
        catch (Exception)
        {
            // The process exits without the queued events.
        }
    }

    private async Task RunAsync()
    {
        MonitorioLoggingSuppression.EnterSendFlow();
        while (!_shutdown.IsCancellationRequested)
        {
            try
            {
                await _signal.WaitAsync(_shutdown.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            if (!_queue.TryDequeue(out var item))
            {
                continue;
            }

            if (item.Flushed is not null)
            {
                item.Flushed.TrySetResult(true);
                continue;
            }

            Interlocked.Decrement(ref _queued);
            try
            {
                await DeliverAsync(item.Credentials!, item.EventId!, item.Payload!).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                MonitorioClient.SafeLog(() => _logger.LogWarning("Monitor.io could not send an error event: {Error}.", Describe(ex)));
            }
        }

        while (_queue.TryDequeue(out var left))
        {
            left.Flushed?.TrySetResult(false);
        }
    }

    private async Task DeliverAsync(IngestCredentials credentials, string eventId, byte[] payload)
    {
        if (_redirectFollowed)
        {
            Interlocked.Increment(ref _dropped);
            return;
        }

        var left = TimeSpan.FromSeconds((Volatile.Read(ref _rateLimitedUntil) - Stopwatch.GetTimestamp()) / (double)Stopwatch.Frequency);
        if (left > TimeSpan.Zero)
        {
            // Dropped, not waited out: the events queued behind it would be delayed into the exit flush and lost there.
            Interlocked.Increment(ref _dropped);
            if (!_reportedRateLimit)
            {
                _reportedRateLimit = true;
                MonitorioClient.SafeLog(() => _logger.LogWarning("Monitor.io is rate limited for {Seconds:0} more seconds; dropping error events until then.", left.TotalSeconds));
            }

            return;
        }

        var body = Envelope.Gzip(Envelope.Build(payload, eventId, credentials.Dsn, DateTimeOffset.UtcNow));
        HttpResponseMessage response;
        try
        {
            response = await PostAsync(credentials, body).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            ReportSendFailure("Monitor.io could not send an error event to {Target}: {Detail}.", credentials.EnvelopeUrl, Describe(ex));
            return;
        }

        using (response)
        {
            var status = (int)response.StatusCode;
            if (_redirectFollowed)
            {
                MonitorioClient.SafeLog(() => _logger.LogError(
                    "The HTTP pipeline given to MonitorioClient followed a redirect of an error event. Error events are not sent until it stops following redirects (AllowAutoRedirect = false)."));
            }
            else if (status >= 200 && status < 300)
            {
                _reportedSendFailure = false;
            }
            else if (status == 429)
            {
                var delay = RetryAfter(response.Headers);
                Volatile.Write(ref _rateLimitedUntil, Stopwatch.GetTimestamp() + (long)(delay.TotalSeconds * Stopwatch.Frequency));
                _reportedRateLimit = false;
                MonitorioClient.SafeLog(() => _logger.LogWarning("Monitor.io rate limited an error event (HTTP 429); not sending for {Seconds:0} seconds.", delay.TotalSeconds));
            }
            else if (status == 401 || status == 403)
            {
                if (!_reportedRejectedKey)
                {
                    _reportedRejectedKey = true;
                    MonitorioClient.SafeLog(() => _logger.LogError("Monitor.io rejected the ingest key (HTTP {Status}). Check MonitorioOptions.IngestKey.", status));
                }
            }
            else
            {
                ReportSendFailure("Monitor.io did not accept an error event sent to {Target}: {Detail}.", credentials.EnvelopeUrl, "HTTP " + status.ToString(CultureInfo.InvariantCulture));
            }
        }
    }

    /// <summary>
    /// Posts one envelope to the first of the credentials' hosts that answers. Each attempt gets
    /// the ingest timeout. With several hosts each gets one attempt; a single host is tried again
    /// <see cref="ConnectionRetries"/> time after a connection failure, never after a response or
    /// a timeout.
    /// </summary>
    private Task<HttpResponseMessage> PostAsync(IngestCredentials credentials, byte[] body) =>
        _hosts.SendAsync(credentials.Hosts, host => PostAsync(new Uri(host + "/e"), credentials, body, credentials.Hosts.Length > 1 ? 0 : ConnectionRetries));

    private async Task<HttpResponseMessage> PostAsync(Uri target, IngestCredentials credentials, byte[] body, int connectionRetries)
    {
        var http = _http ??= _createHttp();
        for (var attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, target);
            request.Content = new ByteArrayContent(body);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/x-sentry-envelope");
            request.Content.Headers.ContentEncoding.Add("gzip");
            request.Headers.TryAddWithoutValidation("User-Agent", MonitorioClient.UserAgent);
            request.Headers.TryAddWithoutValidation(
                "X-Sentry-Auth",
                $"Sentry sentry_key={credentials.IngestKey}, sentry_version=7, sentry_client={EventBuilder.SdkName}/{EventBuilder.SdkVersion}");

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
            timeout.CancelAfter(_options.EffectiveIngestTimeout);
            try
            {
                // Only the status and the headers are used. An HttpClient reads the whole body
                // into memory unless it is told not to; a plain invoker never does.
                var response = http is HttpClient client
                    ? await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false)
                    : await http.SendAsync(request, timeout.Token).ConfigureAwait(false);

                // A handler that follows a redirect points the request at the new address.
                _redirectFollowed = request.RequestUri != target;
                return response;
            }
            catch (HttpRequestException) when (attempt < connectionRetries)
            {
            }
            catch (OperationCanceledException) when (!_shutdown.IsCancellationRequested)
            {
                throw new TimeoutException($"no response within {_options.EffectiveIngestTimeout.TotalSeconds:0.###} seconds");
            }
        }
    }

    /// <summary>Logs a failed send, unless one was logged since the last send that succeeded.</summary>
    private void ReportSendFailure(string message, string target, string detail)
    {
        if (!_reportedSendFailure)
        {
            _reportedSendFailure = true;
            MonitorioClient.SafeLog(() => _logger.LogWarning(message + " Further failures are not logged until a send succeeds.", target, detail));
        }
    }

    /// <summary>The type and message of an exception, without any key the message may repeat.</summary>
    private string Describe(Exception exception)
    {
        var text = $"{exception.GetType().Name}: {exception.Message}";
        foreach (var secret in new[] { _options.IngestKey, _options.ApiKey })
        {
            if (!string.IsNullOrEmpty(secret))
            {
                text = text.Replace(secret!, "[redacted]");
            }
        }

        return text;
    }

    private sealed class Item
    {
        public Item(IngestCredentials? credentials, string? eventId, byte[]? payload, TaskCompletionSource<bool>? flushed)
        {
            Credentials = credentials;
            EventId = eventId;
            Payload = payload;
            Flushed = flushed;
        }

        public IngestCredentials? Credentials { get; }

        public string? EventId { get; }

        public byte[]? Payload { get; }

        /// <summary>Set on a flush marker: completed when the worker reaches it.</summary>
        public TaskCompletionSource<bool>? Flushed { get; }
    }
}
