using System;
using Cronitor;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.Logging;

/// <summary>Extension methods for registering <see cref="CronitorLoggerProvider"/> on an <see cref="ILoggingBuilder"/>.</summary>
public static class CronitorLoggingBuilderExtensions
{
    /// <summary>
    /// Adds <see cref="CronitorLoggerProvider"/> using the singleton <see cref="CronitorClient"/>
    /// registered in dependency injection, registering the default client and flush hosted service
    /// when none is registered.
    /// </summary>
    public static ILoggingBuilder AddCronitor(
        this ILoggingBuilder builder,
        Action<CronitorLoggingOptions>? configure = null)
    {
        if (builder is null)
        {
            throw new ArgumentNullException(nameof(builder));
        }

        CronitorServiceCollectionExtensions.RegisterDefaultClient(builder.Services);
        AddProviderRegistration(builder.Services, configure);
        CronitorServiceCollectionExtensions.RegisterHostedService(builder.Services);
        return builder;
    }

    /// <summary>
    /// Adds <see cref="CronitorLoggerProvider"/> using an existing <see cref="CronitorClient"/>,
    /// replacing any earlier <see cref="CronitorClient"/> and <see cref="CronitorLoggerProvider"/>
    /// registrations.
    /// </summary>
    public static ILoggingBuilder AddCronitor(
        this ILoggingBuilder builder,
        CronitorClient client,
        Action<CronitorLoggingOptions>? configure = null)
    {
        if (builder is null)
        {
            throw new ArgumentNullException(nameof(builder));
        }

        if (client is null)
        {
            throw new ArgumentNullException(nameof(client));
        }

        builder.Services.Replace(ServiceDescriptor.Singleton(client));
        ReplaceProviderRegistration(builder.Services, configure);
        CronitorServiceCollectionExtensions.RegisterHostedService(builder.Services);
        return builder;
    }

    internal static void AddProviderRegistration(
        IServiceCollection services,
        Action<CronitorLoggingOptions>? configure = null)
    {
        if (configure is not null)
        {
            services.AddSingleton(new CronitorLoggingOptionsConfigurator(configure));
        }

        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<ILoggerProvider, CronitorLoggerProvider>(CreateProvider));
        AddDefaultFilter(services);
    }

    internal static void AddIgnoredBreadcrumbCategory(IServiceCollection services, string categoryPrefix)
    {
        if (services is null || string.IsNullOrEmpty(categoryPrefix))
        {
            return;
        }

        for (var i = 0; i < services.Count; i++)
        {
            if (services[i].ImplementationInstance is CronitorIgnoredBreadcrumbCategory existing
                && string.Equals(existing.CategoryPrefix, categoryPrefix, StringComparison.Ordinal))
            {
                return;
            }
        }

        services.AddSingleton(new CronitorIgnoredBreadcrumbCategory(categoryPrefix));
    }

    private static void ReplaceProviderRegistration(
        IServiceCollection services,
        Action<CronitorLoggingOptions>? configure)
    {
        RemoveDescriptors(services, static d => d.ServiceType == typeof(CronitorLoggingOptionsConfigurator));
        if (configure is not null)
        {
            services.AddSingleton(new CronitorLoggingOptionsConfigurator(configure));
        }

        RemoveDescriptors(services, IsCronitorProvider);
        services.Add(ServiceDescriptor.Singleton<ILoggerProvider, CronitorLoggerProvider>(CreateProvider));
        AddDefaultFilter(services);
    }

    private static void AddDefaultFilter(IServiceCollection services) =>
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IConfigureOptions<LoggerFilterOptions>, CronitorDefaultLoggerFilterConfigureOptions>());

    private static void RemoveDescriptors(IServiceCollection services, Func<ServiceDescriptor, bool> predicate)
    {
        for (var i = services.Count - 1; i >= 0; i--)
        {
            if (predicate(services[i]))
            {
                services.RemoveAt(i);
            }
        }
    }

    private static bool IsCronitorProvider(ServiceDescriptor descriptor) =>
        descriptor.ServiceType == typeof(ILoggerProvider)
        && (descriptor.ImplementationType == typeof(CronitorLoggerProvider)
            || descriptor.ImplementationInstance is CronitorLoggerProvider
            || descriptor.ImplementationFactory?.Method.ReturnType == typeof(CronitorLoggerProvider));

    private static CronitorLoggerProvider CreateProvider(IServiceProvider services)
    {
        var options = new CronitorLoggingOptions();
        foreach (var ignored in services.GetServices<CronitorIgnoredBreadcrumbCategory>())
        {
            options.IgnoreBreadcrumbCategory(ignored.CategoryPrefix);
        }

        foreach (var configurator in services.GetServices<CronitorLoggingOptionsConfigurator>())
        {
            configurator.Configure(options);
        }

        var client = services.GetRequiredService<CronitorClient>();
        client.TrySetHostEnvironment(services.GetService<IHostEnvironment>()?.EnvironmentName);
        return new CronitorLoggerProvider(client, options);
    }

    private sealed class CronitorIgnoredBreadcrumbCategory
    {
        public CronitorIgnoredBreadcrumbCategory(string categoryPrefix) => CategoryPrefix = categoryPrefix;

        public string CategoryPrefix { get; }
    }

    private sealed class CronitorLoggingOptionsConfigurator
    {
        public CronitorLoggingOptionsConfigurator(Action<CronitorLoggingOptions> configure) => Configure = configure;

        public Action<CronitorLoggingOptions> Configure { get; }
    }

    private sealed class CronitorDefaultLoggerFilterConfigureOptions : IConfigureOptions<LoggerFilterOptions>
    {
        private static readonly string ProviderName = typeof(CronitorLoggerProvider).FullName!;

        public void Configure(LoggerFilterOptions options) =>
            options.Rules.Insert(0, new LoggerFilterRule(ProviderName, categoryName: null, logLevel: LogLevel.Trace, filter: null));
    }
}
