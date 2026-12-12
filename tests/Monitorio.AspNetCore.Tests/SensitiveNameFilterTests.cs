using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Monitorio.AspNetCore.Tests;

/// <summary>One application for every test of <see cref="SensitiveNameFilterTests"/>: <c>GET /boom</c> fails, so each request gives one event.</summary>
public sealed class FailingEndpointFixture : IAsyncLifetime
{
    private KestrelTestApp? _app;

    // With SendDefaultPii off every query value is filtered, whatever its name. The name rules
    // tested here decide what is filtered when it is on.
    public async Task InitializeAsync() =>
        _app = await KestrelTestApp.StartAsync(
            configureCore: o => o.SendDefaultPii = true,
            configureApp: web => web.MapGet("/boom", string () => throw new InvalidOperationException("query boom")));

    public async Task DisposeAsync()
    {
        if (_app is not null)
        {
            await _app.DisposeAsync();
        }
    }

    /// <summary>Sends the query to the failing endpoint and returns <c>request.query_string</c> of its event.</summary>
    public async Task<string?> CapturedQueryStringAsync(string query)
    {
        var marker = Guid.NewGuid().ToString("N");
        using var message = new HttpRequestMessage(HttpMethod.Get, "/boom?" + query);
        message.Headers.TryAddWithoutValidation("X-Request-ID", marker);
        using var response = await _app!.Http.SendAsync(message);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        var captured = Assert.Single(
            _app.Harness.Envelopes(),
            e => e.Event.GetProperty("request").GetProperty("headers").GetProperty("X-Request-ID").GetString() == marker);
        return captured.Event.GetProperty("request").GetProperty("query_string").GetString();
    }
}

/// <summary>Which query-string and body keys have their values replaced with <c>[Filtered]</c>.</summary>
public class SensitiveNameFilterTests : IClassFixture<FailingEndpointFixture>
{
    private readonly FailingEndpointFixture _app;

    public SensitiveNameFilterTests(FailingEndpointFixture app) => _app = app;

    [Theory]
    // Credential keys the filter used to miss.
    [InlineData("userpwd")]
    [InlineData("cc")]
    [InlineData("cc_number")]
    [InlineData("refresh")]
    [InlineData("connectionString")]
    [InlineData("connection_string")]
    [InlineData("ConnectionStrings:Default")]
    [InlineData("dsn")]
    [InlineData("sentry_dsn")]
    [InlineData("state")]
    [InlineData("nonce")]
    [InlineData("_wpnonce")]
    [InlineData("%EF%BD%90assword")] // "password" with a full-width p
    // Keys that were filtered before and still are.
    [InlineData("password")]
    [InlineData("pwd")]
    [InlineData("code")]
    [InlineData("session")]
    [InlineData("sessionId")]
    [InlineData("sessionid")]
    [InlineData("JSESSIONID")]
    [InlineData("PHPSESSID")]
    [InlineData("session_token")]
    [InlineData("sso")]
    [InlineData("sso_token")]
    [InlineData("SSOSession")]
    [InlineData("ssn")]
    [InlineData("user_ssn")]
    [InlineData("signature")]
    [InlineData("X-Amz-Signature")]
    [InlineData("sig")]
    [InlineData("ticket")]
    [InlineData("cas_ticket")]
    [InlineData("recovery")]
    [InlineData("recovery_code")]
    [InlineData("key")]
    [InlineData("keys")]
    [InlineData("api_key")]
    [InlineData("api-key")]
    [InlineData("apiKey")]
    [InlineData("APIKEY")]
    [InlineData("apikey")]
    [InlineData("accesskey")]
    [InlineData("private-key")]
    [InlineData("privatekey")]
    [InlineData("AWSAccessKeyId")]
    [InlineData("X-Api-Key")]
    [InlineData("card")]
    [InlineData("card_number")]
    [InlineData("credit_card")]
    [InlineData("client_secret")]
    [InlineData("id_token")]
    public async Task ACredentialKeyInTheQueryStringIsFiltered(string key)
    {
        var query = await _app.CapturedQueryStringAsync($"first=1&{key}=hunter2&last=2");

        Assert.Equal($"first=1&{key}=[Filtered]&last=2", query);
    }

