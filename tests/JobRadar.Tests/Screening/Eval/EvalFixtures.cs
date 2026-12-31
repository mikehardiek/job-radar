using System.Text.Json.Nodes;
using JobRadar.Core.Profiles;
using JobRadar.Core.Screening;
using JobRadar.Data.Entities;
using JobRadar.Screening;

namespace JobRadar.Tests.Screening.Eval;

/// <summary>
/// The synthetic eval sample (<c>Fixtures/eval-sample.jsonl</c>), its profile and a fake model with canned answers for
/// every case. Invented companies and generic technologies only.
/// </summary>
internal static class EvalFixtures
{
    public static readonly string[] InventedCompanies =
    [
        "Contoso Invented", "Fabrikam Invented", "Northwind Invented", "Tailspin Invented", "Litware Invented", "Adatum Invented",
        "Wingtip Invented", "Proseware Invented",
    ];

    public static string SamplePath() => Path.Combine(AppContext.BaseDirectory, "Fixtures", "eval-sample.jsonl");

    public static string[] SampleLines() => File.ReadAllLines(SamplePath());

    /// <summary>The fixture profile with the language rule (Fortran required, enforcing) and the cloud rule (ExampleCloud, shadow) active.</summary>
    public static Profile Profile() => TestProfiles.LoadFixture() with
    {
        Prune = new PruneSettings([PruneRules.Language, PruneRules.Cloud], new LanguageLists([new StackItem("Fortran", [])], [], []),
            [new StackItem("ExampleCloud", [])], []),
        Rules = new RuleSwitches(new HashSet<string>([PruneRules.Language], StringComparer.Ordinal)),
    };

    public static ScreeningOptions Options() => new() { Concurrency = 1, MaxAttempts = 2, TransportRetries = 0 };

    private static string Role(string family, string quote) =>
        new JsonObject { ["role_family"] = family, ["writes_code_share"] = family == "sales_or_presales" ? "little" : "most", ["confidence"] = "high", ["quote"] = quote }.ToJsonString();

    /// <summary>Request A with no fact a rule or flag reads.</summary>
    public static string NeutralA()
    {
        var n = JsonNode.Parse(FactFixtures.AJson())!;
        n["employer_type"] = Neutral("direct");
        n["contract_or_w2"] = Neutral("no");
        n["seniority_fit"] = Neutral("ic_senior");
        n["travel_heavy"] = Neutral("no");
        n["clearance"] = Neutral("none");
        n["salary"] = new JsonArray();
        n["location_options"] = new JsonArray();
        return n.ToJsonString();
    }

    private static JsonObject Neutral(string value) => new() { ["value"] = value, ["quote"] = null, ["section"] = "other", ["confidence"] = "high" };

    /// <summary>Request B with nothing a rule reads, then <paramref name="edit"/> applied.</summary>
    public static string B(Action<JsonNode>? edit = null)
    {
        var n = JsonNode.Parse(FactFixtures.BJson())!;
        n["languages_required"] = new JsonArray();
        n["stack_hits"] = new JsonArray();
        n["cloud"] = new JsonObject
        {
            ["value"] = "not_mentioned", ["clouds_named"] = new JsonArray(), ["quote"] = null, ["section"] = "other", ["confidence"] = "high",
        };
        n["iac_years_required"]!["value"] = "not_mentioned";
        n["iac_years_required"]!["quote"] = null;
        n["staff_scope"] = Neutral("none");
        n["mostly_mentoring"] = Neutral("no");
        n["devrel"] = Neutral("no");
        edit?.Invoke(n);
        var json = n.ToJsonString();
        Assert.True(ScreenBAnswer.TryParse(json, out _), json);
        return json;
    }

    public static string FortranB(bool hard, string quote, string section) => B(n => n["languages_required"] = new JsonArray(new JsonObject
    {
        ["language"] = "Fortran", ["hard_requirement"] = hard, ["is_primary"] = false, ["years_required"] = 5,
        ["equivalent_accepted"] = false, ["section"] = section, ["quote"] = quote,
    }));

    public static string CloudB(string quote) => B(n => n["cloud"] = new JsonObject
    {
        ["value"] = "specific_clouds", ["clouds_named"] = new JsonArray("ExampleCloud"), ["quote"] = quote, ["section"] = "required",
        ["confidence"] = "high",
    });

    public static string LanguageAnswer(bool alternative, string quote) =>
        new JsonObject
        {
            ["languages"] = new JsonArray(new JsonObject
            {
                ["language"] = "Fortran", ["required"] = true, ["alternative_accepted"] = alternative, ["main_language"] = "yes", ["quote"] = quote,
            }),
        }.ToJsonString();

