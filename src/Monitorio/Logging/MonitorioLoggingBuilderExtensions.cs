using System;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Monitorio;

namespace Microsoft.Extensions.Logging;

/// <summary>Extension methods for registering <see cref="MonitorioLoggerProvider"/> on an <see cref="ILoggingBuilder"/>.</summary>
public static class MonitorioLoggingBuilderExtensions
{
    /// <summary>
    /// Adds <see cref="MonitorioLoggerProvider"/> using the singleton <see cref="MonitorioClient"/>
    /// registered in dependency injection, registering the default client and flush hosted service
    /// when none is registered. The provider follows the log filters of the host: it adds no
    /// filter rule of its own, so it sees an entry only when the configured minimum level of the
    /// entry's category allows it. Use the <c>Logging:Monitorio:LogLevel</c> configuration section
    /// or <c>AddFilter&lt;MonitorioLoggerProvider&gt;</c> to give it more or less.
    /// </summary>
    public static ILoggingBuilder AddMonitorio(
        this ILoggingBuilder builder,
        Action<MonitorioLoggingOptions>? configure = null)
    {
        if (builder is null)
        {
            throw new ArgumentNullException(nameof(builder));
        }

        MonitorioServiceCollectionExtensions.RegisterDefaultClient(builder.Services);
        AddProviderRegistration(builder.Services, configure);
        MonitorioServiceCollectionExtensions.RegisterHostedService(builder.Services);
        return builder;
    }

