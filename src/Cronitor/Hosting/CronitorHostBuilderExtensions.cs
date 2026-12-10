using System;
using Cronitor;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Microsoft.Extensions.Hosting;

/// <summary>Extension methods for configuring Cronitor on a Generic Host builder.</summary>
public static class CronitorHostBuilderExtensions
{
    /// <summary>
    /// Registers Cronitor services and logging on an <see cref="IHostApplicationBuilder"/>
    /// (for example <c>Host.CreateApplicationBuilder</c> or <c>WebApplication.CreateBuilder</c>).
    /// </summary>
    public static IHostApplicationBuilder UseCronitor(
        this IHostApplicationBuilder builder,
        Action<CronitorOptions>? configure = null)
    {
        if (builder is null)
        {
            throw new ArgumentNullException(nameof(builder));
        }

        builder.Services.AddCronitor(configure);
        builder.Logging.AddCronitor();
        return builder;
    }

    /// <summary>
    /// Registers Cronitor services and logging on an <see cref="IHostBuilder"/>
    /// (for example <c>Host.CreateDefaultBuilder</c>).
    /// </summary>
    public static IHostBuilder UseCronitor(
        this IHostBuilder builder,
        Action<CronitorOptions>? configure = null)
    {
        if (builder is null)
        {
            throw new ArgumentNullException(nameof(builder));
        }

        builder.ConfigureServices((_, services) => services.AddCronitor(configure));
        return builder;
    }
}
