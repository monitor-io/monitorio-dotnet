using System;
using Cronitor;
using Cronitor.AspNetCore;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.Extensions.Hosting;

/// <summary>Extension methods for configuring Cronitor ASP.NET Core integration on an <see cref="IHostBuilder"/>.</summary>
public static class CronitorAspNetCoreHostBuilderExtensions
{
    /// <summary>
    /// Registers Cronitor services, logging, shutdown flushing, and the ASP.NET Core middleware on
    /// an <see cref="IHostBuilder"/>.
    /// </summary>
    public static IHostBuilder UseCronitor(this IHostBuilder builder) =>
        UseCronitor(builder, configure: null, configureAspNetCore: null);

    /// <summary>
    /// Registers Cronitor services, logging, shutdown flushing, and the ASP.NET Core middleware on
    /// an <see cref="IHostBuilder"/>.
    /// </summary>
    public static IHostBuilder UseCronitor(
        this IHostBuilder builder,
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
