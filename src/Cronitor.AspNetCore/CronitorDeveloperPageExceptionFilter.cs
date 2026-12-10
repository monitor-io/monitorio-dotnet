using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Cronitor.AspNetCore;

internal sealed class CronitorDeveloperPageExceptionFilter : IDeveloperPageExceptionFilter
{
    private readonly CronitorClient? _client;
    private readonly CronitorAspNetCoreOptions _options;

    public CronitorDeveloperPageExceptionFilter(IServiceProvider services)
    {
        _client = services.GetService<CronitorClient>();
        _options = services.GetService<IOptions<CronitorAspNetCoreOptions>>()?.Value ?? new CronitorAspNetCoreOptions();
    }

    public Task HandleExceptionAsync(ErrorContext errorContext, Func<ErrorContext, Task> next)
    {
        if (_client is not null && errorContext?.Exception is { } exception)
        {
            if (CronitorMiddleware.ShouldSkipRequest(errorContext.HttpContext, _options))
            {
                _client.SuppressException(exception);
            }
            else
            {
                CronitorMiddleware.TryCaptureUnhandled(exception, errorContext.HttpContext, _client, _options);
            }
        }

        return next(errorContext!);
    }
}
