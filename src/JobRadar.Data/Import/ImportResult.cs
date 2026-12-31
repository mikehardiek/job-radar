namespace JobRadar.Data.Import;

public sealed record ImportResult(int Added, int Skipped, IReadOnlyList<string> Errors);
