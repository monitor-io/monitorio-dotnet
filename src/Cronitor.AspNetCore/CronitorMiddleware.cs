using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Claims;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

namespace Cronitor.AspNetCore;

internal sealed class CronitorMiddleware
{
    internal const string UnhandledExceptionMechanism = "AspNetCore.UnhandledException";
    private const string DeveloperPageUnhandledExceptionEventName = "UnhandledException";

    private static readonly object ActiveItemKey = new();
    private static readonly AsyncLocal<ActiveRequest?> CurrentRequest = new();

    private readonly RequestDelegate _next;
    private readonly CronitorClient? _client;
    private readonly CronitorAspNetCoreOptions _options;

    public CronitorMiddleware(RequestDelegate next, IServiceProvider services)
    {
        _next = next ?? throw new ArgumentNullException(nameof(next));
        _client = services.GetService<CronitorClient>();
        _client?.TrySetLogCategoryRules(services.GetService<CronitorLogCategoryRules>());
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
            context.Items[ActiveItemKey] = true;
            var skippedRequest = new ActiveRequest(context, skipped: true);
            var previousSkipped = CurrentRequest.Value;
            CurrentRequest.Value = skippedRequest;
            using var skippedScopePop = _client.PushScope();
            try
            {
                await _next(context).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _client.SuppressException(ex);
                throw;
            }
            finally
            {
                skippedRequest.Complete();
                CurrentRequest.Value = previousSkipped;
                context.Items.Remove(ActiveItemKey);
            }

            return;
        }

        context.Items[ActiveItemKey] = true;

        var method = context.Request.Method;
        var pathBase = context.Request.PathBase.Value ?? string.Empty;
        var incomingExceptionPath = GetExceptionFeature(context)?.Path;
        var requestPath = !string.IsNullOrEmpty(incomingExceptionPath)
            ? incomingExceptionPath
            : context.Request.Path.Value;
        var displayPath = BuildDisplayPath(pathBase, requestPath);
        var url = BuildUrl(context.Request.Scheme, context.Request.Host, displayPath);
        var rawQuery = context.Request.QueryString.Value;

        BufferedBody? bufferedBody = null;
        if (_options.CaptureRequestBody)
        {
            bufferedBody = await TryBufferBodyAsync(context).ConfigureAwait(false);
        }

        var state = new RequestScopeState(context, method, url, displayPath, pathBase, rawQuery, bufferedBody);
        var activeRequest = new ActiveRequest(context, skipped: false);
        var previousRequest = CurrentRequest.Value;
        CurrentRequest.Value = activeRequest;

        var originalRequestFeature = context.Features.Get<IHttpRequestFeature>();
        RequestTrackingFeature? trackingFeature = null;
        if (originalRequestFeature is not null)
        {
            trackingFeature = new RequestTrackingFeature(context, originalRequestFeature, state);
            context.Features.Set<IHttpRequestFeature>(trackingFeature);
        }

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

                var exceptionFeature = GetExceptionFeature(context);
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
            if (trackingFeature is not null
                && ReferenceEquals(context.Features.Get<IHttpRequestFeature>(), trackingFeature))
            {
                context.Features.Set(originalRequestFeature);
            }

            activeRequest.Complete();
            CurrentRequest.Value = previousRequest;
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

