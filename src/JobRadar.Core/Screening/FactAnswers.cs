using System.Text.Json;

namespace JobRadar.Core.Screening;

/// <summary>One fact: its value, the posting quote that supports it (null when there is none), the section and confidence.</summary>
public sealed record Fact(string Value, string? Quote, string Section, string Confidence);

public sealed record LocationOption(
    string Kind,
    IReadOnlyList<string> Places,
    string? Country,
    IReadOnlyList<string> AllowedStates,
    IReadOnlyList<string> ExcludedStates,
    string? Quote);

public sealed record SalaryFact(
    double? Min,
    double? Max,
    string Currency,
    string Period,
    string Kind,
    IReadOnlyList<string> Places,
    string? Quote)
{
    /// <summary>
    /// <c>range</c>, <c>exact</c>, <c>minimum</c> ("starting at") or <c>maximum</c> ("up to"), as the model read it (prompt
    /// v2); null on answers written before it existed, which infer it from the figures.
    /// </summary>
    public string? Bound { get; init; }
}

/// <summary>
/// Pay beyond base the posting mentions (request A v2): <see cref="Type"/> is <c>annual_bonus</c>, <c>signing_bonus</c>,
/// <c>commission</c> or <c>equity</c>; percent and amount as stated, else null.
/// </summary>
public sealed record CompensationExtra(string Type, double? Percent, double? Amount, string? Quote);

/// <summary>The answer to request A (the facts read from the whole posting, without the stack list).</summary>
public sealed record ScreenAAnswer(
    IReadOnlyList<LocationOption> LocationOptions,
    IReadOnlyList<SalaryFact> Salary,
    Fact Clearance,
    Fact EmployerType,
    Fact ContractOrW2,
    Fact SeniorityFit,
    Fact OteNotBase,
    Fact TravelHeavy)
{
    /// <summary>The pay extras the model read (prompt v2; empty on answers written before it existed).</summary>
    public IReadOnlyList<CompensationExtra> CompensationExtras { get; init; } = [];

    private static readonly string[] LocationKinds = ["remote", "hybrid", "onsite", "unknown"];
    private static readonly string[] Periods = ["year", "hour", "week", "month", "unknown"];
    private static readonly string[] Bounds = ["range", "exact", "minimum", "maximum"];
    private static readonly string[] ExtraTypes = ["annual_bonus", "signing_bonus", "commission", "equity"];
    private static readonly string[] SalaryKinds = ["base", "ote", "level", "not_base", "unknown"];
    private static readonly string[] ClearanceValues = ["active_required", "obtainable_sponsored", "none", "unknown"];
    private static readonly string[] EmployerValues =
        ["direct", "agency_named_client", "agency_unnamed_client", "reposting_account", "unknown"];
    private static readonly string[] SeniorityValues = ["ic_senior", "staff_plus", "junior", "manager", "unknown"];

    public static bool TryParse(string json, out ScreenAAnswer? answer) =>
        FactJson.TryParse(json, e => new ScreenAAnswer(
            FactJson.List(e, "location_options", ReadLocationOption),
            FactJson.List(e, "salary", ReadSalaryFact),
            FactJson.Fact(e, "clearance", ClearanceValues),
            FactJson.Fact(e, "employer_type", EmployerValues),
            FactJson.Fact(e, "contract_or_w2", FactJson.YesNo),
            FactJson.Fact(e, "seniority_fit", SeniorityValues),
            FactJson.Fact(e, "ote_not_base", FactJson.YesNo),
            FactJson.Fact(e, "travel_heavy", FactJson.YesNo))
        {
            CompensationExtras = FactJson.OptionalList(e, "compensation_extras", ReadExtra),
        }, out answer);

    private static CompensationExtra ReadExtra(JsonElement o) => new(
        FactJson.Enum(o, "type", ExtraTypes),
        FactJson.NullableNumber(o, "percent"),
        FactJson.NullableNumber(o, "amount"),
        FactJson.NullableStr(o, "quote"));

    /// <summary>One work arrangement item (request A's <c>location_options</c>, a location second check's <c>arrangements</c>).</summary>
    internal static LocationOption ReadLocationOption(JsonElement o) => new(
        FactJson.Enum(o, "kind", LocationKinds),
        FactJson.Strings(o, "places"),
        FactJson.NullableStr(o, "country"),
        FactJson.Strings(o, "allowed_states"),
        FactJson.Strings(o, "excluded_states"),
        FactJson.NullableStr(o, "quote"));

    /// <summary>One pay range item (request A's <c>salary</c>, a salary second check's <c>ranges</c>).</summary>
    internal static SalaryFact ReadSalaryFact(JsonElement o) => new(
        FactJson.NullableNumber(o, "min"),
        FactJson.NullableNumber(o, "max"),
        FactJson.Str(o, "currency"),
        FactJson.Enum(o, "period", Periods),
        FactJson.Enum(o, "kind", SalaryKinds),
        FactJson.Strings(o, "places"),
        FactJson.NullableStr(o, "quote"))
    {
        Bound = FactJson.OptionalEnum(o, "bound", Bounds),
    };
}

