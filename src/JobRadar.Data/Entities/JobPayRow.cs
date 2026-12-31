namespace JobRadar.Data.Entities;

/// <summary>
/// One job's resolved pay (1:1 with <see cref="VerdictRow"/>): what the inbox shows and the rank counts as "salary
/// published". Recomputed by every prefilter pass that rebuilds the AI verdicts, in its transaction, for every open job with a
/// verdict (a closed job keeps its row once written). Not backed up: it is derived from the job, its description and its
/// stored answers. Yearly amounts are in <see cref="Currency"/> as stated (no conversion).
/// </summary>
public class JobPayRow
{
    public long JobId { get; set; }
    /// <summary><c>ok</c>, <c>none</c> or <c>unreadable</c>.</summary>
    public string Status { get; set; } = "";
    /// <summary>Why pay given cannot be read (<c>period</c>, <c>implausible</c>, <c>tier marker</c>, <c>timeout</c>, <c>no figures</c>, <c>currency</c>); null otherwise.</summary>
    public string? UnreadableWhy { get; set; }
    /// <summary>The yearly bounds; both set when <see cref="Status"/> is ok (a single figure sets both).</summary>
    public int? YearMin { get; set; }
    /// <inheritdoc cref="YearMin"/>
    public int? YearMax { get; set; }
    /// <summary>Three letters, as stated; the salary rules judge only USD.</summary>
    public string? Currency { get; set; }
    /// <summary><c>range</c>, <c>single</c>, <c>from</c> or <c>up_to</c>.</summary>
    public string? Shape { get; set; }
    /// <summary><c>base</c> or <c>ote</c>.</summary>
    public string? Kind { get; set; }
    /// <summary><c>board</c>, <c>text</c> or <c>ai</c>.</summary>
    public string? Source { get; set; }
    /// <summary><c>only</c>, <c>metro</c>, <c>state</c>, <c>catch_all</c>, <c>full_span</c> or <c>board</c>.</summary>
    public string? Choice { get; set; }
    /// <summary>The matched place, or "full range of N ranges".</summary>
    public string? ChoiceDetail { get; set; }
    /// <summary>The chosen pay as written (for a full span, the yearly span).</summary>
    public decimal? StatedMin { get; set; }
    /// <inheritdoc cref="StatedMin"/>
    public decimal? StatedMax { get; set; }
    /// <inheritdoc cref="StatedMin"/>
    public string? StatedPeriod { get; set; }
    public bool HasBonus { get; set; }
    public bool HasEquity { get; set; }
    /// <summary>The extras mentioned: a JSON array of <c>{type, percent, amount, source, quote}</c>; null for none.</summary>
    public string? ExtrasJson { get; set; }
    /// <summary>The text and the AI read pay that differs beyond rounding; the yearly bounds span both.</summary>
    public bool Conflict { get; set; }
}
