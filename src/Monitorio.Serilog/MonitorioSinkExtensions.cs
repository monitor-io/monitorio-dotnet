using System;
using Monitorio;
using Monitorio.Serilog;
using Serilog.Configuration;
using Serilog.Events;

namespace Serilog;

/// <summary>
/// Extension methods for registering <see cref="MonitorioSink"/> on <see cref="LoggerSinkConfiguration"/>.
/// </summary>
public static class MonitorioSinkExtensions
{
    /// <summary>
    /// Writes Serilog log events to a <see cref="MonitorioClient"/> as error or message events and
    /// scope breadcrumbs.
    /// </summary>
    public static LoggerConfiguration Monitorio(
        this LoggerSinkConfiguration loggerSinkConfiguration,
        MonitorioClient client,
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

        var sink = new MonitorioSink(
            client,
            minimumEventLevel,
            minimumBreadcrumbLevel,
            captureMessagesWithoutException);

        return loggerSinkConfiguration.Sink(sink, restrictedToMinimumLevel);
    }
}
