using System.Text.Json.Nodes;
using JobRadar.Core.Profiles;
using JobRadar.Core.Screening;

namespace JobRadar.Tests.Screening;

/// <summary>
/// A made-up posting with a hard-required language (Fortran) and an active clearance, with the fact and second-check
/// answers that make them prune candidates, for the rules pass and the recheck. Generic values only.
/// </summary>
internal static class RuleFixtures
{
    public const string FortranQuote = "5 years of Fortran required";
    public const string ClearanceQuote = "Active Secret clearance required";

    /// <summary>The posting's description.</summary>
    public const string Text = "Requirements:\n5 years of Fortran required\nActive Secret clearance required\nWe offer snacks.\n";

    public const string LanguageAgrees =
        """{"languages":[{"language":"Fortran","required":true,"alternative_accepted":false,"main_language":"yes","quote":"5 years of Fortran required"}]}""";
    public const string ClearanceAgrees = """{"clearance":"held_required","quote":"Active Secret clearance required"}""";

    /// <summary>Request B with Fortran hard-required and nothing else a rule reads.</summary>
    public static string FortranBJson()
    {
        var node = JsonNode.Parse(FactFixtures.BJson())!;
        node["languages_required"] = new JsonArray(new JsonObject
        {
            ["language"] = "Fortran", ["hard_requirement"] = true, ["is_primary"] = false, ["years_required"] = 5,
            ["equivalent_accepted"] = false, ["section"] = "required", ["quote"] = FortranQuote,
        });
        node["stack_hits"] = new JsonArray();
        node["cloud"]!["clouds_named"] = new JsonArray();
        node["cloud"]!["value"] = "not_mentioned";
        node["cloud"]!["quote"] = null;
        node["iac_years_required"]!["quote"] = null;
        var json = node.ToJsonString();
        Assert.True(ScreenBAnswer.TryParse(json, out _));
        return json;
    }

    /// <summary>Request A with an active clearance required.</summary>
    public static string ClearanceAJson()
    {
        var node = JsonNode.Parse(FactFixtures.AJson())!;
        node["clearance"] = new JsonObject
        {
            ["value"] = "active_required", ["quote"] = ClearanceQuote, ["section"] = "required", ["confidence"] = "high",
        };
        var json = node.ToJsonString();
        Assert.True(ScreenAAnswer.TryParse(json, out _));
        return json;
    }

    /// <summary>The checks of request A's <paramref name="json"/> over <paramref name="evidence"/>.</summary>
    public static string ChecksA(string json, string evidence)
    {
        Assert.True(ScreenAAnswer.TryParse(json, out var a));
        return FactChecks.CheckA(a!, evidence, false).ToJson();
    }

    /// <summary>The checks of request B's <paramref name="json"/> over <paramref name="evidence"/>.</summary>
    public static string ChecksB(string json, string evidence)
    {
        Assert.True(ScreenBAnswer.TryParse(json, out var b));
        return FactChecks.CheckB(b!, evidence, false).ToJson();
    }

    /// <summary>The prune section with the language and clearance rules active, Fortran required.</summary>
    public static PruneSettings Prune(params string[] rules) =>
        new(rules.Length == 0 ? [PruneRules.Language, PruneRules.Clearance] : rules,
            new LanguageLists([new StackItem("Fortran", [])], [], []), [], []);

    /// <summary>The second-check answer that agrees with the rule's candidate in <see cref="Text"/> (or <see cref="ManagerText"/>).</summary>
    public static string Agrees(string rule) => rule switch
    {
        PruneRules.Clearance => ClearanceAgrees,
        PruneRules.Seniority => SeniorityAgrees,
        _ => LanguageAgrees,
    };

    public const string ManagerQuote = "You will manage a team of five engineers";

    /// <summary>A posting whose request A answer makes a people manager (a seniority candidate).</summary>
    public const string ManagerText = "Responsibilities:\nYou will manage a team of five engineers\nWe offer snacks.\n";

    public const string SeniorityAgrees = """{"track":"people_manager","level":"senior","quote":"You will manage a team of five engineers"}""";

    /// <summary>Request A with a people-manager seniority quoted from <see cref="ManagerText"/>.</summary>
    public static string ManagerAJson()
    {
        var node = JsonNode.Parse(FactFixtures.AJson())!;
        node["seniority_fit"] = new JsonObject
        {
            ["value"] = "manager", ["quote"] = ManagerQuote, ["section"] = "responsibilities", ["confidence"] = "high",
        };
        var json = node.ToJsonString();
        Assert.True(ScreenAAnswer.TryParse(json, out _));
        return json;
    }
}
