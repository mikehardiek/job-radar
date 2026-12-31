using JobRadar.Core.Profiles;

namespace JobRadar.Core.Screening;

/// <summary>A stack item found in the posting, by its canonical profile name, with the section of its first hit.</summary>
public sealed record StackHit(string Name, string Section);

public static class StackMatch
{
    /// <summary>
    /// The model's stack hits that hold up: the item equals a stack name or alias (ignoring case), its quote was found
    /// verbatim in the posting (<see cref="QuoteCheck.VerifiesVerbatim"/>), and the quote names that item or one of its
    /// aliases (<see cref="QuoteCheck.ContainsTerm"/>). Each
    /// item appears once, by its canonical name, in profile order, with the section of its first hit.
    /// </summary>
    public static IReadOnlyList<StackHit> Hits(ScreenBAnswer b, CheckedFacts cb, StackSettings stack)
    {
        var hits = new List<StackHit>();
        foreach (var item in stack.Items)
        {
            string[] terms = [item.Name, .. item.Aliases];
            for (var i = 0; i < b.StackHits.Count; i++)
            {
                var hit = b.StackHits[i];
                if (!terms.Contains(hit.Item.Trim(), StringComparer.OrdinalIgnoreCase)) continue;
                if (!cb.QuoteOk.TryGetValue($"stack_hits[{i}]", out var ok) || !ok) continue;
                if (!terms.Any(t => QuoteCheck.ContainsTerm(hit.Quote, t))) continue;
                hits.Add(new StackHit(item.Name, hit.Section));
                break;
            }
        }
        return hits;
    }
}
