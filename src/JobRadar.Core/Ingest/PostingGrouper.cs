using JobRadar.Core.Text;

namespace JobRadar.Core.Ingest;

/// <summary>
/// One job of a (company_norm, title_norm) partition as grouping sees it: description signals only, never the text.
/// <see cref="Status"/> is <c>open</c> or <c>closed</c>; <see cref="Misses"/> is the job's Stapply miss count.
/// </summary>
public sealed record GroupCandidate(
    long JobId,
    string CompanyNorm,
    string TitleNorm,
    string? ReqKey,
    uint[]? MinHash,
    string? DescriptionHash,
    int DescriptionLength,
    long? ExistingGroupId,
    DateTimeOffset FirstSeen,
    string Status,
    DateTimeOffset? ClosedAt,
    int Misses)
{
    /// <summary>
    /// The requisition key: for Greenhouse the internal job id when present (finer than its requisition
    /// id), else the requisition id. Blank values count as absent.
    /// </summary>
    public static string? ReqKeyFor(string atsType, string? requisitionId, string? internalJobId)
    {
        static string? Value(string? v) => string.IsNullOrWhiteSpace(v) ? null : v;
        return atsType == "greenhouse" ? Value(internalJobId) ?? Value(requisitionId) : Value(requisitionId);
    }
}

/// <summary>
/// Size caps on one partition's clustering, which runs inside stage B. A partition with more open jobs, or more linking
/// candidate pairs, than these groups only by equal description hash (see <see cref="PostingGrouper.Cluster(IReadOnlyList{GroupCandidate}, IReadOnlyDictionary{long, long}?, GroupingLimits, out bool)"/>).
/// </summary>
public sealed record GroupingLimits(
    int MaxPartitionOpen = PostingGrouper.MaxPartitionOpen,
    int MaxCandidatePairs = PostingGrouper.MaxCandidatePairs)
{
    public static GroupingLimits Default { get; } = new();
}

/// <summary>A job of one component, for id assignment: its id and the group id it carried.</summary>
public readonly record struct GroupMember(long JobId, long? ExistingGroupId);

/// <summary>
/// Posting groups (location variants of one req) and repost links within one (company_norm, title_norm) partition.
/// <para>A pair of open jobs links when they have equal description hashes with both lengths ≥ 400; or share a ReqKey,
/// both have signatures and Jaccard ≥ 0.50; or neither has a ReqKey, both have signatures and Jaccard ≥ 0.90. A job
/// with no signature (short, failed or missing description) links only by hash, never by req alone.</para>
/// <para>Clustering is complete linkage: candidate pairs are taken in descending similarity (equal-hash pairs first,
/// then Jaccard, then job ids), and two clusters merge only when every cross pair links. So similarity never chains,
/// and a cluster holds two different ReqKeys only when every cross-req pair links by equal hash (the only rule that
/// links different reqs). A repost and its target never link.</para>
/// <para>A partition over <see cref="GroupingLimits"/> (open jobs or candidate pairs) degrades to equal-hash classes
/// only, which trivially satisfy complete linkage; under-grouping is the safe failure (dedupe removes less).</para>
/// <para>Group ids are stable (<see cref="AssignIds"/>): each existing id goes to the component holding the most members
/// that carried it, so a drifting or retitled member never takes it from the members left behind.</para>
/// </summary>
public static class PostingGrouper
{
    public const double SameReqMinJaccard = 0.50;
    public const int HashMinLength = 400;
    public const double NoReqMinJaccard = 0.90;

    public const double RepostMinJaccard = 0.80;
    /// <summary>Repost links are evaluated, and cleared, only for jobs first seen within this many days.</summary>
    public const int RepostWindowDays = 7;
    public const int RepostTargetClosedDays = 60;
    public const int RepostTargetEarlierDays = 1;

    /// <summary>Above this many open jobs a partition groups only by equal hash (measured: about 5 s worst case at 3,000).</summary>
    public const int MaxPartitionOpen = 3_000;
    /// <summary>Above this many linking pairs (16 bytes each, about 32 MB) a partition groups only by equal hash.</summary>
    public const int MaxCandidatePairs = 2_000_000;

    private const string Open = "open";
    private const string Closed = "closed";
    private const double HashScore = 2.0;

