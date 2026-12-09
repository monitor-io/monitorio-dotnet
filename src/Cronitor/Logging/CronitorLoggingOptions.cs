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
    private List<string>? _ignoredCategories;
    private List<string>? _ignoredBreadcrumbCategories;
    private List<CronitorLogCategoryEventFilter>? _categoryEventFilters;
    private List<CronitorLogCategoryInterceptor>? _categoryInterceptors;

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

    internal IReadOnlyList<string>? IgnoredCategories => _ignoredCategories;

    internal IReadOnlyList<string>? IgnoredBreadcrumbCategories => _ignoredBreadcrumbCategories;

    internal IReadOnlyList<CronitorLogCategoryEventFilter>? CategoryEventFilters => _categoryEventFilters;

    internal IReadOnlyList<CronitorLogCategoryInterceptor>? CategoryInterceptors => _categoryInterceptors;

    internal void IgnoreCategory(string categoryPrefix) =>
        AddUniqueCategory(ref _ignoredCategories, categoryPrefix);

    internal void IgnoreBreadcrumbCategory(string categoryPrefix) =>
        AddUniqueCategory(ref _ignoredBreadcrumbCategories, categoryPrefix);

    internal void AddCategoryEventFilter(string categoryPrefix, Func<LogLevel, Exception?, bool> predicate)
    {
        if (string.IsNullOrEmpty(categoryPrefix) || predicate is null)
        {
            return;
        }

        _categoryEventFilters ??= new List<CronitorLogCategoryEventFilter>();
        for (var i = 0; i < _categoryEventFilters.Count; i++)
        {
            if (string.Equals(_categoryEventFilters[i].CategoryPrefix, categoryPrefix, StringComparison.Ordinal))
            {
                return;
            }
        }

        _categoryEventFilters.Add(new CronitorLogCategoryEventFilter(categoryPrefix, predicate));
    }

    internal void AddCategoryInterceptor(string categoryPrefix, Action<CronitorClient, LogLevel, EventId, Exception?> handler)
    {
        if (string.IsNullOrEmpty(categoryPrefix) || handler is null)
        {
            return;
        }

        _categoryInterceptors ??= new List<CronitorLogCategoryInterceptor>();
        for (var i = 0; i < _categoryInterceptors.Count; i++)
        {
            if (string.Equals(_categoryInterceptors[i].CategoryPrefix, categoryPrefix, StringComparison.Ordinal))
            {
                return;
            }
        }

        _categoryInterceptors.Add(new CronitorLogCategoryInterceptor(categoryPrefix, handler));
    }

    private static void AddUniqueCategory(ref List<string>? list, string categoryPrefix)
    {
        if (string.IsNullOrEmpty(categoryPrefix))
        {
            return;
        }

        list ??= new List<string>();
        for (var i = 0; i < list.Count; i++)
        {
            if (string.Equals(list[i], categoryPrefix, StringComparison.Ordinal))
            {
                return;
            }
        }

        list.Add(categoryPrefix);
    }
}

internal readonly struct CronitorLogCategoryEventFilter
{
    public CronitorLogCategoryEventFilter(string categoryPrefix, Func<LogLevel, Exception?, bool> predicate)
    {
        CategoryPrefix = categoryPrefix;
        Predicate = predicate;
    }

    public string CategoryPrefix { get; }

    public Func<LogLevel, Exception?, bool> Predicate { get; }
}

internal readonly struct CronitorLogCategoryInterceptor
{
    public CronitorLogCategoryInterceptor(string categoryPrefix, Action<CronitorClient, LogLevel, EventId, Exception?> handler)
    {
        CategoryPrefix = categoryPrefix;
        Handler = handler;
    }

    public string CategoryPrefix { get; }

    public Action<CronitorClient, LogLevel, EventId, Exception?> Handler { get; }
}
