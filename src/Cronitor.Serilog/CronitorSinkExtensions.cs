using System;
using Cronitor;
using Cronitor.Serilog;
using Serilog.Configuration;
using Serilog.Events;

namespace Serilog;

/// <summary>
/// Extension methods for registering <see cref="CronitorSink"/> on <see cref="LoggerSinkConfiguration"/>.
/// </summary>
public static class CronitorSinkExtensions
{
    /// <summary>
    /// Writes Serilog log events to a <see cref="CronitorClient"/> as error or message events and
    /// scope breadcrumbs.
    /// </summary>
    public static LoggerConfiguration Cronitor(
        this LoggerSinkConfiguration loggerSinkConfiguration,
        CronitorClient client,
        LogEventLevel minimumEventLevel = LogEventLevel.Error,
        LogEventLevel minimumBreadcrumbLevel = LogEventLevel.Information,
        bool captureMessagesWithoutException = true,
        LogEventLevel restrictedToMinimumLevel = LogEventLevel.Verbose)
    {
        if (loggerSinkConfiguration is null)
        {
            throw new ArgumentNullException(nameof(loggerSinkConfiguration));
        }

        if (client is null)
        {
            throw new ArgumentNullException(nameof(client));
        }

        var sink = new CronitorSink(
            client,
            minimumEventLevel,
            minimumBreadcrumbLevel,
            captureMessagesWithoutException);

        return loggerSinkConfiguration.Sink(sink, restrictedToMinimumLevel);
    }
}
