using JobRadar.Core.Text;

namespace JobRadar.App.Copies;

/// <summary>
/// The key by which a mark covers true copies of a posting: the normalized company, the normalized title and the
/// normalized-text description hash the screening keys on. All three must be equal (compared ordinally).
/// </summary>
public sealed record CopyKey(string CompanyNorm, string TitleNorm, string? DescriptionHash)
{
    public static CopyKey Of(string company, string title, string? descriptionHash) =>
        new(Normalize.Company(company), Normalize.Title(title), string.IsNullOrEmpty(descriptionHash) ? null : descriptionHash);

    /// <summary>
    /// True when <paramref name="job"/> is a true copy of <paramref name="mark"/>. A mark with no hash covers no other
    /// posting (only its own job, which callers match by id), and a copy with no hash is never covered.
    /// </summary>
    public static bool Covers(CopyKey mark, CopyKey job)
    {
        ArgumentNullException.ThrowIfNull(mark);
        ArgumentNullException.ThrowIfNull(job);
        return mark.DescriptionHash is not null && job.DescriptionHash is not null
            && string.Equals(mark.CompanyNorm, job.CompanyNorm, StringComparison.Ordinal)
            && string.Equals(mark.TitleNorm, job.TitleNorm, StringComparison.Ordinal)
            && string.Equals(mark.DescriptionHash, job.DescriptionHash, StringComparison.Ordinal);
    }
}
