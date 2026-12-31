namespace JobRadar.Ingest;

/// <summary>Bound from configuration section "WorkdayLookup": the polite Workday detail lookup.</summary>
public sealed class WorkdayLookupOptions
{
    public const string SectionName = "WorkdayLookup";

    public bool Enabled { get; set; } = true;
    /// <summary>Jobs looked up per run at most.</summary>
    public int MaxPerRun { get; set; } = 2000;
    /// <summary>Jobs selected from one host per run at most, so one large tenant cannot take the whole run.</summary>
    public int MaxPerHost { get; set; } = 500;
    /// <summary>Wait between two requests to the same host.</summary>
    public int PerHostDelayMs { get; set; } = 750;
    /// <summary>Hosts fetched at the same time; each host gets one request at a time.</summary>
    public int MaxParallelHosts { get; set; } = 4;
    public int TimeoutSeconds { get; set; } = 20;
    /// <summary>The whole lookup starts no request after this long.</summary>
    public int TimeBudgetMinutes { get; set; } = 45;
    /// <summary>A failed lookup is tried again after this many days.</summary>
    public int RetryAfterDays { get; set; } = 7;
    /// <summary>A job is looked up at most this many times while it keeps failing.</summary>
    public int MaxAttempts { get; set; } = 3;
    public string UserAgent { get; set; } = "JobRadar/0.1";
}
