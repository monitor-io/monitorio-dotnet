using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Monitorio.AspNetCore.Tests;

/// <summary>URLs inside query values, header values and body values.</summary>
public class UrlValueFilterTests
{
    private static void MapEndpoints(WebApplication web)
    {
        web.MapGet("/boom", string () => throw new InvalidOperationException("url boom"));
        web.MapPost("/boom", async (HttpContext ctx) =>
        {
            using var reader = new StreamReader(ctx.Request.Body);
            _ = await reader.ReadToEndAsync();
            throw new InvalidOperationException("url boom");
        });
    }

    [Theory]
    [InlineData(false, "email=[Filtered]&page=[Filtered]&flag&empty=&token=[Filtered]", "https://app.example/r?q=[Filtered]&ok=[Filtered]")]
    [InlineData(true, "email=bob%40example.com&page=2&flag&empty=&token=[Filtered]", "https://app.example/r?q=hello&ok=1")]
    public async Task WithoutPersonalDataNoQueryValueOfTheRequestIsSent(bool sendDefaultPii, string expectedQuery, string expectedReferer)
    {
        await using var app = await KestrelTestApp.StartAsync(configureCore: o => o.SendDefaultPii = sendDefaultPii, configureApp: MapEndpoints);
        using var message = new HttpRequestMessage(HttpMethod.Get, "/boom?email=bob%40example.com&page=2&flag&empty=&token=t-1");
        message.Headers.TryAddWithoutValidation("Referer", "https://app.example/r?q=hello&ok=1");
        using var response = await app.Http.SendAsync(message);
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);

        var ev = app.Harness.Event();
        var request = ev.GetProperty("request");
        Assert.Equal(expectedQuery, request.GetProperty("query_string").GetString());
        Assert.Equal(expectedReferer, request.GetProperty("headers").GetProperty("Referer").GetString());

        // The URL, the transaction and the request breadcrumb never held the query.
        Assert.DoesNotContain("?", request.GetProperty("url").GetString());
        Assert.DoesNotContain("?", ev.GetProperty("transaction").GetString());
        var crumb = ev.GetProperty("breadcrumbs").GetProperty("values").EnumerateArray().Single(c => c.GetProperty("category").GetString() == "http");
        Assert.Equal("GET /boom", crumb.GetProperty("message").GetString());
        Assert.DoesNotContain("?", crumb.GetProperty("data").GetProperty("url").GetString());
    }

    [Fact]
    public async Task TheUserAndPasswordOfAUrlInsideAQueryValueOrAUrlHeaderAreFiltered()
    {
        await using var app = await KestrelTestApp.StartAsync(configureCore: o => o.SendDefaultPii = true, configureApp: MapEndpoints);
        using var message = new HttpRequestMessage(
            HttpMethod.Get,
            "/boom?next=https%3A%2F%2Fnx%3Apw-1%40b.example%2Fx%3Fpage%3D3&page=2");
        message.Headers.TryAddWithoutValidation("Referer", "https://ref:pw-2@app.example/r?ok=1");
        using var response = await app.Http.SendAsync(message);
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);

        var request = app.Harness.Event().GetProperty("request");
        Assert.Equal(
            "next=https%3A%2F%2F%5BFiltered%5D%40b.example%2Fx%3Fpage%3D3&page=2",
            request.GetProperty("query_string").GetString());
        Assert.Equal("https://[Filtered]@app.example/r?ok=1", request.GetProperty("headers").GetProperty("Referer").GetString());
        Assert.DoesNotContain("pw-", request.GetRawText());
    }

    [Fact]
    public async Task AnyHeaderWhoseValueIsAUrlIsFilteredLikeTheReferer()
    {
        await using var app = await KestrelTestApp.StartAsync(configureCore: o => o.SendDefaultPii = true, configureApp: MapEndpoints);
        using var message = new HttpRequestMessage(HttpMethod.Get, "/boom");
        message.Headers.TryAddWithoutValidation("X-Callback", "https://cb:pw-3@hooks.example/h?token=t-1&ok=1");
        message.Headers.TryAddWithoutValidation("X-Return-To", "https://app.example/back?code=c-1");
        message.Headers.TryAddWithoutValidation("X-Plain", "token=kept-as-a-value");
        using var response = await app.Http.SendAsync(message);
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);

        var headers = app.Harness.Event().GetProperty("request").GetProperty("headers");
        Assert.Equal("https://[Filtered]@hooks.example/h?token=[Filtered]&ok=1", headers.GetProperty("X-Callback").GetString());
        Assert.Equal("https://app.example/back?code=[Filtered]", headers.GetProperty("X-Return-To").GetString());
        Assert.Equal("token=kept-as-a-value", headers.GetProperty("X-Plain").GetString());
    }

    [Fact]
    public async Task AUrlInsideACapturedBodyValueLosesItsPasswordAndItsCredentialQueryValues()
    {
        await using var app = await KestrelTestApp.StartAsync(
            configureAspNetCore: a => a.CaptureRequestBody = true,
            configureApp: MapEndpoints);
        var json = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["callback"] = "https://cb:pw-4@hooks.example/h?token=t-2&ok=1",
            ["mirrors"] = new[] { "ftp://u:pw-5@files.example/a", "plain text" },
        });

        using var response = await app.Http.PostAsync("/boom", new StringContent(json, Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        using var form = await app.Http.PostAsync("/boom", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["return"] = "https://f:pw-6@x.example/?ok=1",
        }));

        var envelopes = app.Harness.Envelopes();
        var data = envelopes[0].Event.GetProperty("request").GetProperty("data");
        Assert.Equal("https://[Filtered]@hooks.example/h?token=[Filtered]&ok=1", data.GetProperty("callback").GetString());
        Assert.Equal("ftp://[Filtered]@files.example/a", data.GetProperty("mirrors")[0].GetString());
        Assert.Equal("plain text", data.GetProperty("mirrors")[1].GetString());
        var formData = envelopes[1].Event.GetProperty("request").GetProperty("data");
        Assert.Equal("https://[Filtered]@x.example/?ok=1", formData.GetProperty("return").GetString());
    }
}