    [Theory]
    // Harmless keys that contain a credential word inside another word.
    [InlineData("businessName")]
    [InlineData("className")]
    [InlineData("classname")]
    [InlineData("professor")]
    [InlineData("lesson")]
    [InlineData("association")]
    [InlineData("possession")]
    [InlineData("turkey")]
    [InlineData("monkey")]
    [InlineData("hockey")]
    [InlineData("keyboard")]
    [InlineData("keyword")]
    [InlineData("keynote")]
    // A count is a number, whatever it counts.
    [InlineData("sessionCount")]
    [InlineData("signature_count")]
    // Kept before and still kept.
    [InlineData("zipcode")]
    [InlineData("postcode")]
    [InlineData("countryCode")]
    [InlineData("errorCode")]
    [InlineData("promoCode")]
    [InlineData("shipping")]
    [InlineData("user_id")]
    [InlineData("device_id")]
    [InlineData("author_id")]
    [InlineData("author")]
    [InlineData("authors")]
    [InlineData("passenger")]
    [InlineData("passport")]
    [InlineData("assessment")]
    [InlineData("hotpink")]
    [InlineData("page")]
    [InlineData("refresh_interval")]
    [InlineData("state_code")]
    [InlineData("statement")]
    public async Task AHarmlessKeyInTheQueryStringIsKept(string key)
    {
        var query = await _app.CapturedQueryStringAsync($"first=1&{key}=visible&last=2");

        Assert.Equal($"first=1&{key}=visible&last=2", query);
    }

    [Theory]
    // An encoded URL as a value: the credential in its query is filtered, the rest stays readable.
    [InlineData(
        "next=https%3A%2F%2Fexample.test%2Freset%3Ftoken%3Dnested-secret%26page%3D2",
        "next=https%3A%2F%2Fexample.test%2Freset%3Ftoken%3D%5BFiltered%5D%26page%3D2")]
    [InlineData(
        "ReturnUrl=%2Freset%3Ftoken%3Dnested-secret",
        "ReturnUrl=%2Freset%3Ftoken%3D%5BFiltered%5D")]
    // The same with the inner URL not encoded.
    [InlineData(
        "return=/reset?token=nested-secret",
        "return=%2Freset%3Ftoken%3D%5BFiltered%5D")]
    // A URL inside a URL inside the query.
    [InlineData(
        "a=%2Flogin%3Fnext%3D%252Freset%253Fpassword%253Dnested-secret",
        "a=%2Flogin%3Fnext%3D%252Freset%253Fpassword%253D%255BFiltered%255D")]
    // Nothing to filter: the value is sent byte for byte as it arrived.
    [InlineData(
        "next=%2Fhome%3Fpage%3D2%26sort%3Dname",
        "next=%2Fhome%3Fpage%3D2%26sort%3Dname")]
    [InlineData("q=what%3F", "q=what%3F")]
    [InlineData("q=is+a%3Db+true%3F", "q=is+a%3Db+true%3F")]
    public async Task ACredentialInsideAUrlValueIsFiltered(string sent, string expected)
    {
        var query = await _app.CapturedQueryStringAsync($"first=1&{sent}&last=2");

        Assert.Equal($"first=1&{expected}&last=2", query);
        Assert.DoesNotContain("nested-secret", query);
    }

    [Fact]
    public async Task StateAndRefreshAreFilteredInTheQueryStringOnlyNotInABody()
    {
        await using var app = await KestrelTestApp.StartAsync(
            configureAspNetCore: a => a.CaptureRequestBody = true,
            configureApp: web =>
            {
                web.MapPost("/address", async (HttpContext ctx) =>
                {
                    using var reader = new StreamReader(ctx.Request.Body);
                    _ = await reader.ReadToEndAsync();
                    throw new InvalidOperationException("address boom");
                });
            });

        var body = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["city"] = "Springfield",
            ["state"] = "IL",
            ["refresh"] = true,
            ["nonce"] = "n-0S6_WzA2Mj",
            ["className"] = "Algebra",
            ["card_id"] = "still filtered: card is a whole word here",
        });
        using var response = await app.Http.PostAsync(
            "/address?state=oauth-state-value&refresh=refresh-token-value",
            new StringContent(body, Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        var request = app.Harness.Event().GetProperty("request");
        Assert.Equal("state=[Filtered]&refresh=[Filtered]", request.GetProperty("query_string").GetString());
        var data = request.GetProperty("data");
        Assert.Equal("Springfield", data.GetProperty("city").GetString());
        Assert.Equal("IL", data.GetProperty("state").GetString());
        Assert.True(data.GetProperty("refresh").GetBoolean());
        Assert.Equal("[Filtered]", data.GetProperty("nonce").GetString());
        Assert.Equal("Algebra", data.GetProperty("className").GetString());
        Assert.Equal("[Filtered]", data.GetProperty("card_id").GetString());
    }
}
