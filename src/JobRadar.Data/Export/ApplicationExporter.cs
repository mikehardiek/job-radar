using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using JobRadar.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace JobRadar.Data.Export;

/// <summary>Writes applications in the tracker format, ordered by Id. Output is deterministic.</summary>
public static class ApplicationExporter
{
    public static string StatusToString(ApplicationStatus s) => s switch
    {
        ApplicationStatus.Applied => "applied",
        ApplicationStatus.Interviewing => "interviewing",
        ApplicationStatus.Offer => "offer",
        ApplicationStatus.Rejected => "rejected",
        ApplicationStatus.NoResponse => "no_response",
        ApplicationStatus.JobFilled => "job_filled",
        ApplicationStatus.Withdrawn => "withdrawn",
        ApplicationStatus.Lead => "lead",
        ApplicationStatus.NotSubmitted => "not_submitted",
        _ => throw new ArgumentOutOfRangeException(nameof(s), s, null),
    };

    public static async Task ExportAsync(JobRadarDbContext db, Stream output, CancellationToken ct)
    {
        var rows = await db.Applications.AsNoTracking().OrderBy(a => a.Id).ToListAsync(ct);

        // UTF-8 without BOM, LF newlines, fixed key order.
        var options = new JsonWriterOptions
        {
            Indented = true,
            NewLine = "\n",
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };
        await using (var writer = new Utf8JsonWriter(output, options))
        {
            writer.WriteStartArray();
            foreach (var r in rows)
            {
                writer.WriteStartObject();
                writer.WriteString("company", r.Company);
                writer.WriteString("title", r.Title);
                writer.WriteString("status", StatusToString(r.Status));
                WriteDate(writer, "appliedOn", r.AppliedOn);
                WriteDate(writer, "statusChangedOn", r.StatusChangedOn);
                writer.WriteString("resumeVariant", r.ResumeVariant);
                writer.WriteString("url", r.Url);
                writer.WriteString("notes", r.Notes);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            await writer.FlushAsync(ct);
        }

        output.WriteByte((byte)'\n');
        await output.FlushAsync(ct);
    }

    private static void WriteDate(Utf8JsonWriter w, string name, DateOnly? d)
    {
        if (d is null)
        {
            w.WriteNull(name);
        }
        else
        {
            w.WriteString(name, d.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        }
    }
}
