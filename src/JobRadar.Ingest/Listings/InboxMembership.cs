using JobRadar.Data;
using JobRadar.Data.Entities;

namespace JobRadar.Ingest.Listings;

/// <summary>
/// The inbox's membership as SQL fragments over <c>Jobs j</c>, <c>Verdicts v</c> and <c>JobDescriptions d</c>, shared by the
/// inbox and the listing check so both mean the same jobs. Keys are compared with the binary collation.
/// </summary>
public static class InboxMembership
{
    private const string Bin = JobRadarDbContext.BinaryCollation;

    /// <summary>
    /// An open, scored job, not marked or applied to (nor a true copy of one), whose company is not excluded. The inbox
    /// also requires <see cref="NotTakenDown"/>; the listing check does not, so a hidden job is checked again.
    /// </summary>
    public static readonly string Kept = $"""
        j.Status = 'open' AND v.Score IS NOT NULL
        AND NOT EXISTS (SELECT 1 FROM JobActions x WHERE x.JobId = j.Id)
        AND NOT EXISTS (
            SELECT 1 FROM JobActions x
            WHERE x.DescriptionHash IS NOT NULL AND d.DescriptionHash IS NOT NULL
              AND x.CompanyNorm COLLATE {Bin} = j.CompanyNorm COLLATE {Bin}
              AND x.TitleNorm COLLATE {Bin} = j.TitleNorm COLLATE {Bin}
              AND x.DescriptionHash COLLATE {Bin} = d.DescriptionHash COLLATE {Bin})
        AND {NotApplied("j.CompanyNorm", "j.TitleNorm", "d.DescriptionHash", "j.Id")}
        AND NOT EXISTS (
            SELECT 1 FROM Decisions x
            WHERE x.Scope = 'Company' AND x.Kind = 'Exclude' AND x.CompanyNorm COLLATE {Bin} = j.CompanyNorm COLLATE {Bin})
        """;

    /// <summary>The latest listing check did not find the posting taken down (no check, or it was listed).</summary>
    public const string NotTakenDown = "NOT EXISTS (SELECT 1 FROM ListingChecks lcx WHERE lcx.JobId = j.Id AND lcx.Listed = 0)";

    /// <summary>
    /// An interested mark is on the job or on a true copy of it, and no application covers it (the shortlist's jobs).
    /// The caller adds a parameter <c>@interested</c> with <see cref="Data.Entities.JobActionKinds.Interested"/>.
    /// </summary>
    public static readonly string Interested = $"""
        EXISTS (
            SELECT 1 FROM JobActions x
            WHERE x.Action = @interested
              AND (x.JobId = j.Id OR (x.DescriptionHash IS NOT NULL AND d.DescriptionHash IS NOT NULL
                  AND x.CompanyNorm COLLATE {Bin} = j.CompanyNorm COLLATE {Bin}
                  AND x.TitleNorm COLLATE {Bin} = j.TitleNorm COLLATE {Bin}
                  AND x.DescriptionHash COLLATE {Bin} = d.DescriptionHash COLLATE {Bin})))
        AND {NotApplied("j.CompanyNorm", "j.TitleNorm", "d.DescriptionHash", "j.Id")}
        """;

    /// <summary>
    /// No present application is on this job, or on a posting copy with the same key (company, title and hash given as SQL
    /// expressions). Removed applications (DeletedAt set) do not count, and a copy captured from a job counts only while its
    /// application is linked to that same job: an unlinked (or relinked) application keeps its copy but no longer covers that posting.
    /// </summary>
    public static string NotApplied(string company, string title, string hash, string jobId) => $"""
        NOT EXISTS (SELECT 1 FROM Applications ap WHERE ap.JobId = {jobId} AND ap.DeletedAt IS NULL)
        AND NOT EXISTS (
            SELECT 1 FROM Applications ap JOIN PostingCopies pc ON pc.Id = ap.PostingCopyId
            WHERE ap.DeletedAt IS NULL AND pc.DescriptionHash IS NOT NULL AND {hash} IS NOT NULL
              AND (pc.Source <> '{PostingCopySources.Job}' OR ap.JobId = pc.JobId)
              AND pc.CompanyNorm COLLATE {Bin} = {company} COLLATE {Bin}
              AND pc.TitleNorm COLLATE {Bin} = {title} COLLATE {Bin}
              AND pc.DescriptionHash COLLATE {Bin} = {hash} COLLATE {Bin})
        """;
}
