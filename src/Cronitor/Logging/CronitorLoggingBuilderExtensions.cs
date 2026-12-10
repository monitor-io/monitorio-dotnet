using System;
using Cronitor;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Microsoft.Extensions.Logging;

/// <summary>Extension methods for registering <see cref="CronitorLoggerProvider"/> on an <see cref="ILoggingBuilder"/>.</summary>
public static class CronitorLoggingBuilderExtensions
{
    /// <summary>
    /// Adds <see cref="CronitorLoggerProvider"/> using the singleton <see cref="CronitorClient"/>
    /// registered in dependency injection, registering the default client and flush hosted service
    /// when none is registered. The provider follows the log filters of the host: it adds no
    /// filter rule of its own, so it sees an entry only when the configured minimum level of the
    /// entry's category allows it. Use the <c>Logging:Cronitor:LogLevel</c> configuration section
    /// or <c>AddFilter&lt;CronitorLoggerProvider&gt;</c> to give it more or less.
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

        services.TryAddSingleton(BuildCategoryRules);
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<ILoggerProvider, CronitorLoggerProvider>(CreateProvider));
    }

    internal static void AddIgnoredCategory(IServiceCollection services, string categoryPrefix)
    {
        if (services is null || string.IsNullOrEmpty(categoryPrefix))
        {
            return;
        }

        for (var i = 0; i < services.Count; i++)
        {
            if (services[i].ImplementationInstance is CronitorIgnoredCategory existing
                && string.Equals(existing.CategoryPrefix, categoryPrefix, StringComparison.Ordinal))
            {
                return;
            }
        }

        services.AddSingleton(new CronitorIgnoredCategory(categoryPrefix));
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

    internal static void AddCategoryEventFilter(
        IServiceCollection services,
        string categoryPrefix,
        Func<LogLevel, Exception?, bool> predicate)
    {
        if (services is null || string.IsNullOrEmpty(categoryPrefix) || predicate is null)
        {
            return;
        }

        for (var i = 0; i < services.Count; i++)
        {
            if (services[i].ImplementationInstance is CronitorCategoryEventFilterRegistration existing
                && string.Equals(existing.CategoryPrefix, categoryPrefix, StringComparison.Ordinal))
            {
                return;
            }
        }

        services.AddSingleton(new CronitorCategoryEventFilterRegistration(categoryPrefix, predicate));
    }

    internal static void AddCategoryInterceptor(
        IServiceCollection services,
        string categoryPrefix,
        Func<IServiceProvider, Action<CronitorClient, LogLevel, EventId, Exception?>> handlerFactory)
    {
        if (services is null || string.IsNullOrEmpty(categoryPrefix) || handlerFactory is null)
        {
            return;
        }

        for (var i = 0; i < services.Count; i++)
        {
            if (services[i].ImplementationInstance is CronitorCategoryInterceptorRegistration existing
                && string.Equals(existing.CategoryPrefix, categoryPrefix, StringComparison.Ordinal))
            {
                return;
            }
        }

        services.AddSingleton(new CronitorCategoryInterceptorRegistration(categoryPrefix, handlerFactory));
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

        services.TryAddSingleton(BuildCategoryRules);
        RemoveDescriptors(services, IsCronitorProvider);
        services.Add(ServiceDescriptor.Singleton<ILoggerProvider, CronitorLoggerProvider>(CreateProvider));
    }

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

    internal static CronitorLogCategoryRules BuildCategoryRules(IServiceProvider services)
    {
        var options = BuildOptions(services, includeConfigurators: false);
        var rules = new CronitorLogCategoryRules(options);
        return rules.IsEmpty ? CronitorLogCategoryRules.Empty : rules;
    }

    private static CronitorLoggingOptions BuildOptions(IServiceProvider services, bool includeConfigurators)
    {
        var options = new CronitorLoggingOptions();
        foreach (var ignored in services.GetServices<CronitorIgnoredCategory>())
        {
            options.IgnoreCategory(ignored.CategoryPrefix);
        }

        foreach (var ignored in services.GetServices<CronitorIgnoredBreadcrumbCategory>())
        {
            options.IgnoreBreadcrumbCategory(ignored.CategoryPrefix);
        }

        foreach (var filter in services.GetServices<CronitorCategoryEventFilterRegistration>())
        {
            options.AddCategoryEventFilter(filter.CategoryPrefix, filter.Predicate);
        }

        foreach (var interceptor in services.GetServices<CronitorCategoryInterceptorRegistration>())
        {
            options.AddCategoryInterceptor(interceptor.CategoryPrefix, interceptor.HandlerFactory(services));
        }

        if (includeConfigurators)
        {
            foreach (var configurator in services.GetServices<CronitorLoggingOptionsConfigurator>())
            {
                configurator.Configure(options);
            }
        }

        return options;
    }

    private static CronitorLoggerProvider CreateProvider(IServiceProvider services)
    {
        var options = BuildOptions(services, includeConfigurators: true);
        var rules = new CronitorLogCategoryRules(options);

        // A client the application registered itself gets the rules now: the Serilog sink reads
        // them from the client, and a record can reach the sink before the provider first needs
        // the client. A client the container builds gets them when it is built.
        if (!rules.IsEmpty
            && services.GetService<CronitorServiceCollectionExtensions.CronitorSuppliedClient>() is { } supplied)
        {
            supplied.Client.LogCategoryRules = rules;
        }

        return new CronitorLoggerProvider(
            () =>
            {
                var client = services.GetRequiredService<CronitorClient>();
                client.TrySetHostEnvironment(services.GetService<IHostEnvironment>()?.EnvironmentName);
                if (!rules.IsEmpty)
                {
                    client.LogCategoryRules = rules;
                }

                return client;
            },
            options,
            rules);
    }

    private sealed class CronitorIgnoredCategory
    {
        public CronitorIgnoredCategory(string categoryPrefix) => CategoryPrefix = categoryPrefix;

        public string CategoryPrefix { get; }
    }

    private sealed class CronitorIgnoredBreadcrumbCategory
    {
        public CronitorIgnoredBreadcrumbCategory(string categoryPrefix) => CategoryPrefix = categoryPrefix;

        public string CategoryPrefix { get; }
    }

    private sealed class CronitorCategoryEventFilterRegistration
    {
        public CronitorCategoryEventFilterRegistration(
            string categoryPrefix,
            Func<LogLevel, Exception?, bool> predicate)
        {
            CategoryPrefix = categoryPrefix;
            Predicate = predicate;
        }

        public string CategoryPrefix { get; }

        public Func<LogLevel, Exception?, bool> Predicate { get; }
    }

    private sealed class CronitorCategoryInterceptorRegistration
    {
        public CronitorCategoryInterceptorRegistration(
            string categoryPrefix,
            Func<IServiceProvider, Action<CronitorClient, LogLevel, EventId, Exception?>> handlerFactory)
        {
            CategoryPrefix = categoryPrefix;
            HandlerFactory = handlerFactory;
        }

        public string CategoryPrefix { get; }

        public Func<IServiceProvider, Action<CronitorClient, LogLevel, EventId, Exception?>> HandlerFactory { get; }
    }

    private sealed class CronitorLoggingOptionsConfigurator
    {
        public CronitorLoggingOptionsConfigurator(Action<CronitorLoggingOptions> configure) => Configure = configure;

        public Action<CronitorLoggingOptions> Configure { get; }
    }
}
