using System;
using System.Threading;
using Cronitor;
using Cronitor.AspNetCore;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Extension methods for registering Cronitor ASP.NET Core services in an <see cref="IServiceCollection"/>.</summary>
public static class CronitorAspNetCoreServiceCollectionExtensions
{
    private const string ExceptionHandlerMiddlewareCategory =
        "Microsoft.AspNetCore.Diagnostics.ExceptionHandlerMiddleware";
    private const string DeveloperExceptionPageMiddlewareCategory =
        "Microsoft.AspNetCore.Diagnostics.DeveloperExceptionPageMiddleware";
    private const string HostingDiagnosticsCategory =
        "Microsoft.AspNetCore.Hosting.Diagnostics";
    private const string HostFilteringCategory =
        "Microsoft.AspNetCore.HostFiltering";
    private const string KestrelCategory =
        "Microsoft.AspNetCore.Server.Kestrel";

    /// <summary>
    /// Registers Cronitor ASP.NET Core integration, including an <see cref="IStartupFilter"/> that
    /// places the Cronitor middleware at the front of the HTTP pipeline. Calling this method more
    /// than once does not register duplicate startup filters or middleware.
    /// </summary>
    public static IServiceCollection AddCronitorAspNetCore(
        this IServiceCollection services,
        Action<CronitorAspNetCoreOptions>? configure = null)
    {
        if (services is null)
        {
            throw new ArgumentNullException(nameof(services));
        }

        services.AddCronitor();
        services.AddOptions<CronitorAspNetCoreOptions>();
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IConfigureOptions<CronitorAspNetCoreOptions>, CronitorAspNetCoreOptionsSetup>());

        if (configure is not null)
        {
            services.Configure(configure);
        }

        CronitorLoggingBuilderExtensions.AddIgnoredCategory(services, ExceptionHandlerMiddlewareCategory);
        CronitorLoggingBuilderExtensions.AddIgnoredBreadcrumbCategory(services, HostingDiagnosticsCategory);
        CronitorLoggingBuilderExtensions.AddCategoryEventFilter(
            services,
            HostingDiagnosticsCategory,
            static (logLevel, exception) => exception is not null || logLevel >= LogLevel.Error);
        CronitorLoggingBuilderExtensions.AddIgnoredBreadcrumbCategory(services, KestrelCategory);
        CronitorLoggingBuilderExtensions.AddIgnoredBreadcrumbCategory(services, HostFilteringCategory);
        CronitorLoggingBuilderExtensions.AddCategoryInterceptor(
            services,
            DeveloperExceptionPageMiddlewareCategory,
            CreateDeveloperPageInterceptor);
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IConfigureOptions<LoggerFilterOptions>, CronitorAspNetCoreLogFilterSetup>());
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IDeveloperPageExceptionFilter, CronitorDeveloperPageExceptionFilter>());

        services.TryAddEnumerable(ServiceDescriptor.Transient<IStartupFilter, CronitorStartupFilter>());
        return services;
    }

    private static Action<CronitorClient, LogLevel, EventId, Exception?> CreateDeveloperPageInterceptor(IServiceProvider services)
    {
        CronitorAspNetCoreOptions? cachedOptions = null;
        return (client, logLevel, eventId, exception) =>
        {
            var options = Volatile.Read(ref cachedOptions);
            if (options is null)
            {
                var resolved = services.GetService<IOptions<CronitorAspNetCoreOptions>>()?.Value
                    ?? new CronitorAspNetCoreOptions();
                options = Interlocked.CompareExchange(ref cachedOptions, resolved, null) ?? resolved;
            }

            CronitorMiddleware.HandleDeveloperPageLog(client, options, logLevel, eventId, exception);
        };
    }

    private sealed class CronitorAspNetCoreOptionsSetup : IConfigureOptions<CronitorAspNetCoreOptions>
    {
        private readonly IConfiguration? _configuration;

        public CronitorAspNetCoreOptionsSetup(IConfiguration? configuration = null) =>
            _configuration = configuration;

        public void Configure(CronitorAspNetCoreOptions options)
        {
            var section = _configuration?.GetSection(CronitorConfiguration.SectionName);
            if (section is null)
            {
                return;
            }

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

    private sealed class CronitorAspNetCoreLogFilterSetup : IConfigureOptions<LoggerFilterOptions>
    {
        public void Configure(LoggerFilterOptions options)
        {
            options.AddFilter<CronitorLoggerProvider>(ExceptionHandlerMiddlewareCategory, LogLevel.None);
        }
    }
}