public sealed record LanguageRequirement(
    string Language,
    bool HardRequirement,
    bool IsPrimary,
    int? YearsRequired,
    bool EquivalentAccepted,
    string Section,
    string? Quote);

public sealed record IacFact(string Value, IReadOnlyList<string> Tools, int? Years, string? Quote, string Section, string Confidence);

public sealed record CloudFact(string Value, IReadOnlyList<string> CloudsNamed, string? Quote, string Section, string Confidence);

public sealed record AgentFact(string Value, IReadOnlyList<string> FrameworksNamed, string? Quote, string Section, string Confidence);

public sealed record PlatformYears(string Platform, int? Years, bool Required, string Section, string? Quote);

/// <summary>One stack item the model found in the posting, as named in the stack list it was given.</summary>
public sealed record StackHitAnswer(string Item, string Section, string Quote);

/// <summary>The answer to request B (the facts that need the stack list).</summary>
public sealed record ScreenBAnswer(
    IReadOnlyList<LanguageRequirement> LanguagesRequired,
    IacFact IacYearsRequired,
    CloudFact Cloud,
    AgentFact AgentRequirement,
    Fact AgentsAreProduct,
    Fact SecurityDomainRequired,
    IReadOnlyList<PlatformYears> EnterprisePlatformYearsRequired,
    Fact StaffScope,
    Fact MostlyMentoring,
    Fact Devrel,
    IReadOnlyList<StackHitAnswer> StackHits,
    Fact DeepDistributedSystemsRequired,
    Fact SelfDisqualifier)
{
    private static readonly string[] IacValues =
        ["years_required", "years_preferred", "mentioned_no_years", "not_mentioned", "unknown"];
    private static readonly string[] CloudValues =
        ["aws_only_required", "specific_clouds", "cloud_agnostic", "not_mentioned", "unknown"];
    private static readonly string[] AgentValues = ["required", "exposure", "none", "unknown"];
    private static readonly string[] ScopeValues = ["none", "some_cross_team", "org_wide_direction", "unknown"];

    public static bool TryParse(string json, out ScreenBAnswer? answer) =>
        FactJson.TryParse(json, e =>
        {
            var iac = FactJson.Obj(e, "iac_years_required");
            var cloud = FactJson.Obj(e, "cloud");
            var agent = FactJson.Obj(e, "agent_requirement");
            return new ScreenBAnswer(
                FactJson.List(e, "languages_required", o => new LanguageRequirement(
                    FactJson.Str(o, "language"),
                    FactJson.Bool(o, "hard_requirement"),
                    FactJson.Bool(o, "is_primary"),
                    FactJson.NullableInt(o, "years_required"),
                    FactJson.Bool(o, "equivalent_accepted"),
                    FactJson.Enum(o, "section", FactJson.Sections),
                    FactJson.NullableStr(o, "quote"))),
                new IacFact(
                    FactJson.Enum(iac, "value", IacValues),
                    FactJson.Strings(iac, "tools"),
                    FactJson.NullableInt(iac, "years"),
                    FactJson.NullableStr(iac, "quote"),
                    FactJson.Enum(iac, "section", FactJson.Sections),
                    FactJson.Enum(iac, "confidence", FactJson.Confidences)),
                new CloudFact(
                    FactJson.Enum(cloud, "value", CloudValues),
                    FactJson.Strings(cloud, "clouds_named"),
                    FactJson.NullableStr(cloud, "quote"),
                    FactJson.Enum(cloud, "section", FactJson.Sections),
                    FactJson.Enum(cloud, "confidence", FactJson.Confidences)),
                new AgentFact(
                    FactJson.Enum(agent, "value", AgentValues),
                    FactJson.Strings(agent, "frameworks_named"),
                    FactJson.NullableStr(agent, "quote"),
                    FactJson.Enum(agent, "section", FactJson.Sections),
                    FactJson.Enum(agent, "confidence", FactJson.Confidences)),
                FactJson.Fact(e, "agents_are_product", FactJson.YesNo),
                FactJson.Fact(e, "security_domain_required", FactJson.YesNo),
                FactJson.List(e, "enterprise_platform_years_required", o => new PlatformYears(
                    FactJson.Str(o, "platform"),
                    FactJson.NullableInt(o, "years"),
                    FactJson.Bool(o, "required"),
                    FactJson.Enum(o, "section", FactJson.Sections),
                    FactJson.NullableStr(o, "quote"))),
                FactJson.Fact(e, "staff_scope", ScopeValues),
                FactJson.Fact(e, "mostly_mentoring", FactJson.YesNo),
                FactJson.Fact(e, "devrel", FactJson.YesNo),
                FactJson.List(e, "stack_hits", o => new StackHitAnswer(
                    FactJson.Str(o, "item"),
                    FactJson.Enum(o, "section", FactJson.Sections),
                    FactJson.Str(o, "quote"))),
                FactJson.Fact(e, "deep_distributed_systems_required", FactJson.YesNo),
                FactJson.Fact(e, "self_disqualifier", FactJson.YesNo));
        }, out answer);
}

