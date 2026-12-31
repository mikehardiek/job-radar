namespace JobRadar.Core.Prefilter;

/// <summary>A standing decision (company or requisition scope). Mapped from the data layer's row in Ingest, so Core never references Data.</summary>
/// <param name="Scope">company|req</param>
/// <param name="Kind">exclude|fit|note|reposting</param>
public sealed record Decision(string Scope, string Kind, string CompanyNorm, string? TitleNorm, string Reason);
