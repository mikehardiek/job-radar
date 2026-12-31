namespace JobRadar.Data.Entities;

/// <summary>Values of <see cref="WorkdayDetailRow.Status"/>.</summary>
public static class WorkdayDetailStatus
{
    public const string Ok = "ok";
    public const string Failed = "failed";
    /// <summary>Two 404s, at least RetryAfterDays apart: never fetched again.</summary>
    public const string Gone = "gone";
}

/// <summary>
/// The cached Workday detail of one job (1:1 with <see cref="JobRow"/>), fetched for jobs whose stored location is
/// only a count or empty. Backed up: rebuilding takes hours of polite fetching, and <c>gone</c> cannot be rebuilt.
/// </summary>
public class WorkdayDetailRow
{
    public long JobId { get; set; }
    /// <summary><see cref="WorkdayDetailStatus"/>: ok, failed or gone.</summary>
    public string Status { get; set; } = WorkdayDetailStatus.Ok;
    /// <summary>The last response's status code; null after a timeout or network error.</summary>
    public int? HttpStatus { get; set; }
    /// <summary>JSON array of the detail's locations; <c>[]</c> unless ok.</summary>
    public string LocationsJson { get; set; } = "[]";
    public string? RemoteType { get; set; }
    public DateOnly? PostedOn { get; set; }
    /// <summary>The stored <c>Jobs.Location</c> when fetched; the overlay applies only while it is unchanged.</summary>
    public string? SourceLocation { get; set; }
    public int Attempts { get; set; }
    public int NotFoundCount { get; set; }
    public DateTimeOffset FetchedAt { get; set; }
}
