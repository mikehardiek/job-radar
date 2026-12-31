namespace JobRadar.Data.Entities;

/// <summary>Values of <see cref="ScreeningRow.Kind"/>.</summary>
public static class ScreeningKinds
{
    public const string Role = "role";
    public const string ScreenA = "screen_a";
    public const string ScreenB = "screen_b";
    public const string Verify = "verify";
    public const string Audit = "audit";

    public static IReadOnlyList<string> All { get; } = [Role, ScreenA, ScreenB, Verify, Audit];
}

/// <summary>Values of <see cref="ScreeningRow.State"/>.</summary>
public static class ScreeningStates
{
    public const string Ok = "ok";
    public const string Retry = "not_screened_retry";

    public static IReadOnlyList<string> All { get; } = [Ok, Retry];
}

/// <summary>One stored model call about a job. Costs money to rebuild, so it is backed up.</summary>
public class ScreeningRow
{
    public long Id { get; set; }
    public long JobId { get; set; }
    public string Kind { get; set; } = ScreeningKinds.Role;
    /// <summary>The rule a second check applies ("role" for the role second check); null for the role call itself.</summary>
    public string? Rule { get; set; }
    /// <summary>JobDescriptions.DescriptionHash at call time.</summary>
    public string DescriptionHash { get; set; } = "";
    public string Model { get; set; } = "";
    public string PromptVersion { get; set; } = "";
    public string State { get; set; } = ScreeningStates.Ok;
    public string? Reason { get; set; }
    /// <summary>False for transport errors, which do not use up a screening attempt.</summary>
    public bool CountsAsAttempt { get; set; }
    public string StopReason { get; set; } = "";
    public string? ResultJson { get; set; }
    public bool? QuoteVerified { get; set; }
    /// <summary>The code-side checks of a full-screen fact answer (kinds screen_a and screen_b), as JSON; null otherwise.</summary>
    public string? ChecksJson { get; set; }
    /// <summary>The 16-hex hash of the ATS header lines the model saw (<c>PostingBlock.FieldsHash</c>); null on rows written before it existed.</summary>
    public string? FieldsHash { get; set; }
    public string Transport { get; set; } = "sync";
    public long? RunId { get; set; }
    public int Attempt { get; set; }
    public long InputTokens { get; set; }
    public long OutputTokens { get; set; }
    public long CacheWriteTokens { get; set; }
    public long CacheReadTokens { get; set; }
    public decimal CostUsd { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}
