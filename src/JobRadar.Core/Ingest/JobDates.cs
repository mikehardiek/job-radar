namespace JobRadar.Core.Ingest;

/// <summary>Job date rules. The merge applies the same rule in SQL; keep the two in step.</summary>
public static class JobDates
{
    /// <summary>A posted_at more than this many days older than first_seen makes the age unknown.</summary>
    public const int PostedBeforeFirstSeenDays = 14;

    /// <summary>A tenant (or company) first seen tonight with more than this many jobs was just added by Stapply.</summary>
    public const int NewTenantJobThreshold = 5;

    /// <summary>
    /// "Age unknown" scores 0 on age. True when posted_at is more than 14 days older than first_seen (an old job at a
    /// newly covered company), or when the job is dateless and either from the first run or from a tenant or company
    /// first seen tonight with more than 5 jobs.
    /// </summary>
    public static bool AgeUnknown(DateTimeOffset? postedAt, DateTimeOffset firstSeen, bool isFirstRun, bool tenantNewTonightWithMoreThan5)
        => postedAt is { } posted
            ? posted < firstSeen.AddDays(-PostedBeforeFirstSeenDays)
            : isFirstRun || tenantNewTonightWithMoreThan5;
}
