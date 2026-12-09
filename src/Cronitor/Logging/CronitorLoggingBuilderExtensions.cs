using System;
using Cronitor;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Microsoft.Extensions.Logging;

/// <summary>Extension methods for registering <see cref="CronitorLoggerProvider"/> on an <see cref="ILoggingBuilder"/>.</summary>
public static class CronitorLoggingBuilderExtensions
{
    /// <summary>
    /// Adds <see cref="CronitorLoggerProvider"/> using the singleton <see cref="CronitorClient"/>
    /// registered in dependency injection.
    /// </summary>
    public static ILoggingBuilder AddCronitor(
        this ILoggingBuilder builder,
        Action<CronitorLoggingOptions>? configure = null)
    {
        if (builder is null)
        {
            throw new ArgumentNullException(nameof(builder));
        }

        AddProviderRegistration(builder.Services, configure);
        return builder;
    }

    /// <summary>
    /// Adds <see cref="CronitorLoggerProvider"/> using an existing <see cref="CronitorClient"/>.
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

        var options = new CronitorLoggingOptions();
        configure?.Invoke(options);
        builder.Services.TryAddEnumerable(
            ServiceDescriptor.Singleton<ILoggerProvider>(new CronitorLoggerProvider(client, options)));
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
    }

    private static CronitorLoggerProvider CreateProvider(IServiceProvider services)
    {
        var options = new CronitorLoggingOptions();
        foreach (var configurator in services.GetServices<CronitorLoggingOptionsConfigurator>())
        {
            configurator.Configure(options);
        }

        return new CronitorLoggerProvider(services.GetRequiredService<CronitorClient>(), options);
    }

    private sealed class CronitorLoggingOptionsConfigurator
    {
        public CronitorLoggingOptionsConfigurator(Action<CronitorLoggingOptions> configure) => Configure = configure;

        public Action<CronitorLoggingOptions> Configure { get; }
    }
}