    /// <summary>
    /// Adds <see cref="MonitorioLoggerProvider"/> using an existing <see cref="MonitorioClient"/>,
    /// replacing any earlier <see cref="MonitorioClient"/> and <see cref="MonitorioLoggerProvider"/>
    /// registrations.
    /// </summary>
    public static ILoggingBuilder AddMonitorio(
        this ILoggingBuilder builder,
        MonitorioClient client,
        Action<MonitorioLoggingOptions>? configure = null)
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
        MonitorioServiceCollectionExtensions.RegisterHostedService(builder.Services);
        return builder;
    }

    internal static void AddProviderRegistration(
        IServiceCollection services,
        Action<MonitorioLoggingOptions>? configure = null)
    {
        if (configure is not null)
        {
            services.AddSingleton(new MonitorioLoggingOptionsConfigurator(configure));
        }

        services.TryAddSingleton(BuildCategoryRules);
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<ILoggerProvider, MonitorioLoggerProvider>(CreateProvider));
    }

    internal static void AddIgnoredCategory(IServiceCollection services, string categoryPrefix)
    {
        if (services is null || string.IsNullOrEmpty(categoryPrefix))
        {
            return;
        }

        for (var i = 0; i < services.Count; i++)
        {
            if (services[i].ImplementationInstance is MonitorioIgnoredCategory existing
                && string.Equals(existing.CategoryPrefix, categoryPrefix, StringComparison.Ordinal))
            {
                return;
            }
        }

        services.AddSingleton(new MonitorioIgnoredCategory(categoryPrefix));
    }

    internal static void AddIgnoredBreadcrumbCategory(IServiceCollection services, string categoryPrefix)
    {
        if (services is null || string.IsNullOrEmpty(categoryPrefix))
        {
            return;
        }

        for (var i = 0; i < services.Count; i++)
        {
            if (services[i].ImplementationInstance is MonitorioIgnoredBreadcrumbCategory existing
                && string.Equals(existing.CategoryPrefix, categoryPrefix, StringComparison.Ordinal))
            {
                return;
            }
        }

        services.AddSingleton(new MonitorioIgnoredBreadcrumbCategory(categoryPrefix));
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
            if (services[i].ImplementationInstance is MonitorioCategoryEventFilterRegistration existing
                && string.Equals(existing.CategoryPrefix, categoryPrefix, StringComparison.Ordinal))
            {
                return;
            }
        }

        services.AddSingleton(new MonitorioCategoryEventFilterRegistration(categoryPrefix, predicate));
    }

    internal static void AddCategoryInterceptor(
        IServiceCollection services,
        string categoryPrefix,
        Func<IServiceProvider, Action<MonitorioClient, LogLevel, EventId, Exception?>> handlerFactory)
    {
        if (services is null || string.IsNullOrEmpty(categoryPrefix) || handlerFactory is null)
        {
            return;
        }

        for (var i = 0; i < services.Count; i++)
        {
            if (services[i].ImplementationInstance is MonitorioCategoryInterceptorRegistration existing
                && string.Equals(existing.CategoryPrefix, categoryPrefix, StringComparison.Ordinal))
            {
                return;
            }
        }

        services.AddSingleton(new MonitorioCategoryInterceptorRegistration(categoryPrefix, handlerFactory));
    }

    private static void ReplaceProviderRegistration(
        IServiceCollection services,
        Action<MonitorioLoggingOptions>? configure)
    {
        RemoveDescriptors(services, static d => d.ServiceType == typeof(MonitorioLoggingOptionsConfigurator));
        if (configure is not null)
        {
            services.AddSingleton(new MonitorioLoggingOptionsConfigurator(configure));
        }

        services.TryAddSingleton(BuildCategoryRules);
        RemoveDescriptors(services, IsMonitorioProvider);
        services.Add(ServiceDescriptor.Singleton<ILoggerProvider, MonitorioLoggerProvider>(CreateProvider));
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

    private static bool IsMonitorioProvider(ServiceDescriptor descriptor) =>
        descriptor.ServiceType == typeof(ILoggerProvider)
        && (descriptor.ImplementationType == typeof(MonitorioLoggerProvider)
            || descriptor.ImplementationInstance is MonitorioLoggerProvider
            || descriptor.ImplementationFactory?.Method.ReturnType == typeof(MonitorioLoggerProvider));

    internal static MonitorioLogCategoryRules BuildCategoryRules(IServiceProvider services)
    {
        var options = BuildOptions(services, includeConfigurators: false);
        var rules = new MonitorioLogCategoryRules(options);
        return rules.IsEmpty ? MonitorioLogCategoryRules.Empty : rules;
    }

    private static MonitorioLoggingOptions BuildOptions(IServiceProvider services, bool includeConfigurators)
    {
        var options = new MonitorioLoggingOptions();
        foreach (var ignored in services.GetServices<MonitorioIgnoredCategory>())
        {
            options.IgnoreCategory(ignored.CategoryPrefix);
        }

        foreach (var ignored in services.GetServices<MonitorioIgnoredBreadcrumbCategory>())
        {
            options.IgnoreBreadcrumbCategory(ignored.CategoryPrefix);
        }

        foreach (var filter in services.GetServices<MonitorioCategoryEventFilterRegistration>())
        {
            options.AddCategoryEventFilter(filter.CategoryPrefix, filter.Predicate);
        }

        foreach (var interceptor in services.GetServices<MonitorioCategoryInterceptorRegistration>())
        {
            options.AddCategoryInterceptor(interceptor.CategoryPrefix, interceptor.HandlerFactory(services));
        }

        if (includeConfigurators)
        {
            foreach (var configurator in services.GetServices<MonitorioLoggingOptionsConfigurator>())
            {
                configurator.Configure(options);
            }
        }

        return options;
    }

    private static MonitorioLoggerProvider CreateProvider(IServiceProvider services)
    {
        var options = BuildOptions(services, includeConfigurators: true);
        var rules = new MonitorioLogCategoryRules(options);

        // A client the application registered itself gets the rules now: the Serilog sink reads
        // them from the client, and a record can reach the sink before the provider first needs
        // the client. A client the container builds gets them when it is built.
        if (!rules.IsEmpty
            && services.GetService<MonitorioServiceCollectionExtensions.MonitorioSuppliedClient>() is { } supplied)
        {
            supplied.Client.LogCategoryRules = rules;
        }

        return new MonitorioLoggerProvider(
            () =>
            {
                var client = services.GetRequiredService<MonitorioClient>();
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

    private sealed class MonitorioIgnoredCategory
    {
        public MonitorioIgnoredCategory(string categoryPrefix) => CategoryPrefix = categoryPrefix;

        public string CategoryPrefix { get; }
    }

    private sealed class MonitorioIgnoredBreadcrumbCategory
    {
        public MonitorioIgnoredBreadcrumbCategory(string categoryPrefix) => CategoryPrefix = categoryPrefix;

        public string CategoryPrefix { get; }
    }

    private sealed class MonitorioCategoryEventFilterRegistration
    {
        public MonitorioCategoryEventFilterRegistration(
            string categoryPrefix,
            Func<LogLevel, Exception?, bool> predicate)
        {
            CategoryPrefix = categoryPrefix;
            Predicate = predicate;
        }

        public string CategoryPrefix { get; }

        public Func<LogLevel, Exception?, bool> Predicate { get; }
    }

    private sealed class MonitorioCategoryInterceptorRegistration
    {
        public MonitorioCategoryInterceptorRegistration(
            string categoryPrefix,
            Func<IServiceProvider, Action<MonitorioClient, LogLevel, EventId, Exception?>> handlerFactory)
        {
            CategoryPrefix = categoryPrefix;
            HandlerFactory = handlerFactory;
        }

        public string CategoryPrefix { get; }

        public Func<IServiceProvider, Action<MonitorioClient, LogLevel, EventId, Exception?>> HandlerFactory { get; }
    }

    private sealed class MonitorioLoggingOptionsConfigurator
    {
        public MonitorioLoggingOptionsConfigurator(Action<MonitorioLoggingOptions> configure) => Configure = configure;

        public Action<MonitorioLoggingOptions> Configure { get; }
    }
}
