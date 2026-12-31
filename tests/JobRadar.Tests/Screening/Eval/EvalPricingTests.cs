using JobRadar.Core.Screening;
using JobRadar.Data.Entities;
using JobRadar.Screening.Eval;
using JobRadar.Tests.Data;
using JobRadar.Tests.Ingest;
using Microsoft.Data.SqlClient;

namespace JobRadar.Tests.Screening.Eval;

public sealed class EvalPricingTests : ScoredWorldBase, IClassFixture<SqlFixture>
{
    public EvalPricingTests(SqlFixture db) : base(db)
    {
    }

    private async Task<KindCosts> CostsAsync(string model = ScreeningKey.DefaultModel)
    {
        await using var conn = new SqlConnection(Db.ConnectionString);
        await conn.OpenAsync(Ct);
        return await EvalPricing.ExpectedCostsAsync(conn, model, Ct);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Expected_costs_from_recent_ok_rows()
    {
        var job = await AddJobAsync();
        var recent = DateTimeOffset.UtcNow.AddDays(-1);
        await SeedAsync(job, ScreeningKinds.Role, BackendRole, cost: 0.001m, createdAt: recent);
        await SeedAsync(job, ScreeningKinds.Role, BackendRole, cost: 0.003m, createdAt: recent);
        await SeedAsync(job, ScreeningKinds.Role, "", cost: 0.5m, createdAt: recent, state: ScreeningStates.Retry);   // failed: not counted
        await SeedAsync(job, ScreeningKinds.Role, BackendRole, cost: 0.9m, createdAt: DateTimeOffset.UtcNow.AddDays(-40)); // too old
        await SeedAsync(job, ScreeningKinds.Verify, SalesVerifierNo, cost: 0.0002m, createdAt: recent);
        await SeedAsync(job, ScreeningKinds.ScreenA, "{}", cost: 0.004m, createdAt: recent);
        await SeedAsync(job, ScreeningKinds.ScreenB, "{}", cost: 0.005m, createdAt: recent);
        await SeedAsync(job, ScreeningKinds.Verify, LanguageAgrees, rule: PruneRules.Language, cost: 0.0007m, createdAt: recent);

        var c = await CostsAsync();

        Assert.Equal(new KindCosts(0.002m, 0.0002m, 0.004m, 0.005m, 0.0007m), c);
        Assert.Equal(KindCosts.Measured, await CostsAsync("another-model"));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Expected_costs_fall_back_to_measured_figures()
    {
        Assert.Equal(new KindCosts(0.0003m, 0.0003m, 0.0006m, 0.0008m, 0.0005m), await CostsAsync());
    }

    [Fact]
    public void Fully_stored_case_costs_nothing()
    {
        var (expected, atMost, calls) = EvalPricing.Estimate([CaseNeeds.None, CaseNeeds.None], KindCosts.Measured, _ => 1m);
        Assert.Equal((0m, 0m, 0), (expected, atMost, calls));
    }

    [Fact]
    public void Expected_counts_role_check_at_one_in_three_and_half_a_rule_check_for_unread_facts()
    {
        var costs = new KindCosts(0.3m, 0.3m, 0.6m, 0.8m, 0.5m);
        var fresh = new CaseNeeds(true, true, true, true, 0, 3);
        var pending = new CaseNeeds(false, false, false, false, 2, 2);
        var (expected, _, calls) = EvalPricing.Estimate([fresh, pending], costs, _ => 0m);
        Assert.Equal(0.3m + 0.1m + 0.6m + 0.8m + 0.25m + 2 * 0.5m, expected);
        Assert.Equal(3 + 2, calls);
    }

    [Fact]
    public void At_most_counts_every_possible_call()
    {
        var needs = new[] { new CaseNeeds(true, true, true, true, 0, 3), CaseNeeds.None, new CaseNeeds(false, false, false, false, 1, 1) };
        var (_, atMost, _) = EvalPricing.Estimate(needs, KindCosts.Measured, n => n == CaseNeeds.None ? 0m : n.Role ? 2m : 0.5m);
        Assert.Equal(2.5m, atMost);
    }
}
