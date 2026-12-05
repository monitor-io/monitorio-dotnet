namespace Cronitor;

/// <summary>Paging for <see cref="CronitorClient.ListErrorAppsAsync"/>.</summary>
public sealed class ErrorAppListOptions
{
    /// <summary>Page number, starting at 1.</summary>
    public int Page { get; set; } = 1;

    /// <summary>Rows per page (default 50). A value above <see cref="CronitorClient.MaxErrorPageSize"/> is sent as that maximum.</summary>
    public int PageSize { get; set; } = 50;

    /// <summary>Keep fetching pages until one returns fewer than <see cref="PageSize"/> rows.</summary>
    public bool AutoPaginate { get; set; }

    /// <summary>API key for this call, in place of <see cref="CronitorOptions.ApiKey"/>.</summary>
    public string? ApiKey { get; set; }
}