    /// <inheritdoc cref="Group(IReadOnlyList{GroupCandidate}, IReadOnlyDictionary{long, long}?)"/>
    public static IReadOnlyList<(long jobId, long groupId)> Group(IReadOnlyList<GroupCandidate> openOfOneCompanyTitle)
        => Group(openOfOneCompanyTitle, null);

    /// <summary>
    /// Groups the open jobs of one partition and assigns their ids (<see cref="Cluster"/> then <see cref="AssignIds"/>).
    /// <paramref name="repostOf"/> maps a job to its repost target; the pair is never grouped. A recompute over several
    /// partitions clusters each and assigns ids once over all of them.
    /// </summary>
    public static IReadOnlyList<(long jobId, long groupId)> Group(
        IReadOnlyList<GroupCandidate> openOfOneCompanyTitle, IReadOnlyDictionary<long, long>? repostOf)
    {
        var components = Cluster(openOfOneCompanyTitle, repostOf);
        var ids = AssignIds(components);
        var result = new List<(long, long)>(openOfOneCompanyTitle.Count);
        for (var c = 0; c < components.Count; c++)
            foreach (var m in components[c]) result.Add((m.JobId, ids[c]));
        return result;
    }

    /// <summary>The components of one partition's open jobs, each ordered by job id, in order of their smallest job id.</summary>
    public static IReadOnlyList<GroupMember[]> Cluster(
        IReadOnlyList<GroupCandidate> openOfOneCompanyTitle, IReadOnlyDictionary<long, long>? repostOf)
        => Cluster(openOfOneCompanyTitle, repostOf, GroupingLimits.Default, out _);

    /// <summary>
    /// As <see cref="Cluster(IReadOnlyList{GroupCandidate}, IReadOnlyDictionary{long, long}?)"/>, under
    /// <paramref name="limits"/>. Over either cap (pair collection stops the moment the pair cap is crossed),
    /// <paramref name="degraded"/> is true and the components are the equal-hash classes (both lengths ≥ 400), with every
    /// repost whose target is in its class taken out alone; every other job is alone.
    /// </summary>
    public static IReadOnlyList<GroupMember[]> Cluster(
        IReadOnlyList<GroupCandidate> openOfOneCompanyTitle, IReadOnlyDictionary<long, long>? repostOf, GroupingLimits limits,
        out bool degraded)
    {
        degraded = false;
        var jobs = openOfOneCompanyTitle.OrderBy(j => j.JobId).ToArray();
        var n = jobs.Length;
        if (n == 0) return [];
        var index = new Dictionary<long, int>(n);
        for (var i = 0; i < n; i++) index[jobs[i].JobId] = i;

        // Cannot-link pairs (repost and target), as index pairs.
        var apart = new HashSet<(int, int)>();
        if (repostOf is not null)
            foreach (var j in jobs)
                if (repostOf.TryGetValue(j.JobId, out var target) && index.TryGetValue(target, out var t) && t != index[j.JobId])
                    apart.Add(Pair(index[j.JobId], t));

        bool Linked(int x, int y) => !apart.Contains(Pair(x, y)) && Score(jobs[x], jobs[y]) is not null;

        if (n > limits.MaxPartitionOpen)
        {
            degraded = true;
            return HashClasses(jobs, repostOf);
        }
        var candidates = new List<(double Score, int A, int B)>();
        for (var i = 0; i < n; i++)
            for (var k = i + 1; k < n; k++)
                if (!apart.Contains((i, k)) && Score(jobs[i], jobs[k]) is { } score)
                {
                    if (candidates.Count >= limits.MaxCandidatePairs)
                    {
                        degraded = true;
                        return HashClasses(jobs, repostOf);
                    }
                    candidates.Add((score, i, k));
                }
        candidates.Sort((p, q) => p.Score != q.Score ? q.Score.CompareTo(p.Score) : p.A != q.A ? p.A.CompareTo(q.A) : p.B.CompareTo(q.B));

        // Complete linkage. A refusal is permanent: clusters only grow, so the unlinked cross pair stays.
        var sets = new Sets(n);
        var refused = new HashSet<(int, int)>();
        foreach (var (_, a, b) in candidates)
        {
            var ra = sets.Find(a);
            var rb = sets.Find(b);
            if (ra == rb || refused.Contains(Pair(ra, rb))) continue;
            if (AllLinked(sets.Members(ra), sets.Members(rb))) sets.Union(ra, rb);
            else refused.Add(Pair(ra, rb));
        }

        bool AllLinked(List<int> ma, List<int> mb)
        {
            foreach (var x in ma)
                foreach (var y in mb)
                    if (!Linked(x, y)) return false;
            return true;
        }

        return Enumerable.Range(0, n)
            .GroupBy(sets.Find)
            .Select(g => g.Select(i => new GroupMember(jobs[i].JobId, jobs[i].ExistingGroupId)).ToArray())
            .OrderBy(c => c[0].JobId)
            .ToList();
    }

