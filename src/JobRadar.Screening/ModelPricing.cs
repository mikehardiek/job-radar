namespace JobRadar.Screening;

/// <summary>Prices in US dollars per million tokens for one model (the cache write price is for the 1-hour cache).</summary>
public sealed record ModelPrices(decimal InputPerMillion, decimal OutputPerMillion, decimal CacheWritePerMillion, decimal CacheReadPerMillion);

/// <summary>The price table keyed by model id, and cost estimates. A model without an entry is never called.</summary>
public static class ModelPricing
{
    private static readonly Dictionary<string, ModelPrices> Table = new(StringComparer.Ordinal)
    {
        ["claude-haiku-5-5"] = new(0.10m, 0.50m, 0.20m, 0.01m),
    };

    /// <summary>The prices of <paramref name="modelId"/> (ordinal match), or false when the model is not priced.</summary>
    public static bool TryGet(string modelId, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out ModelPrices? prices)
        => Table.TryGetValue(modelId ?? "", out prices);

    public static string UnpricedMessage(string modelId)
        => $"No prices for model '{modelId}'; screening runs only with a priced model.";

    /// <summary>Characters per token for the worst-case estimate: deliberately low so dense or non-English text is covered.</summary>
    private const int CharsPerToken = 2;

    /// <summary>Tokens added to every worst-case input for structured-output and message overhead.</summary>
    private const int InputOverheadTokens = 200;

    public static decimal Cost(ModelPrices p, long input, long output, long cacheWrite, long cacheRead) =>
        (input * p.InputPerMillion + output * p.OutputPerMillion + cacheWrite * p.CacheWritePerMillion + cacheRead * p.CacheReadPerMillion)
        / 1_000_000m;

    /// <summary>
    /// An upper estimate of one call's cost to reserve against the spend cap: every input character counted at the input
    /// price (rounded up, plus a fixed overhead), the system prompt again at the cache-write price when cached, and the
    /// full output allowance.
    /// </summary>
    public static decimal WorstCase(ModelPrices p, ModelRequest r)
    {
        long input = Tokens(r.SystemPrompt.Length + r.UserContent.Length + r.SchemaJson.Length) + InputOverheadTokens;
        long cacheWrite = r.CacheSystem ? Tokens(r.SystemPrompt.Length) : 0;
        return Cost(p, input, r.MaxTokens, cacheWrite, 0);
    }

    private static long Tokens(long chars) => (chars + CharsPerToken - 1) / CharsPerToken;
}
