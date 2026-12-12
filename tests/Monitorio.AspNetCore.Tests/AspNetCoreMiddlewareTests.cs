using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Rewrite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Monitorio.Tests;

namespace Monitorio.AspNetCore.Tests;

[ApiController]
[Route("mvc/orders")]
public sealed class TestOrdersController : ControllerBase
{
    [HttpPost("{id:int}/explode")]
    public IActionResult Explode(int id) =>
        throw new InvalidOperationException($"mvc order {id} exploded");

    [HttpGet("{id:int}/review")]
    public IActionResult Review(int id, [FromServices] MonitorioClient client)
    {
        client.SetTag("order", $"o-{id}");
        client.AddBreadcrumb($"order {id} reviewed", category: "orders");
        client.CaptureMessage($"order {id} needs review", new CaptureOptions { Level = CaptureLevel.Warning });
        return Ok(id);
    }
}

public sealed class ConventionalHomeController : Controller
{
    public IActionResult Boom(int id) =>
        throw new InvalidOperationException($"conventional {id}");
}

[Area("Admin")]
public sealed class AreaAdminController : Controller
{
    public IActionResult Boom(int id) =>
        throw new InvalidOperationException($"area {id}");
}

public class AspNetCoreMiddlewareTests
{
    [Fact]
    public async Task MinimalApiAndAsyncUnhandledExceptionsCaptureOnceWithRouteTransactionAndBreadcrumbs()
    {
        await using var app = await KestrelTestApp.StartAsync(
            configureApp: web =>
            {
                web.MapGet("/ok", () => Results.Ok("ok"));
                web.MapGet("/orders/{id:int}/checkout", (int id, ILoggerFactory loggerFactory) =>
                {
                    loggerFactory.CreateLogger("MyApp.Orders").LogInformation("Loading order {OrderId}", id);
                    throw new InvalidOperationException($"checkout failed for {id}");
                });
                web.MapGet("/orders/{id:int}/async", async (int id) =>
                {
                    await Task.Run(async () =>
                    {
                        await Task.Delay(10);
                        throw new ApplicationException($"async boom {id}");
                    });
                });
            });

        // Healthy 200 and 404 requests produce no events.
        Assert.Equal(HttpStatusCode.OK, (await app.Http.GetAsync("/ok")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await app.Http.GetAsync("/missing")).StatusCode);
        Assert.Empty(app.Harness.Envelopes());

        using var syncResponse = await app.Http.GetAsync("/orders/42/checkout?page=2&password=secret");
        Assert.Equal(HttpStatusCode.InternalServerError, syncResponse.StatusCode);

        using var asyncResponse = await app.Http.GetAsync("/orders/7/async");
        Assert.Equal(HttpStatusCode.InternalServerError, asyncResponse.StatusCode);

        var envelopes = app.Harness.Envelopes();
        Assert.Equal(2, envelopes.Count);

        var syncEnv = envelopes[0];
        var syncEv = syncEnv.Event;
        Assert.Equal("error", syncEv.GetProperty("level").GetString());
        Assert.Equal("GET /orders/{id:int}/checkout", syncEv.GetProperty("transaction").GetString());
        var syncEx = Assert.Single(syncEnv.Exceptions.EnumerateArray());
        Assert.Equal("System.InvalidOperationException", syncEx.GetProperty("type").GetString());
        Assert.Equal("checkout failed for 42", syncEx.GetProperty("value").GetString());
        Assert.Equal("AspNetCore.UnhandledException", syncEx.GetProperty("mechanism").GetProperty("type").GetString());
        Assert.False(syncEx.GetProperty("mechanism").GetProperty("handled").GetBoolean());
        Assert.DoesNotContain(
            syncEx.GetProperty("stacktrace").GetProperty("frames").EnumerateArray(),
            f => f.TryGetProperty("module", out var m) && IsSdkModule(m.GetString()));

        var req = syncEv.GetProperty("request");
        Assert.Equal($"{app.BaseAddress.ToString().TrimEnd('/')}/orders/42/checkout", req.GetProperty("url").GetString());
        Assert.Equal("GET", req.GetProperty("method").GetString());
        Assert.Equal("page=[Filtered]&password=[Filtered]", req.GetProperty("query_string").GetString());

        var crumbs = syncEv.GetProperty("breadcrumbs").GetProperty("values").EnumerateArray().ToList();
        var httpCrumb = Assert.Single(crumbs, c => c.GetProperty("category").GetString() == "http");
        Assert.Equal("GET /orders/42/checkout", httpCrumb.GetProperty("message").GetString());
        Assert.Equal("http", httpCrumb.GetProperty("type").GetString());
        Assert.Equal($"{app.BaseAddress.ToString().TrimEnd('/')}/orders/42/checkout", httpCrumb.GetProperty("data").GetProperty("url").GetString());
        Assert.Equal("GET", httpCrumb.GetProperty("data").GetProperty("method").GetString());
        Assert.Contains(crumbs, c => c.GetProperty("message").GetString() == "Loading order 42");

        var asyncEnv = envelopes[1];
        Assert.Equal("GET /orders/{id:int}/async", asyncEnv.Event.GetProperty("transaction").GetString());
        var asyncEx = Assert.Single(asyncEnv.Exceptions.EnumerateArray());
        Assert.Equal("System.ApplicationException", asyncEx.GetProperty("type").GetString());
        Assert.False(asyncEx.GetProperty("mechanism").GetProperty("handled").GetBoolean());
    }

    [Fact]
    public async Task MvcControllerUnhandledExceptionSetsRouteTransactionAndControllerActionTags()
    {
        await using var app = await KestrelTestApp.StartAsync(
            configureBuilder: b => b.Services.AddControllers().AddApplicationPart(typeof(TestOrdersController).Assembly),
            configureApp: web => web.MapControllers());

        using var response = await app.Http.PostAsync("/mvc/orders/19/explode", content: null);
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);

        var envelope = Assert.Single(app.Harness.Envelopes());
        Assert.Equal("POST /mvc/orders/{id:int}/explode", envelope.Event.GetProperty("transaction").GetString());
        Assert.Equal("TestOrders", envelope.Tag("route.controller"));
        Assert.Equal("Explode", envelope.Tag("route.action"));
        Assert.False(string.IsNullOrEmpty(envelope.Tag("RequestId")));
        Assert.False(string.IsNullOrEmpty(envelope.Tag("ConnectionId")));

