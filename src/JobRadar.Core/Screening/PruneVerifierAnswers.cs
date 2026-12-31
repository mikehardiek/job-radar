using System.Text.Json;

namespace JobRadar.Core.Screening;

/// <summary>The blind second-check answer of one prune rule. Parsed strictly: a missing field or unknown value is unreadable.</summary>
public abstract record PruneVerifierAnswer
{
    /// <summary>Parses the stored answer text of <paramref name="rule"/>; false for an unknown rule or an unreadable answer.</summary>
    public static bool TryParse(string rule, string json, out PruneVerifierAnswer? answer)
    {
        answer = null;
        if (json is null) return false;
        // The location and salary answers reuse request A's item shapes.
        if (rule == PruneRules.Location)
        {
            var ok = FactJson.TryParse(json, e => new LocationVerifierAnswer(FactJson.List(e, "arrangements", ScreenAAnswer.ReadLocationOption)), out var l);
            answer = ok ? l : null;
            return answer is not null;
        }
        if (rule == PruneRules.Salary)
        {
            var ok = FactJson.TryParse(json, e => new SalaryVerifierAnswer(FactJson.List(e, "ranges", ScreenAAnswer.ReadSalaryFact)), out var s);
            answer = ok ? s : null;
            return answer is not null;
        }
        if (!AnswerJson.TryObject(json, out var doc)) return false;
        using (doc)
        {
            answer = rule switch
            {
                PruneRules.Language => LanguageVerifierAnswer.Read(doc.RootElement),
                PruneRules.IacYears => IacVerifierAnswer.Read(doc.RootElement),
                PruneRules.Cloud => CloudVerifierAnswer.Read(doc.RootElement),
                PruneRules.Clearance => ClearanceVerifierAnswer.Read(doc.RootElement),
                PruneRules.AgentsProduct => AgentsVerifierAnswer.Read(doc.RootElement),
                PruneRules.SecurityDomain => SecurityVerifierAnswer.Read(doc.RootElement),
                PruneRules.EnterprisePlatform => PlatformVerifierAnswer.Read(doc.RootElement),
                PruneRules.Seniority => SeniorityVerifierAnswer.Read(doc.RootElement),
                PruneRules.Travel => TravelVerifierAnswer.Read(doc.RootElement),
                _ => null,
            };
        }
        return answer is not null;
    }

    internal static readonly string[] Tri = ["yes", "no", "unclear"];

    internal static string? Enum(JsonElement e, string name, string[] allowed)
    {
        var v = AnswerJson.Str(e, name);
        return v is not null && allowed.Contains(v) ? v : null;
    }

    internal static bool? Bool(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v)) return null;
        return v.ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => null };
    }

    /// <summary>A required integer-or-null field: <paramref name="ok"/> is false when the key is missing or is another type.</summary>
    internal static int? NullableInt(JsonElement e, string name, out bool ok)
    {
        ok = false;
        if (!e.TryGetProperty(name, out var v)) return null;
        if (v.ValueKind == JsonValueKind.Null) { ok = true; return null; }
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n)) { ok = true; return n; }
        return null;
    }

    internal static List<string>? Strings(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.Array) return null;
        var list = new List<string>();
        foreach (var x in v.EnumerateArray())
        {
            if (x.ValueKind != JsonValueKind.String) return null;
            list.Add(x.GetString()!);
        }
        return list;
    }
}

public sealed record LanguageVerifierItem(string Language, bool Required, bool AlternativeAccepted, string MainLanguage, string Quote);

public sealed record LanguageVerifierAnswer(IReadOnlyList<LanguageVerifierItem> Languages) : PruneVerifierAnswer
{
    internal static LanguageVerifierAnswer? Read(JsonElement e)
    {
        if (!e.TryGetProperty("languages", out var arr) || arr.ValueKind != JsonValueKind.Array) return null;
        var items = new List<LanguageVerifierItem>();
        foreach (var x in arr.EnumerateArray())
        {
            if (x.ValueKind != JsonValueKind.Object) return null;
            var language = AnswerJson.Str(x, "language");
            var required = Bool(x, "required");
            var alt = Bool(x, "alternative_accepted");
            var main = Enum(x, "main_language", Tri);
            var quote = AnswerJson.Str(x, "quote");
            if (language is null || required is null || alt is null || main is null || quote is null) return null;
            items.Add(new LanguageVerifierItem(language, required.Value, alt.Value, main, quote));
        }
        return new LanguageVerifierAnswer(items);
    }
}

public sealed record IacVerifierAnswer(string Tool, int? Years, string YearsApplyToTool, bool Required, string Quote) : PruneVerifierAnswer
{
    internal static IacVerifierAnswer? Read(JsonElement e)
    {
        var tool = AnswerJson.Str(e, "tool");
        var years = NullableInt(e, "years", out var yearsOk);
        var apply = Enum(e, "years_apply_to_tool", Tri);
        var required = Bool(e, "required");
        var quote = AnswerJson.Str(e, "quote");
        if (tool is null || !yearsOk || apply is null || required is null || quote is null) return null;
        return new IacVerifierAnswer(tool, years, apply, required.Value, quote);
    }
}