    /// <summary>
    /// Stable group ids for components of one recompute (all partitions together), in the order given.
    /// <list type="number">
    /// <item>Each existing id goes to the component holding the most members that carried it (tie: the component with the
    /// smallest job id). A component winning several keeps the one most of its members carried (tie: the smallest id),
    /// releasing the others.</item>
    /// <item>Components without an id repeat step 1 over the unclaimed ids until none is taken.</item>
    /// <item>The rest take their smallest job id not claimed, else the next id above every job and group id given.</item>
    /// </list>
    /// No two components get the same id.
    /// </summary>
    public static long[] AssignIds(IReadOnlyList<IReadOnlyList<GroupMember>> components)
    {
        var n = components.Count;
        var ids = new long?[n];
        var minJob = components.Select(c => c.Min(m => m.JobId)).ToArray();
        var carriers = new Dictionary<long, Dictionary<int, int>>();
        for (var c = 0; c < n; c++)
            foreach (var m in components[c])
                if (m.ExistingGroupId is { } g)
                {
                    if (!carriers.TryGetValue(g, out var byComponent)) carriers[g] = byComponent = [];
                    byComponent[c] = byComponent.GetValueOrDefault(c) + 1;
                }

        var claimed = new HashSet<long>();
        while (true)
        {
            var wins = new Dictionary<int, List<(long Id, int Count)>>();
            foreach (var (g, byComponent) in carriers)
            {
                if (claimed.Contains(g)) continue;
                int? best = null;
                foreach (var (c, count) in byComponent)
                {
                    if (ids[c] is not null) continue;
                    if (best is not { } b || count > byComponent[b] || (count == byComponent[b] && minJob[c] < minJob[b])) best = c;
                }
                if (best is not { } winner) continue;
                if (!wins.TryGetValue(winner, out var list)) wins[winner] = list = [];
                list.Add((g, byComponent[winner]));
            }
            if (wins.Count == 0) break;
            foreach (var (c, list) in wins)
            {
                var keep = list.OrderByDescending(w => w.Count).ThenBy(w => w.Id).First().Id;
                ids[c] = keep;
                claimed.Add(keep);
            }
        }

        var next = components.SelectMany(c => c).Max(m => Math.Max(m.JobId, m.ExistingGroupId ?? long.MinValue)) + 1;
        foreach (var c in Enumerable.Range(0, n).Where(c => ids[c] is null).OrderBy(c => minJob[c]))
        {
            long? own = components[c].Select(m => m.JobId).Where(id => !claimed.Contains(id)).Order().Cast<long?>().FirstOrDefault();
            if (own is null)
            {
                while (claimed.Contains(next)) next++;
                own = next++;
            }
            ids[c] = own;
            claimed.Add(own.Value);
        }
        return ids.Select(id => id!.Value).ToArray();
    }

