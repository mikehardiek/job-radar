using JobRadar.Core.Profiles;
using JobRadar.Core.Screening;
using JobRadar.Data.Entities;
using JobRadar.Screening;
using JobRadar.Screening.Eval;

namespace JobRadar.Tests.Screening.Eval;

/// <summary>The in-memory eval pipeline with a fake model: the same requests and pure decisions as live, no database.</summary>
public sealed class EvalPipelineTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static EvalCase Case(string id) => EvalCase.Read(EvalFixtures.SampleLines()).Single(c => c.Id == id);

    private static Task<EvalOutcome> RunAsync(EvalCase c, FakeScreeningModel model, Profile? profile = null, decimal cap = 1m) =>
        EvalPipeline.RunAsync(c, model, profile ?? EvalFixtures.Profile(), EvalFixtures.Options(), new SpendCap(cap), null, Ct);

    private static string[] Keys(FakeScreeningModel m) => [.. m.Requests.Select(EvalFixtures.KeyOf)];

    [Fact]
    public async Task Software_case_is_kept_with_three_calls()
    {
        var model = EvalFixtures.Model();
        var o = await RunAsync(Case("syn-01"), model);
        Assert.Equal(("syn-01", "kept", (string?)null), (o.CaseId, o.Outcome, o.PrunedBy));
        Assert.Equal(["role", "screen_a", "screen_b"], Keys(model));
        Assert.Equal("called", o.AnswerSource);
    }

    [Fact]
    public async Task Non_software_case_pruned_by_role_after_second_check_and_no_facts_call()
    {
        var model = EvalFixtures.Model();
        var o = await RunAsync(Case("syn-03"), model);
        Assert.Equal(("pruned", "role"), (o.Outcome, o.PrunedBy));
        Assert.Equal(["role", "verify"], Keys(model));
        Assert.Equal("You will own the sales pipeline", o.Quote);
        Assert.False(string.IsNullOrWhiteSpace(o.Reason));
    }

    [Fact]
    public async Task Language_case_pruned_by_language_after_rule_check()
    {
        var model = EvalFixtures.Model();
        var o = await RunAsync(Case("syn-04"), model);
        Assert.Equal(("pruned", "language", "requires Fortran", "5 years of Fortran required"), (o.Outcome, o.PrunedBy, o.Reason, o.Quote));
        Assert.Equal(["role", "screen_a", "screen_b", "verify:language"], Keys(model));
    }

    [Fact]
    public async Task Rule_disagree_keeps()
    {
        var model = EvalFixtures.Model(r => EvalFixtures.KeyOf(r) == "verify:language"
            ? FakeScreeningModel.Ok(EvalFixtures.LanguageAnswer(true, "5 years of Fortran required")) : null);
        var o = await RunAsync(Case("syn-04"), model);
        Assert.Equal(("kept", (string?)null), (o.Outcome, o.PrunedBy));
        Assert.Contains("verify:language", Keys(model));
    }

    [Fact]
    public async Task Rule_unclear_keeps_and_lists_unsure()
    {
        var unclear = """{"languages":[{"language":"COBOL","required":true,"alternative_accepted":false,"main_language":"yes","quote":"5 years of Fortran required"}]}""";
        var model = EvalFixtures.Model(r => EvalFixtures.KeyOf(r) == "verify:language" ? FakeScreeningModel.Ok(unclear) : null);
        var o = await RunAsync(Case("syn-04"), model);
        Assert.Equal(("kept", (string?)null), (o.Outcome, o.PrunedBy));
        Assert.Equal("unsure: language", o.Reason);
    }

    [Fact]
    public async Task Shadow_rule_agreement_counts_as_pruned()
    {
        // The cloud rule is active but not enforcing: a would-remove still counts as a prune.
        Assert.DoesNotContain(PruneRules.Cloud, EvalFixtures.Profile().Rules.Enabled);
        var o = await RunAsync(Case("syn-06"), EvalFixtures.Model());
        Assert.Equal(("pruned", "cloud"), (o.Outcome, o.PrunedBy));
    }

    [Fact]
    public async Task Failed_call_is_not_checked()
    {
        var model = EvalFixtures.Model(r => r.Kind == ScreeningKinds.ScreenB ? FakeScreeningModel.Failed() : null);
        var o = await RunAsync(Case("syn-01"), model);
        Assert.Equal(("not checked", (string?)null), (o.Outcome, o.PrunedBy));
    }

    [Fact]
    public async Task Cap_left_case_is_not_checked()
    {
        var model = EvalFixtures.Model();
        var o = await RunAsync(Case("syn-01"), model, cap: 0m);
        Assert.Equal("not checked", o.Outcome);
        Assert.Empty(model.Requests);
    }

    [Fact]
    public async Task Unpriced_model_is_refused()
    {
        var model = new FakeScreeningModel { ModelId = "unpriced-model" };
        var options = EvalFixtures.Options();
        options.Model = "unpriced-model";
        await Assert.ThrowsAsync<ArgumentException>(() =>
            EvalPipeline.RunAsync(Case("syn-01"), model, EvalFixtures.Profile(), options, new SpendCap(1m), null, Ct));
        Assert.Empty(model.Requests);
    }

    [Fact]
    public async Task Seniority_shadow_only_counts_as_pruned()
    {
        var profile = TestProfiles.LoadFixture() with
        {
            Prune = new PruneSettings([PruneRules.Seniority], LanguageLists.Empty, [], []),
        };
        var c = new EvalCase("mgr-1", new PostingFields("Engineering Manager", "Contoso Invented", "Remote, US", [], [], null, null, null, null,
            null, null, null, RuleFixtures.ManagerText), "remove", PruneRules.Seniority, null, null, "synthetic");
        var model = new FakeScreeningModel(keyOf: EvalFixtures.KeyOf, fallback: r => FakeScreeningModel.Ok(EvalFixtures.KeyOf(r) switch
        {
            "role" => """{"role_family":"backend_fullstack_frontend","writes_code_share":"some","confidence":"high","quote":"You will manage a team of five engineers"}""",
            "screen_a" => RuleFixtures.ManagerAJson(),
            "screen_b" => EvalFixtures.B(),
            "verify:seniority" => RuleFixtures.SeniorityAgrees,
            var k => throw new InvalidOperationException(k),
        }));

        var o = await EvalPipeline.RunAsync(c, model, profile, EvalFixtures.Options(), new SpendCap(1m), null, Ct);

        Assert.Equal(("pruned", "seniority"), (o.Outcome, o.PrunedBy));
    }

    [Fact]
    public async Task Every_rule_that_would_prune_is_listed()
    {
        // syn-04 with a B that also names ExampleCloud: both the language and the cloud rule prune.
        var b = EvalFixtures.B(n =>
        {
            n["languages_required"] = System.Text.Json.Nodes.JsonNode.Parse(System.Text.Json.Nodes.JsonNode.Parse(
                EvalFixtures.FortranB(true, "5 years of Fortran required", "required"))!["languages_required"]!.ToJsonString());
            n["cloud"] = new System.Text.Json.Nodes.JsonObject
            {
                ["value"] = "specific_clouds", ["clouds_named"] = new System.Text.Json.Nodes.JsonArray("ExampleCloud"),
                ["quote"] = "5 years of Fortran required", ["section"] = "required", ["confidence"] = "high",
            };
        });
        var model = EvalFixtures.Model(r => EvalFixtures.KeyOf(r) switch
        {
            "screen_b" => FakeScreeningModel.Ok(b),
            "verify:cloud" => FakeScreeningModel.Ok(EvalFixtures.CloudAnswer("core", false, "5 years of Fortran required")),
            _ => null,
        });

        var o = await RunAsync(Case("syn-04"), model);

        Assert.Equal(("pruned", "language"), (o.Outcome, o.PrunedBy));
        Assert.Equal([PruneRules.Language, PruneRules.Cloud], o.PrunedByAll);
    }

    [Fact]
    public async Task Location_and_salary_are_not_evaluated_in_memory()
    {
        var p = EvalFixtures.Profile();
        var profile = p with { Prune = p.Prune with { Rules = [PruneRules.Language, PruneRules.Cloud, PruneRules.Location, PruneRules.Salary] } };

        var o = await RunAsync(Case("syn-01"), EvalFixtures.Model(), profile);

        Assert.Equal(["role", PruneRules.Language, PruneRules.Cloud], o.Evaluated);
    }

    [Fact]
    public async Task Role_pruned_case_evaluates_only_the_role()
    {
        var o = await RunAsync(Case("syn-03"), EvalFixtures.Model());
        Assert.Equal(["role"], o.Evaluated);
        Assert.Equal(["role"], o.PrunedByAll);
    }

    [Fact]
    public async Task Every_fixture_case_decides_as_expected()
    {
        foreach (var c in EvalCase.Read(EvalFixtures.SampleLines()))
        {
            var o = await RunAsync(c, EvalFixtures.Model());
            Assert.True(EvalFixtures.Expected[c.Id] == (o.Outcome, o.PrunedBy), $"{c.Id}: {o.Outcome} {o.PrunedBy} {o.Reason}");
        }
    }
}
