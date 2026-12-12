using System;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Xunit;

namespace Monitorio.Tests;

public class RetryingHttpMessageHandlerTests
{
    [Fact]
    public async Task Factory_style_constructor_retries_once_inner_handler_is_attached()
    {
        var fake = new FakeHttpMessageHandler()
            .Respond(HttpStatusCode.InternalServerError)
            .Respond(HttpStatusCode.OK, "ok");

        // Mirrors IHttpClientFactory, which constructs the DelegatingHandler
        // without an inner handler and assigns InnerHandler afterwards.
        var retrying = new RetryingHttpMessageHandler(retries: 3, backoff: TimeSpan.Zero) { InnerHandler = fake };
        using var http = new HttpClient(retrying);

        var response = await http.GetAsync("https://example.test/");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, fake.Requests.Count);
    }
}
