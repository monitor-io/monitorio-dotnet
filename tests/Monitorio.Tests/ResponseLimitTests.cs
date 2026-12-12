using System.Net;
using System.Net.Http.Headers;
using System.Text;

namespace Monitorio.Tests;

public class ResponseLimitTests
{
    private const string Key = "nightly-import";
    private const long Endless = 100_000_000;

    private static (MonitorioClient Client, FakeHttpMessageHandler Http) Build(Action<MonitorioOptions>? configure = null)
    {
        var http = new FakeHttpMessageHandler();
        var options = new MonitorioOptions
        {
            ApiKey = "0123456789abcdef0123456789abcdef",
            ApiVersion = null,
            Environment = null,
            CaptureUnhandledExceptions = false,
            RetryBackoff = TimeSpan.Zero,
        };
        configure?.Invoke(options);
        return (new MonitorioClient(options, http), http);
    }

    private static HttpResponseMessage Streamed(HttpStatusCode status, Stream body) =>
        new(status) { Content = new StreamContent(body) };

    [Fact]
    public async Task A_ping_does_not_read_the_response_body()
    {
        var (client, http) = Build();
        using var body = new CountingStream(Endless);
        http.Respond(_ => Streamed(HttpStatusCode.OK, body));

        using (client)
        {
            Assert.True(await client.Monitor(Key).PingAsync());
        }

        Assert.Equal(0, body.BytesRead);
    }

    [Fact]
    public async Task A_failed_ping_does_not_read_the_response_body_either()
    {
        var (client, http) = Build(o => o.Retries = 0);
        using var body = new CountingStream(Endless);
        http.Respond(_ => Streamed(HttpStatusCode.InternalServerError, body));

        using (client)
        {
            Assert.False(await client.Monitor(Key).PingAsync());
        }

        Assert.Equal(0, body.BytesRead);
    }

    [Fact]
    public void An_error_event_sent_through_an_HttpClient_does_not_read_the_response_body()
    {
        var http = new FakeHttpMessageHandler();
        using var body = new CountingStream(Endless);
        http.Respond(_ => Streamed(HttpStatusCode.OK, body));
        using var httpClient = new HttpClient(http);
        var options = new MonitorioOptions
        {
            ApiKey = null,
            IngestKey = "0123456789abcdef0123456789abcdef",
            IngestUrl = MonitorioOptions.DefaultIngestUrl,
            Environment = null,
            Release = null,
            CaptureUnhandledExceptions = false,
        };

        using (var client = new MonitorioClient(httpClient, options))
        {
            Assert.NotNull(client.CaptureMessage("sent through the application's HttpClient"));
            Assert.True(client.Flush(TimeSpan.FromSeconds(10)));
        }

        lock (http.Requests)
        {
            Assert.Single(http.Requests);
        }

        Assert.Equal(0, body.BytesRead);
    }

    [Fact]
    public async Task An_API_response_over_the_limit_fails_and_is_not_read_to_its_end()
    {
        var (client, http) = Build();
        using var body = new CountingStream(Endless);
        http.Respond(_ => Streamed(HttpStatusCode.OK, body));

        using (client)
        {
            var ex = await Assert.ThrowsAsync<HttpRequestException>(() => client.AsYamlAsync());
            Assert.Contains("larger than", ex.Message);
        }

        Assert.InRange(body.BytesRead, 1, MonitorioClient.MaxResponseBytes + (64 * 1024));
    }

    [Fact]
    public async Task An_API_response_that_announces_a_length_over_the_limit_is_not_read()
    {
        var (client, http) = Build();
        using var body = new CountingStream(Endless);
        http.Respond(_ =>
        {
            var response = Streamed(HttpStatusCode.OK, body);
            response.Content.Headers.ContentLength = Endless;
            return response;
        });

        using (client)
        {
            await Assert.ThrowsAsync<HttpRequestException>(() => client.AsYamlAsync());
        }

        Assert.Equal(0, body.BytesRead);
    }

    [Fact]
    public async Task Of_an_error_response_only_the_first_64_KB_are_kept()
    {
        var (client, http) = Build();
        using var body = new CountingStream(Endless);
        http.Respond(_ => Streamed(HttpStatusCode.BadRequest, body));

        using (client)
        {
            var ex = await Assert.ThrowsAsync<ApiValidationException>(
                () => client.PutAsync(new object[] { new Dictionary<string, object?> { ["key"] = Key } }));
            Assert.Equal(new string('a', MonitorioClient.MaxErrorResponseBytes), ex.Message);
        }

        Assert.InRange(body.BytesRead, MonitorioClient.MaxErrorResponseBytes, MonitorioClient.MaxErrorResponseBytes + (64 * 1024));
    }

    [Fact]
    public async Task A_streamed_response_within_the_limit_is_returned_whole_with_its_encoding()
    {
        var (client, http) = Build();
        const string Yaml = "jobs:\n  nightly-import:\n    note: über café\n";
        http.Respond(_ =>
        {
            var response = Streamed(HttpStatusCode.OK, new MemoryStream(Encoding.Latin1.GetBytes(Yaml)));
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/yaml") { CharSet = "iso-8859-1" };
            return response;
        });

        using (client)
        {
            Assert.Equal(Yaml, await client.AsYamlAsync());
        }
    }

    [Fact]
    public async Task A_body_that_stalls_ends_with_the_timeout_even_when_its_stream_ignores_cancellation()
    {
        var (client, http) = Build(o => o.Timeout = TimeSpan.FromMilliseconds(200));
        using var body = new StalledStream();
        http.Respond(_ => Streamed(HttpStatusCode.OK, body));

        using (client)
        {
            var ex = await Assert.ThrowsAsync<HttpRequestException>(() => client.AsYamlAsync());
            Assert.Contains("timed out", ex.Message);
        }

        Assert.True(body.Disposed);
    }

    [Fact]
    public async Task Cancelling_while_the_body_is_read_throws_the_cancellation()
    {
        var (client, http) = Build();
        using var body = new StalledStream();
        http.Respond(_ => Streamed(HttpStatusCode.OK, body));
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        using (client)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.AsYamlAsync(cancel.Token));
        }

        Assert.True(body.Disposed);
    }

    /// <summary>Serves the letter "a" up to a length, without a known length, and counts what was read.</summary>
    private sealed class CountingStream : Stream
    {
        private readonly long _length;
        private long _read;

        public CountingStream(long length) => _length = length;

        public long BytesRead => Interlocked.Read(ref _read);

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var take = (int)Math.Min(count, _length - Interlocked.Read(ref _read));
            if (take <= 0)
            {
                return 0;
            }

            Array.Fill(buffer, (byte)'a', offset, take);
            Interlocked.Add(ref _read, take);
            return take;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            Task.FromResult(Read(buffer, offset, count));

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var take = (int)Math.Min(buffer.Length, _length - Interlocked.Read(ref _read));
            if (take <= 0)
            {
                return new ValueTask<int>(0);
            }

            buffer.Span.Slice(0, take).Fill((byte)'a');
            Interlocked.Add(ref _read, take);
            return new ValueTask<int>(take);
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>Never returns data and does not watch the cancellation token: a read ends only when the stream is disposed.</summary>
    private sealed class StalledStream : Stream
    {
        private readonly TaskCompletionSource<int> _blocked = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool Disposed => _blocked.Task.IsFaulted;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => _blocked.Task;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => new(_blocked.Task);

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            _blocked.TrySetException(new ObjectDisposedException(nameof(StalledStream)));
            base.Dispose(disposing);
        }
    }
}
