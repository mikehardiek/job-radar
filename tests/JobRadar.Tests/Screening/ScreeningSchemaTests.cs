using System.Text.Json;
using System.Text.Json.Nodes;
using JobRadar.Core.Screening;
using JobRadar.Screening;

namespace JobRadar.Tests.Screening;

public sealed class ScreeningSchemaTests
{
    [Fact]
    public void Schemas_parse_with_additional_properties_false()
    {
        foreach (var schema in new[] { ScreeningPrompts.FactsASchema, ScreeningPrompts.FactsBSchema })
        {
            using var doc = JsonDocument.Parse(schema);
            Assert.False(doc.RootElement.GetProperty("additionalProperties").GetBoolean());
            Assert.False(doc.RootElement.GetProperty("properties").TryGetProperty("role_kind", out _));
            Assert.DoesNotContain(doc.RootElement.GetProperty("required").EnumerateArray(), e => e.GetString() == "role_kind");
        }
    }

    [Fact]
    public void Schema_b_cloud_values_are_exact()
    {
        var cloud = JsonNode.Parse(ScreeningPrompts.FactsBSchema)!["properties"]!["cloud"]!;
        var values = cloud["properties"]!["value"]!["enum"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray();

        Assert.Equal(["aws_only_required", "specific_clouds", "cloud_agnostic", "not_mentioned", "unknown"], values);
        Assert.Equal("array", cloud["properties"]!["clouds_named"]!["type"]!.GetValue<string>());
        Assert.Contains(cloud["required"]!.AsArray(), n => n!.GetValue<string>() == "clouds_named");
    }

    // The sample answers satisfy their schema (checked here by a small validator for the keywords the schemas use) and parse
    // into the answer records, so a schema change that the records do not follow, or the reverse, fails one of the two.
    [Fact]
    public void Sample_a_answer_satisfies_schema_a_and_parses()
    {
        var errors = Validate(ScreeningPrompts.FactsASchema, FactFixtures.AJson());
        Assert.Empty(errors);
        Assert.True(ScreenAAnswer.TryParse(FactFixtures.AJson(), out var a));
        Assert.NotNull(a);
    }

    [Fact]
    public void Sample_b_answer_satisfies_schema_b_and_parses()
    {
        var errors = Validate(ScreeningPrompts.FactsBSchema, FactFixtures.BJson());
        Assert.Empty(errors);
        Assert.True(ScreenBAnswer.TryParse(FactFixtures.BJson(), out var b));
        Assert.Equal(["AWS", "GCP"], b!.Cloud.CloudsNamed);
    }

    [Fact]
    public void Validator_rejects_a_missing_required_and_an_extra_property()
    {
        var node = JsonNode.Parse(FactFixtures.BJson())!.AsObject();
        node["cloud"]!.AsObject().Remove("clouds_named");
        node["role_kind"] = "x";

        var errors = Validate(ScreeningPrompts.FactsBSchema, node.ToJsonString());

        Assert.Contains(errors, e => e.Contains("clouds_named"));
        Assert.Contains(errors, e => e.Contains("role_kind"));
    }

    private static readonly Dictionary<string, string> RuleSamples = new()
    {
        [PruneRules.Language] = """{"languages":[{"language":"Fortran","required":true,"alternative_accepted":false,"main_language":"yes","quote":"must know Fortran"}]}""",
        [PruneRules.IacYears] = """{"tool":"Tool","years":5,"years_apply_to_tool":"yes","required":true,"quote":"5 years of Tool"}""",
        [PruneRules.Cloud] = """{"clouds_required":["ExampleCloud"],"alternative_accepted":false,"strength":"core","quote":"ExampleCloud required"}""",
        [PruneRules.Clearance] = """{"clearance":"held_required","quote":"active clearance"}""",
        [PruneRules.AgentsProduct] = """{"product_is_agents":true,"product_quote":"agents product","framework_required":true,"frameworks":["Fw"],"framework_quote":"Fw experience"}""",
        [PruneRules.SecurityDomain] = """{"required":"yes","section":"required","quote":"security experience"}""",
        [PruneRules.EnterprisePlatform] = """{"platform":"ExamplePlatform","years":null,"required":false,"quote":"ExamplePlatform plus"}""",
        [PruneRules.Seniority] = """{"track":"ic","level":"mid","quote":"mid level"}""",
        [PruneRules.Travel] = """{"travel":"heavy_required","amount":"50%","quote":"travel 50% of the time"}""",
        [PruneRules.Location] = """{"arrangements":[{"kind":"onsite","places":["Austin, TX"],"country":"US","allowed_states":[],"excluded_states":[],"quote":"On site in Austin"},{"kind":"remote","places":[],"country":null,"allowed_states":["TX"],"excluded_states":[],"quote":"remote in Texas"}]}""",
        [PruneRules.Salary] = """{"ranges":[{"min":95000,"max":115000,"bound":"range","currency":"USD","period":"year","kind":"base","places":["Austin"],"quote":"base pay range"},{"min":null,"max":null,"bound":"range","currency":"USD","period":"unknown","kind":"ote","places":[],"quote":"plus commission"}]}""",
    };

    [Fact]
    public void Every_rule_verify_schema_accepts_its_sample_and_the_sample_parses()
    {
        Assert.Equal(PruneRules.Checked.Count, RuleSamples.Count);
        foreach (var rule in PruneRules.Checked)
        {
            var schema = ScreeningPrompts.RuleVerifySchema(rule);
            Assert.Empty(Validate(schema, RuleSamples[rule]));
            Assert.True(PruneVerifierAnswer.TryParse(rule, RuleSamples[rule], out var answer), rule);
            Assert.NotNull(answer);
        }
    }

    [Fact]
    public void Every_rule_verify_schema_requires_all_properties_and_forbids_extras()
    {
        foreach (var rule in PruneRules.Checked)
        {
            var schema = JsonNode.Parse(ScreeningPrompts.RuleVerifySchema(rule))!;
            Assert.False(schema["additionalProperties"]!.GetValue<bool>());
            var props = schema["properties"]!.AsObject().Select(p => p.Key).Order().ToArray();
            var required = schema["required"]!.AsArray().Select(n => n!.GetValue<string>()).Order().ToArray();
            Assert.Equal(props, required);

            var extra = JsonNode.Parse(RuleSamples[rule])!.AsObject();
            extra["surprise"] = "x";
            Assert.Contains(Validate(ScreeningPrompts.RuleVerifySchema(rule), extra.ToJsonString()), e => e.Contains("surprise"));
        }
    }

    private static List<string> Validate(string schemaJson, string instanceJson)
    {
        var root = JsonNode.Parse(schemaJson)!;
        var errors = new List<string>();
        Check(root, JsonNode.Parse(instanceJson), "$", root, errors);
        return errors;
    }

    private static bool Check(JsonNode schema, JsonNode? value, string path, JsonNode root, List<string> errors)
    {
        if (schema["$ref"] is { } r)
        {
            var target = root;
            foreach (var part in r.GetValue<string>().TrimStart('#', '/').Split('/')) target = target[part]!;
            return Check(target, value, path, root, errors);
        }
        if (schema["anyOf"] is JsonArray any)
        {
            if (any.Any(s => Check(s!, value, path, root, [])))
                return true;
            errors.Add($"{path}: matches no anyOf branch");
            return false;
        }
        var ok = true;
        void Fail(string message) { errors.Add($"{path}: {message}"); ok = false; }
        var type = schema["type"]?.GetValue<string>();
        switch (type)
        {
            case "object" when value is JsonObject o:
                var props = schema["properties"]!.AsObject();
                foreach (var req in schema["required"]!.AsArray())
                    if (!o.ContainsKey(req!.GetValue<string>())) Fail($"missing required property {req}");
                foreach (var (k, v) in o)
                {
                    if (props[k] is { } sub) ok &= Check(sub, v, $"{path}.{k}", root, errors);
                    else if (schema["additionalProperties"] is JsonValue { } ap && !ap.GetValue<bool>()) Fail($"unexpected property {k}");
                }
                break;
            case "array" when value is JsonArray a:
                for (var i = 0; i < a.Count; i++) ok &= Check(schema["items"]!, a[i], $"{path}[{i}]", root, errors);
                break;
            case "string" when value is JsonValue sv && sv.TryGetValue<string>(out _):
            case "boolean" when value is JsonValue bv && bv.TryGetValue<bool>(out _):
            case "null" when value is null:
                break;
            case "number" or "integer" when value is JsonValue nv && nv.TryGetValue<double>(out _):
                break;
            default:
                Fail($"expected {type}");
                return false;
        }
        if (schema["enum"] is JsonArray allowed && !allowed.Any(e => e!.GetValue<string>() == value?.GetValue<string>()))
            Fail("value not in enum");
        return ok;
    }
}
