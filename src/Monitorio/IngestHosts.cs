using System;
using System.Diagnostics;
using System.Net.Http;
using System.Threading.Tasks;

namespace Monitorio;

/// <summary>
/// Chooses the hosts a telemetry ping or an error event is sent to. One of Monitor.io's own
/// ingest URLs stands for the hosts of its region, tried in order until one answers; any other
/// ingest URL is used alone. A later host that answered is where requests start for
/// <see cref="Memory"/> from that answer.
/// </summary>
internal sealed class IngestHosts
{
    public static readonly TimeSpan Memory = TimeSpan.FromMinutes(5);

    private static readonly string[] Us = { "https://ingest.monitor.io", "https://cronitor.link", "https://monitor.io" };
    private static readonly string[] Eu = { "https://eu.ingest.monitor.io", "https://eu.cronitor.link" };

    private volatile Answer? _answered;

    /// <summary>
    /// The base URLs a ping or an error event is tried on, in order: the hosts of a region for
    /// one of Monitor.io's ingest URLs, <paramref name="custom"/> alone for any other.
    /// </summary>
    public static string[] For(string? ingestUrl, string custom)
    {
        var url = IngestEndpoint.BaseUrl(ingestUrl);
        bool Is(string host) => string.Equals(host, url, StringComparison.OrdinalIgnoreCase);

        // The last US host is a fallback only: as an ingest URL it is used alone.
        return Is(Us[0]) || Is(Us[1]) ? Us : Array.Exists(Eu, Is) ? Eu : new[] { custom };
    }

    /// <summary>
    /// Sends one request to the first of <paramref name="hosts"/> that answers: the remembered
    /// host when it is one of them, then the others in order. <paramref name="send"/> gets a
    /// base URL and is called once for a host. Without an HTTP response the next host is tried;
    /// any response is returned, and so is thrown what the last host fails with.
    /// </summary>
    public async Task<HttpResponseMessage> SendAsync(string[] hosts, Func<string, Task<HttpResponseMessage>> send)
    {
        var start = Start(hosts);
        for (var attempt = 0; ; attempt++)
        {
            var index = attempt == 0 ? start : attempt <= start ? attempt - 1 : attempt;
            try
            {
                var response = await send(hosts[index]).ConfigureAwait(false);
                if (attempt > 0)
                {
                    // The first host of the list needs no memory to be where requests start.
                    _answered = index == 0 ? null : new Answer(hosts[index], Stopwatch.GetTimestamp());
                }

                return response;
            }
            catch (Exception ex) when (attempt < hosts.Length - 1 && NoResponse(ex))
            {
            }
        }
    }

    private int Start(string[] hosts)
    {
        var answered = _answered;
        return answered is null || Stopwatch.GetTimestamp() - answered.At >= Memory.TotalSeconds * Stopwatch.Frequency
            ? 0
            : Math.Max(0, Array.IndexOf(hosts, answered.Url));
    }

    // A timeout arrives as one of these two: the senders throw them when their own timeout
    // ends a request, and an OperationCanceledException only when their caller cancelled.
    private static bool NoResponse(Exception exception) =>
#if NET8_0_OR_GREATER
        exception is TimeoutException or HttpRequestException { StatusCode: null };
#else
        exception is TimeoutException or HttpRequestException;
#endif

    private sealed class Answer
    {
        public Answer(string url, long at)
        {
            Url = url;
            At = at;
        }

        public string Url { get; }

        public long At { get; }
    }
}
