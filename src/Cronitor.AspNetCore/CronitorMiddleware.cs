using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

namespace Cronitor.AspNetCore;

internal sealed class CronitorMiddleware
{
    internal const string UnhandledExceptionMechanism = "AspNetCore.UnhandledException";

    private static readonly object ActiveItemKey = new();

    private readonly RequestDelegate _next;
    private readonly CronitorClient? _client;
    private readonly CronitorAspNetCoreOptions _options;

    public CronitorMiddleware(RequestDelegate next, IServiceProvider services)
    {
        _next = next ?? throw new ArgumentNullException(nameof(next));
        _client = services.GetService<CronitorClient>();
        _options = services.GetService<IOptions<CronitorAspNetCoreOptions>>()?.Value ?? new CronitorAspNetCoreOptions();
    }

    public async Task InvokeAsync(HttpContext context)
    {
        if (_client is null || context.Items.ContainsKey(ActiveItemKey))
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        if (ShouldSkipRequest(context, _options))
        {
            try
            {
                await _next(context).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _client.SuppressException(ex);
                throw;
            }

            return;
        }

        context.Items[ActiveItemKey] = true;

        var method = context.Request.Method;
        var pathBase = context.Request.PathBase.Value ?? string.Empty;
        var displayPath = BuildDisplayPath(pathBase, context.Request.Path.Value);
        var url = BuildUrl(context.Request.Scheme, context.Request.Host, displayPath);
        var rawQuery = context.Request.QueryString.Value;

        BufferedBody? bufferedBody = null;
        if (_options.CaptureRequestBody)
        {
            bufferedBody = await TryBufferBodyAsync(context).ConfigureAwait(false);
        }

        var state = new RequestScopeState(context, method, url, displayPath, pathBase, rawQuery, bufferedBody);

        using var scopePop = _client.PushScope();
        try
        {
            _client.ConfigureScope(scope => scope.AddEvaluator(evaluated => PopulateScope(evaluated, state)));
            _client.AddBreadcrumb(
                message: $"{method} {displayPath}",
                category: "http",
                level: BreadcrumbLevel.Info,
                data: new Dictionary<string, string>
                {
                    ["url"] = url,
                    ["method"] = method,
                },
                type: "http");

            try
            {
                await _next(context).ConfigureAwait(false);

                var exceptionFeature = context.Features.Get<IExceptionHandlerFeature>();
                if (exceptionFeature?.Error is { } featureError)
                {
                    TryCaptureUnhandled(featureError, context, _client, _options);
                }
            }
            catch (Exception ex)
            {
                TryCaptureUnhandled(ex, context, _client, _options);
                throw;
            }
        }
        finally
        {
            state.Complete();
            context.Items.Remove(ActiveItemKey);
        }
    }

