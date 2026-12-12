using System;
using Microsoft.Extensions.DependencyInjection;
using Monitorio;
using Monitorio.AspNetCore;

namespace Microsoft.Extensions.Hosting;

/// <summary>Extension methods for configuring Monitor.io ASP.NET Core integration on an <see cref="IHostBuilder"/>.</summary>
public static class MonitorioAspNetCoreHostBuilderExtensions
{
    /// <summary>
    /// Registers Monitor.io services, logging, shutdown flushing, and the ASP.NET Core middleware on
    /// an <see cref="IHostBuilder"/>.
    /// </summary>
    public static IHostBuilder UseMonitorio(this IHostBuilder builder) =>
        UseMonitorio(builder, configure: null, configureAspNetCore: null);

    /// <summary>
    /// Registers Monitor.io services, logging, shutdown flushing, and the ASP.NET Core middleware on
    /// an <see cref="IHostBuilder"/>.
    /// </summary>
    public static IHostBuilder UseMonitorio(
        this IHostBuilder builder,
        Action<MonitorioOptions>? configure,
        Action<MonitorioAspNetCoreOptions>? configureAspNetCore)
    {
        if (builder is null)
        {
            throw new ArgumentNullException(nameof(builder));
        }

        builder.ConfigureServices((_, services) =>
        {
            services.AddMonitorio(configure);
            services.AddMonitorioAspNetCore(configureAspNetCore);
        });
        return builder;
    }
}
