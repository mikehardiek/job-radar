namespace JobRadar.Data.Entities;

/// <summary>
/// The latest still-listed check of one job (1:1 with <see cref="JobRow"/>). Only a definite answer is stored: the source
/// lists the posting, or it answered clearly that it does not (taken down). An error leaves the row as it was. Not backed
/// up: a check is only trusted for a day and the next run rebuilds it.
/// </summary>
public class ListingCheckRow
{
    public long JobId { get; set; }
    /// <summary>False: the source no longer lists the posting; the inbox hides the job until a later check finds it.</summary>
    public bool Listed { get; set; }
    public DateTimeOffset CheckedAt { get; set; }
    /// <summary>The status of the response that decided it (200, or 404 for a source that answers a removed posting so).</summary>
    public int? HttpStatus { get; set; }
}
