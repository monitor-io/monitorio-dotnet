using System.Net;

namespace Monitorio.Tests;

/// <summary>
/// Records every request and answers each with the next scripted response.
/// </summary>
public sealed class FakeHttpMessageHandler : HttpMessageHandler
{
    private readonly Queue<Func<HttpRequestMessage, HttpResponseMessage>> _responses = new();

    public List<RecordedRequest> Requests { get; } = new();

    public FakeHttpMessageHandler Respond(HttpStatusCode status, string body = "", string contentType = "application/json")
    {
        return Respond(_ => new HttpResponseMessage(status)
        {
            Content = new StringContent(body, System.Text.Encoding.UTF8, contentType),
        });
    }

    public FakeHttpMessageHandler Respond(Func<HttpRequestMessage, HttpResponseMessage> factory)
    {
        lock (Requests)
        {
            _responses.Enqueue(factory);
        }

        return this;
    }

    public FakeHttpMessageHandler Throw(Exception exception)
    {
        return Respond(_ => throw exception);
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var bytes = request.Content is null ? null : await request.Content.ReadAsByteArrayAsync(cancellationToken);
        var body = bytes is null ? null : System.Text.Encoding.UTF8.GetString(bytes);
        Func<HttpRequestMessage, HttpResponseMessage>? respond;
        lock (Requests)
        {
            Requests.Add(new RecordedRequest(request, body) { Bytes = bytes });
            respond = _responses.Count == 0 ? null : _responses.Dequeue();
        }

        return respond is null
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") }
            : respond(request);
    }
}

public sealed record RecordedRequest(HttpRequestMessage Message, string? Body)
{
    public byte[]? Bytes { get; init; }

    public HttpMethod Method => Message.Method;

    public Uri Uri => Message.RequestUri!;

    public string Path => Uri.GetLeftPart(UriPartial.Path);

    public string? Header(string name) =>
        Message.Headers.TryGetValues(name, out var values)
            ? string.Join(name.Equals("User-Agent", StringComparison.OrdinalIgnoreCase) ? " " : ",", values)
            : null;

    public string? ContentType => Message.Content?.Headers.ContentType?.ToString();

    /// <summary>Query parameters, preserving repeated keys.</summary>
    public List<KeyValuePair<string, string>> Query
    {
        get
        {
            var list = new List<KeyValuePair<string, string>>();
            var q = Uri.Query.TrimStart('?');
            if (q.Length == 0)
            {
                return list;
            }

            foreach (var part in q.Split('&'))
            {
                var idx = part.IndexOf('=');
                var key = Uri.UnescapeDataString(idx < 0 ? part : part[..idx]).Replace('+', ' ');
                var value = idx < 0 ? "" : Uri.UnescapeDataString(part[(idx + 1)..].Replace('+', ' '));
                list.Add(new KeyValuePair<string, string>(key, value));
            }

            return list;
        }
    }

    public string? QueryValue(string key) => Query.FirstOrDefault(kv => kv.Key == key).Value;

    public List<string> QueryValues(string key) => Query.Where(kv => kv.Key == key).Select(kv => kv.Value).ToList();
}
