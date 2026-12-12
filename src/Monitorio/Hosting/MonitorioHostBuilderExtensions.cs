using System;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Monitorio;

namespace Microsoft.Extensions.Hosting;

/// <summary>Extension methods for configuring Monitor.io on a Generic Host builder.</summary>
public static class MonitorioHostBuilderExtensions
{
    /// <summary>
    /// Registers Monitor.io services and logging on an <see cref="IHostApplicationBuilder"/>
    /// (for example <c>Host.CreateApplicationBuilder</c> or <c>WebApplication.CreateBuilder</c>).
    /// </summary>
    public static IHostApplicationBuilder UseMonitorio(
        this IHostApplicationBuilder builder,
        Action<MonitorioOptions>? configure = null)
    {
        if (builder is null)
        {
            throw new ArgumentNullException(nameof(builder));
        }

        builder.Services.AddMonitorio(configure);
        builder.Logging.AddMonitorio();
        return builder;
    }

    /// <summary>
    /// Registers Monitor.io services and logging on an <see cref="IHostBuilder"/>
    /// (for example <c>Host.CreateDefaultBuilder</c>).
    /// </summary>
    public static IHostBuilder UseMonitorio(
        this IHostBuilder builder,
        Action<MonitorioOptions>? configure = null)
    {
        if (builder is null)
        {
            throw new ArgumentNullException(nameof(builder));
        }

        builder.ConfigureServices((_, services) => services.AddMonitorio(configure));
        return builder;
    }
}
