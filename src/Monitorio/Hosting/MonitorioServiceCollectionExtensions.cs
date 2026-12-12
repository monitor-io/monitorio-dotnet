using System;
using System.Threading;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Monitorio;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Extension methods for registering Monitor.io services in an <see cref="IServiceCollection"/>.</summary>
public static class MonitorioServiceCollectionExtensions
{
    /// <summary>
    /// Registers a singleton <see cref="MonitorioClient"/>, <see cref="MonitorioLoggerProvider"/>,
    /// and a hosted service that flushes queued events on host shutdown. Calling this method more
    /// than once does not register duplicate services.
    /// </summary>
    public static IServiceCollection AddMonitorio(
        this IServiceCollection services,
        Action<MonitorioOptions>? configure = null)
    {
        if (services is null)
        {
            throw new ArgumentNullException(nameof(services));
        }

        if (configure is not null)
        {
            services.AddSingleton(new MonitorioOptionsConfigurator(configure));
        }

        RegisterDefaultClient(services);
        RegisterCommon(services);
        return services;
    }

    /// <summary>
    /// Registers an existing <see cref="MonitorioClient"/> as a singleton along with
    /// <see cref="MonitorioLoggerProvider"/> and a hosted service that flushes queued events on
    /// host shutdown. Replaces any earlier <see cref="MonitorioClient"/> registration without
    /// duplicating the provider or hosted service.
    /// </summary>
    public static IServiceCollection AddMonitorio(this IServiceCollection services, MonitorioClient client)
    {
        if (services is null)
        {
            throw new ArgumentNullException(nameof(services));
        }

        if (client is null)
        {
            throw new ArgumentNullException(nameof(client));
        }

        services.Replace(ServiceDescriptor.Singleton(client));
        services.Replace(ServiceDescriptor.Singleton(new MonitorioSuppliedClient(client)));
        RegisterCommon(services);
        return services;
    }

    internal static void RegisterDefaultClient(IServiceCollection services) =>
        services.TryAddSingleton(CreateClient);

    internal static void RegisterHostedService(IServiceCollection services) =>
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, MonitorioHostedService>());

    private static void RegisterCommon(IServiceCollection services)
    {
        MonitorioLoggingBuilderExtensions.AddProviderRegistration(services);
        RegisterHostedService(services);
    }

    private static MonitorioClient CreateClient(IServiceProvider services)
    {
        var options = new MonitorioOptions();
        var configuration = services.GetService<IConfiguration>();
        if (configuration is not null)
        {
            MonitorioConfiguration.Apply(options, configuration.GetSection(MonitorioConfiguration.LegacySectionName));
            MonitorioConfiguration.Apply(options, configuration.GetSection(MonitorioConfiguration.SectionName));
        }

        foreach (var configurator in services.GetServices<MonitorioOptionsConfigurator>())
        {
            configurator.Configure(options);
        }

        // Resolve ILoggerFactory lazily so building ILoggerFactory -> MonitorioLoggerProvider -> MonitorioClient has no cycle.
        var client = new MonitorioClient(options, logger: new LazyClientLogger(services));
        client.TrySetHostEnvironment(services.GetService<IHostEnvironment>()?.EnvironmentName);
        client.TrySetLogCategoryRules(services.GetService<MonitorioLogCategoryRules>());
        return client;
    }

    /// <summary>
    /// The client an application registered itself. The logger provider can hand it the category
    /// rules when it is built, as asking the container for it cannot start a cycle.
    /// </summary>
    internal sealed class MonitorioSuppliedClient
    {
        public MonitorioSuppliedClient(MonitorioClient client) => Client = client;

        public MonitorioClient Client { get; }
    }

    private sealed class MonitorioOptionsConfigurator
    {
        public MonitorioOptionsConfigurator(Action<MonitorioOptions> configure) => Configure = configure;

        public Action<MonitorioOptions> Configure { get; }
    }

    private sealed class LazyClientLogger : ILogger
    {
        private readonly IServiceProvider _services;
        private ILogger? _inner;
        private int _resolving;

        public LazyClientLogger(IServiceProvider services) => _services = services;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull =>
            Resolve().BeginScope(state);

        public bool IsEnabled(LogLevel logLevel) => Resolve().IsEnabled(logLevel);

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Resolve().Log(logLevel, eventId, state, exception, formatter);

        private ILogger Resolve()
        {
            var current = Volatile.Read(ref _inner);
            if (current is not null)
            {
                return current;
            }

            if (Interlocked.Exchange(ref _resolving, 1) != 0)
            {
                return NullLogger.Instance;
            }

            try
            {
                current = (ILogger?)_services.GetService<ILoggerFactory>()?.CreateLogger<MonitorioClient>() ?? NullLogger.Instance;
                Volatile.Write(ref _inner, current);
                return current;
            }
            catch (Exception)
            {
                return NullLogger.Instance;
            }
            finally
            {
                Volatile.Write(ref _resolving, 0);
            }
        }
    }
}