    internal static bool ShouldSkipRequest(HttpContext context, CronitorAspNetCoreOptions options)
    {
        var filter = options.FilterRequest;
        if (filter is null)
        {
            return false;
        }

        try
        {
            return filter(context);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool ShouldIgnoreException(Exception exception, HttpContext context, CronitorAspNetCoreOptions options)
    {
        var filters = options.ExceptionFilters;
        if (filters is null || filters.Count == 0)
        {
            return false;
        }

        for (var i = 0; i < filters.Count; i++)
        {
            var filter = filters[i];
            if (filter is null)
            {
                continue;
            }

            try
            {
                if (filter(exception, context))
                {
                    return true;
                }
            }
            catch (Exception)
            {
            }
        }

        return false;
    }

    internal static void TryCaptureUnhandled(
        Exception exception,
        HttpContext context,
        CronitorClient client,
        CronitorAspNetCoreOptions options)
    {
        try
        {
            if (ShouldIgnoreException(exception, context, options))
            {
                client.SuppressException(exception);
                return;
            }

            client.SendException(
                exception,
                new CaptureOptions { Level = CaptureLevel.Error },
                monitor: null,
                environment: null,
                mechanism: UnhandledExceptionMechanism,
                handled: false);
        }
        catch (Exception)
        {
        }
    }

    private void PopulateScope(CronitorScope scope, RequestScopeState state)
    {
        var context = state.Context;
        if (context is null)
        {
            return;
        }

        var sendDefaultPii = _client!.Options.SendDefaultPii;
        var exceptionFeature = context.Features.Get<IExceptionHandlerFeature>();
        var endpoint = exceptionFeature?.Endpoint ?? context.GetEndpoint();

        if (scope.Request is null)
        {
            scope.Request = BuildRequest(context, state, sendDefaultPii);
        }

        if (string.IsNullOrEmpty(scope.Transaction))
        {
            scope.Transaction = BuildTransaction(state, endpoint, exceptionFeature);
        }

        if (endpoint?.Metadata.GetMetadata<ControllerActionDescriptor>() is { } descriptor)
        {
            var existingTags = scope.Tags;
            if (!string.IsNullOrEmpty(descriptor.ControllerName) && !existingTags.ContainsKey("route.controller"))
            {
                scope.SetTag("route.controller", descriptor.ControllerName);
            }

            if (!string.IsNullOrEmpty(descriptor.ActionName) && !existingTags.ContainsKey("route.action"))
            {
                scope.SetTag("route.action", descriptor.ActionName);
            }
        }

        var tags = scope.Tags;
        if (!string.IsNullOrEmpty(context.TraceIdentifier) && !tags.ContainsKey("RequestId"))
        {
            scope.SetTag("RequestId", context.TraceIdentifier);
        }

        if (!string.IsNullOrEmpty(context.Connection.Id) && !tags.ContainsKey("ConnectionId"))
        {
            scope.SetTag("ConnectionId", context.Connection.Id);
        }

        var includeUser = _options.IncludeUserFromClaims ?? sendDefaultPii;
        if (includeUser && scope.User is null)
        {
            var user = BuildUser(context, sendDefaultPii);
            if (user is not null)
            {
                scope.User = user;
            }
        }
    }

    private static CronitorRequest BuildRequest(HttpContext context, RequestScopeState state, bool sendDefaultPii)
    {
        var request = new CronitorRequest
        {
            Url = state.Url,
            Method = state.Method,
            QueryString = RequestDataFilter.FilterQueryString(state.RawQuery),
            Cookies = RequestDataFilter.FilterCookies(context.Request.Headers, sendDefaultPii),
        };

        var headers = RequestDataFilter.FilterHeaders(context.Request.Headers, sendDefaultPii);
        if (headers is not null)
        {
            request.Headers = headers;
        }

        if (state.BufferedBody is { } body)
        {
            request.Data = RequestDataFilter.ParseAndFilterBody(body.Bytes, body.MediaType);
        }

        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!string.IsNullOrEmpty(Environment.MachineName))
        {
            env["SERVER_NAME"] = Environment.MachineName;
        }

        var port = RequestDataFilter.FormatPort(context);
        if (port is not null)
        {
            env["SERVER_PORT"] = port;
        }

        if (sendDefaultPii && context.Connection.RemoteIpAddress?.ToString() is { Length: > 0 } remoteAddr)
        {
            env["REMOTE_ADDR"] = remoteAddr;
        }

        if (env.Count > 0)
        {
            request.Env = env;
        }

        return request;
    }

    private static string BuildTransaction(
        RequestScopeState state,
        Endpoint? endpoint,
        IExceptionHandlerFeature? exceptionFeature)
    {
        if (endpoint is RouteEndpoint routeEndpoint
            && !string.IsNullOrEmpty(routeEndpoint.RoutePattern.RawText))
        {
            var pattern = routeEndpoint.RoutePattern.RawText!;
            if (!pattern.StartsWith('/'))
            {
                pattern = "/" + pattern;
            }

            var fullPattern = state.PathBase.Length > 0 ? state.PathBase + pattern : pattern;
            return $"{state.Method} {fullPattern}";
        }

        var fallbackPath = !string.IsNullOrEmpty(exceptionFeature?.Path)
            ? exceptionFeature!.Path
            : state.DisplayPath;
        return $"{state.Method} {fallbackPath}";
    }

    private static CronitorUser? BuildUser(HttpContext context, bool sendDefaultPii)
    {
        string? id = null;
        string? username = null;
        string? email = null;

        var principal = context.User;
        if (principal is not null)
        {
            id = FindClaimValue(principal, ClaimTypes.NameIdentifier) ?? FindClaimValue(principal, "sub");
            username = principal.Identity?.Name ?? FindClaimValue(principal, ClaimTypes.Name);
            email = FindClaimValue(principal, ClaimTypes.Email) ?? FindClaimValue(principal, "email");
        }

        var ipAddress = sendDefaultPii ? context.Connection.RemoteIpAddress?.ToString() : null;
        if (string.IsNullOrEmpty(id)
            && string.IsNullOrEmpty(username)
            && string.IsNullOrEmpty(email)
            && string.IsNullOrEmpty(ipAddress))
        {
            return null;
        }

        return new CronitorUser
        {
            Id = id,
            Username = username,
            Email = email,
            IpAddress = ipAddress,
        };
    }

    private static string? FindClaimValue(ClaimsPrincipal principal, string claimType)
    {
        var value = principal.FindFirst(claimType)?.Value;
        return string.IsNullOrEmpty(value) ? null : value;
    }

    private static async Task<BufferedBody?> TryBufferBodyAsync(HttpContext context)
    {
        if (!RequestDataFilter.TryGetSupportedBodyMediaType(context.Request.ContentType, out var mediaType)
            || mediaType is null)
        {
            return null;
        }

        var contentLength = context.Request.ContentLength;
        if (!contentLength.HasValue
            || contentLength.Value <= 0
            || contentLength.Value > CronitorAspNetCoreOptions.MaxRequestBodyBytes)
        {
            return null;
        }

        try
        {
            context.Request.EnableBuffering();
            var body = context.Request.Body;
            var maxRead = CronitorAspNetCoreOptions.MaxRequestBodyBytes + 1;
            var buffer = new byte[maxRead];
            var totalRead = 0;

            try
            {
                while (totalRead < maxRead)
                {
                    var read = await body.ReadAsync(
                        buffer.AsMemory(totalRead, maxRead - totalRead),
                        context.RequestAborted).ConfigureAwait(false);
                    if (read == 0)
                    {
                        break;
                    }

                    totalRead += read;
                }
            }
            finally
            {
                if (body.CanSeek)
                {
                    body.Position = 0;
                }
            }

            if (totalRead == 0 || totalRead > CronitorAspNetCoreOptions.MaxRequestBodyBytes)
            {
                return null;
            }

            var exact = new byte[totalRead];
            Buffer.BlockCopy(buffer, 0, exact, 0, totalRead);
            return new BufferedBody(exact, mediaType);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string BuildDisplayPath(string pathBase, string? path)
    {
        var combined = pathBase + (path ?? string.Empty);
        return combined.Length == 0 ? "/" : combined;
    }

    private static string BuildUrl(string scheme, HostString host, string displayPath)
    {
        if (host.HasValue)
        {
            var effectiveScheme = string.IsNullOrEmpty(scheme) ? "http" : scheme;
            return $"{effectiveScheme}://{host.Value}{displayPath}";
        }

        return displayPath;
    }

    private sealed class BufferedBody
    {
        public BufferedBody(byte[] bytes, MediaTypeHeaderValue mediaType)
        {
            Bytes = bytes;
            MediaType = mediaType;
        }

        public byte[] Bytes { get; }

        public MediaTypeHeaderValue MediaType { get; }
    }

    private sealed class RequestScopeState
    {
        private HttpContext? _context;

        public RequestScopeState(
            HttpContext context,
            string method,
            string url,
            string displayPath,
            string pathBase,
            string? rawQuery,
            BufferedBody? bufferedBody)
        {
            _context = context;
            Method = method;
            Url = url;
            DisplayPath = displayPath;
            PathBase = pathBase;
            RawQuery = rawQuery;
            BufferedBody = bufferedBody;
        }

        public HttpContext? Context => Volatile.Read(ref _context);

        public string Method { get; }

        public string Url { get; }

        public string DisplayPath { get; }

        public string PathBase { get; }

        public string? RawQuery { get; }

        public BufferedBody? BufferedBody { get; }

        // Clear the HttpContext reference before Kestrel recycles it for another request.
        public void Complete() => Interlocked.Exchange(ref _context, null);
    }
}
