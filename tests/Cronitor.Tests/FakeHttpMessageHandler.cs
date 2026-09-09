using System.Net;

namespace Cronitor.Tests;

/// <summary>
/// Records every request and answers each with the next scripted response.
/// </summary>
public sealed class FakeHttpMessageHandler : HttpMessageHandler
{
    private readonly Queue<Func<HttpRequestMessage, HttpResponseMessage>> _responses = new();

    public List<RecordedRequest> Requests { get; } = new();

    public FakeHttpMessageHandler Respond(HttpStatusCode status, string body = "", string contentType = "application/json")
    {
        _responses.Enqueue(_ => new HttpResponseMessage(status)
        {
            Content = new StringContent(body, System.Text.Encoding.UTF8, contentType),
        });
        return this;
    }

    public FakeHttpMessageHandler Respond(Func<HttpRequestMessage, HttpResponseMessage> factory)
    {
        _responses.Enqueue(factory);
        return this;
    }

    public FakeHttpMessageHandler Throw(Exception exception)
    {
        _responses.Enqueue(_ => throw exception);
        return this;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        Requests.Add(new RecordedRequest(request, body));
        if (_responses.Count == 0)
        {
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
        }

        return _responses.Dequeue()(request);
    }
}

public sealed record RecordedRequest(HttpRequestMessage Message, string? Body)
{
    public HttpMethod Method => Message.Method;

    public Uri Uri => Message.RequestUri!;

    public string Path => Uri.GetLeftPart(UriPartial.Path);

    public string? Header(string name) =>
        Message.Headers.TryGetValues(name, out var values) ? string.Join(",", values) : null;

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
