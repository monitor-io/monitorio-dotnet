using System;
using Cronitor;
using Cronitor.AspNetCore;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.AspNetCore.Hosting;

/// <summary>Extension methods for configuring Cronitor on an <see cref="IWebHostBuilder"/>.</summary>
public static class CronitorWebHostBuilderExtensions
{
    /// <summary>
    /// Registers Cronitor services, logging, shutdown flushing, and the ASP.NET Core middleware on
    /// an <see cref="IWebHostBuilder"/>.
    /// </summary>
    public static IWebHostBuilder UseCronitor(this IWebHostBuilder builder) =>
        UseCronitor(builder, configure: null, configureAspNetCore: null);

    /// <summary>
    /// Registers Cronitor services, logging, shutdown flushing, and the ASP.NET Core middleware on
    /// an <see cref="IWebHostBuilder"/>.
    /// </summary>
    public static IWebHostBuilder UseCronitor(
        this IWebHostBuilder builder,
        Action<CronitorOptions>? configure) =>
        UseCronitor(builder, configure, configureAspNetCore: null);

    /// <summary>
    /// Registers Cronitor services, logging, shutdown flushing, and the ASP.NET Core middleware on
    /// an <see cref="IWebHostBuilder"/>.
    /// </summary>
    public static IWebHostBuilder UseCronitor(
        this IWebHostBuilder builder,
        Action<CronitorOptions>? configure,
        Action<CronitorAspNetCoreOptions>? configureAspNetCore)
    {
        if (builder is null)
        {
            throw new ArgumentNullException(nameof(builder));
        }

        builder.ConfigureServices((_, services) =>
        {
            services.AddCronitor(configure);
            services.AddCronitorAspNetCore(configureAspNetCore);
        });
        return builder;
    }
}
