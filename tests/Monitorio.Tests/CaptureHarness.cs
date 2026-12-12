using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace Monitorio.Tests;

/// <summary>A client with an ingest key whose pings and envelopes go to a <see cref="FakeHttpMessageHandler"/>.</summary>
public sealed class CaptureHarness : IDisposable
{
    public const string ApiKey = "harness-api-key";
    public const string IngestKey = "0123456789abcdef0123456789abcdef";

    public CaptureHarness(Action<MonitorioOptions>? configure = null, HttpMessageHandler? handler = null)
    {
        var options = new MonitorioOptions
        {
            ApiKey = ApiKey,
            ApiVersion = null,
            Environment = null,
            IngestKey = IngestKey,
            IngestUrl = MonitorioOptions.DefaultIngestUrl,
            IngestTimeout = TimeSpan.FromSeconds(5),
            Release = null,
            CaptureUnhandledExceptions = false,
            RetryBackoff = TimeSpan.Zero,
        };
        configure?.Invoke(options);
        Client = new MonitorioClient(options, handler ?? Http, Log);
    }

    public MonitorioClient Client { get; }

    public FakeHttpMessageHandler Http { get; } = new();

    public TestLogger Log { get; } = new();

    /// <summary>Flushes, then returns every envelope posted so far, oldest first.</summary>
    public List<SentEnvelope> Envelopes()
    {
        Assert.True(Client.Flush(TimeSpan.FromSeconds(10)));
        lock (Http.Requests)
        {
            return Http.Requests.Where(r => r.Method == HttpMethod.Post && r.Path.EndsWith("/e", StringComparison.Ordinal))
                .Select(r => SentEnvelope.Parse(r))
                .ToList();
        }
    }

    /// <summary>The event of the only envelope posted so far.</summary>
    public JsonElement Event() => Assert.Single(Envelopes()).Event;

    public void Dispose() => Client.Dispose();
}

/// <summary>One decoded envelope: its header line, its item header line and the event.</summary>
public sealed record SentEnvelope(RecordedRequest Request, JsonElement Header, JsonElement ItemHeader, JsonElement Event, int PayloadBytes)
{
    public static SentEnvelope Parse(RecordedRequest request) => Parse(request, request.Bytes!);

    public static SentEnvelope Parse(RecordedRequest request, byte[] gzipped)
    {
        using var input = new GZipStream(new MemoryStream(gzipped), CompressionMode.Decompress);
        using var raw = new MemoryStream();
        input.CopyTo(raw);
        var bytes = raw.ToArray();

        var firstBreak = Array.IndexOf(bytes, (byte)'\n');
        var secondBreak = Array.IndexOf(bytes, (byte)'\n', firstBreak + 1);
        Assert.Equal((byte)'\n', bytes[^1]);
        var payload = bytes[(secondBreak + 1)..^1];
        return new SentEnvelope(
            request,
            JsonDocument.Parse(Encoding.UTF8.GetString(bytes, 0, firstBreak)).RootElement,
            JsonDocument.Parse(Encoding.UTF8.GetString(bytes, firstBreak + 1, secondBreak - firstBreak - 1)).RootElement,
            JsonDocument.Parse(payload).RootElement,
            payload.Length);
    }

    public JsonElement Exceptions => Event.GetProperty("exception").GetProperty("values");

    public string? Tag(string name) =>
        Event.GetProperty("tags").TryGetProperty(name, out var value) ? value.GetString() : null;
}