/// <summary>Strict readers for the fact answers: any missing field, wrong type or unknown enum value rejects the answer.</summary>
internal static class FactJson
{
    public static readonly string[] Sections = ["required", "preferred", "responsibilities", "company_blurb", "benefits", "other"];
    public static readonly string[] Confidences = ["high", "medium", "low"];
    public static readonly string[] YesNo = ["yes", "no", "unknown"];

    private sealed class Invalid : Exception;

    public static bool TryParse<T>(string json, Func<JsonElement, T> read, out T? answer) where T : class
    {
        answer = null;
        if (!AnswerJson.TryObject(json, out var doc)) return false;
        using (doc)
        {
            try
            {
                answer = read(doc.RootElement);
                return true;
            }
            catch (Invalid)
            {
                return false;
            }
        }
    }

    private static JsonElement Get(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) ? v : throw new Invalid();

    public static JsonElement Obj(JsonElement e, string name)
    {
        var v = Get(e, name);
        return v.ValueKind == JsonValueKind.Object ? v : throw new Invalid();
    }

    public static string Str(JsonElement e, string name)
    {
        var v = Get(e, name);
        return v.ValueKind == JsonValueKind.String ? v.GetString()! : throw new Invalid();
    }

    public static string? NullableStr(JsonElement e, string name)
    {
        var v = Get(e, name);
        return v.ValueKind == JsonValueKind.Null ? null : v.ValueKind == JsonValueKind.String ? v.GetString() : throw new Invalid();
    }

    public static string Enum(JsonElement e, string name, string[] allowed)
    {
        var s = Str(e, name);
        return allowed.Contains(s, StringComparer.Ordinal) ? s : throw new Invalid();
    }

    public static bool Bool(JsonElement e, string name)
    {
        var v = Get(e, name);
        return v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : throw new Invalid();
    }

    public static int? NullableInt(JsonElement e, string name)
    {
        var v = Get(e, name);
        if (v.ValueKind == JsonValueKind.Null) return null;
        return v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : throw new Invalid();
    }

    public static double? NullableNumber(JsonElement e, string name)
    {
        var v = Get(e, name);
        if (v.ValueKind == JsonValueKind.Null) return null;
        return v.ValueKind == JsonValueKind.Number ? v.GetDouble() : throw new Invalid();
    }

    public static IReadOnlyList<string> Strings(JsonElement e, string name) =>
        List(e, name, x => x.ValueKind == JsonValueKind.String ? x.GetString()! : throw new Invalid(), objects: false);

    public static IReadOnlyList<T> List<T>(JsonElement e, string name, Func<JsonElement, T> read) => List(e, name, read, objects: true);

    /// <summary>A list of objects that answers of an older prompt lack: empty when the member is missing.</summary>
    public static IReadOnlyList<T> OptionalList<T>(JsonElement e, string name, Func<JsonElement, T> read) =>
        e.TryGetProperty(name, out _) ? List(e, name, read, objects: true) : [];

    /// <summary>An enum value that answers of an older prompt lack: null when the member is missing.</summary>
    public static string? OptionalEnum(JsonElement e, string name, string[] allowed) =>
        e.TryGetProperty(name, out _) ? Enum(e, name, allowed) : null;

    private static IReadOnlyList<T> List<T>(JsonElement e, string name, Func<JsonElement, T> read, bool objects)
    {
        var v = Get(e, name);
        if (v.ValueKind != JsonValueKind.Array) throw new Invalid();
        var list = new List<T>();
        foreach (var item in v.EnumerateArray())
        {
            if (objects && item.ValueKind != JsonValueKind.Object) throw new Invalid();
            list.Add(read(item));
        }
        return list;
    }

    public static Fact Fact(JsonElement e, string name, string[] values)
    {
        var o = Obj(e, name);
        return new Fact(Enum(o, "value", values), NullableStr(o, "quote"), Enum(o, "section", Sections), Enum(o, "confidence", Confidences));
    }
}
