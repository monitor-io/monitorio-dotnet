using System;
using System.Diagnostics;
using System.Net.Http;
using System.Threading.Tasks;

namespace Cronitor;

/// <summary>
/// Chooses the hosts a telemetry ping or an error event is sent to. One of Cronitor's own
/// ingest URLs stands for the hosts of its region, tried in order until one answers; any other
/// ingest URL is used alone. A later host that answered is where requests start for
/// <see cref="Memory"/> from that answer.
/// </summary>
internal sealed class IngestHosts
{
    public static readonly TimeSpan Memory = TimeSpan.FromMinutes(5);

    // cronitor.io takes pings and no error events.
    private static readonly string[] UsPings = { "https://ingest.monitor.io", "https://cronitor.link", "https://cronitor.io" };
    private static readonly string[] UsEvents = { "https://ingest.monitor.io", "https://cronitor.link" };
    private static readonly string[] Eu = { "https://eu.ingest.monitor.io", "https://eu.cronitor.link" };

    private volatile Answer? _answered;

    /// <summary>The base URLs a ping is tried on, in order.</summary>
    public static string[] Pings(string? ingestUrl) =>
        Region(ingestUrl, UsPings) ?? new[] { IngestEndpoint.BaseUrl(ingestUrl) };

    /// <summary>
    /// The base URLs an error event is tried on, in order: <paramref name="custom"/> alone
    /// when the ingest URL is not one of Cronitor's.
    /// </summary>
    public static string[] Events(string? ingestUrl, string custom) =>
        Region(ingestUrl, UsEvents) ?? new[] { custom };

    /// <summary>
    /// Sends one request to the first of <paramref name="hosts"/> that answers: the remembered
    /// host when it is one of them, then the others in order. <paramref name="send"/> gets a
    /// base URL and whether another host follows it. Without an HTTP response the next host is
    /// tried; any response is returned, and so is thrown what the last host fails with.
    /// </summary>
    public async Task<HttpResponseMessage> SendAsync(string[] hosts, Func<string, bool, Task<HttpResponseMessage>> send)
    {
        var start = Start(hosts);
        for (var attempt = 0; ; attempt++)
        {
            var index = attempt == 0 ? start : attempt <= start ? attempt - 1 : attempt;
            var hasNext = attempt < hosts.Length - 1;
            try
            {
                var response = await send(hosts[index], hasNext).ConfigureAwait(false);
                if (attempt > 0)
                {
                    // The first host of the list needs no memory to be where requests start.
                    _answered = index == 0 ? null : new Answer(hosts[index], Stopwatch.GetTimestamp());
                }

                return response;
            }
            catch (Exception ex) when (hasNext && NoResponse(ex))
            {
            }
        }
    }

    private static string[]? Region(string? ingestUrl, string[] us)
    {
        var url = IngestEndpoint.BaseUrl(ingestUrl);
        bool Has(string[] hosts) => Array.Exists(hosts, host => string.Equals(host, url, StringComparison.OrdinalIgnoreCase));
        return Has(UsEvents) ? us : Has(Eu) ? Eu : null;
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
