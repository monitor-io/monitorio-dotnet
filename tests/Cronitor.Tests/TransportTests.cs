using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;

namespace Cronitor.Tests;

public class TransportTests
{
    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public void A_rejected_ingest_key_is_reported_once_without_the_key(HttpStatusCode status)
    {
        using var harness = new CaptureHarness();
        harness.Http.Respond(status).Respond(status).Respond(status);

        for (var i = 0; i < 3; i++)
        {
            harness.Client.CaptureMessage("hello");
        }

        Assert.Equal(3, harness.Envelopes().Count);
        var entry = Assert.Single(harness.Log.Entries);
        Assert.Equal(LogLevel.Error, entry.Level);
        Assert.Contains("CronitorOptions.IngestKey", entry.Message);
        Assert.DoesNotContain(CaptureHarness.IngestKey, harness.Log.Text);
    }

    [Fact]
    public void A_429_stops_sending_for_its_retry_after()
    {
        using var harness = new CaptureHarness();
        harness.Http.Respond(_ =>
        {
            var response = new HttpResponseMessage((HttpStatusCode)429);
            response.Headers.TryAddWithoutValidation("Retry-After", "30");
            return response;
        });

        harness.Client.CaptureMessage("rate limited");
        Assert.Single(harness.Envelopes());
        harness.Client.CaptureMessage("dropped while limited");

        Assert.Single(harness.Envelopes());
        Assert.Contains(harness.Log.Entries, e => e.Message.Contains("30 seconds"));
    }

    [Theory]
    [InlineData("12", null, 12)]
    [InlineData(null, "20:error:org, 5:transaction", 20)]
    [InlineData("12", "7:error", 7)]
    [InlineData("3600", null, 60)]
    [InlineData("soon", null, 60)]
    [InlineData(null, null, 60)]
    public void The_rate_limit_delay_prefers_sentry_rate_limits_and_is_at_most_60_seconds(string? retryAfter, string? rateLimits, int expected)
    {
        using var response = new HttpResponseMessage((HttpStatusCode)429);
        if (retryAfter is not null)
        {
            response.Headers.TryAddWithoutValidation("Retry-After", retryAfter);
        }

        if (rateLimits is not null)
        {
            response.Headers.TryAddWithoutValidation("X-Sentry-Rate-Limits", rateLimits);
        }

        Assert.Equal(TimeSpan.FromSeconds(expected), IngestTransport.RetryAfter(response.Headers));
    }

    [Fact]
    public void A_failed_send_is_logged_once_until_a_send_succeeds_and_never_shows_a_key()
    {
        var secret = new HttpRequestException($"POST failed for {CaptureHarness.IngestKey} and {CaptureHarness.ApiKey}");
        using var harness = new CaptureHarness();
        harness.Http.Throw(secret).Throw(secret).Throw(secret).Respond(HttpStatusCode.InternalServerError)
            .Respond(HttpStatusCode.OK)
            .Respond(HttpStatusCode.BadGateway);

        // A connection failure moves on to the second host, which is tried twice.
        foreach (var message in new[] { "one", "two", "three", "four" })
        {
            harness.Client.CaptureMessage(message);
        }

        Assert.Equal(6, harness.Envelopes().Count);
        Assert.Equal(2, harness.Log.Entries.Count);
        Assert.Contains("HttpRequestException", harness.Log.Entries[0].Message);
        Assert.Contains("HTTP 502", harness.Log.Entries[1].Message);
        Assert.DoesNotContain(CaptureHarness.IngestKey, harness.Log.Text);
        Assert.DoesNotContain(CaptureHarness.ApiKey, harness.Log.Text);
    }

