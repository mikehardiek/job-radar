using System.Data;
using JobRadar.Data.Entities;
using Microsoft.Data.SqlClient;

namespace JobRadar.Screening.Eval;

/// <summary>The expected cost of one call of each kind: the role check, its second check, A, B and a rule second check.</summary>
public sealed record KindCosts(decimal Role, decimal RoleVerify, decimal A, decimal B, decimal RuleVerify)
{
    /// <summary>Measured figures, used when the database has no recent answer of a kind.</summary>
    public static KindCosts Measured { get; } = new(0.0003m, 0.0003m, 0.0006m, 0.0008m, 0.0005m);
}

/// <summary>
/// The calls one case may still need: the role check, the role second check (only possible), A, B, the rule second checks
/// of known pending candidates (<see cref="RuleChecks"/>), and every rule second check the case could need
/// (<see cref="PossibleRuleChecks"/>, for the at-most price).
/// </summary>
public sealed record CaseNeeds(bool Role, bool RoleVerify, bool A, bool B, int RuleChecks, int PossibleRuleChecks)
{
    public static CaseNeeds None { get; } = new(false, false, false, false, 0, 0);

    public bool Free => this == None;
}

/// <summary>Prices an eval run without a call.</summary>
public static class EvalPricing
{
    /// <summary>
    /// The average <c>CostUsd</c> of the <c>ok</c> rows of each kind for <paramref name="model"/> in the last 30 days (a
    /// <c>verify</c> row of the role and of a prune rule apart), each falling back to <see cref="KindCosts.Measured"/>.
    /// </summary>
    public static async Task<KindCosts> ExpectedCostsAsync(SqlConnection conn, string model, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(conn);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT CASE WHEN Kind = @verify AND [Rule] = 'role' THEN 'role_verify' WHEN Kind = @verify THEN 'rule_verify' ELSE Kind END AS K,
                   AVG(CostUsd)
            FROM Screenings
            WHERE State = @ok AND Model = @model AND CreatedAt >= DATEADD(day, -30, SYSDATETIMEOFFSET())
            GROUP BY CASE WHEN Kind = @verify AND [Rule] = 'role' THEN 'role_verify' WHEN Kind = @verify THEN 'rule_verify' ELSE Kind END;
            """;
        cmd.Parameters.Add("@verify", SqlDbType.VarChar, 20).Value = ScreeningKinds.Verify;
        cmd.Parameters.Add("@ok", SqlDbType.VarChar, 20).Value = ScreeningStates.Ok;
        cmd.Parameters.Add("@model", SqlDbType.VarChar, 50).Value = model;
        var avg = new Dictionary<string, decimal>(StringComparer.Ordinal);
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            while (await r.ReadAsync(ct)) avg[r.GetString(0)] = decimal.Round(r.GetDecimal(1), 6);
        }
        var m = KindCosts.Measured;
        return new KindCosts(
            avg.GetValueOrDefault(ScreeningKinds.Role, m.Role), avg.GetValueOrDefault("role_verify", m.RoleVerify),
            avg.GetValueOrDefault(ScreeningKinds.ScreenA, m.A), avg.GetValueOrDefault(ScreeningKinds.ScreenB, m.B),
            avg.GetValueOrDefault("rule_verify", m.RuleVerify));
    }

    /// <summary>
    /// The expected cost (a role second check counted at one in three, a rule check per known pending candidate, and half a
    /// rule check per case whose facts are not yet read), the most it could cost (<paramref name="worstCase"/> of every case)
    /// and the calls certain to be made (role checks, fact reads and known rule checks).
    /// </summary>
    public static (decimal Expected, decimal AtMost, int Calls) Estimate(IReadOnlyList<CaseNeeds> needs, KindCosts costs, Func<CaseNeeds, decimal> worstCase)
    {
        ArgumentNullException.ThrowIfNull(needs);
        ArgumentNullException.ThrowIfNull(costs);
        ArgumentNullException.ThrowIfNull(worstCase);
        decimal expected = 0, atMost = 0;
        var calls = 0;
        foreach (var n in needs)
        {
            if (n.Free) continue;
            if (n.Role) { expected += costs.Role; calls++; }
            if (n.RoleVerify) expected += costs.RoleVerify / 3;
            if (n.A) { expected += costs.A; calls++; }
            if (n.B) { expected += costs.B; calls++; }
            if (n.A || n.B) expected += costs.RuleVerify / 2;
            expected += n.RuleChecks * costs.RuleVerify;
            calls += n.RuleChecks;
            atMost += worstCase(n);
        }
        return (expected, atMost, calls);
    }
}
