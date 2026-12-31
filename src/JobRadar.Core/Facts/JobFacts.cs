using System.Text.Json;
using System.Text.Json.Serialization;
using JobRadar.Core.Pay;

namespace JobRadar.Core.Facts;

public enum PayKind { Base, Ote, Level, NotBase }

/// <summary>
/// One pay range or figure read from a description. A single figure has <see cref="Min"/> equal to <see cref="Max"/> and
/// says in <see cref="Bound"/> whether it is the pay (<c>Exact</c>), a minimum ("starting at") or a maximum ("up to").
/// </summary>
public sealed record PayRange(
    double Min, double Max, string Currency, string Period, IReadOnlyList<string> Places,
    bool CatchAll, bool PlacesAreExamples, PayKind Kind, string Label)
{
    public PayBound Bound { get; init; } = PayBound.Range;
}

/// <summary>A pay extra a description mentions near its pay: <see cref="Type"/> as in <see cref="PayExtra"/>, with a percent when stated.</summary>
public sealed record PayMention(string Type, double? Percent);

public enum FactsSource { Text, Agent }

/// <summary>Where a remote role may be worked from. Codes are sorted and distinct; <see cref="Evidence"/> is at most 200 characters.</summary>
public sealed record RemoteScope(bool AnyUs, IReadOnlyList<string> AllowedStates, IReadOnlyList<string> ExcludedStates, string Evidence);

public sealed record JobFacts(int Version, FactsSource Source, IReadOnlyList<PayRange> Pay, RemoteScope? Remote)
{
    /// <summary>3: single figures, monthly / weekly / daily periods, place hygiene and pay extras (backfill with <c>facts backfill</c>).</summary>
    public const int CurrentVersion = 3;

    /// <summary>The bonus, commission and equity mentions found beside the pay ranges; empty for none (and for facts written before version 3).</summary>
    public IReadOnlyList<PayMention> Extras { get; init; } = [];

    private static readonly JsonSerializerOptions Options = BuildOptions();

    /// <summary>camelCase JSON with enums as their names.</summary>
    public string ToJson() => JsonSerializer.Serialize(this, Options);

    /// <summary>The facts in <paramref name="json"/>; null when it is null, empty, malformed or incomplete.</summary>
    public static JobFacts? FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            var f = JsonSerializer.Deserialize<JobFacts>(json, Options);
            return f is not null && IsComplete(f) ? f : null;
        }
        catch (JsonException)
        {
            return null;
        }
        catch (NotSupportedException)
        {
            return null;
        }
    }

    // Deserialization leaves missing members null even where the record says they are not.
    private static bool IsComplete(JobFacts f)
    {
        if (f.Pay is null) return false;
        if (f.Extras is null || f.Extras.Any(x => x is null || x.Type is null)) return false;
        foreach (var p in f.Pay)
        {
            if (p is null || p.Currency is null || p.Period is null || p.Label is null || p.Places is null) return false;
            if (p.Places.Any(x => x is null)) return false;
        }
        if (f.Remote is { } r
            && (r.AllowedStates is null || r.ExcludedStates is null || r.Evidence is null
                || r.AllowedStates.Any(x => x is null) || r.ExcludedStates.Any(x => x is null)))
            return false;
        return true;
    }

    private static JsonSerializerOptions BuildOptions()
    {
        var o = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = false,
        };
        o.Converters.Add(new JsonStringEnumConverter(namingPolicy: null, allowIntegerValues: false));
        return o;
    }
}
