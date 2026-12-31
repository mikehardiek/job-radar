using System.Globalization;
using System.Text.Json;
using JobRadar.Core.Text;
using JobRadar.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace JobRadar.Data.Import;

public static class TrackerImporter
{
    public const string SourceTag = "tracker-import";

    private static readonly IReadOnlySet<string> KnownKeys = new HashSet<string>(StringComparer.Ordinal)
    {
        "company", "title", "status", "appliedOn", "statusChangedOn", "resumeVariant", "url", "notes",
    };

    public static async Task<ImportResult> ImportAsync(JobRadarDbContext db, Stream json, CancellationToken ct)
    {
        JsonDocument doc;
        try
        {
            doc = await JsonDocument.ParseAsync(json, cancellationToken: ct);
        }
        catch (JsonException ex)
        {
            return new ImportResult(0, 0, [$"Invalid JSON: {ex.Message}"]);
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return new ImportResult(0, 0, ["Expected a JSON array of applications."]);
            }

            var errors = new List<string>();
            var rows = new List<ApplicationRow>();
            var index = 0;
            foreach (var entry in doc.RootElement.EnumerateArray())
            {
                var row = Parse(entry, index, errors);
                if (row is not null)
                {
                    rows.Add(row);
                }

                index++;
            }

            if (errors.Count > 0)
            {
                return new ImportResult(0, 0, errors);
            }

            // Serializable so no row can appear between the check below and the insert.
            await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
            // Removed rows count too: the import must not duplicate them.
            var existing = await db.Applications.IgnoreQueryFilters().Where(a => a.Source == SourceTag).CountAsync(ct);
            if (existing > 0)
            {
                return new ImportResult(0, 0, [$"{existing} tracker-import rows already exist. The tracker import is one-time."]);
            }

            db.Applications.AddRange(rows);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return new ImportResult(rows.Count, 0, []);
        }
    }

    private static ApplicationStatus? ParseStatus(string? s) => s switch
    {
        "applied" => ApplicationStatus.Applied,
        "interviewing" => ApplicationStatus.Interviewing,
        "offer" => ApplicationStatus.Offer,
        "rejected" => ApplicationStatus.Rejected,
        "no_response" => ApplicationStatus.NoResponse,
        "job_filled" => ApplicationStatus.JobFilled,
        "withdrawn" => ApplicationStatus.Withdrawn,
        "lead" => ApplicationStatus.Lead,
        "not_submitted" => ApplicationStatus.NotSubmitted,
        _ => null,
    };

    private static ApplicationRow? Parse(JsonElement e, int i, List<string> errors)
    {
        var before = errors.Count;
        void Err(string m) => errors.Add($"tracker[{i}]: {m}");

        if (e.ValueKind != JsonValueKind.Object)
        {
            Err("entry must be an object.");
            return null;
        }

        var entry = JsonEntry.Create(e, KnownKeys, Err);

        var company = entry.Str("company")?.Trim() ?? "";
        var companyNorm = Normalize.Company(company);
        if (companyNorm.Length == 0)
        {
            if (!entry.WasWrongKind("company"))
            {
                Err("company is missing or normalizes to empty.");
            }
        }
        else if (company.Length > 200)
        {
            Err("company is longer than 200 characters.");
        }

        var title = entry.Str("title")?.Trim() ?? "";
        var titleNorm = Normalize.Title(title);
        if (titleNorm.Length == 0)
        {
            if (!entry.WasWrongKind("title"))
            {
                Err("title is missing or normalizes to empty.");
            }
        }
        else if (title.Length > 300)
        {
            Err("title is longer than 300 characters.");
        }

        var rawStatus = entry.Str("status");
        var status = ParseStatus(rawStatus);
        if (status is null && !entry.WasWrongKind("status"))
        {
            Err(rawStatus == "interested"
                ? "interested is no longer an application status; mark it in the app."
                : $"unknown status '{rawStatus}'.");
        }

        var applied = ParseDate(entry, "appliedOn", Err);
        var changed = ParseDate(entry, "statusChangedOn", Err);

        var variant = entry.Str("resumeVariant");
        if (variant?.Length > 50)
        {
            Err("resumeVariant is longer than 50 characters.");
        }

        var url = entry.Str("url");
        if (url?.Length > 2000)
        {
            Err("url is longer than 2000 characters.");
        }

        var notes = entry.Str("notes");

        if (errors.Count > before)
        {
            return null;
        }

        return new ApplicationRow
        {
            Company = company, CompanyNorm = companyNorm, Title = title, TitleNorm = titleNorm,
            Status = status!.Value, AppliedOn = applied, StatusChangedOn = changed,
            ResumeVariant = variant, Url = url, Notes = notes, Source = SourceTag,
        };
    }

    private static DateOnly? ParseDate(JsonEntry entry, string name, Action<string> err)
    {
        var raw = entry.Str(name);
        if (raw is null)
        {
            return null;
        }

        if (DateOnly.TryParseExact(raw, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
        {
            return d;
        }

        err($"bad {name} '{raw}' (expected yyyy-MM-dd).");
        return null;
    }
}
