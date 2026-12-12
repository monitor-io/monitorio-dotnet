using System;
using System.Threading;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Monitorio;
using Monitorio.AspNetCore;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Extension methods for registering Monitor.io ASP.NET Core services in an <see cref="IServiceCollection"/>.</summary>
public static class MonitorioAspNetCoreServiceCollectionExtensions
{
    private const string ExceptionHandlerMiddlewareCategory =
        "Microsoft.AspNetCore.Diagnostics.ExceptionHandlerMiddleware";
    private const string DeveloperExceptionPageMiddlewareCategory =
        "Microsoft.AspNetCore.Diagnostics.DeveloperExceptionPageMiddleware";

    // The category of Serilog.AspNetCore's request logging (app.UseSerilogRequestLogging()).
    private const string SerilogRequestLoggingCategory =
        "Serilog.AspNetCore.RequestLoggingMiddleware";

    private const string HostingDiagnosticsCategory =
        "Microsoft.AspNetCore.Hosting.Diagnostics";
    private const string HostFilteringCategory =
        "Microsoft.AspNetCore.HostFiltering";
    private const string KestrelCategory =
        "Microsoft.AspNetCore.Server.Kestrel";

    // The frame in which Kestrel catches the exception of a body reader it cannot drain.
    private const string KestrelBodyDrainFrame =
        "Kestrel.Core.Internal.Http.Http1MessageBody.OnConsumeAsync";

    /// <summary>
    /// Registers Monitor.io ASP.NET Core integration, including an <see cref="IStartupFilter"/> that
    /// places the Monitor.io middleware at the front of the HTTP pipeline. Calling this method more
    /// than once does not register duplicate startup filters or middleware.
    /// </summary>
    public static IServiceCollection AddMonitorioAspNetCore(
        this IServiceCollection services,
        Action<MonitorioAspNetCoreOptions>? configure = null)
    {
        if (services is null)
        {
            throw new ArgumentNullException(nameof(services));
        }

        services.AddMonitorio();
        services.AddOptions<MonitorioAspNetCoreOptions>();
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IConfigureOptions<MonitorioAspNetCoreOptions>, MonitorioAspNetCoreOptionsSetup>());

        if (configure is not null)
        {
            services.Configure(configure);
        }

        MonitorioLoggingBuilderExtensions.AddIgnoredCategory(services, ExceptionHandlerMiddlewareCategory);
        MonitorioLoggingBuilderExtensions.AddIgnoredBreadcrumbCategory(services, HostingDiagnosticsCategory);
        MonitorioLoggingBuilderExtensions.AddCategoryEventFilter(
            services,
            HostingDiagnosticsCategory,
            static (logLevel, exception) => exception is not null || logLevel >= LogLevel.Error);
        MonitorioLoggingBuilderExtensions.AddIgnoredBreadcrumbCategory(services, KestrelCategory);
        MonitorioLoggingBuilderExtensions.AddCategoryEventFilter(
            services,
            KestrelCategory,
            static (_, exception) => !IsLostConnectionReport(exception));
        MonitorioLoggingBuilderExtensions.AddIgnoredBreadcrumbCategory(services, HostFilteringCategory);
        MonitorioLoggingBuilderExtensions.AddCategoryInterceptor(
            services,
            DeveloperExceptionPageMiddlewareCategory,
            CreateDeveloperPageInterceptor);

        // Request logging writes one completion line per request: at Error with the exception
        // when the request failed, and at Error for any 5xx response. It runs inside the Monitor.io
        // middleware and lets the exception continue. As an event that line would claim the
        // exception as a handled log error before the middleware reports it as unhandled, and
        // would turn every 5xx status into a message event. It stays a breadcrumb.
        MonitorioLoggingBuilderExtensions.AddCategoryEventFilter(
            services,
            SerilogRequestLoggingCategory,
            static (_, _) => false);

        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IConfigureOptions<LoggerFilterOptions>, MonitorioAspNetCoreLogFilterSetup>());
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IDeveloperPageExceptionFilter, MonitorioDeveloperPageExceptionFilter>());

        services.TryAddEnumerable(ServiceDescriptor.Transient<IStartupFilter, MonitorioStartupFilter>());
        return services;
    }

    /// <summary>
    /// True for what Kestrel logs at Error after a client went away: a reset or aborted connection,
    /// and a request body it could not drain because the reset interrupted a read. Kestrel logs the
    /// last one after the request is over, so no exception filter of the middleware sees it.
    /// </summary>
    private static bool IsLostConnectionReport(Exception? exception) =>
        exception is ConnectionResetException or ConnectionAbortedException
        || (exception is InvalidOperationException
            && exception.StackTrace is { } stackTrace
            && stackTrace.Contains(KestrelBodyDrainFrame, StringComparison.Ordinal));

    private static Action<MonitorioClient, LogLevel, EventId, Exception?> CreateDeveloperPageInterceptor(IServiceProvider services)
    {
        MonitorioAspNetCoreOptions? cachedOptions = null;
        return (client, logLevel, eventId, exception) =>
        {
            var options = Volatile.Read(ref cachedOptions);
            if (options is null)
            {
                var resolved = services.GetService<IOptions<MonitorioAspNetCoreOptions>>()?.Value
                    ?? new MonitorioAspNetCoreOptions();
                options = Interlocked.CompareExchange(ref cachedOptions, resolved, null) ?? resolved;
            }

            MonitorioMiddleware.HandleDeveloperPageLog(client, options, logLevel, eventId, exception);
        };
    }

    private sealed class MonitorioAspNetCoreOptionsSetup : IConfigureOptions<MonitorioAspNetCoreOptions>
    {
        private readonly IConfiguration? _configuration;

        public MonitorioAspNetCoreOptionsSetup(IConfiguration? configuration = null) =>
            _configuration = configuration;

        public void Configure(MonitorioAspNetCoreOptions options)
        {
            if (_configuration is null)
            {
                return;
            }

            ApplySection(options, _configuration.GetSection(MonitorioConfiguration.LegacySectionName));
            ApplySection(options, _configuration.GetSection(MonitorioConfiguration.SectionName));
        }

        private static void ApplySection(MonitorioAspNetCoreOptions options, IConfiguration section)
        {
            var captureRequestBody = section["CaptureRequestBody"];
            if (captureRequestBody is not null && bool.TryParse(captureRequestBody, out var parsedBody))
            {
                options.CaptureRequestBody = parsedBody;
            }

            var includeUserFromClaims = section["IncludeUserFromClaims"];
            if (includeUserFromClaims is not null && bool.TryParse(includeUserFromClaims, out var parsedUser))
            {
                options.IncludeUserFromClaims = parsedUser;
            }
        }
    }

    private sealed class MonitorioAspNetCoreLogFilterSetup : IConfigureOptions<LoggerFilterOptions>
    {
        public void Configure(LoggerFilterOptions options)
        {
            options.AddFilter<MonitorioLoggerProvider>(ExceptionHandlerMiddlewareCategory, LogLevel.None);
        }
    }
}
