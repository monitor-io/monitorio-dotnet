using System;
using System.Collections.Generic;
using Microsoft.Extensions.Logging;

namespace Cronitor;

internal sealed class CronitorLogCategoryRules
{
    public static readonly CronitorLogCategoryRules Empty = new(
        Array.Empty<string>(),
        Array.Empty<string>(),
        Array.Empty<CronitorLogCategoryEventFilter>(),
        Array.Empty<CronitorLogCategoryInterceptor>());

    private readonly string[] _ignoredCategories;
    private readonly string[] _ignoredBreadcrumbCategories;
    private readonly CronitorLogCategoryEventFilter[] _categoryEventFilters;
    private readonly CronitorLogCategoryInterceptor[] _categoryInterceptors;

    public CronitorLogCategoryRules(CronitorLoggingOptions? options)
        : this(
            Copy(options?.IgnoredCategories),
            Copy(options?.IgnoredBreadcrumbCategories),
            Copy(options?.CategoryEventFilters),
            Copy(options?.CategoryInterceptors))
    {
    }

    private CronitorLogCategoryRules(
        string[] ignoredCategories,
        string[] ignoredBreadcrumbCategories,
        CronitorLogCategoryEventFilter[] categoryEventFilters,
        CronitorLogCategoryInterceptor[] categoryInterceptors)
    {
        _ignoredCategories = ignoredCategories;
        _ignoredBreadcrumbCategories = ignoredBreadcrumbCategories;
        _categoryEventFilters = categoryEventFilters;
        _categoryInterceptors = categoryInterceptors;
    }

    public bool IsEmpty =>
        _ignoredCategories.Length == 0
        && _ignoredBreadcrumbCategories.Length == 0
        && _categoryEventFilters.Length == 0
        && _categoryInterceptors.Length == 0;

    public bool HasCategoryInterceptors => _categoryInterceptors.Length > 0;

    public static bool IsSdkCategory(string? categoryName) =>
        MatchesCategoryPrefix(categoryName, "Cronitor");

    public bool IsIgnoredCategory(string? categoryName)
    {
        if (IsSdkCategory(categoryName))
        {
            return true;
        }

        for (var i = 0; i < _ignoredCategories.Length; i++)
        {
            if (MatchesCategoryPrefix(categoryName, _ignoredCategories[i]))
            {
                return true;
            }
        }

        return false;
    }

    public bool IsBreadcrumbIgnoredCategory(string? categoryName)
    {
        if (string.IsNullOrEmpty(categoryName) || _ignoredBreadcrumbCategories.Length == 0)
        {
            return false;
        }

        for (var i = 0; i < _ignoredBreadcrumbCategories.Length; i++)
        {
            if (MatchesCategoryPrefix(categoryName, _ignoredBreadcrumbCategories[i]))
            {
                return true;
            }
        }

        return false;
    }

    public Func<LogLevel, Exception?, bool>? FindCategoryEventFilter(string? categoryName)
    {
        if (string.IsNullOrEmpty(categoryName) || _categoryEventFilters.Length == 0)
        {
            return null;
        }

        for (var i = 0; i < _categoryEventFilters.Length; i++)
        {
            if (MatchesCategoryPrefix(categoryName, _categoryEventFilters[i].CategoryPrefix))
            {
                return _categoryEventFilters[i].Predicate;
            }
        }

        return null;
    }

    public bool ShouldCaptureEvent(string? categoryName, LogLevel logLevel, Exception? exception)
    {
        var filter = FindCategoryEventFilter(categoryName);
        return filter is null || filter(logLevel, exception);
    }

    public Action<CronitorClient, LogLevel, EventId, Exception?>? FindCategoryInterceptor(string? categoryName)
    {
        if (string.IsNullOrEmpty(categoryName) || _categoryInterceptors.Length == 0)
        {
            return null;
        }

        for (var i = 0; i < _categoryInterceptors.Length; i++)
        {
            if (MatchesCategoryPrefix(categoryName, _categoryInterceptors[i].CategoryPrefix))
            {
                return _categoryInterceptors[i].Handler;
            }
        }

        return null;
    }

    private static bool MatchesCategoryPrefix(string? categoryName, string prefix) =>
        !string.IsNullOrEmpty(categoryName)
        && !string.IsNullOrEmpty(prefix)
        && (string.Equals(categoryName, prefix, StringComparison.Ordinal)
            || (categoryName!.Length > prefix.Length
                && categoryName.StartsWith(prefix, StringComparison.Ordinal)
                && categoryName[prefix.Length] == '.'));

    private static T[] Copy<T>(IReadOnlyList<T>? items)
    {
        if (items is null || items.Count == 0)
        {
            return Array.Empty<T>();
        }

        var copy = new T[items.Count];
        for (var i = 0; i < items.Count; i++)
        {
            copy[i] = items[i];
        }

        return copy;
    }
}