        var ex = Assert.Single(envelope.Exceptions.EnumerateArray());
        Assert.Equal("AspNetCore.UnhandledException", ex.GetProperty("mechanism").GetProperty("type").GetString());
        Assert.False(ex.GetProperty("mechanism").GetProperty("handled").GetBoolean());
    }

    [Fact]
    public async Task InRequestCaptureAndLoggerAttachRequestContextAndDedupeRethrownExceptions()
    {
        await using var app = await KestrelTestApp.StartAsync(
            configureApp: web =>
            {
                web.MapGet("/items/{id:int}/manual", (int id, MonitorioClient client) =>
                {
                    client.CaptureException(new InvalidOperationException($"manual {id}"));
                    return Results.Ok();
                });

                web.MapGet("/items/{id:int}/logged", (int id, ILoggerFactory loggerFactory) =>
                {
                    loggerFactory.CreateLogger("MyApp.Items").LogError(new InvalidOperationException($"logged {id}"), "Item {ItemId} failed", id);
                    return Results.Ok();
                });

                web.MapGet("/items/{id:int}/capture-and-throw", (int id, MonitorioClient client) =>
                {
                    var ex = new InvalidOperationException($"once {id}");
                    client.CaptureException(ex);
                    throw ex;
                });
            });

        Assert.Equal(HttpStatusCode.OK, (await app.Http.GetAsync("/items/3/manual")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await app.Http.GetAsync("/items/4/logged")).StatusCode);
        Assert.Equal(HttpStatusCode.InternalServerError, (await app.Http.GetAsync("/items/5/capture-and-throw")).StatusCode);

        var envelopes = app.Harness.Envelopes();
        Assert.Equal(3, envelopes.Count);

        Assert.Equal("GET /items/{id:int}/manual", envelopes[0].Event.GetProperty("transaction").GetString());
        Assert.EndsWith("/items/3/manual", envelopes[0].Event.GetProperty("request").GetProperty("url").GetString());
        Assert.Equal("generic", Assert.Single(envelopes[0].Exceptions.EnumerateArray()).GetProperty("mechanism").GetProperty("type").GetString());

        Assert.Equal("GET /items/{id:int}/logged", envelopes[1].Event.GetProperty("transaction").GetString());
        Assert.EndsWith("/items/4/logged", envelopes[1].Event.GetProperty("request").GetProperty("url").GetString());
        Assert.Equal("ILogger", Assert.Single(envelopes[1].Exceptions.EnumerateArray()).GetProperty("mechanism").GetProperty("type").GetString());

        // Captured manually then rethrown: deduplicated to a single event.
        Assert.Equal("GET /items/{id:int}/capture-and-throw", envelopes[2].Event.GetProperty("transaction").GetString());
        Assert.Equal("once 5", Assert.Single(envelopes[2].Exceptions.EnumerateArray()).GetProperty("value").GetString());
    }

    [Fact]
    public async Task MessageCapturedInMinimalApiEndpointCarriesRequestTagAndBreadcrumbWithoutPii()
    {
        await using var app = await KestrelTestApp.StartAsync(
            configureApp: web =>
            {
                web.MapGet("/reports/{id:int}/notice", (int id, MonitorioClient client) =>
                {
                    client.SetTag("report", $"r-{id}");
                    client.AddBreadcrumb($"report {id} loaded", category: "reports");
                    client.CaptureMessage($"report {id} is stale", new CaptureOptions { Level = CaptureLevel.Warning });
                    return Results.Ok(id);
                });
            });

        using var request = new HttpRequestMessage(HttpMethod.Get, "/reports/7/notice?page=2&token=t1");
        request.Headers.TryAddWithoutValidation("User-Agent", "MonitorioTest/1.0");
        request.Headers.TryAddWithoutValidation("Cookie", "session_id=cookie-secret");
        request.Headers.TryAddWithoutValidation("X-Forwarded-For", "203.0.113.5");
        using var response = await app.Http.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await app.Http.GetAsync("/reports/8/notice")).StatusCode);

        // One event for each request, and it is a message: no exception, no mechanism, no stack trace.
        var envelopes = app.Harness.Envelopes();
        Assert.Equal(2, envelopes.Count);
        var ev = envelopes[0].Event;
        Assert.Equal("report 7 is stale", ev.GetProperty("message").GetProperty("formatted").GetString());
        Assert.Equal("warning", ev.GetProperty("level").GetString());
        Assert.False(ev.TryGetProperty("exception", out _));
        Assert.DoesNotContain("mechanism", ev.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("stacktrace", ev.GetRawText(), StringComparison.Ordinal);

        // The request data an error event of this request carries.
        Assert.Equal("GET /reports/{id:int}/notice", ev.GetProperty("transaction").GetString());
        var req = ev.GetProperty("request");
        Assert.Equal($"{app.BaseAddress.ToString().TrimEnd('/')}/reports/7/notice", req.GetProperty("url").GetString());
        Assert.Equal("GET", req.GetProperty("method").GetString());
        Assert.Equal("page=[Filtered]&token=[Filtered]", req.GetProperty("query_string").GetString());
        Assert.Equal("MonitorioTest/1.0", req.GetProperty("headers").GetProperty("User-Agent").GetString());
        Assert.False(string.IsNullOrEmpty(envelopes[0].Tag("RequestId")));

        Assert.Equal("r-7", envelopes[0].Tag("report"));
        var crumbs = ev.GetProperty("breadcrumbs").GetProperty("values").EnumerateArray().ToList();
        var httpCrumb = Assert.Single(crumbs, c => c.GetProperty("category").GetString() == "http");
        Assert.Equal("GET /reports/7/notice", httpCrumb.GetProperty("message").GetString());
        Assert.Single(crumbs, c => c.GetProperty("message").GetString() == "report 7 loaded");

        // PII defaults: no user, no cookies, no client address.
        Assert.False(ev.TryGetProperty("user", out _));
        Assert.False(req.TryGetProperty("cookies", out _));
        Assert.False(req.GetProperty("headers").TryGetProperty("Cookie", out _));
        Assert.False(req.GetProperty("headers").TryGetProperty("X-Forwarded-For", out _));
        Assert.False(req.GetProperty("env").TryGetProperty("REMOTE_ADDR", out _));
        Assert.DoesNotContain("cookie-secret", ev.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("203.0.113.5", ev.GetRawText(), StringComparison.Ordinal);

        // The next request starts clean: it has its own tag and none of the first one's breadcrumbs.
        var next = envelopes[1];
        Assert.Equal("report 8 is stale", next.Event.GetProperty("message").GetProperty("formatted").GetString());
        Assert.EndsWith("/reports/8/notice", next.Event.GetProperty("request").GetProperty("url").GetString());
        Assert.False(next.Event.GetProperty("request").TryGetProperty("query_string", out _));
        Assert.Equal("r-8", next.Tag("report"));
        Assert.NotEqual(envelopes[0].Tag("RequestId"), next.Tag("RequestId"));
        var nextCrumbs = next.Event.GetProperty("breadcrumbs").GetProperty("values").EnumerateArray().ToList();
        Assert.Equal("GET /reports/8/notice", Assert.Single(nextCrumbs, c => c.GetProperty("category").GetString() == "http").GetProperty("message").GetString());
        Assert.DoesNotContain(nextCrumbs, c => c.GetProperty("message").GetString() == "report 7 loaded");
    }

    [Fact]
    public async Task MessageCapturedInMvcControllerActionCarriesRouteRequestTagAndBreadcrumbWithoutPii()
    {
        await using var app = await KestrelTestApp.StartAsync(
            configureBuilder: b => b.Services.AddControllers().AddApplicationPart(typeof(TestOrdersController).Assembly),
            configureApp: web => web.MapControllers());

        using var request = new HttpRequestMessage(HttpMethod.Get, "/mvc/orders/19/review?page=3");
        request.Headers.TryAddWithoutValidation("Cookie", "session_id=cookie-secret");
        request.Headers.TryAddWithoutValidation("X-Real-IP", "203.0.113.5");
        using var response = await app.Http.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var envelope = Assert.Single(app.Harness.Envelopes());
        var ev = envelope.Event;
        Assert.Equal("order 19 needs review", ev.GetProperty("message").GetProperty("formatted").GetString());
        Assert.Equal("warning", ev.GetProperty("level").GetString());
        Assert.False(ev.TryGetProperty("exception", out _));
        Assert.DoesNotContain("mechanism", ev.GetRawText(), StringComparison.Ordinal);

        Assert.Equal("GET /mvc/orders/{id:int}/review", ev.GetProperty("transaction").GetString());
        Assert.Equal("TestOrders", envelope.Tag("route.controller"));
        Assert.Equal("Review", envelope.Tag("route.action"));
        var req = ev.GetProperty("request");
        Assert.Equal($"{app.BaseAddress.ToString().TrimEnd('/')}/mvc/orders/19/review", req.GetProperty("url").GetString());
        Assert.Equal("GET", req.GetProperty("method").GetString());
        Assert.Equal("page=[Filtered]", req.GetProperty("query_string").GetString());

        Assert.Equal("o-19", envelope.Tag("order"));
        var crumbs = ev.GetProperty("breadcrumbs").GetProperty("values").EnumerateArray().ToList();
        Assert.Single(crumbs, c => c.GetProperty("category").GetString() == "http");
        Assert.Single(crumbs, c => c.GetProperty("message").GetString() == "order 19 reviewed");

        Assert.False(ev.TryGetProperty("user", out _));
        Assert.False(req.TryGetProperty("cookies", out _));
        Assert.DoesNotContain("cookie-secret", ev.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("203.0.113.5", ev.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExceptionHandlerFeatureCapturesOnceUnhandledWithOriginalRouteAndPreservesCustomResponse()
    {
        await using var app = await KestrelTestApp.StartAsync(
            configureApp: web =>
            {
                web.UseExceptionHandler("/error");
                web.Map("/error", () => Results.Json(new { status = "custom-error" }, statusCode: 500));
                web.MapGet("/orders/{id:int}/boom", (int id) =>
                {
                    throw new InvalidOperationException($"handled by error page {id}");
                });
                web.MapGet("/orders/{id:int}/already-captured", (int id, MonitorioClient client) =>
                {
                    var ex = new InvalidOperationException($"already {id}");
                    client.CaptureException(ex);
                    throw ex;
                });
            });

        using var response = await app.Http.GetAsync("/orders/88/boom");
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Contains("custom-error", await response.Content.ReadAsStringAsync());

        using var second = await app.Http.GetAsync("/orders/89/already-captured");
        Assert.Equal(HttpStatusCode.InternalServerError, second.StatusCode);

        var envelopes = app.Harness.Envelopes();
        Assert.Equal(2, envelopes.Count);

        var first = envelopes[0];
        Assert.Equal("GET /orders/{id:int}/boom", first.Event.GetProperty("transaction").GetString());
        Assert.EndsWith("/orders/88/boom", first.Event.GetProperty("request").GetProperty("url").GetString());
        var firstEx = Assert.Single(first.Exceptions.EnumerateArray());
        Assert.Equal("AspNetCore.UnhandledException", firstEx.GetProperty("mechanism").GetProperty("type").GetString());
        Assert.False(firstEx.GetProperty("mechanism").GetProperty("handled").GetBoolean());

        var dupEx = Assert.Single(envelopes[1].Exceptions.EnumerateArray());
        Assert.Equal("already 89", dupEx.GetProperty("value").GetString());
    }

    [Fact]
    public async Task RequestFilteringAndPiiDefaultsRespectSendDefaultPiiAndIncludeUserFromClaims()
    {
        static void AttachAuthMiddleware(WebApplication web)
        {
            web.Use(async (ctx, next) =>
            {
                var identity = new ClaimsIdentity(
                    new[]
                    {
                        new Claim(ClaimTypes.NameIdentifier, "usr-42"),
                        new Claim(ClaimTypes.Name, "ada"),
                        new Claim(ClaimTypes.Email, "ada@example.com"),
                    },
                    authenticationType: "Test");
                ctx.User = new ClaimsPrincipal(identity);
                await next();
            });
            web.MapGet("/inspect", () =>
            {
                throw new InvalidOperationException("inspect");
            });
        }

        static HttpRequestMessage BuildRichRequest()
        {
            var req = new HttpRequestMessage(
                HttpMethod.Get,
                "/inspect?page=1&author=ada&password=p1&passwd=p2&secret=s1&token=t1&api_key=k1&apikey=k2&access_token=a1&auth=a2&authorization=a3&key=k3&sig=sg1&signature=sg2&session=ss1&sid=sd1&card=c1&cvv=999&ssn=123");
            req.Headers.TryAddWithoutValidation("User-Agent", "MonitorioTest/1.0");
            req.Headers.TryAddWithoutValidation("Accept-Language", "en-US");
            req.Headers.TryAddWithoutValidation("If-None-Match", "\"etag-1\"");
            req.Headers.TryAddWithoutValidation("X-Request-ID", "req-123");
            req.Headers.TryAddWithoutValidation("traceparent", "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01");
            req.Headers.TryAddWithoutValidation("Authorization", "Bearer top-secret");
            req.Headers.TryAddWithoutValidation("Cookie", "session_id=s123; auth_token=t456; XSRF-TOKEN=x789; .AspNetCore.Cookies=c1; theme=dark; locale=en-US");
            req.Headers.TryAddWithoutValidation("Proxy-Authorization", "Basic abc");
            req.Headers.TryAddWithoutValidation("X-Api-Key", "api-secret");
            req.Headers.TryAddWithoutValidation("X-Auth-Token", "auth-secret");
            req.Headers.TryAddWithoutValidation("X-Csrf-Token", "csrf-secret");
            req.Headers.TryAddWithoutValidation("X-Xsrf-Token", "xsrf-secret");
            req.Headers.TryAddWithoutValidation("X-Custom-Secret", "custom-secret");
            req.Headers.TryAddWithoutValidation("X-Forwarded-For", "203.0.113.5");
            req.Headers.TryAddWithoutValidation("Forwarded", "for=203.0.113.5");
            req.Headers.TryAddWithoutValidation("X-Real-IP", "203.0.113.5");
            req.Headers.TryAddWithoutValidation("CF-Connecting-IP", "203.0.113.5");
            req.Headers.TryAddWithoutValidation("True-Client-IP", "203.0.113.5");
            req.Headers.TryAddWithoutValidation("X-Client-IP", "203.0.113.5");
            req.Headers.TryAddWithoutValidation("X-App-Trace", "trace-123");
            return req;
        }

        // 1. Default (SendDefaultPii = false): no user, no cookies, no REMOTE_ADDR, allowlisted headers only.
        await using (var noPiiApp = await KestrelTestApp.StartAsync(
            configureCore: o => o.SendDefaultPii = false,
            configureApp: AttachAuthMiddleware))
        {
            using var req = BuildRichRequest();
            using var resp = await noPiiApp.Http.SendAsync(req);
            Assert.Equal(HttpStatusCode.InternalServerError, resp.StatusCode);

            var ev = noPiiApp.Harness.Event();
            Assert.False(ev.TryGetProperty("user", out _));

            var r = ev.GetProperty("request");
            Assert.False(r.TryGetProperty("cookies", out _));

            var qs = r.GetProperty("query_string").GetString()!;
            // Without personal data no query value is sent, only the names.
            Assert.Contains("page=[Filtered]", qs);
            Assert.Contains("author=[Filtered]", qs);
            foreach (var key in new[]
                     {
                         "password", "passwd", "secret", "token", "api_key", "apikey", "access_token",
                         "auth", "authorization", "key", "sig", "signature", "session", "sid", "card", "cvv", "ssn",
                     })
            {
                Assert.Contains($"{key}=[Filtered]", qs);
            }

            var headers = r.GetProperty("headers");
            Assert.Equal("MonitorioTest/1.0", headers.GetProperty("User-Agent").GetString());
            Assert.Equal("en-US", headers.GetProperty("Accept-Language").GetString());
            Assert.Equal("\"etag-1\"", headers.GetProperty("If-None-Match").GetString());
            Assert.Equal("req-123", headers.GetProperty("X-Request-ID").GetString());
            Assert.Equal("00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01", headers.GetProperty("traceparent").GetString());

            foreach (var omitted in new[]
                     {
                         "Authorization", "Cookie", "Proxy-Authorization", "X-Api-Key", "X-Auth-Token",
                         "X-Csrf-Token", "X-Xsrf-Token", "X-Custom-Secret", "X-App-Trace",
                         "X-Forwarded-For", "Forwarded", "X-Real-IP", "CF-Connecting-IP", "True-Client-IP", "X-Client-IP",
                     })
            {
                Assert.False(headers.TryGetProperty(omitted, out _), $"Expected {omitted} to be omitted when SendDefaultPii is false");
            }

            var env = r.GetProperty("env");
            Assert.False(string.IsNullOrEmpty(env.GetProperty("SERVER_NAME").GetString()));
            Assert.False(string.IsNullOrEmpty(env.GetProperty("SERVER_PORT").GetString()));
            Assert.False(env.TryGetProperty("REMOTE_ADDR", out _));
        }

        // 2. SendDefaultPii = true: user from claims + IP, filtered cookies, REMOTE_ADDR, denylist headers.
        await using (var piiApp = await KestrelTestApp.StartAsync(
            configureCore: o => o.SendDefaultPii = true,
            configureApp: AttachAuthMiddleware))
        {
            using var req = BuildRichRequest();
            using var resp = await piiApp.Http.SendAsync(req);
            Assert.Equal(HttpStatusCode.InternalServerError, resp.StatusCode);

            var ev = piiApp.Harness.Event();
            var user = ev.GetProperty("user");
            Assert.Equal("usr-42", user.GetProperty("id").GetString());
            Assert.Equal("ada", user.GetProperty("username").GetString());
            Assert.Equal("ada@example.com", user.GetProperty("email").GetString());
            Assert.Equal("127.0.0.1", user.GetProperty("ip_address").GetString());

            var r = ev.GetProperty("request");
            var cookies = r.GetProperty("cookies").GetString()!;
            Assert.Contains("session_id=[Filtered]", cookies);
            Assert.Contains("auth_token=[Filtered]", cookies);
            Assert.Contains("XSRF-TOKEN=[Filtered]", cookies);
            Assert.Contains(".AspNetCore.Cookies=[Filtered]", cookies);
            Assert.Contains("theme=dark", cookies);
            Assert.Contains("locale=en-US", cookies);

            var headers = r.GetProperty("headers");
            foreach (var filtered in new[]
                     {
                         "Authorization", "Cookie", "Proxy-Authorization", "X-Api-Key", "X-Auth-Token",
                         "X-Csrf-Token", "X-Xsrf-Token", "X-Custom-Secret",
                     })
            {
                Assert.Equal("[Filtered]", headers.GetProperty(filtered).GetString());
            }

            Assert.Equal("203.0.113.5", headers.GetProperty("X-Forwarded-For").GetString());
            Assert.Equal("203.0.113.5", headers.GetProperty("X-Real-IP").GetString());
            Assert.Equal("trace-123", headers.GetProperty("X-App-Trace").GetString());

            Assert.Equal("127.0.0.1", r.GetProperty("env").GetProperty("REMOTE_ADDR").GetString());
        }

        // 3. IncludeUserFromClaims overrides SendDefaultPii in both directions.
        await using (var claimsOnly = await KestrelTestApp.StartAsync(
            configureCore: o => o.SendDefaultPii = false,
            configureAspNetCore: a => a.IncludeUserFromClaims = true,
            configureApp: AttachAuthMiddleware))
        {
            using var req = BuildRichRequest();
            await claimsOnly.Http.SendAsync(req);
            var ev = claimsOnly.Harness.Event();
            Assert.Equal("usr-42", ev.GetProperty("user").GetProperty("id").GetString());
            Assert.False(ev.GetProperty("request").TryGetProperty("cookies", out _));
        }

        await using (var piiWithoutUser = await KestrelTestApp.StartAsync(
            configureCore: o => o.SendDefaultPii = true,
            configureAspNetCore: a => a.IncludeUserFromClaims = false,
            configureApp: AttachAuthMiddleware))
        {
            using var req = BuildRichRequest();
            await piiWithoutUser.Http.SendAsync(req);
            var ev = piiWithoutUser.Harness.Event();
            Assert.False(ev.TryGetProperty("user", out _));
        }
    }

    [Fact]
    public async Task CaptureRequestBodyOptInBuffersRewindsAndFiltersJsonAndFormBodies()
    {
        var bodyWasSeekableWhenDisabled = true;

        // Default (CaptureRequestBody = false): never calls EnableBuffering and omits data.
        await using (var disabledApp = await KestrelTestApp.StartAsync(
            configureApp: web =>
            {
                web.MapPost("/json", async (HttpContext ctx) =>
                {
                    bodyWasSeekableWhenDisabled = ctx.Request.Body.CanSeek;
                    using var reader = new StreamReader(ctx.Request.Body);
                    var raw = await reader.ReadToEndAsync();
                    Assert.Contains("hunter2", raw);
                    throw new InvalidOperationException("disabled boom");
                });
            }))
        {
            using var content = new StringContent("""{"user":"ada","password":"hunter2"}""", Encoding.UTF8, "application/json");
            await disabledApp.Http.PostAsync("/json", content);
            Assert.False(bodyWasSeekableWhenDisabled);
            Assert.False(disabledApp.Harness.Event().GetProperty("request").TryGetProperty("data", out _));
        }

        // CaptureRequestBody = true: JSON, URL-encoded form, multipart form, oversized, and plain text.
        string? observedJson = null;
        string? observedFormPassword = null;
        string? observedMultipartSecret = null;
        int observedOversizedLength = 0;

        await using (var enabledApp = await KestrelTestApp.StartAsync(
            configureAspNetCore: a => a.CaptureRequestBody = true,
            configureApp: web =>
            {
                web.MapPost("/json", async (HttpContext ctx) =>
                {
                    using var reader = new StreamReader(ctx.Request.Body);
                    observedJson = await reader.ReadToEndAsync();
                    throw new InvalidOperationException("json boom");
                });

                web.MapPost("/form", async (HttpContext ctx) =>
                {
                    var form = await ctx.Request.ReadFormAsync();
                    observedFormPassword = form["password"].ToString();
                    throw new InvalidOperationException("form boom");
                });

                web.MapPost("/multipart", async (HttpContext ctx) =>
                {
                    var form = await ctx.Request.ReadFormAsync();
                    observedMultipartSecret = form["client_secret"].ToString();
                    throw new InvalidOperationException("multipart boom");
                });

                web.MapPost("/large", async (HttpContext ctx) =>
                {
                    using var reader = new StreamReader(ctx.Request.Body);
                    observedOversizedLength = (await reader.ReadToEndAsync()).Length;
                    throw new InvalidOperationException("large boom");
                });

                web.MapPost("/plain", async (HttpContext ctx) =>
                {
                    using var reader = new StreamReader(ctx.Request.Body);
                    _ = await reader.ReadToEndAsync();
                    throw new InvalidOperationException("plain boom");
                });
            }))
        {
            var jsonPayload = """{"orderId":42,"password":"hunter2","payment":{"card_number":"4111","cvv":"123","brand":"visa"}}""";
            await enabledApp.Http.PostAsync("/json", new StringContent(jsonPayload, Encoding.UTF8, "application/json"));
            Assert.Equal(jsonPayload, observedJson);

            await enabledApp.Http.PostAsync("/form", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["username"] = "ada",
                ["password"] = "hunter2",
                ["api_key"] = "secret-key",
            }));
            Assert.Equal("hunter2", observedFormPassword);

            using var multipart = new MultipartFormDataContent();
            multipart.Add(new StringContent("orders"), "name");
            multipart.Add(new StringContent("s3cr3t"), "client_secret");
            await enabledApp.Http.PostAsync("/multipart", multipart);
            Assert.Equal("s3cr3t", observedMultipartSecret);

            var largePayload = $$"""{"blob":"{{new string('a', 9000)}}"}""";
            await enabledApp.Http.PostAsync("/large", new StringContent(largePayload, Encoding.UTF8, "application/json"));
            Assert.Equal(largePayload.Length, observedOversizedLength);

            await enabledApp.Http.PostAsync("/plain", new StringContent("raw text body", Encoding.UTF8, "text/plain"));

            var events = enabledApp.Harness.Envelopes().Select(e => e.Event).ToList();
            Assert.Equal(5, events.Count);

            var jsonData = events[0].GetProperty("request").GetProperty("data");
            Assert.Equal(42, jsonData.GetProperty("orderId").GetInt64());
            Assert.Equal("[Filtered]", jsonData.GetProperty("password").GetString());
            Assert.Equal("[Filtered]", jsonData.GetProperty("payment").GetProperty("card_number").GetString());
            Assert.Equal("[Filtered]", jsonData.GetProperty("payment").GetProperty("cvv").GetString());
            Assert.Equal("visa", jsonData.GetProperty("payment").GetProperty("brand").GetString());

            var formData = events[1].GetProperty("request").GetProperty("data");
            Assert.Equal("ada", formData.GetProperty("username").GetString());
            Assert.Equal("[Filtered]", formData.GetProperty("password").GetString());
            Assert.Equal("[Filtered]", formData.GetProperty("api_key").GetString());

            var multipartData = events[2].GetProperty("request").GetProperty("data");
            Assert.Equal("orders", multipartData.GetProperty("name").GetString());
            Assert.Equal("[Filtered]", multipartData.GetProperty("client_secret").GetString());

            Assert.False(events[3].GetProperty("request").TryGetProperty("data", out _));
            Assert.False(events[4].GetProperty("request").TryGetProperty("data", out _));
        }
    }

    [Fact]
    public async Task FilterRequestAndExceptionFiltersIgnoreExpectedRequestsAndExceptions()
    {
        var abortedStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var abortedObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var app = await KestrelTestApp.StartAsync(
            configureAspNetCore: a =>
            {
                a.FilterRequest = ctx => ctx.Request.Path.StartsWithSegments("/health");
                a.AddExceptionFilter<CustomIgnoredException>();
            },
            configureApp: web =>
            {
                web.MapGet("/health", () => { throw new InvalidOperationException("ignored health"); });
                web.MapGet("/bad-request", () => { throw new BadHttpRequestException("malformed"); });
                web.MapGet("/custom-ignored", () => { throw new CustomIgnoredException("ignore me"); });
                web.MapGet("/unaborted-cancel", () => { throw new OperationCanceledException("upstream timeout"); });
                web.MapGet("/aborted", async (HttpContext ctx) =>
                {
                    abortedStarted.TrySetResult();
                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(10), ctx.RequestAborted);
                    }
                    catch (OperationCanceledException)
                    {
                        abortedObserved.TrySetResult();
                        throw;
                    }
                });
            });

        Assert.Equal(HttpStatusCode.InternalServerError, (await app.Http.GetAsync("/health")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await app.Http.GetAsync("/bad-request")).StatusCode);
        Assert.Equal(HttpStatusCode.InternalServerError, (await app.Http.GetAsync("/custom-ignored")).StatusCode);

        using (var cts = new CancellationTokenSource())
        {
            var pending = app.Http.GetAsync("/aborted", cts.Token);
            await abortedStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
            await abortedObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }

        // Unaborted OperationCanceledException IS captured.
        Assert.Equal(HttpStatusCode.InternalServerError, (await app.Http.GetAsync("/unaborted-cancel")).StatusCode);

        var envelope = Assert.Single(app.Harness.Envelopes());
        Assert.Equal("GET /unaborted-cancel", envelope.Event.GetProperty("transaction").GetString());
        Assert.Equal("upstream timeout", Assert.Single(envelope.Exceptions.EnumerateArray()).GetProperty("value").GetString());
    }

    [Fact]
    public async Task ConcurrentRequestsIsolateScopesAndExplicitUseMonitorioDoesNotDoubleRegister()
    {
        var bothEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var enteredCount = 0;

        await using var app = await KestrelTestApp.StartAsync(
            configureApp: web =>
            {
                // Calling UseMonitorio explicitly alongside AddMonitorioAspNetCore (IStartupFilter) must not double-register.
                web.UseMonitorio();
                web.UseMonitorio();

                web.MapGet("/tenant/{name}", async (string name, MonitorioClient client) =>
                {
                    client.SetUser(new MonitorioUser { Id = $"user-{name}" });
                    client.SetTag("tenant", name);
                    client.AddBreadcrumb($"step-{name}", category: "tenant");

                    if (Interlocked.Increment(ref enteredCount) == 2)
                    {
                        bothEntered.TrySetResult();
                    }

                    await bothEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    client.CaptureException(new InvalidOperationException($"err-{name}"));
                    return Results.Ok(name);
                });
            });

        var reqA = app.Http.GetAsync("/tenant/alpha");
        var reqB = app.Http.GetAsync("/tenant/beta");
        await Task.WhenAll(reqA, reqB);

        var envelopes = app.Harness.Envelopes();
        Assert.Equal(2, envelopes.Count);

        var alpha = Assert.Single(envelopes, e => e.Tag("tenant") == "alpha");
        var beta = Assert.Single(envelopes, e => e.Tag("tenant") == "beta");

        Assert.Equal("user-alpha", alpha.Event.GetProperty("user").GetProperty("id").GetString());
        Assert.Equal("user-beta", beta.Event.GetProperty("user").GetProperty("id").GetString());

        var alphaCrumbs = alpha.Event.GetProperty("breadcrumbs").GetProperty("values").EnumerateArray().ToList();
        var betaCrumbs = beta.Event.GetProperty("breadcrumbs").GetProperty("values").EnumerateArray().ToList();

        // Only one http breadcrumb per request proves middleware did not run twice.
        Assert.Equal(1, alphaCrumbs.Count(c => c.GetProperty("category").GetString() == "http"));
        Assert.Equal(1, betaCrumbs.Count(c => c.GetProperty("category").GetString() == "http"));
        Assert.Contains(alphaCrumbs, c => c.GetProperty("message").GetString() == "step-alpha");
        Assert.DoesNotContain(alphaCrumbs, c => c.GetProperty("message").GetString() == "step-beta");
        Assert.Contains(betaCrumbs, c => c.GetProperty("message").GetString() == "step-beta");
        Assert.DoesNotContain(betaCrumbs, c => c.GetProperty("message").GetString() == "step-alpha");

        // Root scope has no leaked user or tags.
        app.Harness.Client.CaptureMessage("outside-request");
        var rootEvent = app.Harness.Envelopes().Last().Event;
        Assert.False(rootEvent.TryGetProperty("user", out _));
        Assert.False(rootEvent.TryGetProperty("request", out _));
        Assert.False(rootEvent.GetProperty("tags").TryGetProperty("tenant", out _));

        // Explicit app.UseMonitorio() also works without AddMonitorioAspNetCore().
        await using var explicitApp = await KestrelTestApp.StartAsync(
            addMonitorioAspNetCore: false,
            configureApp: web =>
            {
                web.UseMonitorio();
                web.MapGet("/explicit", () => { throw new InvalidOperationException("explicit boom"); });
            });

        Assert.Equal(HttpStatusCode.InternalServerError, (await explicitApp.Http.GetAsync("/explicit")).StatusCode);
        Assert.Equal("GET /explicit", explicitApp.Harness.Event().GetProperty("transaction").GetString());
    }

    [Fact]
    public async Task MessagesCapturedAfterAwaitInConcurrentRequestsKeepTheirOwnRequestTagAndBreadcrumb()
    {
        var bothEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var enteredCount = 0;

        await using var app = await KestrelTestApp.StartAsync(
            configureApp: web =>
            {
                web.MapGet("/rooms/{name}/notice", async (string name, MonitorioClient client) =>
                {
                    client.SetTag("room", name);
                    client.AddBreadcrumb($"entered-{name}", category: "rooms");

                    if (Interlocked.Increment(ref enteredCount) == 2)
                    {
                        bothEntered.TrySetResult();
                    }

                    // Both requests are in flight here. Each one resumes on a thread-pool thread.
                    await bothEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    await Task.Delay(10);
                    client.CaptureMessage($"notice-{name}", new CaptureOptions { Level = CaptureLevel.Warning });
                    return Results.Ok(name);
                });
            });

        var responses = await Task.WhenAll(
            app.Http.GetAsync("/rooms/alpha/notice?seat=1"),
            app.Http.GetAsync("/rooms/beta/notice?seat=2"));
        Assert.All(responses, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));

        var envelopes = app.Harness.Envelopes();
        Assert.Equal(2, envelopes.Count);

        foreach (var (name, other, seat) in new[] { ("alpha", "beta", "1"), ("beta", "alpha", "2") })
        {
            var envelope = Assert.Single(
                envelopes,
                e => e.Event.GetProperty("message").GetProperty("formatted").GetString() == $"notice-{name}");
            var ev = envelope.Event;
            Assert.Equal("warning", ev.GetProperty("level").GetString());
            Assert.False(ev.TryGetProperty("exception", out _));

            Assert.Equal("GET /rooms/{name}/notice", ev.GetProperty("transaction").GetString());
            var req = ev.GetProperty("request");
            Assert.Equal($"{app.BaseAddress.ToString().TrimEnd('/')}/rooms/{name}/notice", req.GetProperty("url").GetString());
            Assert.Equal("GET", req.GetProperty("method").GetString());
            Assert.Equal("seat=[Filtered]", req.GetProperty("query_string").GetString());

            Assert.Equal(name, envelope.Tag("room"));
            var crumbs = ev.GetProperty("breadcrumbs").GetProperty("values").EnumerateArray().ToList();
            var httpCrumb = Assert.Single(crumbs, c => c.GetProperty("category").GetString() == "http");
            Assert.Equal($"GET /rooms/{name}/notice", httpCrumb.GetProperty("message").GetString());
            Assert.Single(crumbs, c => c.GetProperty("message").GetString() == $"entered-{name}");
            Assert.DoesNotContain(crumbs, c => c.GetProperty("message").GetString() == $"entered-{other}");
        }

        Assert.NotEqual(envelopes[0].Tag("RequestId"), envelopes[1].Tag("RequestId"));
    }

    [Fact]
    public async Task MessageCapturedInBackgroundServiceKeepsItsScopeApartFromRequestInFlight()
    {
        var sweep = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var swept = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var app = await KestrelTestApp.StartAsync(
            configureBuilder: b => b.Services.AddHostedService(
                sp => new SweepWorker(sp.GetRequiredService<MonitorioClient>(), sweep, swept)),
            configureApp: web =>
            {
                web.MapGet("/tenants/{name}/busy", async (string name, MonitorioClient client) =>
                {
                    client.SetTag("tenant", name);
                    client.AddBreadcrumb($"busy-{name}", category: "tenants");

                    // The worker does its sweep while this request is in flight.
                    sweep.TrySetResult();
                    await swept.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    client.CaptureMessage($"tenant {name} is slow", new CaptureOptions { Level = CaptureLevel.Warning });
                    return Results.Ok(name);
                });
            });

        Assert.Equal(HttpStatusCode.OK, (await app.Http.GetAsync("/tenants/alpha/busy")).StatusCode);

        var envelopes = app.Harness.Envelopes();
        Assert.Equal(2, envelopes.Count);

        // The worker's event is a message with the worker's tag and breadcrumb, and nothing of the request.
        var worker = Assert.Single(
            envelopes,
            e => e.Event.GetProperty("message").GetProperty("formatted").GetString() == "sweep found stale rows");
        Assert.Equal("warning", worker.Event.GetProperty("level").GetString());
        Assert.False(worker.Event.TryGetProperty("exception", out _));
        Assert.False(worker.Event.TryGetProperty("request", out _));
        Assert.False(worker.Event.TryGetProperty("transaction", out _));
        Assert.Equal("sweep", worker.Tag("worker"));
        Assert.Null(worker.Tag("tenant"));
        Assert.Null(worker.Tag("RequestId"));
        var workerCrumbs = worker.Event.GetProperty("breadcrumbs").GetProperty("values").EnumerateArray().ToList();
        Assert.Single(workerCrumbs, c => c.GetProperty("message").GetString() == "sweep started");
        Assert.DoesNotContain(workerCrumbs, c => c.GetProperty("category").GetString() == "http");
        Assert.DoesNotContain(workerCrumbs, c => c.GetProperty("message").GetString() == "busy-alpha");

        // The request's event has the request, and nothing of the worker.
        var request = Assert.Single(
            envelopes,
            e => e.Event.GetProperty("message").GetProperty("formatted").GetString() == "tenant alpha is slow");
        Assert.Equal("GET /tenants/{name}/busy", request.Event.GetProperty("transaction").GetString());
        Assert.EndsWith("/tenants/alpha/busy", request.Event.GetProperty("request").GetProperty("url").GetString());
        Assert.Equal("alpha", request.Tag("tenant"));
        Assert.Null(request.Tag("worker"));
        var requestCrumbs = request.Event.GetProperty("breadcrumbs").GetProperty("values").EnumerateArray().ToList();
        Assert.Single(requestCrumbs, c => c.GetProperty("message").GetString() == "busy-alpha");
        Assert.DoesNotContain(requestCrumbs, c => c.GetProperty("message").GetString() == "sweep started");
    }

    [Fact]
    public async Task ProxyPiiHeadersSensitiveNamesRefererAndAnonymousClaimsUserFiltering()
    {
        static void MapEndpoints(WebApplication web)
        {
            web.MapGet("/boom", () => { throw new InvalidOperationException("boom"); });
            web.MapPost("/form", async (HttpContext ctx) =>
            {
                _ = await ctx.Request.ReadFormAsync();
                throw new InvalidOperationException("form boom");
            });
            web.MapPost("/json", async (HttpContext ctx) =>
            {
                using var reader = new StreamReader(ctx.Request.Body);
                _ = await reader.ReadToEndAsync();
                throw new InvalidOperationException("json boom");
            });
        }

        static HttpRequestMessage BuildProxyRequest()
        {
            var req = new HttpRequestMessage(
                HttpMethod.Get,
                "/boom?keyword=hello&country_code=US&zipcode=94107&code=reset-tok&otp=123456&passcode=4242&passphrase=horse&assertion=as1&client_assertion=ca1&code_verifier=pkce1&recovery=rec1&resetCode=rc1&ticket=tkt1&PHPSESSID=s1&jwt=j1&SAMLResponse=sm1&credential=c1&X-Amz-Credential=c2&accesskey=k1&privatekey=k2&signingkey=k3&bearer=b1&sso=o1");
            req.Headers.TryAddWithoutValidation("X-Original-Forwarded-For", "203.0.113.5");
            req.Headers.TryAddWithoutValidation("Fastly-Client-IP", "203.0.113.5");
            req.Headers.TryAddWithoutValidation("X-Azure-ClientIP", "203.0.113.5");
            req.Headers.TryAddWithoutValidation("X-Azure-SocketIP", "203.0.113.5");
            req.Headers.TryAddWithoutValidation("CloudFront-Viewer-Address", "203.0.113.5:46532");
            req.Headers.TryAddWithoutValidation("X-Envoy-External-Address", "203.0.113.5");
            req.Headers.TryAddWithoutValidation("Remote-Addr", "203.0.113.5");
            req.Headers.TryAddWithoutValidation("Remote-User", "ada");
            req.Headers.TryAddWithoutValidation("X-MS-CLIENT-PRINCIPAL-NAME", "ada@example.com");
            req.Headers.TryAddWithoutValidation("X-MS-CLIENT-PRINCIPAL-ID", "uid-1");
            req.Headers.TryAddWithoutValidation("X-MS-CLIENT-PRINCIPAL", "base64-principal-blob");
            req.Headers.TryAddWithoutValidation("X-Amzn-Oidc-Identity", "sub-1");
            req.Headers.TryAddWithoutValidation("X-Amzn-Oidc-Data", "jwt-oidc-data");
            req.Headers.TryAddWithoutValidation("X-Goog-IAP-JWT-Assertion", "jwt-iap");
            req.Headers.TryAddWithoutValidation("Cf-Access-Jwt-Assertion", "jwt-cf");
            req.Headers.TryAddWithoutValidation("X-authentik-email", "ada@example.com");
            req.Headers.TryAddWithoutValidation("X-Pomerium-Claim-Email", "ada@example.com");
            req.Headers.TryAddWithoutValidation("Authentication", "cred-1");
            req.Headers.TryAddWithoutValidation("X-Authentication", "cred-2");
            req.Headers.TryAddWithoutValidation("X-Authorisation", "cred-3");
            req.Headers.TryAddWithoutValidation("X-OAuth", "cred-4");
            req.Headers.TryAddWithoutValidation("X-Authn", "cred-5");
            req.Headers.TryAddWithoutValidation("X-Api-Keys", "cred-6");
            req.Headers.TryAddWithoutValidation("X-Keys", "cred-7");
            req.Headers.TryAddWithoutValidation("X-Auth0-Client", "cred-8");
            req.Headers.TryAddWithoutValidation("X-Keyid", "cred-9");
            req.Headers.TryAddWithoutValidation("Accept-Token", "cred-10");
            req.Headers.TryAddWithoutValidation("X-Session-Id", "sess-123");
            req.Headers.TryAddWithoutValidation("Stripe-Signature", "sig-123");
            req.Headers.TryAddWithoutValidation("X-JWT-Assertion", "jwt-123");
            req.Headers.TryAddWithoutValidation("X-Keyword", "keep-me");
            req.Headers.TryAddWithoutValidation("X-Correlation-ID", "corr-1");
            req.Headers.TryAddWithoutValidation("Sec-Fetch-Mode", "navigate");
            req.Headers.TryAddWithoutValidation("baggage", "userId=alice%40example.com,session_token=bag-secret,env=prod");
            req.Headers.TryAddWithoutValidation("Correlation-Context", "userId=alice%40example.com,session_token=cc-secret,api_key=cc-key,env=prod");
            req.Headers.TryAddWithoutValidation("tracestate", "congo=t61rcWkgMzE,acme=userEmail:alice@example.com");
            req.Headers.TryAddWithoutValidation("X-Original-URL", "/reset?token=orig-1;session=orig-2&page=2");
            req.Headers.TryAddWithoutValidation("X-Original-URL", "/other?token=orig-3&ok=1");
            req.Headers.TryAddWithoutValidation("X-Rewrite-URL", "/reset?code=rw-1&ok=1");
            req.Headers.TryAddWithoutValidation("X-Waws-Unencoded-Url", "/reset?password=waws-1");
            req.Headers.TryAddWithoutValidation("X-Envoy-Original-Path", "/reset?api_key=envoy-1");
            req.Headers.TryAddWithoutValidation("X-Original-URI", "/reset?jwt=uri-1");
            req.Headers.TryAddWithoutValidation("X-Forwarded-Uri", "/reset?secret=fwd-1");
            req.Headers.TryAddWithoutValidation("Referer", "https://app.example.com/reset?token=tok-1;session=sem-1&password=pw-1&page=2#top");
            req.Headers.TryAddWithoutValidation("Referer", "https://app.example.com/next?token=tok-3&ok=1");
            req.Headers.TryAddWithoutValidation("Origin", "https://app.example.com?jwt=tok-2&ok=1");
            return req;
        }

        var credentialHeaders = new[]
        {
            "Authentication", "X-Authentication", "X-Authorisation", "X-OAuth", "X-Authn",
            "X-Api-Keys", "X-Keys", "X-Auth0-Client", "X-Keyid",
            "X-Session-Id", "Stripe-Signature", "X-JWT-Assertion", "X-Keyword",
        };

        // SendDefaultPii = false + IncludeUserFromClaims = true on anonymous request.
        await using (var app = await KestrelTestApp.StartAsync(
            configureCore: o => o.SendDefaultPii = false,
            configureAspNetCore: a =>
            {
                a.IncludeUserFromClaims = true;
                a.CaptureRequestBody = true;
            },
            configureApp: MapEndpoints))
        {
            using var req = BuildProxyRequest();
            using var resp = await app.Http.SendAsync(req);
            Assert.Equal(HttpStatusCode.InternalServerError, resp.StatusCode);

            var ev = app.Harness.Event();
            Assert.False(ev.TryGetProperty("user", out _));

            var request = ev.GetProperty("request");
            var qs = request.GetProperty("query_string").GetString()!;
            // Without personal data no query value is sent, only the names.
            Assert.Contains("keyword=[Filtered]", qs);
            Assert.Contains("country_code=[Filtered]", qs);
            Assert.Contains("zipcode=[Filtered]", qs);
            foreach (var key in new[]
                     {
                         "code", "otp", "passcode", "passphrase", "assertion", "client_assertion",
                         "code_verifier", "recovery", "resetCode", "ticket",
                         "PHPSESSID", "jwt", "SAMLResponse", "credential", "X-Amz-Credential",
                         "accesskey", "privatekey", "signingkey", "bearer", "sso",
                     })
            {
                Assert.Contains($"{key}=[Filtered]", qs);
            }

            var headers = request.GetProperty("headers");
            foreach (var dropped in new[]
                     {
                         "X-Original-Forwarded-For", "Fastly-Client-IP", "X-Azure-ClientIP",
                         "X-Azure-SocketIP", "CloudFront-Viewer-Address",
                         "X-Envoy-External-Address", "Remote-Addr", "Remote-User",
                         "X-MS-CLIENT-PRINCIPAL-NAME", "X-MS-CLIENT-PRINCIPAL-ID", "X-MS-CLIENT-PRINCIPAL",
                         "X-Amzn-Oidc-Identity", "X-Amzn-Oidc-Data", "X-Goog-IAP-JWT-Assertion", "Cf-Access-Jwt-Assertion",
                         "X-authentik-email", "X-Pomerium-Claim-Email",
                         "X-Original-URL", "X-Rewrite-URL", "X-Waws-Unencoded-Url",
                         "X-Envoy-Original-Path", "X-Original-URI", "X-Forwarded-Uri",
                         "baggage", "Correlation-Context", "tracestate",
                     }.Concat(credentialHeaders))
            {
                Assert.False(headers.TryGetProperty(dropped, out _), $"Expected {dropped} to be omitted");
            }

            Assert.Equal("[Filtered]", headers.GetProperty("Accept-Token").GetString());
            Assert.Equal("corr-1", headers.GetProperty("X-Correlation-ID").GetString());
            Assert.Equal("navigate", headers.GetProperty("Sec-Fetch-Mode").GetString());
            Assert.Equal(
                "https://app.example.com/reset?token=[Filtered];session=[Filtered]&password=[Filtered]&page=[Filtered]#top, https://app.example.com/next?token=[Filtered]&ok=[Filtered]",
                headers.GetProperty("Referer").GetString());
            Assert.Equal("https://app.example.com?jwt=[Filtered]&ok=[Filtered]", headers.GetProperty("Origin").GetString());

            await app.Http.PostAsync("/form", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["Input.Code"] = "reset-token",
                ["Input.TwoFactorCode"] = "123456",
                ["Input.RecoveryCode"] = "ABCD-EFGH",
                ["credential"] = "id-token",
                ["SAMLResponse"] = "saml-blob",
                ["country_code"] = "US",
                ["keyword"] = "visible",
            }));
            await app.Http.PostAsync("/json", new StringContent(
                """{"resetCode":"rc-1","twoFactorCode":"123456","twoFactorRecoveryCode":"ABCD-EFGH","jwt":"j","privatekey":"p","signingkey":"s","accesskey":"a","credentials":{"u":"ada"},"zipcode":"94107","keyword":"visible"}""",
                Encoding.UTF8,
                "application/json"));

            var events = app.Harness.Envelopes().Select(e => e.Event).ToList();
            var formData = events[1].GetProperty("request").GetProperty("data");
            foreach (var key in new[] { "Input.Code", "Input.TwoFactorCode", "Input.RecoveryCode", "credential", "SAMLResponse" })
            {
                Assert.Equal("[Filtered]", formData.GetProperty(key).GetString());
            }

            Assert.Equal("US", formData.GetProperty("country_code").GetString());
            Assert.Equal("visible", formData.GetProperty("keyword").GetString());

            var jsonData = events[2].GetProperty("request").GetProperty("data");
            foreach (var key in new[] { "resetCode", "twoFactorCode", "twoFactorRecoveryCode", "jwt", "privatekey", "signingkey", "accesskey", "credentials" })
            {
                Assert.Equal("[Filtered]", jsonData.GetProperty(key).GetString());
            }

            Assert.Equal("94107", jsonData.GetProperty("zipcode").GetString());
            Assert.Equal("visible", jsonData.GetProperty("keyword").GetString());
        }

        // SendDefaultPii = true: denylist mode; proxy/identity allowed, credential headers [Filtered], URL headers filtered.
        await using (var piiApp = await KestrelTestApp.StartAsync(
            configureCore: o => o.SendDefaultPii = true,
            configureApp: MapEndpoints))
        {
            using var req = BuildProxyRequest();
            using var resp = await piiApp.Http.SendAsync(req);
            Assert.Equal(HttpStatusCode.InternalServerError, resp.StatusCode);

            var headers = piiApp.Harness.Event().GetProperty("request").GetProperty("headers");
            Assert.Equal("203.0.113.5", headers.GetProperty("Fastly-Client-IP").GetString());
            Assert.Equal("203.0.113.5", headers.GetProperty("X-Azure-SocketIP").GetString());
            Assert.Equal("ada@example.com", headers.GetProperty("X-MS-CLIENT-PRINCIPAL-NAME").GetString());
            Assert.Equal("uid-1", headers.GetProperty("X-MS-CLIENT-PRINCIPAL-ID").GetString());
            Assert.Equal("sub-1", headers.GetProperty("X-Amzn-Oidc-Identity").GetString());
            Assert.Equal("ada@example.com", headers.GetProperty("X-Pomerium-Claim-Email").GetString());
            Assert.Equal("[Filtered]", headers.GetProperty("X-MS-CLIENT-PRINCIPAL").GetString());
            Assert.Equal("[Filtered]", headers.GetProperty("X-Amzn-Oidc-Data").GetString());
            Assert.Equal("[Filtered]", headers.GetProperty("X-Goog-IAP-JWT-Assertion").GetString());
            Assert.Equal("[Filtered]", headers.GetProperty("Cf-Access-Jwt-Assertion").GetString());
            Assert.Equal("[Filtered]", headers.GetProperty("Accept-Token").GetString());

            foreach (var cred in credentialHeaders)
            {
                Assert.Equal("[Filtered]", headers.GetProperty(cred).GetString());
            }

            Assert.Equal(
                "userId=alice%40example.com,session_token=[Filtered],env=prod",
                headers.GetProperty("baggage").GetString());
            Assert.Equal(
                "userId=alice%40example.com,session_token=[Filtered],api_key=[Filtered],env=prod",
                headers.GetProperty("Correlation-Context").GetString());
            Assert.Equal(
                "congo=t61rcWkgMzE,acme=userEmail:alice@example.com",
                headers.GetProperty("tracestate").GetString());
            Assert.Equal(
                "/reset?token=[Filtered];session=[Filtered]&page=2, /other?token=[Filtered]&ok=1",
                headers.GetProperty("X-Original-URL").GetString());
            Assert.Equal("/reset?code=[Filtered]&ok=1", headers.GetProperty("X-Rewrite-URL").GetString());
            Assert.Equal("/reset?password=[Filtered]", headers.GetProperty("X-Waws-Unencoded-Url").GetString());
            Assert.Equal("/reset?api_key=[Filtered]", headers.GetProperty("X-Envoy-Original-Path").GetString());
            Assert.Equal("/reset?jwt=[Filtered]", headers.GetProperty("X-Original-URI").GetString());
            Assert.Equal("/reset?secret=[Filtered]", headers.GetProperty("X-Forwarded-Uri").GetString());
        }
    }

    [Fact]
    public async Task CaptureRequestBodyDoesNotBufferChunkedBodyOver8Kb()
    {
        bool? observedCanSeek = null;
        long? observedContentLength = -1;
        var observedLength = 0;

        await using var app = await KestrelTestApp.StartAsync(
            configureAspNetCore: a => a.CaptureRequestBody = true,
            configureApp: web =>
            {
                web.MapPost("/chunked", async (HttpContext ctx) =>
                {
                    observedContentLength = ctx.Request.ContentLength;
                    observedCanSeek = ctx.Request.Body.CanSeek;
                    using var reader = new StreamReader(ctx.Request.Body);
                    observedLength = (await reader.ReadToEndAsync()).Length;
                    throw new InvalidOperationException("chunked boom");
                });
            });

        var payload = $$"""{"blob":"{{new string('x', 16 * 1024)}}"}""";
        var bytes = Encoding.UTF8.GetBytes(payload);
        using var content = new StreamContent(new MemoryStream(bytes));
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        using var req = new HttpRequestMessage(HttpMethod.Post, "/chunked") { Content = content };
        req.Headers.TransferEncodingChunked = true;

        using var resp = await app.Http.SendAsync(req);
        Assert.Equal(HttpStatusCode.InternalServerError, resp.StatusCode);
        Assert.Null(observedContentLength);
        Assert.False(observedCanSeek);
        Assert.Equal(payload.Length, observedLength);
        Assert.False(app.Harness.Event().GetProperty("request").TryGetProperty("data", out _));
    }

    [Fact]
    public async Task DevelopmentExceptionPageCapturesUnhandledWithoutSdkFramesOrHostingDiagnosticsLeak()
    {
        using var ingest = new LoopbackIngestServer();
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = "Development",
        });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.UseMonitorio(o =>
        {
            o.IngestKey = CaptureHarness.IngestKey;
            o.IngestUrl = ingest.Url;
            o.CaptureUnhandledExceptions = false;
        });

        await using var app = builder.Build();
        app.MapGet("/dev/{id:int}", (int id) => { throw new InvalidOperationException($"dev boom {id}"); });
        await app.StartAsync();

        var address = app.Services.GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>()
            .Features.Get<Microsoft.AspNetCore.Hosting.Server.Features.IServerAddressesFeature>()!
            .Addresses.First();
        using var http = new HttpClient { BaseAddress = new Uri(address) };
        using var response = await http.GetAsync("/dev/7?api_key=SECRETVALUE123&page=2");
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);

        await app.StopAsync();

        var envelope = Assert.Single(ingest.Envelopes);
        var ev = envelope.Event;
        Assert.Equal("GET /dev/{id:int}", ev.GetProperty("transaction").GetString());
        Assert.DoesNotContain("SECRETVALUE123", ev.GetRawText(), StringComparison.Ordinal);

        var ex = Assert.Single(envelope.Exceptions.EnumerateArray());
        Assert.Equal("AspNetCore.UnhandledException", ex.GetProperty("mechanism").GetProperty("type").GetString());
        Assert.False(ex.GetProperty("mechanism").GetProperty("handled").GetBoolean());

        var frames = ex.GetProperty("stacktrace").GetProperty("frames").EnumerateArray().ToList();
        Assert.DoesNotContain(frames, f => f.TryGetProperty("module", out var m) && IsSdkModule(m.GetString()));
    }

    [Fact]
    public async Task HostingAndKestrelLogsDoNotLeakBreadcrumbsAcrossRequests()
    {
        await using var app = await KestrelTestApp.StartAsync(
            configureBuilder: b =>
            {
                b.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
                b.Logging.AddFilter<MonitorioLoggerProvider>(null, LogLevel.Trace);
            },
            configureApp: web =>
            {
                web.MapGet("/alice", () => Results.Ok("alice"));
                web.MapGet("/alice/fail", () => { throw new InvalidOperationException("alice boom"); });
                web.MapGet("/bob/boom", () => { throw new InvalidOperationException("bob boom"); });
            });

        Assert.Equal(HttpStatusCode.OK, (await app.Http.GetAsync("/alice?reset_token=SECRET")).StatusCode);
        Assert.Equal(HttpStatusCode.InternalServerError, (await app.Http.GetAsync("/alice/fail?reset_token=SECRET2")).StatusCode);
        await WaitForEnvelopesAsync(app.Harness, 1);

        Assert.Equal(HttpStatusCode.InternalServerError, (await app.Http.GetAsync("/bob/boom")).StatusCode);
        var envelopes = await WaitForEnvelopesAsync(app.Harness, 2);
        Assert.Equal(2, envelopes.Count);

        var bob = envelopes.Single(e =>
            e.Exceptions.EnumerateArray().Last().GetProperty("value").GetString() == "bob boom");
        var bobCrumbs = bob.Event.GetProperty("breadcrumbs").GetProperty("values").EnumerateArray()
            .Select(c => c.GetRawText())
            .ToList();

        Assert.DoesNotContain(bobCrumbs, c => c.Contains("/alice", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(bobCrumbs, c => c.Contains("SECRET", StringComparison.Ordinal));
        Assert.DoesNotContain(bobCrumbs, c => c.Contains("Connection id", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DevelopmentBadHttpRequestIsNotCaptured()
    {
        await using var app = await KestrelTestApp.StartAsync(
            environmentName: "Development",
            configureApp: web => web.MapGet("/q", (int id) => Results.Ok(id)));

        using var response = await app.Http.GetAsync("/q?id=notanumber");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);

        await Task.Delay(250);
        Assert.Empty(app.Harness.Envelopes());
    }

    [Fact]
    public async Task ConventionalAndAreaMvcRoutesSubstituteRouteValuesInTransaction()
    {
        await using var app = await KestrelTestApp.StartAsync(
            configureBuilder: b => b.Services
                .AddControllersWithViews()
                .AddApplicationPart(typeof(ConventionalHomeController).Assembly),
            configureApp: web =>
            {
                web.MapControllerRoute("areas", "{area:exists}/{controller=Home}/{action=Index}/{id?}");
                web.MapControllerRoute("default", "{controller=Home}/{action=Index}/{id?}");
            });

        Assert.Equal(HttpStatusCode.InternalServerError, (await app.Http.GetAsync("/ConventionalHome/Boom/5")).StatusCode);
        Assert.Equal(HttpStatusCode.InternalServerError, (await app.Http.GetAsync("/Admin/AreaAdmin/Boom/6")).StatusCode);

        var envelopes = await WaitForEnvelopesAsync(app.Harness, 2);
        Assert.Equal(2, envelopes.Count);
        Assert.Equal("GET /ConventionalHome/Boom/{id?}", envelopes[0].Event.GetProperty("transaction").GetString());
        Assert.Equal("ConventionalHome", envelopes[0].Tag("route.controller"));
        Assert.Equal("Boom", envelopes[0].Tag("route.action"));

        Assert.Equal("GET /Admin/AreaAdmin/Boom/{id?}", envelopes[1].Event.GetProperty("transaction").GetString());
        Assert.Equal("AreaAdmin", envelopes[1].Tag("route.controller"));
        Assert.Equal("Boom", envelopes[1].Tag("route.action"));
    }

    [Fact]
    public async Task PathBasePreservedForExceptionHandlerFallbackAndReexecutedUrl()
    {
        await using (var app = await KestrelTestApp.StartAsync(
            configureApp: web =>
            {
                web.UsePathBase("/api");
                web.UseExceptionHandler("/error");
                web.Use(async (ctx, next) =>
                {
                    if (ctx.Request.Path == "/raw")
                    {
                        throw new InvalidOperationException("raw boom");
                    }

                    await next();
                });
                web.Map("/error", () => Results.Text("handled", statusCode: 500));
                web.MapGet("/orders/{id:int}", (int id) => { throw new InvalidOperationException($"order {id}"); });
            }))
        {
            using var rawResponse = await app.Http.GetAsync("/api/raw");
            Assert.Equal(HttpStatusCode.InternalServerError, rawResponse.StatusCode);

            using var orderResponse = await app.Http.GetAsync("/api/orders/42");
            Assert.Equal(HttpStatusCode.InternalServerError, orderResponse.StatusCode);

            var envelopes = await WaitForEnvelopesAsync(app.Harness, 2);
            Assert.Equal(2, envelopes.Count);

            Assert.Equal("GET /api/raw", envelopes[0].Event.GetProperty("transaction").GetString());
            Assert.EndsWith("/api/raw", envelopes[0].Event.GetProperty("request").GetProperty("url").GetString());

            Assert.Equal("GET /api/orders/{id:int}", envelopes[1].Event.GetProperty("transaction").GetString());
            Assert.EndsWith("/api/orders/42", envelopes[1].Event.GetProperty("request").GetProperty("url").GetString());
        }

        await using (var reexecApp = await KestrelTestApp.StartAsync(
            addMonitorioAspNetCore: false,
            configureBuilder: b => b.Logging.AddFilter<MonitorioLoggerProvider>(
                "Microsoft.AspNetCore.Diagnostics.ExceptionHandlerMiddleware",
                LogLevel.None),
            configureApp: web =>
            {
                web.UsePathBase("/api");
                web.UseExceptionHandler("/error");
                web.Use(async (ctx, next) =>
                {
                    if (ctx.Request.Path == "/reexec")
                    {
                        throw new InvalidOperationException("reexec boom");
                    }

                    await next();
                });
                web.UseMonitorio();
                web.Map("/error", () => Results.Text("handled", statusCode: 500));
            }))
        {
            using var response = await reexecApp.Http.GetAsync("/api/reexec");
            Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);

            var envelopes = await WaitForEnvelopesAsync(reexecApp.Harness, 1);
            var ev = Assert.Single(envelopes).Event;
            Assert.Equal("GET /api/reexec", ev.GetProperty("transaction").GetString());
            Assert.EndsWith("/api/reexec", ev.GetProperty("request").GetProperty("url").GetString());
        }
    }

    [Fact]
    public async Task DevelopmentShortCircuitFilterRegisteredFirstStillCapturesOnceAndHonorsFilters()
    {
        await using var app = await KestrelTestApp.StartAsync(
            environmentName: "Development",
            addMonitorioAspNetCore: false,
            configureBuilder: b =>
            {
                b.Services.AddSingleton<IDeveloperPageExceptionFilter, ShortCircuitDeveloperPageFilter>();
                b.Services.AddMonitorioAspNetCore(a =>
                {
                    a.FilterRequest = ctx => ctx.Request.Path.StartsWithSegments("/health");
                    a.AddExceptionFilter<CustomIgnoredException>();
                });
            },
            configureApp: web =>
            {
                web.MapGet("/dev/{id:int}", (int id) => { throw new InvalidOperationException($"dev boom {id}"); });
                web.MapGet("/health/boom", () => { throw new InvalidOperationException("health boom"); });
                web.MapGet("/ignored", () => { throw new CustomIgnoredException("ignored boom"); });
                web.MapGet("/bad", (int id) => Results.Ok(id));
            });

        using var filteredResp = await app.Http.GetAsync("/health/boom");
        Assert.Equal((HttpStatusCode)418, filteredResp.StatusCode);

        using var ignoredResp = await app.Http.GetAsync("/ignored");
        Assert.Equal((HttpStatusCode)418, ignoredResp.StatusCode);

        using var badResp = await app.Http.GetAsync("/bad?id=notanumber");
        Assert.Equal((HttpStatusCode)418, badResp.StatusCode);

        using var resp = await app.Http.GetAsync("/dev/8");
        Assert.Equal((HttpStatusCode)418, resp.StatusCode);
        Assert.Equal("custom-dev-page", await resp.Content.ReadAsStringAsync());

        var envelopes = await WaitForEnvelopesAsync(app.Harness, 1);
        await Task.Delay(150);
        var envelope = Assert.Single(app.Harness.Envelopes());
        Assert.Equal("GET /dev/{id:int}", envelope.Event.GetProperty("transaction").GetString());
        var ex = Assert.Single(envelope.Exceptions.EnumerateArray());
        Assert.Equal("AspNetCore.UnhandledException", ex.GetProperty("mechanism").GetProperty("type").GetString());
        Assert.False(ex.GetProperty("mechanism").GetProperty("handled").GetBoolean());
    }

    [Fact]
    public async Task CustomExceptionHandlerFeatureWithoutEndpointFallsBackToCurrentRoute()
    {
        await using (var app = await KestrelTestApp.StartAsync(
            configureApp: web =>
            {
                web.UseRouting();
                web.Use(async (ctx, next) =>
                {
                    try
                    {
                        await next();
                    }
                    catch (Exception ex)
                    {
                        ctx.Features.Set<IExceptionHandlerFeature>(new ExceptionHandlerFeature
                        {
                            Error = ex,
                            Path = ctx.Request.Path.Value!,
                        });
                        ctx.Response.StatusCode = 500;
                    }
                });
                web.MapGet("/orders/{id:int}", (int id) => { throw new InvalidOperationException($"order {id}"); });
            }))
        {
            using var response = await app.Http.GetAsync("/orders/12345");
            Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);

            var ev = Assert.Single(await WaitForEnvelopesAsync(app.Harness, 1)).Event;
            Assert.Equal("GET /orders/{id:int}", ev.GetProperty("transaction").GetString());
        }

        await using (var pathBaseApp = await KestrelTestApp.StartAsync(
            configureApp: web =>
            {
                web.UsePathBase("/app");
                web.UseRouting();
                web.Use(async (ctx, next) =>
                {
                    try
                    {
                        await next();
                    }
                    catch (Exception ex)
                    {
                        ctx.Features.Set<IExceptionHandlerPathFeature>(new ExceptionHandlerFeature
                        {
                            Error = ex,
                            Path = ctx.Request.Path.Value!,
                        });
                        ctx.Response.StatusCode = 500;
                    }
                });
                web.MapGet("/orders/{id:int}", (int id) => { throw new InvalidOperationException($"order {id}"); });
            }))
        {
            using var response = await pathBaseApp.Http.GetAsync("/app/orders/12345");
            Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);

            var ev = Assert.Single(await WaitForEnvelopesAsync(pathBaseApp.Harness, 1)).Event;
            Assert.Equal("GET /app/orders/{id:int}", ev.GetProperty("transaction").GetString());
        }
    }

    [Fact]
    public async Task RewrittenPathWithAndWithoutExceptionHandlerProducesSameRouteTransaction()
    {
        var transactions = new List<string?>();
        foreach (var withExceptionHandler in new[] { false, true })
        {
            await using var app = await KestrelTestApp.StartAsync(
                configureApp: web =>
                {
                    if (withExceptionHandler)
                    {
                        web.UseExceptionHandler("/error");
                    }

                    web.UseRewriter(new RewriteOptions().AddRewrite("^tenant-acme/(.*)$", "$1", skipRemainingRules: true));
                    web.UseRouting();
                    web.Map("/error", () => Results.Text("handled", statusCode: 500));
                    web.MapGet("/orders/{id:int}", (int id) => { throw new InvalidOperationException($"order {id}"); });
                });

            using var response = await app.Http.GetAsync("/tenant-acme/orders/5");
            Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);

            var ev = Assert.Single(await WaitForEnvelopesAsync(app.Harness, 1)).Event;
            transactions.Add(ev.GetProperty("transaction").GetString());
        }

        Assert.Equal("GET /orders/{id:int}", transactions[0]);
        Assert.Equal(transactions[0], transactions[1]);
    }

    [Fact]
    public async Task HostingDiagnosticsEventsAndHostFilteringBreadcrumbsAreIgnored()
    {
        await using var app = await KestrelTestApp.StartAsync(
            configureBuilder: b =>
            {
                b.Configuration["AllowedHosts"] = "good.example";
                b.Logging.AddMonitorio(o => o.MinimumEventLevel = LogLevel.Information);
            },
            configureApp: web =>
            {
                web.MapGet("/ok", () => Results.Ok("ok"));
                web.MapGet("/boom", () => { throw new InvalidOperationException("bob boom"); });
            });

        using (var rejected = new HttpRequestMessage(HttpMethod.Get, "/ok"))
        {
            rejected.Headers.Host = "alice-tenant.example";
            using var rejectedResp = await app.Http.SendAsync(rejected);
            Assert.Equal(HttpStatusCode.BadRequest, rejectedResp.StatusCode);
        }

        using (var okReq = new HttpRequestMessage(HttpMethod.Get, "/ok?api_key=SECRETINFO1"))
        {
            okReq.Headers.Host = "good.example";
            using var okResp = await app.Http.SendAsync(okReq);
            Assert.Equal(HttpStatusCode.OK, okResp.StatusCode);
        }

        using (var boomReq = new HttpRequestMessage(HttpMethod.Get, "/boom"))
        {
            boomReq.Headers.Host = "good.example";
            using var boomResp = await app.Http.SendAsync(boomReq);
            Assert.Equal(HttpStatusCode.InternalServerError, boomResp.StatusCode);
        }

        var envelopes = await WaitForEnvelopesAsync(app.Harness, 1);
        await Task.Delay(200);
        var allEnvelopes = app.Harness.Envelopes();
        foreach (var env in allEnvelopes)
        {
            Assert.DoesNotContain("SECRETINFO1", env.Event.GetRawText(), StringComparison.Ordinal);
            Assert.False(
                env.Event.TryGetProperty("logger", out var loggerProp)
                && string.Equals(loggerProp.GetString(), "Microsoft.AspNetCore.Hosting.Diagnostics", StringComparison.Ordinal));
        }

        var bob = Assert.Single(allEnvelopes, e =>
            e.Event.TryGetProperty("exception", out _)
            && e.Exceptions.EnumerateArray().Last().GetProperty("value").GetString() == "bob boom");
        var bobCrumbs = bob.Event.GetProperty("breadcrumbs").GetProperty("values").EnumerateArray()
            .Select(c => c.GetRawText())
            .ToList();
        Assert.DoesNotContain(bobCrumbs, c => c.Contains("alice-tenant.example", StringComparison.Ordinal));
        Assert.DoesNotContain(bobCrumbs, c => c.Contains("Microsoft.AspNetCore.HostFiltering", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CaptureStartupErrorsReportsHostingDiagnosticsStartupFailure()
    {
        using var harness = new CaptureHarness();
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = "Production",
            Args = new[] { "--captureStartupErrors=true" },
        });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddMonitorio(harness.Client);
        builder.Logging.AddMonitorio();
        builder.Services.AddMonitorioAspNetCore();

        await using var app = builder.Build();
        app.UseMiddleware<ThrowingConstructorMiddleware>();
        app.MapGet("/ok", () => "ok");
        await app.StartAsync();

        var address = app.Services.GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>()
            .Features.Get<Microsoft.AspNetCore.Hosting.Server.Features.IServerAddressesFeature>()!
            .Addresses.First();
        using var http = new HttpClient { BaseAddress = new Uri(address) };
        using var response = await http.GetAsync("/ok");
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);

        var envelopes = await WaitForEnvelopesAsync(harness, 1);
        await app.StopAsync();

        Assert.Contains(
            envelopes,
            e => e.Event.TryGetProperty("logger", out var logger)
                 && string.Equals(logger.GetString(), "Microsoft.AspNetCore.Hosting.Diagnostics", StringComparison.Ordinal)
                 && e.Event.GetRawText().Contains("startup constructor boom", StringComparison.Ordinal));
    }

    [Fact]
    public async Task FilteredRequestsDoNotLeakBreadcrumbsToOtherRequests()
    {
        await using (var app = await KestrelTestApp.StartAsync(
            configureAspNetCore: a => a.FilterRequest = ctx => ctx.Request.Path.StartsWithSegments("/webhooks"),
            configureApp: web =>
            {
                web.MapGet("/webhooks", (ILoggerFactory lf) =>
                {
                    lf.CreateLogger("MyApp.Webhooks").LogInformation("Webhook for {Email}", "alice@example.com");
                    return Results.Ok("ok");
                });
                web.MapGet("/real", () => { throw new InvalidOperationException("real boom"); });
            }))
        {
            Assert.Equal(HttpStatusCode.OK, (await app.Http.GetAsync("/webhooks")).StatusCode);
            Assert.Equal(HttpStatusCode.InternalServerError, (await app.Http.GetAsync("/real")).StatusCode);

            var envelope = Assert.Single(await WaitForEnvelopesAsync(app.Harness, 1));
            var crumbs = envelope.Event.GetProperty("breadcrumbs").GetProperty("values").EnumerateArray()
                .Select(c => c.GetRawText())
                .ToList();
            Assert.DoesNotContain(crumbs, c => c.Contains("alice@example.com", StringComparison.Ordinal));
            Assert.DoesNotContain(crumbs, c => c.Contains("/webhooks", StringComparison.Ordinal));
        }

        await using (var parallelApp = await KestrelTestApp.StartAsync(
            configureAspNetCore: a => a.FilterRequest = ctx => ctx.Request.Path.StartsWithSegments("/health"),
            configureApp: web =>
            {
                web.MapGet("/health/{n:int}", (int n, ILoggerFactory lf) =>
                {
                    lf.CreateLogger("MyApp.Health").LogInformation("probe SKIPPED-{N}", n);
                    return Results.Ok("ok");
                });
                web.MapGet("/real/{n:int}", (int n, ILoggerFactory lf) =>
                {
                    lf.CreateLogger("MyApp.Real").LogInformation("work REAL-{N}", n);
                    throw new InvalidOperationException($"real {n}");
                });
            }))
        {
            await Task.WhenAll(Enumerable.Range(0, 150).Select(async i =>
            {
                using var resp = await parallelApp.Http.GetAsync($"/health/{i}");
            }));
            await Task.WhenAll(Enumerable.Range(0, 150).Select(async i =>
            {
                using var resp = await parallelApp.Http.GetAsync($"/real/{i}");
            }));

            var envelopes = await WaitForEnvelopesAsync(parallelApp.Harness, 150);
            Assert.Equal(150, envelopes.Count);
            foreach (var env in envelopes)
            {
                var value = env.Exceptions.EnumerateArray().Last().GetProperty("value").GetString()!;
                var expectedId = value.Split(' ')[1];
                var crumbs = env.Event.GetProperty("breadcrumbs").GetProperty("values").EnumerateArray()
                    .Select(c => c.GetRawText())
                    .ToList();
                Assert.DoesNotContain(crumbs, c => c.Contains("SKIPPED-", StringComparison.Ordinal));
                Assert.DoesNotContain(
                    crumbs,
                    c => c.Contains("REAL-", StringComparison.Ordinal)
                         && !c.Contains($"REAL-{expectedId}", StringComparison.Ordinal));
            }
        }
    }

    [Fact]
    public async Task SensitiveCodeAndSegmentKeyMatcherFiltersCredentialsAndKeepsBenignCodes()
    {
        var cases = new (string Key, bool ShouldFilter)[]
        {
            ("api_keys", true),
            ("access_keys", true),
            ("pin", true),
            ("pin_code", true),
            ("device_code", true),
            ("user_code", true),
            ("verification_code", true),
            ("verificationCode", true),
            ("confirmation_code", true),
            ("mfa_code", true),
            ("mfaCode", true),
            ("sms_code", true),
            ("email_code", true),
            ("2fa_code", true),
            ("security_code", true),
            ("otp_code", true),
            ("auth_code", true),
            ("reset_code", true),
            ("recovery_code", true),
            ("twofactor_code", true),
            ("activation_code", true),
            ("invite_code", true),
            ("invitation_code", true),
            ("backup_code", true),
            ("backupCode", true),
            ("Input.BackupCode", true),
            ("confirm_code", true),
            ("verify_code", true),
            ("VerifyCode", true),
            ("access_code", true),
            ("login_code", true),
            ("onetime_code", true),
            ("one_time_code", true),
            ("OneTimeCode", true),
            ("magic_code", true),
            ("signin_code", true),
            ("sign_in_code", true),
            ("phone_code", true),
            ("Input.VerificationCode", true),
            ("country_code", false),
            ("zipcode", false),
            ("postal_code", false),
            ("area_code", false),
            ("currency_code", false),
            ("status_code", false),
            ("promo_code", false),
            ("error_code", false),
            ("language_code", false),
            ("product_code", false),
            ("Input.CountryCode", false),
            ("hotpink", false),
        };

        // The name rules are under test, so personal data is on: without it every query value is filtered.
        await using var app = await KestrelTestApp.StartAsync(
            configureCore: o => o.SendDefaultPii = true,
            configureAspNetCore: a => a.CaptureRequestBody = true,
            configureApp: web =>
            {
                web.MapPost("/keys", async (HttpContext ctx) =>
                {
                    using var reader = new StreamReader(ctx.Request.Body);
                    _ = await reader.ReadToEndAsync();
                    throw new InvalidOperationException("keys boom");
                });
            });

        var query = string.Join("&", cases.Select((c, i) => $"{c.Key}=val{i}"));
        var jsonMap = cases.Select((c, i) => new KeyValuePair<string, string>(c.Key, $"val{i}"))
            .ToDictionary(p => p.Key, p => p.Value);
        using var content = new StringContent(JsonSerializer.Serialize(jsonMap), Encoding.UTF8, "application/json");
        using var resp = await app.Http.PostAsync($"/keys?{query}", content);
        Assert.Equal(HttpStatusCode.InternalServerError, resp.StatusCode);

        var req = Assert.Single(await WaitForEnvelopesAsync(app.Harness, 1)).Event.GetProperty("request");
        var qs = req.GetProperty("query_string").GetString()!;
        var data = req.GetProperty("data");

        for (var i = 0; i < cases.Length; i++)
        {
            var (key, shouldFilter) = cases[i];
            var expected = shouldFilter ? "[Filtered]" : $"val{i}";
            Assert.Contains($"{key}={expected}", qs);
            Assert.Equal(expected, data.GetProperty(key).GetString());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UrlHeaderValuesPreserveCommasInQueryAndFilterMultiValuedHeaders(bool sendDefaultPii)
    {
        var cases = new (string Header, string[] Values, bool AllowedWithoutPii, string Expected)[]
        {
            (
                "Referer",
                new[] { "https://app.example/search?tags=a,b&token=CTRL0SECRET" },
                true,
                "https://app.example/search?tags=a,b&token=[Filtered]"
            ),
            (
                "Referer",
                new[] { "https://app.example/files?paths=/docs,/img&token=COMMA1SECRET" },
                true,
                "https://app.example/files?paths=/docs,/img&token=[Filtered]"
            ),
            (
                "Referer",
                new[] { "https://app.example/files?paths=/docs, /img&access_token=COMMA2SECRET" },
                true,
                "https://app.example/files?paths=/docs, /img&access_token=[Filtered]"
            ),
            (
                "Referer",
                new[] { "https://app.example/cb?allowed=https://a.example,https://b.example&client_secret=COMMA3SECRET" },
                true,
                "https://app.example/cb?allowed=https://a.example,https://b.example&client_secret=[Filtered]"
            ),
            (
                "Referer",
                new[] { "https://app.example/#/reset?dirs=/a,/b&code=COMMA4SECRET" },
                true,
                "https://app.example/#/reset?dirs=/a,/b&code=[Filtered]"
            ),
            (
                "Origin",
                new[] { "https://app.example/?x=/a,/b&session=COMMA5SECRET" },
                true,
                "https://app.example/?x=/a,/b&session=[Filtered]"
            ),
            (
                "X-Original-URL",
                new[] { "/export?cols=/name,/email&api_key=COMMA6SECRET" },
                false,
                "/export?cols=/name,/email&api_key=[Filtered]"
            ),
            (
                "X-Forwarded-Uri",
                new[] { "/Identity/Account/ResetPassword?return=/a,/b&code=COMMA7SECRET" },
                false,
                "/Identity/Account/ResetPassword?return=/a,/b&code=[Filtered]"
            ),
            (
                "Referer",
                new[]
                {
                    "https://app.example/files?paths=/docs,/img&token=MULTI1SECRET",
                    "https://app.example/next?token=MULTI2SECRET&ok=1",
                },
                true,
                "https://app.example/files?paths=/docs,/img&token=[Filtered]&ok=1"
            ),
            (
                "X-Original-URL",
                new[]
                {
                    "/export?cols=/name,/email&api_key=MULTI3SECRET",
                    "/other?token=MULTI4SECRET&ok=1",
                },
                false,
                "/export?cols=/name,/email&api_key=[Filtered]&ok=1"
            ),
            (
                "Referer",
                new[] { "https://app.example/login?password=hunter,/PW1SECRET?x" },
                true,
                "https://app.example/login?password=[Filtered]"
            ),
            (
                "Referer",
                new[] { "https://app.example/cb?token=abc,/x?TOK0SECRET" },
                true,
                "https://app.example/cb?token=[Filtered]"
            ),
            (
                "Referer",
                new[] { "https://app.example/cb?token=abc,https://h/x?y=TOK1SECRET" },
                true,
                "https://app.example/cb?token=[Filtered]"
            ),
            (
                "Referer",
                new[] { "https://app.example/cb?client_secret=a, /x?CS1SECRET" },
                true,
                "https://app.example/cb?client_secret=[Filtered]"
            ),
            (
                "X-Original-URL",
                new[] { "/login?password=hunter,/PW2SECRET?x" },
                false,
                "/login?password=[Filtered]"
            ),
            (
                "Referer",
                new[] { "https://a/?x=1, https://b/?token=SPLIT1SECRET" },
                true,
                "https://a/?x=1, https://b/?token=[Filtered]"
            ),
            (
                "X-Original-URL",
                new[] { "/a?x=1,/b?api_key=SPLIT2SECRET" },
                false,
                "/a?x=1,/b?api_key=[Filtered]"
            ),
        };

        // Without personal data every query value is filtered; null where the header is not sent at all.
        var expectedWithoutPii = new string?[]
        {
            "https://app.example/search?tags=[Filtered]&token=[Filtered]",
            "https://app.example/files?paths=[Filtered]&token=[Filtered]",
            "https://app.example/files?paths=[Filtered]&access_token=[Filtered]",
            "https://app.example/cb?allowed=[Filtered]&client_secret=[Filtered]",
            "https://app.example/#/reset?dirs=[Filtered]&code=[Filtered]",
            "https://app.example/?x=[Filtered]&session=[Filtered]",
            null,
            null,
            "https://app.example/files?paths=[Filtered]&token=[Filtered]&ok=[Filtered]",
            null,
            "https://app.example/login?password=[Filtered]",
            "https://app.example/cb?token=[Filtered]",
            "https://app.example/cb?token=[Filtered]",
            "https://app.example/cb?client_secret=[Filtered]",
            null,
            "https://a/?x=[Filtered]",
            null,
        };
        Assert.Equal(cases.Length, expectedWithoutPii.Length);

        await using var app = await KestrelTestApp.StartAsync(
            configureCore: o => o.SendDefaultPii = sendDefaultPii,
            configureApp: web => web.MapGet("/boom", () => { throw new InvalidOperationException("boom"); }));

        for (var i = 0; i < cases.Length; i++)
        {
            var (header, values, allowedWithoutPii, expected) = cases[i];
            using var req = new HttpRequestMessage(HttpMethod.Get, "/boom");
            foreach (var value in values)
            {
                req.Headers.TryAddWithoutValidation(header, value);
            }

            using var resp = await app.Http.SendAsync(req);
            Assert.Equal(HttpStatusCode.InternalServerError, resp.StatusCode);

            var envelopes = await WaitForEnvelopesAsync(app.Harness, i + 1);
            var headers = envelopes[i].Event.GetProperty("request").GetProperty("headers");
            if (!sendDefaultPii && !allowedWithoutPii)
            {
                Assert.False(headers.TryGetProperty(header, out _), $"Expected {header} to be omitted when SendDefaultPii is false");
            }
            else
            {
                Assert.Equal(sendDefaultPii ? expected : expectedWithoutPii[i], headers.GetProperty(header).GetString());
            }

            Assert.DoesNotContain("SECRET", headers.GetRawText(), StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DevelopmentThrowingFilterStillProducesSingleEventForEndpointException(bool userFilterFirst)
    {
        await using var app = await KestrelTestApp.StartAsync(
            environmentName: "Development",
            configureBuilder: b =>
            {
                var descriptor = ServiceDescriptor.Singleton<IDeveloperPageExceptionFilter, ThrowingDeveloperPageFilter>();
                if (userFilterFirst)
                {
                    b.Services.Insert(0, descriptor);
                }
                else
                {
                    b.Services.Add(descriptor);
                }
            },
            configureApp: web => web.MapGet("/dev-throw/{id:int}", (int id) =>
            {
                throw new InvalidOperationException($"endpoint boom {id}");
            }));

        try
        {
            using var resp = await app.Http.GetAsync("/dev-throw/9");
        }
        catch (HttpRequestException)
        {
        }

        await WaitForEnvelopesAsync(app.Harness, 1);
        await Task.Delay(200);
        var envelope = Assert.Single(app.Harness.Envelopes());
        Assert.Equal("GET /dev-throw/{id:int}", envelope.Event.GetProperty("transaction").GetString());
        var ex = Assert.Single(envelope.Exceptions.EnumerateArray());
        Assert.Equal("endpoint boom 9", ex.GetProperty("value").GetString());
        Assert.Equal("AspNetCore.UnhandledException", ex.GetProperty("mechanism").GetProperty("type").GetString());
        Assert.False(ex.GetProperty("mechanism").GetProperty("handled").GetBoolean());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AspNetCoreOptionsDependingOnLoggingBuildWithoutHangingAndCaptureDevelopmentUnhandledOnce(bool useGenericLogger)
    {
        using var ingest = new LoopbackIngestServer();
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = "Development",
        });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.UseMonitorio(o =>
        {
            o.IngestKey = CaptureHarness.IngestKey;
            o.IngestUrl = ingest.Url;
            o.CaptureUnhandledExceptions = false;
        });

        var optionsBuilder = builder.Services.AddOptions<MonitorioAspNetCoreOptions>();
        if (useGenericLogger)
        {
            optionsBuilder.Configure<ILogger<AspNetCoreMiddlewareTests>>((o, logger) =>
            {
                o.FilterRequest = ctx =>
                {
                    logger.LogDebug("filter {Path}", ctx.Request.Path);
                    return ctx.Request.Path.StartsWithSegments("/health");
                };
                o.AddExceptionFilter<CustomIgnoredException>();
            });
        }
        else
        {
            optionsBuilder.Configure<ILoggerFactory>((o, loggerFactory) =>
            {
                var logger = loggerFactory.CreateLogger("FilterLog");
                o.FilterRequest = ctx =>
                {
                    logger.LogDebug("filter {Path}", ctx.Request.Path);
                    return ctx.Request.Path.StartsWithSegments("/health");
                };
                o.AddExceptionFilter<CustomIgnoredException>();
            });
        }

        var buildTask = Task.Run(() => builder.Build());
        var completed = await Task.WhenAny(buildTask, Task.Delay(TimeSpan.FromSeconds(10)));
        Assert.True(ReferenceEquals(completed, buildTask), "WebApplicationBuilder.Build() timed out.");

        await using var app = await buildTask;
        app.MapGet("/health/boom", () => { throw new InvalidOperationException("health boom"); });
        app.MapGet("/ignored", () => { throw new CustomIgnoredException("ignored boom"); });
        app.MapGet("/dev/{id:int}", (int id) => { throw new InvalidOperationException($"dev boom {id}"); });
        await app.StartAsync();

        var address = app.Services.GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>()
            .Features.Get<Microsoft.AspNetCore.Hosting.Server.Features.IServerAddressesFeature>()!
            .Addresses.First();
        using var http = new HttpClient { BaseAddress = new Uri(address) };

        Assert.Equal(HttpStatusCode.InternalServerError, (await http.GetAsync("/health/boom")).StatusCode);
        Assert.Equal(HttpStatusCode.InternalServerError, (await http.GetAsync("/ignored")).StatusCode);
        Assert.Equal(HttpStatusCode.InternalServerError, (await http.GetAsync("/dev/42")).StatusCode);

        await app.StopAsync();

        var envelope = Assert.Single(ingest.Envelopes);
        Assert.Equal("GET /dev/{id:int}", envelope.Event.GetProperty("transaction").GetString());
        var ex = Assert.Single(envelope.Exceptions.EnumerateArray());
        Assert.Equal("dev boom 42", ex.GetProperty("value").GetString());
        Assert.Equal("AspNetCore.UnhandledException", ex.GetProperty("mechanism").GetProperty("type").GetString());
        Assert.False(ex.GetProperty("mechanism").GetProperty("handled").GetBoolean());
    }

    private sealed class ShortCircuitDeveloperPageFilter : IDeveloperPageExceptionFilter
    {
        public async Task HandleExceptionAsync(ErrorContext errorContext, Func<ErrorContext, Task> next)
        {
            errorContext.HttpContext.Response.StatusCode = 418;
            await errorContext.HttpContext.Response.WriteAsync("custom-dev-page");
        }
    }

    private sealed class ThrowingDeveloperPageFilter : IDeveloperPageExceptionFilter
    {
        public Task HandleExceptionAsync(ErrorContext errorContext, Func<ErrorContext, Task> next) =>
            throw new InvalidCastException("filter bug");
    }

    private sealed class ThrowingConstructorMiddleware
    {
        public ThrowingConstructorMiddleware(RequestDelegate next) =>
            throw new InvalidOperationException("startup constructor boom");

        public Task InvokeAsync(HttpContext context) => Task.CompletedTask;
    }

    private sealed class SweepWorker : BackgroundService
    {
        private readonly MonitorioClient _client;
        private readonly TaskCompletionSource _sweep;
        private readonly TaskCompletionSource _swept;

        public SweepWorker(MonitorioClient client, TaskCompletionSource sweep, TaskCompletionSource swept)
        {
            _client = client;
            _sweep = sweep;
            _swept = swept;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            await _sweep.Task.WaitAsync(stoppingToken);
            using (_client.PushScope())
            {
                _client.SetTag("worker", "sweep");
                _client.AddBreadcrumb("sweep started", category: "worker");
                await Task.Delay(10, stoppingToken);
                _client.CaptureMessage("sweep found stale rows", new CaptureOptions { Level = CaptureLevel.Warning });
            }

            _swept.TrySetResult();
        }
    }

    private static async Task<List<SentEnvelope>> WaitForEnvelopesAsync(CaptureHarness harness, int expectedCount)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            var current = harness.Envelopes();
            if (current.Count >= expectedCount)
            {
                return current;
            }

            await Task.Delay(25);
        }

        return harness.Envelopes();
    }

    private static bool IsSdkModule(string? module) =>
        !string.IsNullOrEmpty(module)
        && module!.StartsWith("Monitorio.", StringComparison.Ordinal)
        && !module.StartsWith("Monitorio.AspNetCore.Tests.", StringComparison.Ordinal)
        && !module.StartsWith("Monitorio.Tests.", StringComparison.Ordinal);

    private sealed class CustomIgnoredException : Exception
    {
        public CustomIgnoredException(string message) : base(message)
        {
        }
    }
}
