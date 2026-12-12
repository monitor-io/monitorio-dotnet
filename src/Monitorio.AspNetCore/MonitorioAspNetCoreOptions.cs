using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Http;

namespace Monitorio.AspNetCore;

/// <summary>Configuration options for the Monitor.io ASP.NET Core middleware.</summary>
public sealed class MonitorioAspNetCoreOptions
{
    /// <summary>Maximum request body size attached when <see cref="CaptureRequestBody"/> is enabled (8 KB).</summary>
    public const int MaxRequestBodyBytes = 8 * 1024;

    /// <summary>
    /// Whether to attach <c>application/json</c> and form request bodies (when
    /// <c>Content-Length</c> is known and up to 8 KB) to captured error events. Credential-like keys
    /// are replaced with <c>[Filtered]</c>. Defaults to <c>false</c>.
    /// </summary>
    /// <remarks>
    /// The SDK does not read the body. It copies the bytes while the application reads them, so
    /// request size limits and the request stream behave as without the SDK. A body the
    /// application did not read to its end is not attached.
    /// </remarks>
    public bool CaptureRequestBody { get; set; }

    /// <summary>
    /// Optional predicate evaluated at the start of each request. Return <c>true</c> to skip
    /// Monitor.io request scoping, breadcrumbs, and unhandled exception capture for the request.
    /// </summary>
    public Func<HttpContext, bool>? FilterRequest { get; set; }

    /// <summary>
    /// Predicates evaluated when the middleware intercepts an unhandled exception. If any predicate
    /// returns <c>true</c>, the exception is not captured (it is still rethrown unchanged). By
    /// default, ignores <see cref="BadHttpRequestException"/> and what a client that went away
    /// leaves behind: <see cref="OperationCanceledException"/> and <see cref="IOException"/> when
    /// <see cref="HttpContext.RequestAborted"/> is cancelled, and
    /// <see cref="ConnectionResetException"/> and <see cref="ConnectionAbortedException"/> always.
    /// </summary>
    public IList<Func<Exception, HttpContext, bool>> ExceptionFilters { get; set; } = CreateDefaultExceptionFilters();

    /// <summary>
    /// Whether to populate <see cref="MonitorioScope.User"/> from <see cref="HttpContext.User"/>
    /// claims (and the connection remote IP address when <see cref="MonitorioOptions.SendDefaultPii"/>
    /// is enabled). When <c>null</c> (the default), follows <see cref="MonitorioOptions.SendDefaultPii"/>.
    /// </summary>
    public bool? IncludeUserFromClaims { get; set; }

    /// <summary>Adds an exception filter that ignores exceptions matching <paramref name="filter"/>.</summary>
    public void AddExceptionFilter(Func<Exception, bool> filter)
    {
        if (filter is null)
        {
            throw new ArgumentNullException(nameof(filter));
        }

        ExceptionFilters.Add((exception, _) => filter(exception));
    }

    /// <summary>Adds an exception filter that ignores exceptions of type <typeparamref name="TException"/>.</summary>
    public void AddExceptionFilter<TException>() where TException : Exception =>
        ExceptionFilters.Add(static (exception, _) => exception is TException);

    private static List<Func<Exception, HttpContext, bool>> CreateDefaultExceptionFilters() =>
        new()
        {
            static (exception, context) =>
                exception is OperationCanceledException && context.RequestAborted.IsCancellationRequested,
            static (exception, _) => exception is BadHttpRequestException,

            // The client closed or reset the connection while the application read the request
            // or wrote the response. The server reports that as one of its connection exceptions,
            // or as an IOException on a request that is already aborted (ASP.NET Core's own
            // exception handler treats the same pair as a client disconnect). The connection
            // exceptions are checked without the token: the server cancels it a moment later.
            static (exception, context) =>
                exception is ConnectionResetException or ConnectionAbortedException
                || (exception is IOException && context.RequestAborted.IsCancellationRequested),
        };
}
