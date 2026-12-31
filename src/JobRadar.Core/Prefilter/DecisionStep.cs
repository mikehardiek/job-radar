namespace JobRadar.Core.Prefilter;

/// <summary>
/// Step 4: standing decisions. Matching is exact on CompanyNorm (and, for req scope, TitleNorm), never a substring.
/// Only a company-scoped exclude removes; everything else flags. Req-scoped decisions never remove.
/// </summary>
public static class DecisionStep
{
    public const string RemovedBy = "decision";

    public static StepResult Apply(PrefilterJob j, IReadOnlyList<Decision> ds)
    {
        var flags = new List<string>();
        string? removal = null;
        foreach (var d in ds)
        {
            if (!string.Equals(d.CompanyNorm, j.CompanyNorm, StringComparison.Ordinal)) continue;
            var kind = d.Kind.ToLowerInvariant();
            switch (d.Scope.ToLowerInvariant())
            {
                case "company":
                    switch (kind)
                    {
                        case "exclude": removal ??= $"excluded company: {d.Reason}"; break;
                        case "reposting": flags.Add($"reposting account: {d.Reason}"); break;
                        case "fit": flags.Add($"looked at before: {d.Reason}"); break;
                        case "note": flags.Add($"note: {d.Reason}"); break;
                    }
                    break;
                case "req":
                    if (d.TitleNorm is not null && string.Equals(d.TitleNorm, j.TitleNorm, StringComparison.Ordinal)
                        && kind is "exclude" or "fit" or "note" or "reposting")
                        flags.Add($"{kind} (this role): {d.Reason}");
                    break;
            }
        }
        return removal is not null ? StepResult.Remove(RemovedBy, removal, flags) : StepResult.Keep([.. flags]);
    }
}