    [Fact]
    public async Task A_redirect_is_not_followed_and_counts_as_a_failed_send()
    {
        using var server = new LoopbackServer(_ => (302, new Dictionary<string, string> { ["Location"] = "/elsewhere" }));
        var log = new TestLogger();
        using var client = new CronitorClient(
            new CronitorOptions { ApiKey = "redirect-api-key", IngestKey = "redirect-ingest-key", IngestUrl = server.Url, CaptureUnhandledExceptions = false },
            logger: log);

        client.CaptureMessage("hello");

        Assert.True(await client.FlushAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(new[] { "POST /e" }, server.Requests);
        var entry = Assert.Single(log.Entries);
        Assert.Contains("HTTP 302", entry.Message);
    }

    [Fact]
    public void A_full_queue_drops_events_without_blocking()
    {
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var options = new CronitorOptions { IngestKey = CaptureHarness.IngestKey, IngestUrl = CronitorOptions.DefaultIngestUrl };
        var log = new TestLogger();
        using var transport = new IngestTransport(options, log, new IngestHosts(), () => new HttpMessageInvoker(new GatedHandler(gate.Task)), ownsHttp: true, capacity: 2);
        transport.ExitFlushTimeout = TimeSpan.Zero;

        var queued = Enumerable.Range(0, 10).Count(i => transport.Submit(new Dictionary<string, object?>(), i.ToString()));

        // The worker may already hold the first event, which frees its place in the queue.
        Assert.InRange(queued, 2, 3);
        Assert.Equal(10 - queued, transport.Dropped);
        Assert.Single(log.Entries, e => e.Message.Contains("queue is full"));
        gate.SetResult(true);
    }

    [Fact]
    public void An_event_over_the_size_limit_loses_source_context_then_extra_then_frames()
    {
        Dictionary<string, object?> Frame(string line) => new()
        {
            ["function"] = "Run",
            ["context_line"] = line,
            ["pre_context"] = new List<object?> { new string('p', 1000) },
            ["post_context"] = new List<object?> { new string('q', 1000) },
        };

        Dictionary<string, object?> Event(int frames, int extraBytes) => new()
        {
            ["extra"] = new Dictionary<string, object?> { ["big"] = new string('e', extraBytes) },
            ["exception"] = new Dictionary<string, object?>
            {
                ["values"] = new List<object?>
                {
                    new Dictionary<string, object?>
                    {
                        ["stacktrace"] = new Dictionary<string, object?>
                        {
                            ["frames"] = Enumerable.Range(0, frames).Select(_ => (object?)Frame(new string('c', 1000))).ToList(),
                        },
                    },
                },
            },
        };

        var contextOnly = System.Text.Json.JsonDocument.Parse(Envelope.EventBytes(Event(100, 10))).RootElement;
        var frame = contextOnly.GetProperty("exception").GetProperty("values")[0].GetProperty("stacktrace").GetProperty("frames")[0];
        Assert.False(frame.TryGetProperty("pre_context", out _));
        Assert.Equal(new string('e', 10), contextOnly.GetProperty("extra").GetProperty("big").GetString());
        Assert.StartsWith("source context dropped:", contextOnly.GetProperty("extra").GetProperty("_trimmed").GetString());

        var all = Envelope.EventBytes(Event(2000, 950_000));
        var trimmed = System.Text.Json.JsonDocument.Parse(all).RootElement;
        Assert.InRange(all.Length, 1, Envelope.MaxEventBytes);
        Assert.Equal(20, trimmed.GetProperty("exception").GetProperty("values")[0].GetProperty("stacktrace").GetProperty("frames").GetArrayLength());
        Assert.False(trimmed.GetProperty("extra").TryGetProperty("big", out _));
        Assert.Equal(
            "source context dropped; extra dropped; frames cut to the last 20 per exception: event over 200 KB",
            trimmed.GetProperty("extra").GetProperty("_trimmed").GetString());
    }

    [Fact]
    public void Events_are_trimmed_to_a_size_the_server_queues_and_stores()
    {
        // The server puts the gzipped, base64-encoded event into one queue message of 240 KiB,
        // drops what does not fit while still answering 200, and stores at most 256 KiB.
        const int serverQueueMessage = 240 * 1024;
        Assert.Equal(200 * 1024, Envelope.MaxEventBytes);

        using var harness = new CaptureHarness();
        var random = new Random(7);
        string Blob(int length)
        {
            const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
            var text = new System.Text.StringBuilder(length);
            for (var i = 0; i < length; i++)
            {
                text.Append(alphabet[random.Next(alphabet.Length)]);
            }

            return text.ToString();
        }

        // 1: about 400 KB of compressible extra, with breadcrumbs and a custom context.
        for (var i = 0; i < 20; i++)
        {
            harness.Client.AddBreadcrumb("step " + i, category: "limits");
        }

        harness.Client.SetContext("order", new Dictionary<string, object?> { ["id"] = 1001 });
        var rows = new Dictionary<string, object?>();
        for (var i = 0; i < 100; i++)
        {
            rows["row" + i] = string.Concat(Enumerable.Repeat($"order {i} line item quantity 2 price 49.95 status pending; ", 70));
        }

        harness.Client.CaptureException(new InvalidOperationException("compressible extra"), new CaptureOptions { Extra = rows });

        // 2: about 480 KB of values that compress badly (ids, hashes, tokens), as extra.
        var blobs = Enumerable.Range(0, 120).Select(_ => Blob(4000)).ToList();
        harness.Client.CaptureException(
            new InvalidOperationException("incompressible extra"),
            new CaptureOptions { Extra = new Dictionary<string, object?> { ["Blobs"] = blobs } });

        // 3: the same values as request data on a pushed scope.
        using (harness.Client.PushScope())
        {
            harness.Client.ConfigureScope(s => s.Request = new CronitorRequest { Url = "https://api.example.com/upload", Method = "POST", Data = blobs });
            harness.Client.CaptureException(new InvalidOperationException("incompressible request data"));
        }

        var envelopes = harness.Envelopes();
        Assert.Equal(3, envelopes.Count);
        Assert.All(envelopes, envelope =>
        {
            Assert.InRange(envelope.PayloadBytes, 1, Envelope.MaxEventBytes);
            Assert.InRange(Convert.ToBase64String(envelope.Request.Bytes!).Length, 1, serverQueueMessage - (16 * 1024));
            Assert.Equal(1001, envelope.Event.GetProperty("contexts").GetProperty("order").GetProperty("id").GetInt32());
            Assert.EndsWith(": event over 200 KB", envelope.Event.GetProperty("extra").GetProperty("_trimmed").GetString());
        });

        // Dropping extra is enough for the first two, so their breadcrumbs stay.
        Assert.Contains("extra dropped", envelopes[0].Event.GetProperty("extra").GetProperty("_trimmed").GetString());
        Assert.False(envelopes[0].Event.GetProperty("extra").TryGetProperty("row0", out _));
        Assert.Equal(20, envelopes[0].Event.GetProperty("breadcrumbs").GetProperty("values").GetArrayLength());
        Assert.Contains("extra dropped", envelopes[1].Event.GetProperty("extra").GetProperty("_trimmed").GetString());
        Assert.Equal(20, envelopes[1].Event.GetProperty("breadcrumbs").GetProperty("values").GetArrayLength());

        // Breadcrumbs come before request details in the trim order, so the third loses both.
        Assert.Contains("breadcrumbs dropped; request details dropped", envelopes[2].Event.GetProperty("extra").GetProperty("_trimmed").GetString());
        var request = envelopes[2].Event.GetProperty("request");
        Assert.Equal("https://api.example.com/upload", request.GetProperty("url").GetString());
        Assert.False(request.TryGetProperty("data", out _));
    }

    private sealed class GatedHandler : HttpMessageHandler
    {
        private readonly Task _gate;

        public GatedHandler(Task gate) => _gate = gate;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await _gate.WaitAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }
}

/// <summary>An HTTP server on a free loopback port that records "METHOD /path" of each request.</summary>
public sealed class LoopbackServer : IDisposable
{
    private readonly HttpListener _listener = new();
    private readonly List<string> _requests = new();
    private readonly Func<HttpListenerRequest, (int Status, Dictionary<string, string> Headers)> _respond;

    public LoopbackServer(Func<HttpListenerRequest, (int Status, Dictionary<string, string> Headers)> respond)
    {
        _respond = respond;
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        Url = $"http://127.0.0.1:{port}";
        _listener.Prefixes.Add(Url + "/");
        _listener.Start();
        _ = Task.Run(ServeAsync);
    }

    public string Url { get; }

    public List<string> Requests
    {
        get
        {
            lock (_requests)
            {
                return _requests.ToList();
            }
        }
    }

    public void Dispose() => _listener.Close();

    private async Task ServeAsync()
    {
        while (_listener.IsListening)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync();
            }
            catch (Exception)
            {
                return;
            }

            lock (_requests)
            {
                _requests.Add($"{context.Request.HttpMethod} {context.Request.Url!.AbsolutePath}");
            }

            var (status, headers) = _respond(context.Request);
            context.Response.StatusCode = status;
            foreach (var header in headers)
            {
                context.Response.Headers[header.Key] = header.Value;
            }

            context.Response.Close();
        }
    }
}
