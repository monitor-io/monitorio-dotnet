using System;
using Microsoft.Extensions.DependencyInjection;
using Monitorio;
using Monitorio.AspNetCore;

namespace Microsoft.AspNetCore.Hosting;

/// <summary>Extension methods for configuring Monitor.io on an <see cref="IWebHostBuilder"/>.</summary>
public static class MonitorioWebHostBuilderExtensions
{
    /// <summary>
    /// Registers Monitor.io services, logging, shutdown flushing, and the ASP.NET Core middleware on
    /// an <see cref="IWebHostBuilder"/>.
    /// </summary>
    public static IWebHostBuilder UseMonitorio(this IWebHostBuilder builder) =>
        UseMonitorio(builder, configure: null, configureAspNetCore: null);

    /// <summary>
    /// Registers Monitor.io services, logging, shutdown flushing, and the ASP.NET Core middleware on
    /// an <see cref="IWebHostBuilder"/>.
    /// </summary>
    public static IWebHostBuilder UseMonitorio(
        this IWebHostBuilder builder,
        Action<MonitorioOptions>? configure) =>
        UseMonitorio(builder, configure, configureAspNetCore: null);

    /// <summary>
    /// Registers Monitor.io services, logging, shutdown flushing, and the ASP.NET Core middleware on
    /// an <see cref="IWebHostBuilder"/>.
    /// </summary>
    public static IWebHostBuilder UseMonitorio(
        this IWebHostBuilder builder,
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