    public static string CloudAnswer(string strength, bool alternative, string quote) =>
        new JsonObject
        {
            ["clouds_required"] = new JsonArray("ExampleCloud"), ["alternative_accepted"] = alternative, ["strength"] = strength, ["quote"] = quote,
        }.ToJsonString();

    /// <summary>Each fixture case's canned answers: role, second check (role), A, B, and a rule second check per rule.</summary>
    private static readonly Dictionary<string, Dictionary<string, string>> Answers = new()
    {
        ["syn-01"] = new() { ["role"] = Role("backend_fullstack_frontend", "You will build services in Python"), ["screen_a"] = NeutralA(), ["screen_b"] = B() },
        ["syn-02"] = new() { ["role"] = Role("backend_fullstack_frontend", "You will run the deploy platform"), ["screen_a"] = NeutralA(), ["screen_b"] = B() },
        ["syn-03"] = new()
        {
            ["role"] = Role("sales_or_presales", "You will own the sales pipeline"),
            ["verify"] = """{"mostly_writes_code":"no","quote":"partner with account executives on renewals"}""",
        },
        ["syn-04"] = new()
        {
            ["role"] = Role("backend_fullstack_frontend", "5 years of Fortran required"), ["screen_a"] = NeutralA(),
            ["screen_b"] = FortranB(true, "5 years of Fortran required", "required"),
            ["verify:language"] = LanguageAnswer(false, "5 years of Fortran required"),
        },
        ["syn-05"] = new()
        {
            ["role"] = Role("backend_fullstack_frontend", "Fortran or COBOL required"), ["screen_a"] = NeutralA(),
            ["screen_b"] = FortranB(true, "Fortran or COBOL required", "required"),
            ["verify:language"] = LanguageAnswer(true, "Fortran or COBOL required"),
        },
        ["syn-06"] = new()
        {
            ["role"] = Role("backend_fullstack_frontend", "Deep hands-on ExampleCloud expertise required"), ["screen_a"] = NeutralA(),
            ["screen_b"] = CloudB("Deep hands-on ExampleCloud expertise required"),
            ["verify:cloud"] = CloudAnswer("core", false, "Deep hands-on ExampleCloud expertise required"),
        },
        ["syn-07"] = new()
        {
            ["role"] = Role("backend_fullstack_frontend", "Experience with a major cloud such as ExampleCloud"), ["screen_a"] = NeutralA(),
            ["screen_b"] = CloudB("Experience with a major cloud such as ExampleCloud"),
            ["verify:cloud"] = CloudAnswer("working", true, "Experience with a major cloud such as ExampleCloud"),
        },
        ["syn-08"] = new()
        {
            ["role"] = Role("backend_fullstack_frontend", "5 years of Fortran"), ["screen_a"] = NeutralA(),
            ["screen_b"] = FortranB(true, "5 years of Fortran", "preferred"),
            ["verify:language"] = LanguageAnswer(true, "5 years of Fortran"),
        },
    };

    /// <summary>The expected outcome and pruning rule of each fixture case under <see cref="Profile"/>.</summary>
    public static readonly Dictionary<string, (string Outcome, string? PrunedBy)> Expected = new()
    {
        ["syn-01"] = ("kept", null), ["syn-02"] = ("kept", null), ["syn-03"] = ("pruned", "role"), ["syn-04"] = ("pruned", "language"),
        ["syn-05"] = ("kept", null), ["syn-06"] = ("pruned", "cloud"), ["syn-07"] = ("kept", null), ["syn-08"] = ("kept", null),
    };

    /// <summary>The case id named by the posting's <c>Case syn-NN.</c> line.</summary>
    public static string CaseOf(ModelRequest r)
    {
        var i = r.UserContent.IndexOf("Case syn-", StringComparison.Ordinal);
        Assert.True(i >= 0, "request without a case marker");
        return r.UserContent.Substring(i + 5, 6);
    }

    /// <summary>The answer key of a request: its kind, or <c>verify:&lt;rule&gt;</c> for a prune rule's second check.</summary>
    public static string KeyOf(ModelRequest r)
    {
        if (r.Kind != ScreeningKinds.Verify) return r.Kind;
        foreach (var rule in PruneRules.Checked)
        {
            if (r.SystemPrompt == ScreeningPrompts.RuleVerify(rule)) return "verify:" + rule;
        }
        return "verify";
    }

    /// <summary>A fake model that answers every fixture case from <see cref="Answers"/>.</summary>
    public static FakeScreeningModel Model(Func<ModelRequest, ModelResult?>? first = null) => new(fallback: r =>
    {
        if (first?.Invoke(r) is { } given) return given;
        var answers = Answers[CaseOf(r)];
        return answers.TryGetValue(KeyOf(r), out var text)
            ? FakeScreeningModel.Ok(text)
            : throw new InvalidOperationException($"no canned {KeyOf(r)} answer for {CaseOf(r)}");
    });
}
