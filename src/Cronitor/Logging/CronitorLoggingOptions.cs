using System;
using System.Collections.Generic;
using Microsoft.Extensions.Logging;

namespace Cronitor;

/// <summary>
/// Options controlling how <see cref="CronitorLoggerProvider"/> turns log entries into Cronitor
/// error events and breadcrumbs.
/// </summary>
public sealed class CronitorLoggingOptions
{
    private List<string>? _ignoredBreadcrumbCategories;

    /// <summary>
    /// Minimum <see cref="LogLevel"/> captured as an error or message event. Defaults to
    /// <see cref="LogLevel.Error"/>. Set to <see cref="LogLevel.None"/> to disable log events.
    /// </summary>
    public LogLevel MinimumEventLevel { get; set; } = LogLevel.Error;

    /// <summary>
    /// Minimum <see cref="LogLevel"/> recorded as a breadcrumb on the active scope. Defaults to
    /// <see cref="LogLevel.Information"/>. Set to <see cref="LogLevel.None"/> to disable log breadcrumbs.
    /// </summary>
    public LogLevel MinimumBreadcrumbLevel { get; set; } = LogLevel.Information;

    /// <summary>
    /// Whether log entries at or above <see cref="MinimumEventLevel"/> without an exception are
    /// captured as message events. Defaults to <c>true</c>.
    /// </summary>
    public bool CaptureMessagesWithoutException { get; set; } = true;

    internal IReadOnlyList<string>? IgnoredBreadcrumbCategories => _ignoredBreadcrumbCategories;

    internal void IgnoreBreadcrumbCategory(string categoryPrefix)
    {
        if (string.IsNullOrEmpty(categoryPrefix))
        {
            return;
        }

        _ignoredBreadcrumbCategories ??= new List<string>();
        for (var i = 0; i < _ignoredBreadcrumbCategories.Count; i++)
        {
            if (string.Equals(_ignoredBreadcrumbCategories[i], categoryPrefix, StringComparison.Ordinal))
            {
                return;
            }
        }

        _ignoredBreadcrumbCategories.Add(categoryPrefix);
    }
}