    /// <summary>
    /// The job this one reposts, or null. Only a job first seen within <see cref="RepostWindowDays"/> of
    /// <paramref name="now"/> is evaluated (the caller keeps the stored link of older jobs). A target is another job of
    /// the partition first seen at least a day earlier, closed within <see cref="RepostTargetClosedDays"/> days or open
    /// with at least one miss, sharing no ReqKey, with Jaccard ≥ 0.80. The most similar target wins, then the smallest id.
    /// A target seen again (open, no misses) is no target, which clears the link.
    /// </summary>
    public static long? FindRepostOf(GroupCandidate job, IReadOnlyList<GroupCandidate> sameCompanyTitle, DateTimeOffset now)
    {
        if (job.FirstSeen < now.AddDays(-RepostWindowDays) || job.MinHash is null) return null;
        long? best = null;
        var bestScore = -1.0;
        foreach (var t in sameCompanyTitle)
        {
            if (t.JobId == job.JobId || t.MinHash is null) continue;
            if (t.FirstSeen > job.FirstSeen.AddDays(-RepostTargetEarlierDays)) continue;
            var eligible = t.Status == Closed
                ? t.ClosedAt is { } closedAt && closedAt >= now.AddDays(-RepostTargetClosedDays)
                : t.Status == Open && t.Misses >= 1;
            if (!eligible) continue;
            if (job.ReqKey is not null && string.Equals(job.ReqKey, t.ReqKey, StringComparison.Ordinal)) continue;
            var score = MinHash.Jaccard(job.MinHash, t.MinHash);
            if (score < RepostMinJaccard) continue;
            if (score > bestScore || (score == bestScore && t.JobId < best))
            {
                best = t.JobId;
                bestScore = score;
            }
        }
        return best;
    }

    /// <summary>The degraded clustering: equal-hash classes (lengths ≥ 400), a repost in its target's class alone.</summary>
    private static List<GroupMember[]> HashClasses(GroupCandidate[] jobs, IReadOnlyDictionary<long, long>? repostOf)
    {
        var classOf = new Dictionary<long, string>();
        foreach (var j in jobs)
            if (j.DescriptionHash is { } h && j.DescriptionLength >= HashMinLength) classOf[j.JobId] = h;
        string? Key(GroupCandidate j)
        {
            if (!classOf.TryGetValue(j.JobId, out var h)) return null;
            var inTargetsClass = repostOf is not null && repostOf.TryGetValue(j.JobId, out var t) && t != j.JobId
                                 && classOf.TryGetValue(t, out var th) && th == h;
            return inTargetsClass ? null : h;
        }
        return jobs
            .Select(j => (Job: j, Key: Key(j)))
            .GroupBy(x => x.Key ?? "#" + x.Job.JobId, StringComparer.Ordinal)
            .Select(g => g.Select(x => new GroupMember(x.Job.JobId, x.Job.ExistingGroupId)).OrderBy(m => m.JobId).ToArray())
            .OrderBy(c => c[0].JobId)
            .ToList();
    }

    /// <summary>The pair's similarity when it links (equal hash ranks above any Jaccard), else null.</summary>
    private static double? Score(GroupCandidate a, GroupCandidate b)
    {
        if (a.DescriptionHash is not null && string.Equals(a.DescriptionHash, b.DescriptionHash, StringComparison.Ordinal)
            && a.DescriptionLength >= HashMinLength && b.DescriptionLength >= HashMinLength)
            return HashScore;
        if (a.MinHash is null || b.MinHash is null) return null;
        var sameReq = a.ReqKey is not null && string.Equals(a.ReqKey, b.ReqKey, StringComparison.Ordinal);
        var noReq = a.ReqKey is null && b.ReqKey is null;
        if (!sameReq && !noReq) return null;
        var jaccard = MinHash.Jaccard(a.MinHash, b.MinHash);
        return jaccard >= (sameReq ? SameReqMinJaccard : NoReqMinJaccard) ? jaccard : null;
    }

    private static (int, int) Pair(int a, int b) => a < b ? (a, b) : (b, a);

    /// <summary>Union-find over job indexes with member lists.</summary>
    private sealed class Sets
    {
        private readonly int[] _parent;
        private readonly Dictionary<int, List<int>> _members = [];

        public Sets(int n)
        {
            _parent = Enumerable.Range(0, n).ToArray();
            for (var i = 0; i < n; i++) _members[i] = [i];
        }

        public int Find(int i)
        {
            while (_parent[i] != i) i = _parent[i] = _parent[_parent[i]];
            return i;
        }

        public List<int> Members(int root) => _members[root];

        /// <summary>Joins two roots.</summary>
        public void Union(int ra, int rb)
        {
            var ma = _members[ra];
            var mb = _members[rb];
            if (ma.Count < mb.Count) (ra, rb, ma, mb) = (rb, ra, mb, ma);
            _parent[rb] = ra;
            ma.AddRange(mb);
            _members.Remove(rb);
        }
    }
}
