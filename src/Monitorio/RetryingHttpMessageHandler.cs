using System;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace Monitorio;

/// <summary>
/// Retries requests that fail with a connection error or a 5xx response, using
/// exponential backoff (<c>backoff * 2^attempt</c>, 0.3s base by default).
/// </summary>
public sealed class RetryingHttpMessageHandler : DelegatingHandler
{
    private static readonly ConditionalWeakTable<HttpRequestMessage, object> ConnectionRetriesSkipped = new();

    /// <summary>Creates the handler around <paramref name="innerHandler"/>.</summary>
    public RetryingHttpMessageHandler(HttpMessageHandler innerHandler, int retries = 3, TimeSpan? backoff = null)
        : this(retries, backoff)
    {
        InnerHandler = innerHandler ?? throw new ArgumentNullException(nameof(innerHandler));
    }

    /// <summary>
    /// Creates the handler without an inner handler, for pipelines that assign
    /// <see cref="DelegatingHandler.InnerHandler"/> later, such as <c>IHttpClientFactory</c>.
    /// </summary>
    public RetryingHttpMessageHandler(int retries = 3, TimeSpan? backoff = null)
    {
        if (retries < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(retries));
        }

        Retries = retries;
        Backoff = backoff ?? TimeSpan.FromMilliseconds(300);
    }

    /// <summary>Maximum number of retries after the first attempt.</summary>
    public int Retries { get; }

    /// <summary>Base delay; doubled on every retry.</summary>
    public TimeSpan Backoff { get; }

    /// <summary>
    /// Marks a request whose connection error is thrown at the first attempt, for a sender that
    /// tries each of several hosts once. Its 5xx responses are retried like any other.
    /// </summary>
    internal static void SkipConnectionRetries(HttpRequestMessage request) =>
        ConnectionRetriesSkipped.Add(request, request);

    /// <inheritdoc />
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            HttpResponseMessage? response = null;
            Exception? failure = null;
            try
            {
                response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
                if ((int)response.StatusCode < 500 || attempt >= Retries)
                {
                    return response;
                }
            }
            catch (HttpRequestException ex)
            {
                failure = ex;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // HttpClient.Timeout surfaces as a TaskCanceledException; treat like a connection error.
                failure = new HttpRequestException("The request timed out.");
            }

            if (failure is not null && (attempt >= Retries || ConnectionRetriesSkipped.TryGetValue(request, out _)))
            {
                throw failure;
            }

            response?.Dispose();
            var delay = TimeSpan.FromTicks(Backoff.Ticks * (1L << attempt));
            if (delay > TimeSpan.Zero)
            {
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            }
        }
    }
}
