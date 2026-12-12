namespace Monitorio;

/// <summary>Paging for <see cref="MonitorioClient.ListErrorAppsAsync"/>.</summary>
public sealed class ErrorAppListOptions
{
    /// <summary>Page number, starting at 1.</summary>
    public int Page { get; set; } = 1;

    /// <summary>Rows per page (default 50). A value above <see cref="MonitorioClient.MaxErrorPageSize"/> is sent as that maximum.</summary>
    public int PageSize { get; set; } = 50;

    /// <summary>Keep fetching pages until one returns fewer than <see cref="PageSize"/> rows.</summary>
    public bool AutoPaginate { get; set; }

    /// <summary>API key for this call, in place of <see cref="MonitorioOptions.ApiKey"/>.</summary>
    public string? ApiKey { get; set; }
}

/// <summary>Filters and paging for <see cref="MonitorioClient.ListErrorGroupsAsync"/>. Unset filters are not sent.</summary>
public sealed class ErrorGroupListOptions
{
    /// <summary>Only groups of this Error App key.</summary>
    public string? App { get; set; }

    /// <summary>Only groups seen in this environment.</summary>
    public string? Env { get; set; }

    /// <summary>Only groups with this status, for example <c>open</c>, <c>resolved</c> or <c>ignored</c>.</summary>
    public string? Status { get; set; }

    /// <summary>Only groups at this level, for example <c>error</c>.</summary>
    public string? Level { get; set; }

    /// <summary>Only groups seen at or after this time.</summary>
    public string? Start { get; set; }

    /// <summary>Only groups seen before this time.</summary>
    public string? End { get; set; }

    /// <summary>Free-text search.</summary>
    public string? Q { get; set; }

    /// <summary>Sort order, as the API names it.</summary>
    public string? OrderBy { get; set; }

    /// <summary>Page number, starting at 1.</summary>
    public int Page { get; set; } = 1;

    /// <summary>Rows per page (default 50). A value above <see cref="MonitorioClient.MaxErrorPageSize"/> is sent as that maximum.</summary>
    public int PageSize { get; set; } = 50;

    /// <summary>Keep fetching pages until one returns fewer than <see cref="PageSize"/> rows.</summary>
    public bool AutoPaginate { get; set; }

    /// <summary>API key for this call, in place of <see cref="MonitorioOptions.ApiKey"/>.</summary>
    public string? ApiKey { get; set; }
}
