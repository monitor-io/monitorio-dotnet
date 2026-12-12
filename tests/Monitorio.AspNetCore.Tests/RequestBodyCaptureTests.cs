using System.Net;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Monitorio.AspNetCore.Tests;

public sealed record BodyCaptureOrder(int OrderId, string? Password, string? Note);

[ApiController]
[Route("mvc/body")]
public sealed class BodyCaptureController : ControllerBase
{
    [HttpPost("bound")]
    public IActionResult Bound([FromBody] BodyCaptureOrder order) =>
        throw new InvalidOperationException($"mvc bound {order.OrderId}");
}

/// <summary>
/// <c>CaptureRequestBody</c> must not change what the application sees: the SDK copies the bytes
/// the application reads and never reads the body itself.
/// </summary>
public class RequestBodyCaptureTests
{
    private static readonly string FiveKilobyteJson = $$"""{"blob":"{{new string('z', 5000)}}"}""";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnEndpointThatLowersTheRequestSizeLimitStillRejectsTheBody(bool captureRequestBody)
    {
        var handlerRan = false;
        await using var app = await KestrelTestApp.StartAsync(
            configureAspNetCore: a => a.CaptureRequestBody = captureRequestBody,
            configureApp: web =>
            {
                web.MapPost("/tiny", async (HttpContext ctx) =>
                {
                    using var reader = new StreamReader(ctx.Request.Body);
                    var text = await reader.ReadToEndAsync();
                    handlerRan = true;
                    return Results.Text("uploaded=" + text.Length);
                }).WithMetadata(new RequestSizeLimitAttribute(100));
            });

        using var response = await app.Http.PostAsync(
            "/tiny", new StringContent(FiveKilobyteJson, Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.False(handlerRan);
        Assert.Empty(app.Harness.Envelopes());
    }

    [Fact]
    public async Task TheApplicationSeesTheSameBodyStreamBehaviourWithCaptureOn()
    {
        bool? canSeek = null;
        string? read = null;
        await using var app = await KestrelTestApp.StartAsync(
            configureAspNetCore: a => a.CaptureRequestBody = true,
            configureApp: web =>
            {
                web.MapPost("/json", async (HttpContext ctx) =>
                {
                    canSeek = ctx.Request.Body.CanSeek;
                    using var reader = new StreamReader(ctx.Request.Body);
                    read = await reader.ReadToEndAsync();
                    throw new InvalidOperationException("json boom");
                });
            });

        var payload = """{"orderId":42,"password":"hunter2"}""";
        using var response = await app.Http.PostAsync("/json", new StringContent(payload, Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal(payload, read);
        Assert.False(canSeek); // as without the SDK: the body is not swapped for a buffered, seekable one
        var data = app.Harness.Event().GetProperty("request").GetProperty("data");
        Assert.Equal(42, data.GetProperty("orderId").GetInt64());
        Assert.Equal("[Filtered]", data.GetProperty("password").GetString());
    }

    [Fact]
    public async Task ABodyBoundByTheFrameworkIsCaptured()
    {
        await using var app = await KestrelTestApp.StartAsync(
            configureAspNetCore: a => a.CaptureRequestBody = true,
            configureBuilder: builder => builder.Services.AddControllers()
                .AddApplicationPart(typeof(BodyCaptureController).Assembly),
            configureApp: web =>
            {
                web.MapControllers();
                web.MapPost("/minimal/bound", (BodyCaptureOrder order) =>
                {
                    throw new InvalidOperationException($"minimal bound {order.OrderId}");
                });
            });

        var payload = """{"orderId":7,"password":"hunter2","note":"fragile"}""";
        using var minimal = await app.Http.PostAsync("/minimal/bound", new StringContent(payload, Encoding.UTF8, "application/json"));
        using var mvc = await app.Http.PostAsync("/mvc/body/bound", new StringContent(payload, Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.InternalServerError, minimal.StatusCode);
        Assert.Equal(HttpStatusCode.InternalServerError, mvc.StatusCode);
        var events = app.Harness.Envelopes().Select(e => e.Event).ToList();
        Assert.Equal(2, events.Count);
        foreach (var captured in events)
        {
            var data = captured.GetProperty("request").GetProperty("data");
            Assert.Equal(7, data.GetProperty("orderId").GetInt64());
            Assert.Equal("[Filtered]", data.GetProperty("password").GetString());
            Assert.Equal("fragile", data.GetProperty("note").GetString());
        }
    }

    [Fact]
    public async Task ABodyTheApplicationDidNotReadIsNotAttached()
    {
        await using var app = await KestrelTestApp.StartAsync(
            configureAspNetCore: a => a.CaptureRequestBody = true,
            configureApp: web =>
            {
                web.MapPost("/unread", (HttpContext _) =>
                {
                    throw new InvalidOperationException("failed before reading the body");
                });
                web.MapPost("/partial", async (HttpContext ctx) =>
                {
                    var first = new byte[10];
                    _ = await ctx.Request.Body.ReadAsync(first.AsMemory(0, 10));
                    throw new InvalidOperationException("failed after reading ten bytes");
                });
            });

        var payload = """{"orderId":42,"password":"hunter2","note":"only complete bodies are attached"}""";
        using var unread = await app.Http.PostAsync("/unread", new StringContent(payload, Encoding.UTF8, "application/json"));
        using var partial = await app.Http.PostAsync("/partial", new StringContent(payload, Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.InternalServerError, unread.StatusCode);
        Assert.Equal(HttpStatusCode.InternalServerError, partial.StatusCode);
        var events = app.Harness.Envelopes().Select(e => e.Event).ToList();
        Assert.Equal(2, events.Count);
        Assert.All(events, captured => Assert.False(captured.GetProperty("request").TryGetProperty("data", out _)));
    }
}
