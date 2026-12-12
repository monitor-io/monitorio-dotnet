using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Monitorio.AspNetCore;

internal sealed class MonitorioDeveloperPageExceptionFilter : IDeveloperPageExceptionFilter
{
    private readonly MonitorioClient? _client;
    private readonly MonitorioAspNetCoreOptions _options;

    public MonitorioDeveloperPageExceptionFilter(IServiceProvider services)
    {
        _client = services.GetService<MonitorioClient>();
        _options = services.GetService<IOptions<MonitorioAspNetCoreOptions>>()?.Value ?? new MonitorioAspNetCoreOptions();
    }

    public Task HandleExceptionAsync(ErrorContext errorContext, Func<ErrorContext, Task> next)
    {
        if (_client is not null && errorContext?.Exception is { } exception)
        {
            if (MonitorioMiddleware.ShouldSkipRequest(errorContext.HttpContext, _options))
            {
                _client.SuppressException(exception);
            }
            else
            {
                MonitorioMiddleware.TryCaptureUnhandled(exception, errorContext.HttpContext, _client, _options);
            }
        }

        return next(errorContext!);
    }
}
