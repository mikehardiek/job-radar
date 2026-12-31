using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace JobRadar.Core.Screening;

public sealed record PostingFields(
    string Title,
    string Company,
    string? Location,
    IReadOnlyList<string> Labels,
    IReadOnlyList<string> WorkdayLocations,
    string? WorkdayRemoteType,
    string? Workplace,
    double? SalaryMin,
    double? SalaryMax,
    string? SalaryCurrency,
    string? SalaryPeriod,
    string? SalarySummary,
    string Description);

/// <summary>
/// The posting text the model reads: ATS fields first, then the description. Any <c>&lt;posting</c> or <c>&lt;/posting</c>
/// in it (ignoring case) gets a space after the <c>&lt;</c>, so posting text can never close the <c>&lt;posting&gt;</c> block it
/// is sent in. The quote checks read this same text.
/// </summary>
public static partial class PostingBlock
{
    /// <summary>Most description characters kept; a longer one is cut and marked.</summary>
    public const int MaxDescriptionChars = 60_000;

    public const string TruncatedMarker = "[Description truncated]";

    public static bool IsTruncated(PostingFields f) => f.Description.Length > MaxDescriptionChars;

    public static string Build(PostingFields f)
    {
        var sb = new StringBuilder();
        sb.Append("[ATS fields]\n");
        sb.Append("Title: ").Append(f.Title).Append('\n');
        sb.Append("Company: ").Append(f.Company).Append('\n');
        sb.Append("Location: ").Append(f.Location).Append('\n');
        if (f.Labels.Count > 0) sb.Append("Location labels: ").Append(string.Join("; ", f.Labels)).Append('\n');
        if (f.WorkdayLocations.Count > 0) sb.Append("Workday locations: ").Append(string.Join("; ", f.WorkdayLocations)).Append('\n');
        if (!string.IsNullOrEmpty(f.WorkdayRemoteType)) sb.Append("Workday remote type: ").Append(f.WorkdayRemoteType).Append('\n');
        if (!string.IsNullOrEmpty(f.Workplace)) sb.Append("Workplace type: ").Append(f.Workplace).Append('\n');
        if (f.SalaryMin is not null || f.SalaryMax is not null)
        {
            sb.Append("Salary: ").Append(Num(f.SalaryMin)).Append(" to ").Append(Num(f.SalaryMax))
              .Append(' ').Append(f.SalaryCurrency).Append(" per ").Append(f.SalaryPeriod).Append('\n');
        }
        if (!string.IsNullOrEmpty(f.SalarySummary)) sb.Append("Salary summary: ").Append(f.SalarySummary).Append('\n');
        sb.Append('\n');
        sb.Append("[Description]\n");
        if (IsTruncated(f))
        {
            var keep = MaxDescriptionChars;
            if (char.IsHighSurrogate(f.Description[keep - 1])) keep--;   // never split a surrogate pair
            sb.Append(f.Description, 0, keep).Append('\n').Append(TruncatedMarker).Append('\n');
        }
        else
        {
            sb.Append(f.Description).Append('\n');
        }
        return PostingTag().Replace(sb.ToString(), "< $1");
    }

    /// <summary>
    /// The index in a built block just after the first <c>[Description]</c> line that follows <c>[ATS fields]</c>, so a
    /// position at or after it lies in the description and one before it in the ATS header lines (the title, for one). A text
    /// without that header (a hand-written test fixture) has no header lines: 0.
    /// </summary>
    public static int DescriptionStart(string evidence)
    {
        const string ats = "[ATS fields]\n";
        const string marker = "\n[Description]\n";
        if (!evidence.StartsWith(ats, StringComparison.Ordinal)) return 0;
        var at = evidence.IndexOf(marker, ats.Length - 1, StringComparison.Ordinal);
        return at < 0 ? 0 : at + marker.Length;
    }

    /// <summary>
    /// The first 16 lower-case hex characters of the SHA-256 (UTF-8) of the built block up to <see cref="DescriptionStart"/>:
    /// the <c>[ATS fields]</c> lines exactly as the model saw them. The description does not affect it; a change to the
    /// header layout of <see cref="Build"/> changes every hash.
    /// </summary>
    public static string FieldsHash(PostingFields f)
    {
        ArgumentNullException.ThrowIfNull(f);
        var block = Build(f with { Description = "" });
        var header = block[..DescriptionStart(block)];
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(header)))[..16];
    }

    [GeneratedRegex("<(/?posting)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, 100)]
    private static partial Regex PostingTag();

    private static string Num(double? v) => v?.ToString("0.##", CultureInfo.InvariantCulture) ?? "";
}
