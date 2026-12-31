using System.Globalization;

namespace JobRadar.Data;

/// <summary>
/// Approximates the database's default collation (SQL_Latin1_General_CP1_CI_AS) in memory, so code that must
/// agree with a unique index (decision import, renormalize) finds collisions before saving.
/// Invariant culture ignoring case, kana type and width, with the German sharp s folded to "ss" first:
/// SQL Server treats the sharp s and "ss" as equal, and ICU's case-insensitive comparison does not.
/// Residual gaps, both ways:
/// - SQL says equal where this says not: ligatures such as ae/ash, oe, thorn/th. Callers must still catch
///   unique-index errors (2601/2627) on save and report them as a validation error.
/// - This says equal where SQL says not: for example a Roman numeral character vs "xii", or a string with a
///   control character vs the same string without it. Such names are exotic; the effect is one being skipped.
/// </summary>
internal sealed class CollationLikeComparer : StringComparer
{
    public static readonly CollationLikeComparer Instance = new();

    private static readonly StringComparer Inner = Create(
        CultureInfo.InvariantCulture, CompareOptions.IgnoreCase | CompareOptions.IgnoreKanaType | CompareOptions.IgnoreWidth);

    private static readonly string SharpS = ((char)0x00DF).ToString();
    private static readonly string CapitalSharpS = ((char)0x1E9E).ToString();

    private CollationLikeComparer()
    {
    }

    private static string? Fold(string? s)
        => s?.Replace(SharpS, "ss", StringComparison.Ordinal).Replace(CapitalSharpS, "ss", StringComparison.Ordinal);

    public override int Compare(string? x, string? y) => Inner.Compare(Fold(x), Fold(y));

    public override bool Equals(string? x, string? y) => Inner.Equals(Fold(x), Fold(y));

    public override int GetHashCode(string obj) => Inner.GetHashCode(Fold(obj)!);
}
