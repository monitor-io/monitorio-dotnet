using System;
using System.Threading;
using Cronitor;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Extension methods for registering Cronitor services in an <see cref="IServiceCollection"/>.</summary>
public static class CronitorServiceCollectionExtensions
{
    /// <summary>
    /// Registers a singleton <see cref="CronitorClient"/>, <see cref="CronitorLoggerProvider"/>,
    /// and a hosted service that flushes queued events on host shutdown. Calling this method more
    /// than once does not register duplicate services.
    /// </summary>
    public static IServiceCollection AddCronitor(
        this IServiceCollection services,
        Action<CronitorOptions>? configure = null)
    {
        if (services is null)
        {
            throw new ArgumentNullException(nameof(services));
        }

        if (configure is not null)
        {
            services.AddSingleton(new CronitorOptionsConfigurator(configure));
        }

        services.TryAddSingleton(CreateClient);
        RegisterCommon(services);
        return services;
    }

    /// <summary>
    /// Registers an existing <see cref="CronitorClient"/> as a singleton along with
    /// <see cref="CronitorLoggerProvider"/> and a hosted service that flushes queued events on
    /// host shutdown. Calling this method more than once does not register duplicate services.
    /// </summary>
    public static IServiceCollection AddCronitor(this IServiceCollection services, CronitorClient client)
    {
        if (services is null)
        {
            throw new ArgumentNullException(nameof(services));
        }

        if (client is null)
        {
            throw new ArgumentNullException(nameof(client));
        }

        services.TryAddSingleton(client);
        RegisterCommon(services);
        return services;
    }

    private static void RegisterCommon(IServiceCollection services)
    {
        CronitorLoggingBuilderExtensions.AddProviderRegistration(services);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, CronitorHostedService>());
    }

    private static CronitorClient CreateClient(IServiceProvider services)
    {
        var options = new CronitorOptions();
        var configuration = services.GetService<IConfiguration>();
        if (configuration is not null)
        {
            CronitorConfiguration.Apply(options, configuration.GetSection(CronitorConfiguration.SectionName));
        }

        foreach (var configurator in services.GetServices<CronitorOptionsConfigurator>())
        {
            configurator.Configure(options);
        }

        // Resolve ILoggerFactory lazily so building ILoggerFactory -> CronitorLoggerProvider -> CronitorClient has no cycle.
        var client = new CronitorClient(options, logger: new LazyClientLogger(services));
        var hostEnvironment = services.GetService<IHostEnvironment>()?.EnvironmentName;
        if (!string.IsNullOrEmpty(hostEnvironment))
        {
            client.HostEnvironment = hostEnvironment;
        }

        return client;
    }

    private sealed class CronitorOptionsConfigurator
    {
        public CronitorOptionsConfigurator(Action<CronitorOptions> configure) => Configure = configure;

        public Action<CronitorOptions> Configure { get; }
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
                current = (ILogger?)_services.GetService<ILoggerFactory>()?.CreateLogger<CronitorClient>() ?? NullLogger.Instance;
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
