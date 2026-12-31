namespace JobRadar.Data.Entities;

/// <summary>Values of the verdict text columns.</summary>
public static class VerdictValues
{
    public const string StateNotScreened = "not_screened";
    public const string StateRemoved = "removed";

    public const string StateKept = "kept";
    public const string StateFlagged = "flagged";
    public const string StatePendingRecheck = "pending_recheck";

    /// <summary>The closed set of prefilter RemovedBy values. A check constraint enforces it.</summary>
    public static IReadOnlyList<string> PrefilterRemovedBy { get; } =
    [
        "ingest_filter", "title", "stale_posting", "location", "remote_signal", "remote_state", "dedupe", "decision", "salary", "unconfirmed_gone",
    ];

    /// <summary>RemovedBy values written by AI screening (the override columns).</summary>
    public static IReadOnlyList<string> AiRemovedBy { get; } = ["role", .. JobRadar.Core.Screening.PruneRules.All];

    /// <summary>The closed set of effective RemovedBy values: prefilter and AI.</summary>
    public static IReadOnlyList<string> RemovedBy { get; } = [.. PrefilterRemovedBy.Union(AiRemovedBy, StringComparer.Ordinal)];
}

/// <summary>The current verdict for one job. Recomputable, so not backed up.</summary>
public class VerdictRow
{
    public long JobId { get; set; }
    public string State { get; set; } = VerdictValues.StateNotScreened;
    public string? NotScreenedReason { get; set; }
    public string? PrefilterRemovedBy { get; set; }
    public string? PrefilterReason { get; set; }
    public string? PrefilterFlagsJson { get; set; }
    /// <summary>
    /// The AI outcome (kept, flagged, pending_recheck or removed), or null. Owned by the AI verdict rebuild from stored
    /// Screenings rows; the prefilter MERGE never writes it, and a prefilter removal wins over it.
    /// </summary>
    public string? OverrideState { get; set; }
    /// <summary>The AI outcome's reason (required, non-blank, when OverrideState is removed). Owned by the AI rebuild.</summary>
    public string? OverrideReason { get; set; }
    /// <summary>Required, from the AI set, when OverrideState is removed.</summary>
    public string? OverrideRemovedBy { get; set; }
    public string? OverrideFlagsJson { get; set; }
    /// <summary>Effective. Required, with a non-empty RemovedReason, when State is removed.</summary>
    public string? RemovedBy { get; set; }
    public string? RemovedReason { get; set; }
    /// <summary>
    /// The best structured location class among the open members of the job's posting group (a <c>GroupLocations</c> value),
    /// written by the prefilter pass for the AI rules. An input, not an outcome: writing it never moves UpdatedAt.
    /// </summary>
    public string? GroupLocation { get; set; }
    /// <summary>Whether the prefilter's salary step could decide pay (a <c>PayBases</c> value); null when removed before that step.</summary>
    public string? PayBasis { get; set; }
    /// <summary>
    /// The rank score of a job that counts as kept, or null. Written by every prefilter pass that rebuilds the AI verdicts;
    /// an output that never moves UpdatedAt or changes a state.
    /// </summary>
    public int? Score { get; set; }
    /// <summary>The reasons of <see cref="Score"/>: a JSON array of fixed strings in weight order, or null with no score.</summary>
    public string? ScoreReasonsJson { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>A change of a job's effective verdict. Written only on a change; creation is not logged.</summary>
public class VerdictChangeRow
{
    public long Id { get; set; }
    public long JobId { get; set; }
    public long? RunId { get; set; }
    public DateTimeOffset ChangedAt { get; set; }
    public string? FromState { get; set; }
    public string? FromRemovedBy { get; set; }
    public string? FromReason { get; set; }
    public string ToState { get; set; } = "";
    public string? ToRemovedBy { get; set; }
    public string? ToReason { get; set; }
}
