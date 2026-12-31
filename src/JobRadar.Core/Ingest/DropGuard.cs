namespace JobRadar.Core.Ingest;

/// <summary>
/// Per-tenant drop guard: a partial scrape can still report <c>ok</c>, so when a tenant's slice count
/// halves, its misses are not counted until a second snapshot agrees.
/// </summary>
public static class DropGuard
{
    /// <summary>
    /// Whether to hold (not count) misses for a tenant in this snapshot.
    /// <list type="bullet">
    /// <item>Not held last snapshot: hold when <paramref name="current"/> &lt; 0.5 × <paramref name="prev"/>; with no previous count, don't hold.</item>
    /// <item>Held last snapshot (so <paramref name="prev"/> is the dropped count and <paramref name="prevPrev"/> the one before the drop):
    /// release when <paramref name="current"/> &lt; 0.5 × <paramref name="prevPrev"/> (the drop persists) or
    /// <paramref name="current"/> ≥ 0.5 × <paramref name="prev"/>; otherwise hold again.</item>
    /// </list>
    /// </summary>
    public static bool ShouldHold(long? prev, long current, long? prevPrev, bool heldLastSnapshot)
    {
        if (prev is not { } p) return false;
        if (!heldLastSnapshot) return Halved(current, p);

        var dropPersists = prevPrev is { } pp && Halved(current, pp);
        var recovered = !Halved(current, p);
        return !(dropPersists || recovered || prevPrev is null);
    }

    /// <summary>Whether a tenant was held in the previous snapshot, from the two counts before it (one-step lookback).</summary>
    public static bool HeldLastSnapshot(long? prev, long? prevPrev)
        => prev is { } p && prevPrev is { } pp && Halved(p, pp);

    // count < 0.5 × reference, in integers.
    private static bool Halved(long count, long reference) => count * 2 < reference;
}
