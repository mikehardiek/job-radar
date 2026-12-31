namespace JobRadar.Data.Entities;

public enum DecisionScope { Company, Req }

public enum DecisionKind { Exclude, Fit, Note, Reposting }

public class DecisionRow
{
    public long Id { get; set; }
    public DecisionScope Scope { get; set; }
    public string Company { get; set; } = "";
    public string CompanyNorm { get; set; } = "";
    public string? Title { get; set; }
    public string? TitleNorm { get; set; }
    public DecisionKind Kind { get; set; }
    public string Reason { get; set; } = "";
    public DateOnly? Date { get; set; }
    public string? Revisit { get; set; }
}
