using System;
using Cronitor;
using Cronitor.AspNetCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Microsoft.AspNetCore.Builder;

/// <summary>Extension methods for adding Cronitor middleware to an <see cref="IApplicationBuilder"/>.</summary>
public static class CronitorApplicationBuilderExtensions
{
    private const string MiddlewareRegisteredKey = "Cronitor.AspNetCore.MiddlewareRegistered";

    /// <summary>
    /// Adds the Cronitor ASP.NET Core middleware to the request pipeline. Repeated calls on the
    /// same <see cref="IApplicationBuilder"/> are ignored, and calling this alongside
    /// <c>AddCronitorAspNetCore</c> / <c>UseCronitor</c> is deduplicated per request so scope,
    /// breadcrumbs, and exception capture run once.
    /// </summary>
    public static IApplicationBuilder UseCronitor(this IApplicationBuilder app)
    {
        if (app is null)
        {
            throw new ArgumentNullException(nameof(app));
        }

        if (app.Properties.ContainsKey(MiddlewareRegisteredKey))
        {
            return app;
        }

        app.Properties[MiddlewareRegisteredKey] = true;
        return app.UseMiddleware<CronitorMiddleware>();
    }
}

/// <summary>Extension methods for configuring Cronitor on a <see cref="WebApplicationBuilder"/>.</summary>
public static class CronitorWebApplicationBuilderExtensions
{
    /// <summary>
    /// Registers Cronitor services, logging, shutdown flushing, and the ASP.NET Core middleware on
    /// a <see cref="WebApplicationBuilder"/>.
    /// </summary>
    public static WebApplicationBuilder UseCronitor(this WebApplicationBuilder builder) =>
        UseCronitor(builder, configure: null, configureAspNetCore: null);

    /// <summary>
    /// Registers Cronitor services, logging, shutdown flushing, and the ASP.NET Core middleware on
    /// a <see cref="WebApplicationBuilder"/>.
    /// </summary>
    public static WebApplicationBuilder UseCronitor(
        this WebApplicationBuilder builder,
        Action<CronitorOptions>? configure) =>
        UseCronitor(builder, configure, configureAspNetCore: null);

    /// <summary>
    /// Registers Cronitor services, logging, shutdown flushing, and the ASP.NET Core middleware on
    /// a <see cref="WebApplicationBuilder"/>.
    /// </summary>
    public static WebApplicationBuilder UseCronitor(
        this WebApplicationBuilder builder,
        Action<CronitorOptions>? configure,
        Action<CronitorAspNetCoreOptions>? configureAspNetCore)
    {
        if (builder is null)
        {
            throw new ArgumentNullException(nameof(builder));
        }

        builder.Services.AddCronitor(configure);
        builder.Logging.AddCronitor();
        builder.Services.AddCronitorAspNetCore(configureAspNetCore);
        return builder;
    }
}