    internal static void HandleDeveloperPageLog(
        CronitorClient client,
        CronitorAspNetCoreOptions options,
        LogLevel logLevel,
        EventId eventId,
        Exception? exception)
    {
        if (exception is null
            || logLevel == LogLevel.None
            || !string.Equals(eventId.Name, DeveloperPageUnhandledExceptionEventName, StringComparison.Ordinal))
        {
            return;
        }

        var active = CurrentRequest.Value;
        var context = active?.Context;
        if (active is null || context is null)
        {
            return;
        }

        if (active.Skipped)
        {
            client.SuppressException(exception);
            return;
        }

        TryCaptureUnhandled(exception, context, client, options);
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
        var exceptionFeature = GetExceptionFeature(context);
        var endpoint = ResolveEndpoint(context, state, exceptionFeature);

        if (scope.Request is null)
        {
            scope.Request = BuildRequest(context, state, sendDefaultPii);
        }

        if (string.IsNullOrEmpty(scope.Transaction))
        {
            scope.Transaction = BuildTransaction(context, state, endpoint, exceptionFeature);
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
        HttpContext context,
        RequestScopeState state,
        Endpoint? endpoint,
        IExceptionHandlerFeature? exceptionFeature)
    {
        var pathBase = ResolvePathBase(context, state);

        if (endpoint is RouteEndpoint routeEndpoint
            && !string.IsNullOrEmpty(routeEndpoint.RoutePattern.RawText))
        {
            var pattern = routeEndpoint.RoutePattern.RawText!;
            if (endpoint.Metadata.GetMetadata<ControllerActionDescriptor>() is { } descriptor
                && HasConventionalRouteParameters(routeEndpoint.RoutePattern))
            {
                var routeValues = exceptionFeature?.RouteValues ?? context.Request.RouteValues;
                pattern = SubstituteConventionalRouteValues(pattern, routeValues, descriptor);
            }

            if (!pattern.StartsWith('/'))
            {
                pattern = "/" + pattern;
            }

            var fullPattern = pathBase.Length > 0 ? pathBase + pattern : pattern;
            return $"{state.Method} {fullPattern}";
        }

        var fallbackPath = !string.IsNullOrEmpty(exceptionFeature?.Path)
            ? BuildDisplayPath(pathBase, exceptionFeature!.Path)
            : state.DisplayPath;
        return $"{state.Method} {fallbackPath}";
    }

    private static IExceptionHandlerFeature? GetExceptionFeature(HttpContext context) =>
        context.Features.Get<IExceptionHandlerPathFeature>()
        ?? context.Features.Get<IExceptionHandlerFeature>();

    private static Endpoint? ResolveEndpoint(
        HttpContext context,
        RequestScopeState state,
        IExceptionHandlerFeature? exceptionFeature)
    {
        if (exceptionFeature is null)
        {
            return context.GetEndpoint();
        }

        if (exceptionFeature.Endpoint is { } featureEndpoint)
        {
            return featureEndpoint;
        }

        if (state.ExceptionReexecuted)
        {
            return null;
        }

        if (!string.IsNullOrEmpty(exceptionFeature.Path))
        {
            var currentPath = context.Request.Path.Value;
            var expectedPath = context.Request.PathBase.HasValue || state.PathBase.Length == 0
                ? exceptionFeature.Path
                : BuildDisplayPath(state.PathBase, exceptionFeature.Path);
            if (!string.Equals(currentPath, expectedPath, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
        }

        return context.GetEndpoint();
    }

    private static string ResolvePathBase(HttpContext context, RequestScopeState state)
    {
        var currentPathBase = context.Request.PathBase.Value;
        if (!string.IsNullOrEmpty(currentPathBase))
        {
            return currentPathBase!;
        }

        return state.PathBase;
    }

    private static bool HasConventionalRouteParameters(RoutePattern routePattern)
    {
        var parameters = routePattern.Parameters;
        for (var i = 0; i < parameters.Count; i++)
        {
            var name = parameters[i].Name;
            if (string.Equals(name, "controller", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "action", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "area", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string SubstituteConventionalRouteValues(
        string pattern,
        RouteValueDictionary? routeValues,
        ControllerActionDescriptor descriptor)
    {
        var area = GetRouteValue(routeValues, descriptor, "area");
        var controller = GetRouteValue(routeValues, descriptor, "controller", descriptor.ControllerName);
        var action = GetRouteValue(routeValues, descriptor, "action", descriptor.ActionName);

        var sb = new StringBuilder(pattern.Length);
        var i = 0;
        while (i < pattern.Length)
        {
            if (pattern[i] != '{')
            {
                sb.Append(pattern[i]);
                i++;
                continue;
            }

            if (i + 1 < pattern.Length && pattern[i + 1] == '{')
            {
                sb.Append("{{");
                i += 2;
                continue;
            }

            var end = FindClosingBrace(pattern, i);
            if (end < 0)
            {
                sb.Append(pattern, i, pattern.Length - i);
                break;
            }

            var nameStart = i + 1;
            while (nameStart < end && pattern[nameStart] == '*')
            {
                nameStart++;
            }

            var nameEnd = nameStart;
            while (nameEnd < end
                   && pattern[nameEnd] != ':'
                   && pattern[nameEnd] != '='
                   && pattern[nameEnd] != '?')
            {
                nameEnd++;
            }

            var paramName = pattern.Substring(nameStart, nameEnd - nameStart);
            string? replacement;
            var isConventionalParam = true;
            if (string.Equals(paramName, "area", StringComparison.OrdinalIgnoreCase))
            {
                replacement = area;
            }
            else if (string.Equals(paramName, "controller", StringComparison.OrdinalIgnoreCase))
            {
                replacement = controller;
            }
            else if (string.Equals(paramName, "action", StringComparison.OrdinalIgnoreCase))
            {
                replacement = action;
            }
            else
            {
                isConventionalParam = false;
                replacement = null;
            }

            if (isConventionalParam && !string.IsNullOrEmpty(replacement))
            {
                sb.Append(replacement);
                i = end + 1;
            }
            else if (isConventionalParam
                     && end > i + 1
                     && pattern[end - 1] == '?'
                     && (i == 0 || pattern[i - 1] == '/')
                     && (end + 1 == pattern.Length || pattern[end + 1] == '/'))
            {
                if (end + 1 < pattern.Length && pattern[end + 1] == '/')
                {
                    i = end + 2;
                }
                else
                {
                    if (sb.Length > 0 && sb[sb.Length - 1] == '/')
                    {
                        sb.Length--;
                    }

                    i = end + 1;
                }
            }
            else
            {
                sb.Append(pattern, i, end - i + 1);
                i = end + 1;
            }
        }

        return sb.ToString();
    }

    private static string? GetRouteValue(
        RouteValueDictionary? routeValues,
        ControllerActionDescriptor descriptor,
        string key,
        string? fallback = null)
    {
        if (routeValues is not null
            && routeValues.TryGetValue(key, out var rawValue)
            && rawValue?.ToString() is { Length: > 0 } value)
        {
            return value;
        }

        if (descriptor.RouteValues.TryGetValue(key, out var descriptorValue)
            && !string.IsNullOrEmpty(descriptorValue))
        {
            return descriptorValue;
        }

        return string.IsNullOrEmpty(fallback) ? null : fallback;
    }

    private static int FindClosingBrace(string pattern, int openBraceIndex)
    {
        var depth = 0;
        for (var i = openBraceIndex; i < pattern.Length; i++)
        {
            if (pattern[i] == '{')
            {
                depth++;
            }
            else if (pattern[i] == '}')
            {
                depth--;
                if (depth == 0)
                {
                    return i;
                }
            }
        }

        return -1;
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
        if (string.IsNullOrEmpty(path))
        {
            return pathBase.Length == 0 ? "/" : pathBase;
        }

        var normalizedPath = path![0] == '/' ? path : "/" + path;
        var combined = pathBase + normalizedPath;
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

    private sealed class ActiveRequest
    {
        private HttpContext? _context;

        public ActiveRequest(HttpContext context, bool skipped)
        {
            _context = context;
            Skipped = skipped;
        }

        public HttpContext? Context => Volatile.Read(ref _context);

        public bool Skipped { get; }

        public void Complete() => Interlocked.Exchange(ref _context, null);
    }

    private sealed class RequestTrackingFeature : IHttpRequestFeature
    {
        private readonly HttpContext _context;
        private readonly IHttpRequestFeature _inner;
        private readonly RequestScopeState _state;

        public RequestTrackingFeature(HttpContext context, IHttpRequestFeature inner, RequestScopeState state)
        {
            _context = context;
            _inner = inner;
            _state = state;
        }

        public string Protocol
        {
            get => _inner.Protocol;
            set => _inner.Protocol = value;
        }

        public string Scheme
        {
            get => _inner.Scheme;
            set => _inner.Scheme = value;
        }

        public string Method
        {
            get => _inner.Method;
            set => _inner.Method = value;
        }

        public string PathBase
        {
            get => _inner.PathBase;
            set
            {
                var previous = _inner.PathBase ?? string.Empty;
                _inner.PathBase = value;
                if (!string.IsNullOrEmpty(value) && value.Length > previous.Length)
                {
                    _state.RecordPathBase(value);
                }
            }
        }

        public string Path
        {
            get => _inner.Path;
            set
            {
                var previous = _inner.Path;
                _inner.Path = value;
                if (!string.Equals(previous, value, StringComparison.OrdinalIgnoreCase)
                    && GetExceptionFeature(_context) is { } exceptionFeature
                    && !IsPathBaseRestore(previous, value, exceptionFeature))
                {
                    _state.MarkExceptionReexecuted();
                }
            }
        }

        private bool IsPathBaseRestore(string? previous, string? value, IExceptionHandlerFeature exceptionFeature)
        {
            if (string.IsNullOrEmpty(value)
                || string.Equals(value, exceptionFeature.Path, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var recordedPathBase = _state.PathBase;
            if (recordedPathBase.Length == 0)
            {
                return false;
            }

            var prev = previous ?? string.Empty;
            if (value!.Length <= prev.Length
                || (prev.Length > 0 && !value.EndsWith(prev, StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }

            var prefix = value.Substring(0, value.Length - prev.Length);
            var currentPathBase = _inner.PathBase ?? string.Empty;
            return string.Equals(prefix, recordedPathBase, StringComparison.OrdinalIgnoreCase)
                || string.Equals(prefix, currentPathBase, StringComparison.OrdinalIgnoreCase)
                || string.Equals(currentPathBase + prefix, recordedPathBase, StringComparison.OrdinalIgnoreCase)
                || (prefix.Length > 0
                    && prefix[0] == '/'
                    && recordedPathBase.EndsWith(prefix, StringComparison.OrdinalIgnoreCase));
        }

        public string QueryString
        {
            get => _inner.QueryString;
            set => _inner.QueryString = value;
        }

        public string RawTarget
        {
            get => _inner.RawTarget;
            set => _inner.RawTarget = value;
        }

        public IHeaderDictionary Headers
        {
            get => _inner.Headers;
            set => _inner.Headers = value;
        }

        public Stream Body
        {
            get => _inner.Body;
            set => _inner.Body = value;
        }
    }

    private sealed class RequestScopeState
    {
        private HttpContext? _context;
        private string _pathBase;
        private int _exceptionReexecuted;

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
            _pathBase = pathBase;
            RawQuery = rawQuery;
            BufferedBody = bufferedBody;
        }

        public HttpContext? Context => Volatile.Read(ref _context);

        public string Method { get; }

        public string Url { get; }

        public string DisplayPath { get; }

        public string PathBase => Volatile.Read(ref _pathBase);

        public bool ExceptionReexecuted => Volatile.Read(ref _exceptionReexecuted) != 0;

        public string? RawQuery { get; }

        public BufferedBody? BufferedBody { get; }

        public void RecordPathBase(string pathBase) => Volatile.Write(ref _pathBase, pathBase);

        public void MarkExceptionReexecuted() => Volatile.Write(ref _exceptionReexecuted, 1);

        // Clear the HttpContext reference before Kestrel recycles it for another request.
        public void Complete() => Interlocked.Exchange(ref _context, null);
    }
}
