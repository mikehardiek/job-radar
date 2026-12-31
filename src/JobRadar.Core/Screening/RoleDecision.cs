using JobRadar.Core.Profiles;

namespace JobRadar.Core.Screening;

public enum RoleOutcomeKind { NeedsRoleCheck, Pass, FlaggedUnsure, NeedsVerifier, WouldRemove, Removed }

/// <summary>The result of the role decision: a stable reason and an optional flag, with no quotes or counts.</summary>
public sealed record RoleOutcome(RoleOutcomeKind Kind, string? Reason, string? Flag);

/// <summary>Maps stored role-check answers and the profile's remove list to an outcome (pure, no I/O).</summary>
public static class RoleDecision
{
    private const string UnsureFlag = "role unsure, read it";
    private const string NotCheckedFlag = "role not checked, read it";

    /// <param name="roleExhausted">
    /// True when the role check cannot be read: no answer and its attempts are used up, or the latest answer no longer
    /// parses. It matters only when <paramref name="role"/> is null.
    /// </param>
    public static RoleOutcome Decide(
        RoleAnswer? role,
        bool roleQuoteOk,
        bool roleExhausted,
        RoleVerifierAnswer? verifier,
        bool verifierQuoteOk,
        bool verifierExhausted,
        RoleSettings roles,
        bool live)
    {
        if (role is null)
        {
            return roleExhausted
                ? new(RoleOutcomeKind.FlaggedUnsure, null, NotCheckedFlag)
                : new(RoleOutcomeKind.NeedsRoleCheck, null, null);
        }

        if (!roles.RemoveFamilies.Contains(role.Family)) return new(RoleOutcomeKind.Pass, null, null);

        if (!roleQuoteOk) return new(RoleOutcomeKind.FlaggedUnsure, null, UnsureFlag);

        // A removed family whose jobs write code (vendor platform development, say): the second check asks whether the job
        // mostly writes code, which cannot confirm this removal, so a confident answer with a verified quote decides it.
        if (RoleFamilies.WritesCode.Contains(role.Family))
        {
            // High or medium confidence decides; only a low-confidence answer stays unsure.
            if (role.Confidence == "low") return new(RoleOutcomeKind.FlaggedUnsure, null, UnsureFlag);
            var notWanted = $"not wanted: {RoleFamilies.Label(role.Family)}";
            return live
                ? new(RoleOutcomeKind.Removed, notWanted, null)
                : new(RoleOutcomeKind.WouldRemove, notWanted, $"would remove: {notWanted}");
        }

        if (verifier is null)
        {
            return verifierExhausted
                ? new(RoleOutcomeKind.FlaggedUnsure, null, UnsureFlag)
                : new(RoleOutcomeKind.NeedsVerifier, null, null);
        }

        // Removed unless the second check finds the job mostly writes code: a clear "no", or "unclear" when the role check
        // itself read only some or little code.
        if (verifierQuoteOk && (verifier.MostlyWritesCode == "no"
                                || (verifier.MostlyWritesCode == "unclear" && role.WritesCodeShare is "some" or "little")))
        {
            var reason = $"not a software role: {RoleFamilies.Label(role.Family)}";
            return live
                ? new(RoleOutcomeKind.Removed, reason, null)
                : new(RoleOutcomeKind.WouldRemove, reason, $"would remove: {reason}");
        }

        return new(RoleOutcomeKind.FlaggedUnsure, null, UnsureFlag);
    }
}