public sealed record CloudVerifierAnswer(IReadOnlyList<string> CloudsRequired, bool AlternativeAccepted, string Strength, string Quote) : PruneVerifierAnswer
{
    /// <summary>The cloud is central to the job and deep hands-on expertise is demanded; the only strength that can agree.</summary>
    public const string Core = "core";
    public const string Working = "working";
    public const string Basic = "basic";
    public const string Unclear = "unclear";

    private static readonly string[] Strengths = [Core, Working, Basic, Unclear];

    internal static CloudVerifierAnswer? Read(JsonElement e)
    {
        var clouds = Strings(e, "clouds_required");
        var alt = Bool(e, "alternative_accepted");
        var strength = Enum(e, "strength", Strengths);
        var quote = AnswerJson.Str(e, "quote");
        if (clouds is null || alt is null || strength is null || quote is null) return null;
        return new CloudVerifierAnswer(clouds, alt.Value, strength, quote);
    }
}

public sealed record ClearanceVerifierAnswer(string Clearance, string Quote) : PruneVerifierAnswer
{
    public const string HeldRequired = "held_required";
    public const string Obtainable = "obtainable";
    public const string None = "none";

    internal static ClearanceVerifierAnswer? Read(JsonElement e)
    {
        var c = Enum(e, "clearance", [HeldRequired, Obtainable, None, "unclear"]);
        var quote = AnswerJson.Str(e, "quote");
        return c is null || quote is null ? null : new ClearanceVerifierAnswer(c, quote);
    }
}

public sealed record AgentsVerifierAnswer(
    bool ProductIsAgents, string ProductQuote, bool FrameworkRequired, IReadOnlyList<string> Frameworks, string FrameworkQuote) : PruneVerifierAnswer
{
    internal static AgentsVerifierAnswer? Read(JsonElement e)
    {
        var product = Bool(e, "product_is_agents");
        var productQuote = AnswerJson.Str(e, "product_quote");
        var required = Bool(e, "framework_required");
        var frameworks = Strings(e, "frameworks");
        var frameworkQuote = AnswerJson.Str(e, "framework_quote");
        if (product is null || productQuote is null || required is null || frameworks is null || frameworkQuote is null) return null;
        return new AgentsVerifierAnswer(product.Value, productQuote, required.Value, frameworks, frameworkQuote);
    }
}

public sealed record SecurityVerifierAnswer(string Required, string Section, string Quote) : PruneVerifierAnswer
{
    internal static SecurityVerifierAnswer? Read(JsonElement e)
    {
        var required = Enum(e, "required", ["yes", "no", "unsure"]);
        var section = Enum(e, "section", ["required", "preferred", "other"]);
        var quote = AnswerJson.Str(e, "quote");
        return required is null || section is null || quote is null ? null : new SecurityVerifierAnswer(required, section, quote);
    }
}

public sealed record PlatformVerifierAnswer(string Platform, int? Years, bool Required, string Quote) : PruneVerifierAnswer
{
    internal static PlatformVerifierAnswer? Read(JsonElement e)
    {
        var platform = AnswerJson.Str(e, "platform");
        var years = NullableInt(e, "years", out var yearsOk);
        var required = Bool(e, "required");
        var quote = AnswerJson.Str(e, "quote");
        if (platform is null || !yearsOk || required is null || quote is null) return null;
        return new PlatformVerifierAnswer(platform, years, required.Value, quote);
    }
}

/// <summary>The location second check: every work arrangement the posting allows, in request A's item shape.</summary>
public sealed record LocationVerifierAnswer(IReadOnlyList<LocationOption> Arrangements) : PruneVerifierAnswer;

/// <summary>The salary second check: every pay range the posting lists, in request A's item shape.</summary>
public sealed record SalaryVerifierAnswer(IReadOnlyList<SalaryFact> Ranges) : PruneVerifierAnswer;

public sealed record SeniorityVerifierAnswer(string Track, string Level, string Quote) : PruneVerifierAnswer
{
    public const string PeopleManager = "people_manager";
    public const string EntryJunior = "entry_junior";

    internal static SeniorityVerifierAnswer? Read(JsonElement e)
    {
        var track = Enum(e, "track", ["ic", "coding_lead", PeopleManager, "unclear"]);
        var level = Enum(e, "level", [EntryJunior, "mid", "senior", "staff_plus", "unclear"]);
        var quote = AnswerJson.Str(e, "quote");
        return track is null || level is null || quote is null ? null : new SeniorityVerifierAnswer(track, level, quote);
    }
}

/// <summary>
/// The travel second check: <see cref="Travel"/> is <see cref="HeavyRequired"/> for required travel of roughly a quarter of
/// the time or more (or regular overnight trips), else light, optional, none or unclear; <see cref="Amount"/> is how much
/// travel the posting states, empty when it states none.
/// </summary>
public sealed record TravelVerifierAnswer(string Travel, string Amount, string Quote) : PruneVerifierAnswer
{
    public const string HeavyRequired = "heavy_required";
    public const string Light = "light";
    public const string Optional = "optional";
    public const string None = "none";

    internal static TravelVerifierAnswer? Read(JsonElement e)
    {
        var travel = Enum(e, "travel", [HeavyRequired, Light, Optional, None, "unclear"]);
        var amount = AnswerJson.Str(e, "amount");
        var quote = AnswerJson.Str(e, "quote");
        return travel is null || amount is null || quote is null ? null : new TravelVerifierAnswer(travel, amount, quote);
    }
}
