using System.Text.Json;
using JobRadar.Core.Ingest;
using JobRadar.Core.Screening;
using JobRadar.Data.Entities;
using Microsoft.Data.SqlClient;

namespace JobRadar.Ingest;

/// <summary>
/// The ATS fields of a job as the model reads them (<see cref="PostingFields"/>), from <c>Jobs</c> (alias <c>j</c>) and its
/// <c>ok</c> Workday details (alias <c>w</c>, joined by <see cref="WorkdayJoin"/>). Shared by the screening calls and the
/// verdict rebuild, so the fields hash the rebuild computes is the one a call stored.
/// </summary>
public static class PostingFieldsReader
{
    /// <summary>The select list: twelve columns, read by <see cref="Read"/> from its first column on.</summary>
    public const string Columns =
        "j.Title, j.Company, j.Location, j.LocationLabelsJson, j.Workplace, j.SalaryMin, j.SalaryMax, j.SalaryCurrency, "
        + "j.SalaryPeriod, j.SalarySummary, w.LocationsJson, w.RemoteType";

    /// <summary>The number of columns in <see cref="Columns"/>.</summary>
    public const int ColumnCount = 12;

    /// <summary>The join of the job's Workday details that count (status <c>ok</c>).</summary>
    public const string WorkdayJoin = $"LEFT JOIN WorkdayDetails w ON w.JobId = j.Id AND w.Status = '{WorkdayDetailStatus.Ok}'";

    /// <summary>
    /// The fields from <see cref="Columns"/> starting at column <paramref name="first"/>, with <paramref name="description"/>.
    /// An <c>Unknown</c> workplace reads as null; label lists drop blank entries and read as empty when not JSON.
    /// </summary>
    public static PostingFields Read(SqlDataReader r, int first, string description)
    {
        ArgumentNullException.ThrowIfNull(r);
        ArgumentNullException.ThrowIfNull(description);
        string? S(int i) => r.IsDBNull(first + i) ? null : r.GetString(first + i);
        double? D(int i) => r.IsDBNull(first + i) ? null : r.GetDouble(first + i);
        var workplace = S(4);
        return new PostingFields(
            Title: r.GetString(first),
            Company: r.GetString(first + 1),
            Location: S(2),
            Labels: ReadList(S(3)),
            WorkdayLocations: ReadList(S(10)),
            WorkdayRemoteType: S(11),
            Workplace: workplace is null || workplace == nameof(Workplace.Unknown) ? null : workplace,
            SalaryMin: D(5),
            SalaryMax: D(6),
            SalaryCurrency: S(7),
            SalaryPeriod: S(8),
            SalarySummary: S(9),
            Description: description);
    }

    private static IReadOnlyList<string> ReadList(string? json)
    {
        if (string.IsNullOrEmpty(json)) return [];
        try { return JsonSerializer.Deserialize<List<string?>>(json)?.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!).ToList() ?? []; }
        catch (JsonException) { return []; }
    }
}
