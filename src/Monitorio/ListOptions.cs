using System.Collections.Generic;

namespace Monitorio;

/// <summary>Filters and paging for <see cref="MonitorioClient.ListAsync"/>.</summary>
public sealed class ListOptions
{
    /// <summary>Default number of monitors per page.</summary>
    public const int DefaultPageSize = 100;

    /// <summary>
    /// Specific monitor keys to fetch. When set, each monitor is fetched individually and
    /// the other filters are ignored.
    /// </summary>
    public IEnumerable<string>? Keys { get; set; }

    /// <summary>Filter by monitor type: job, check, heartbeat or error.</summary>
    public string? Type { get; set; }

    /// <summary>Filter by group.</summary>
    public string? Group { get; set; }

    /// <summary>Filter by tag.</summary>
    public string? Tag { get; set; }

    /// <summary>Filter by state, e.g. <c>failing</c>.</summary>
    public string? State { get; set; }

    /// <summary>Filter by environment.</summary>
    public string? Env { get; set; }

    /// <summary>Free-text search.</summary>
    public string? Search { get; set; }

    /// <summary>Sort order.</summary>
    public string? Sort { get; set; }

    /// <summary>Page number, starting at 1.</summary>
    public int Page { get; set; } = 1;

    /// <summary>Results per page.</summary>
    public int PageSize { get; set; } = DefaultPageSize;

    /// <summary>Keep fetching pages until one returns fewer than <see cref="PageSize"/> monitors.</summary>
    public bool AutoPaginate { get; set; }
}
