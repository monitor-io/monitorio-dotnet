using System;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Monitorio;
using Monitorio.AspNetCore;

namespace Microsoft.AspNetCore.Builder;

/// <summary>Extension methods for adding Monitor.io middleware to an <see cref="IApplicationBuilder"/>.</summary>
public static class MonitorioApplicationBuilderExtensions
{
    private const string MiddlewareRegisteredKey = "Monitorio.AspNetCore.MiddlewareRegistered";

    /// <summary>
    /// Adds the Monitor.io ASP.NET Core middleware to the request pipeline. Repeated calls on the
    /// same <see cref="IApplicationBuilder"/> are ignored, and calling this alongside
    /// <c>AddMonitorioAspNetCore</c> / <c>UseMonitorio</c> is deduplicated per request so scope,
    /// breadcrumbs, and exception capture run once.
    /// </summary>
    public static IApplicationBuilder UseMonitorio(this IApplicationBuilder app)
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
        return app.UseMiddleware<MonitorioMiddleware>();
    }
}

/// <summary>Extension methods for configuring Monitor.io on a <see cref="WebApplicationBuilder"/>.</summary>
public static class MonitorioWebApplicationBuilderExtensions
{
    /// <summary>
    /// Registers Monitor.io services, logging, shutdown flushing, and the ASP.NET Core middleware on
    /// a <see cref="WebApplicationBuilder"/>.
    /// </summary>
    public static WebApplicationBuilder UseMonitorio(this WebApplicationBuilder builder) =>
        UseMonitorio(builder, configure: null, configureAspNetCore: null);

    /// <summary>
    /// Registers Monitor.io services, logging, shutdown flushing, and the ASP.NET Core middleware on
    /// a <see cref="WebApplicationBuilder"/>.
    /// </summary>
    public static WebApplicationBuilder UseMonitorio(
        this WebApplicationBuilder builder,
        Action<MonitorioOptions>? configure) =>
        UseMonitorio(builder, configure, configureAspNetCore: null);

    /// <summary>
    /// Registers Monitor.io services, logging, shutdown flushing, and the ASP.NET Core middleware on
    /// a <see cref="WebApplicationBuilder"/>.
    /// </summary>
    public static WebApplicationBuilder UseMonitorio(
        this WebApplicationBuilder builder,
        Action<MonitorioOptions>? configure,
        Action<MonitorioAspNetCoreOptions>? configureAspNetCore)
    {
        if (builder is null)
        {
            throw new ArgumentNullException(nameof(builder));
        }

        builder.Services.AddMonitorio(configure);
        builder.Logging.AddMonitorio();
        builder.Services.AddMonitorioAspNetCore(configureAspNetCore);
        return builder;
    }
}
