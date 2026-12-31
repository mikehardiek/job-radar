using JobRadar.Core.Ingest;
using JobRadar.Core.Text;

namespace JobRadar.Tests.Ingest;

/// <summary>Synthetic descriptions and signatures for the grouping tests.</summary>
internal static class GroupText
{
    private static readonly string[] Vocabulary =
    [
        "build", "services", "team", "platform", "data", "design", "review", "code", "systems", "reliable", "scale",
        "customers", "deliver", "features", "own", "roadmap", "partner", "product", "quality", "testing", "cloud",
        "distributed", "api", "backend", "frontend", "mentor", "engineers", "improve", "performance", "security",
        "observability", "pipelines", "storage", "latency", "throughput", "migrate", "legacy", "modern", "tooling",
        "automation", "deploy", "monitor", "incident", "response", "document", "decisions", "collaborate", "ship",
        "iterate", "measure", "impact", "experience", "years", "strong", "skills", "communication", "written",
    ];

    /// <summary>A deterministic text of <paramref name="words"/> words; different seeds give unrelated texts.</summary>
    public static string Text(int seed, int words = 220)
    {
        var r = new Random(seed);
        return string.Join(' ', Enumerable.Range(0, words).Select(_ => Vocabulary[r.Next(Vocabulary.Length)] + r.Next(1000)));
    }

    /// <summary>A signature of random values.</summary>
    public static uint[] Sig(int seed)
    {
        var r = new Random(seed);
        return Enumerable.Range(0, MinHash.Size).Select(_ => (uint)r.Next()).ToArray();
    }

    /// <summary>
    /// A copy of <paramref name="s"/> equal to it in exactly the first <paramref name="equal"/> of 128 positions. Copies
    /// with different salts differ from each other wherever both differ from <paramref name="s"/>.
    /// </summary>
    public static uint[] Like(uint[] s, int equal, uint salt = 1)
    {
        var c = (uint[])s.Clone();
        for (var i = equal; i < c.Length; i++) c[i] = unchecked(c[i] + salt);
        return c;
    }
}

public sealed class PostingGrouperTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 20, 15, 30, 0, TimeSpan.Zero);

    private static GroupCandidate C(
        long id,
        string? req = null,
        uint[]? sig = null,
        string? hash = null,
        int length = 1000,
        long? existing = null,
        DateTimeOffset? firstSeen = null,
        string status = "open",
        DateTimeOffset? closedAt = null,
        int misses = 0)
        => new(id, "example co", "senior software engineer", req, sig, hash, length, existing, firstSeen ?? Now.AddDays(-30),
            status, closedAt, misses);

    private static GroupCandidate FromText(long id, string? req, string text, long? existing = null)
        => C(id, req, MinHash.Compute(text), DescriptionHash.Compute(text), DescriptionHash.Normalize(text).Length, existing);

    private static Dictionary<long, long> Groups(IReadOnlyList<GroupCandidate> open, IReadOnlyDictionary<long, long>? repostOf = null)
        => PostingGrouper.Group(open, repostOf).ToDictionary(p => p.jobId, p => p.groupId);

    [Fact]
    public void Same_req_in_three_cities_with_near_identical_text_is_one_group()
    {
        var body = GroupText.Text(1);
        var jobs = new[] { "Minneapolis, MN", "Saint Paul, MN", "Denver, CO" }
            .Select((city, i) => FromText(10 + i, "R-100", $"Location: {city}. {body}"))
            .ToList();
        Assert.True(MinHash.Jaccard(jobs[0].MinHash!, jobs[2].MinHash!) >= 0.5);
        Assert.NotEqual(jobs[0].DescriptionHash, jobs[1].DescriptionHash);

        var g = Groups(jobs);

        Assert.Equal([10L, 10L, 10L], jobs.Select(j => g[j.JobId]));
    }

    [Fact]
    public void Req_1_shared_by_five_same_title_jobs_with_dissimilar_text_is_five_groups()
    {
        var jobs = Enumerable.Range(0, 5).Select(i => FromText(20 + i, "1", GroupText.Text(100 + i))).ToList();
        foreach (var a in jobs)
            foreach (var b in jobs.Where(b => b.JobId > a.JobId))
                Assert.True(MinHash.Jaccard(a.MinHash!, b.MinHash!) < 0.5);

        var g = Groups(jobs);

        Assert.Equal(jobs.Select(j => j.JobId), jobs.Select(j => g[j.JobId]));
    }

    [Fact]
    public void A_job_without_a_signature_never_groups_by_req_alone()
    {
        // Review probe P1: the five dissimilar req-"1" jobs plus a req-"1" job with no signature give six groups.
        var jobs = Enumerable.Range(0, 5).Select(i => FromText(20 + i, "1", GroupText.Text(100 + i))).ToList();
        jobs.Add(C(30, "1", length: 0));

        var g = Groups(jobs);

        Assert.Equal(6, g.Values.Distinct().Count());
        Assert.Equal(30, g[30]);
        var unsigned = Groups([C(1, "R-7", length: 0), C(2, "R-7", length: 0)]);
        Assert.Equal(2, unsigned[2]);
    }

    [Fact]
    public void Same_req_similarity_does_not_chain_under_complete_linkage()
    {
        // Review probe P2: A~B 0.55 and B~C 0.55, but A~C 0.09: two groups, not one.
        var b = GroupText.Sig(1);
        var a = (uint[])b.Clone();
        var c = (uint[])b.Clone();
        for (var i = 0; i < 58; i++) a[i] = unchecked(a[i] + 1);    // a equals b on 58..127
        for (var i = 70; i < 128; i++) c[i] = unchecked(c[i] + 2);  // c equals b on 0..69; c equals a on 58..69
        Assert.Equal(70.0 / 128, MinHash.Jaccard(a, b));
        Assert.Equal(70.0 / 128, MinHash.Jaccard(b, c));
        Assert.True(MinHash.Jaccard(a, c) < 0.10);

        var g = Groups([C(1, "R-1", a, "a"), C(2, "R-1", b, "b"), C(3, "R-1", c, "c")]);

        Assert.Equal(2, g.Values.Distinct().Count());
        Assert.NotEqual(g[1], g[3]);
    }

    [Fact]
    public void The_most_similar_pair_joins_first()
    {
        // B is closer to C (0.70) than to A (0.55); A~C fails, so B joins C.
        var b = GroupText.Sig(1);
        var a = (uint[])b.Clone();
        var c = (uint[])b.Clone();
        for (var i = 0; i < 58; i++) a[i] = unchecked(a[i] + 1);    // a~b 70/128
        for (var i = 90; i < 128; i++) c[i] = unchecked(c[i] + 2);  // c~b 90/128; a~c 32/128

        var g = Groups([C(1, "R-1", a, "a"), C(2, "R-1", b, "b"), C(3, "R-1", c, "c")]);

        Assert.Equal(1, g[1]);
        Assert.Equal(2, g[2]);
        Assert.Equal(2, g[3]);
    }

    [Fact]
    public void A_chain_across_reqs_groups_only_by_hash_and_leaves_the_other_req_member_separate()
    {
        // A(hash X), B(hash X), C(hash Y, text unlike B's).
        var sigX = GroupText.Sig(1);
        var a = C(1, "r1", sigX, "X");
        var b = C(2, "r2", sigX, "X");
        var c = C(3, "r2", GroupText.Like(sigX, 40), "Y");

        var g = Groups([a, b, c]);

        Assert.Equal(1, g[1]);
        Assert.Equal(1, g[2]);
        Assert.Equal(3, g[3]);
    }

    [Fact]
    public void A_same_req_link_never_chains_a_hash_linked_member_of_another_req()
    {
        // B and C share r2 with similar text; A shares B's hash under r1 but not C's. Equal-hash pairs join first, and
        // C may join {A, B} only if it links to A too (complete linkage, which also keeps the cross-req constraint).
        var sigX = GroupText.Sig(1);
        var a = C(1, "r1", sigX, "X");
        var b = C(2, "r2", sigX, "X");
        var c = C(3, "r2", GroupText.Like(sigX, 100), "Y");

        var g = Groups([a, b, c]);

        Assert.Equal(1, g[1]);
        Assert.Equal(1, g[2]);
        Assert.Equal(3, g[3]);
    }

    [Fact]
    public void Different_reqs_stay_together_when_every_cross_req_pair_has_the_same_hash()
    {
        var sig = GroupText.Sig(1);
        var g = Groups([C(1, "r1", sig, "X"), C(2, "r2", sig, "X"), C(3, "r2", sig, "X"), C(4, null, sig, "X")]);

        Assert.All(g.Values, v => Assert.Equal(1, v));
    }

    [Fact]
    public void A_null_req_member_with_the_same_hash_joins_the_hash_group_and_never_bridges_to_another_req()
    {
        var sigX = GroupText.Sig(1);
        var a = C(1, "r1", sigX, "X");
        var b = C(2, "r2", sigX, "X");
        var c = C(3, "r2", GroupText.Like(sigX, 100), "Y");
        var n = C(4, null, sigX, "X");

        var g = Groups([a, b, c, n]);

        Assert.Equal(1, g[1]);
        Assert.Equal(1, g[2]);
        Assert.Equal(3, g[3]);
        Assert.Equal(1, g[4]);
    }

    [Fact]
    public void No_req_groups_only_at_090_similarity()
    {
        var sig = GroupText.Sig(1);
        var g = Groups([C(1, sig: sig, hash: "a"), C(2, sig: GroupText.Like(sig, 116), hash: "b"), C(3, sig: GroupText.Like(sig, 114, salt: 2), hash: "c")]);

        Assert.Equal(1, g[1]);
        Assert.Equal(1, g[2]);   // 116/128 = 0.906
        Assert.Equal(3, g[3]);   // 114/128 = 0.891 to job 1, 0.875 to job 2
    }

    [Fact]
    public void Empty_or_short_descriptions_never_group_by_hash_or_similarity()
    {
        var empty = DescriptionHash.Compute("");
        var shortText = "Build services with the team. " + string.Join(' ', Enumerable.Repeat("ship", 30));
        Assert.Null(MinHash.Compute(shortText));
        var shortHash = DescriptionHash.Compute(shortText);
        var shortLength = DescriptionHash.Normalize(shortText).Length;
        Assert.True(shortLength < PostingGrouper.HashMinLength);

        var g = Groups(
        [
            C(1, hash: empty, length: 0), C(2, hash: empty, length: 0),
            C(3, hash: shortHash, length: shortLength), C(4, hash: shortHash, length: shortLength),
            C(5, "r1", hash: shortHash, length: shortLength), C(6, "r2", hash: shortHash, length: shortLength),
            C(7, hash: "Z", length: 399), C(8, hash: "Z", length: 1200),
        ]);

        Assert.Equal(Enumerable.Range(1, 8).Select(i => (long)i), g.OrderBy(p => p.Key).Select(p => p.Value));
    }

    [Fact]
    public void Equal_hashes_group_from_400_characters()
    {
        var g = Groups([C(1, "r1", hash: "Z", length: 400), C(2, "r2", hash: "Z", length: 400)]);

        Assert.Equal(1, g[2]);
    }

    [Fact]
    public void The_group_id_is_stable_when_the_smallest_member_closes()
    {
        var sig = GroupText.Sig(1);
        var before = Groups([C(1, "R-1", sig), C(2, "R-1", sig), C(3, "R-1", sig)]);
        Assert.All(before.Values, v => Assert.Equal(1, v));

        // Job 1 closed: it is no longer an open candidate, and the others still carry group 1.
        var after = Groups([C(2, "R-1", sig, existing: 1), C(3, "R-1", sig, existing: 1), C(4, "R-1", sig)]);

        Assert.All(after.Values, v => Assert.Equal(1, v));
    }

    [Fact]
    public void The_smallest_existing_group_id_wins_when_groups_merge()
    {
        var sig = GroupText.Sig(1);
        var g = Groups([C(5, "R-1", sig, existing: 9), C(6, "R-1", sig, existing: 4), C(7, "R-1", sig)]);

        Assert.All(g.Values, v => Assert.Equal(4, v));
    }

    [Fact]
    public void When_a_group_splits_the_side_with_most_carriers_keeps_the_id()
    {
        var g = Groups([C(2, "R-1", GroupText.Sig(1), existing: 1), C(3, "R-2", GroupText.Sig(2), existing: 1), C(4, "R-2", GroupText.Sig(2), existing: 1)]);

        Assert.Equal(2, g[2]);
        Assert.Equal(1, g[3]);
        Assert.Equal(1, g[4]);
    }

    [Fact]
    public void A_drifting_member_never_takes_the_id_from_the_members_left_behind()
    {
        // Review probe P3: group 1's owner closed; job 2 drifts to R-2, jobs 3..12 stay on R-1.
        var sig = GroupText.Sig(1);
        var jobs = new List<GroupCandidate> { C(2, "R-2", GroupText.Sig(2), existing: 1) };
        jobs.AddRange(Enumerable.Range(3, 10).Select(i => C(i, "R-1", sig, existing: 1)));

        var g = Groups(jobs);

        Assert.All(Enumerable.Range(3, 10), i => Assert.Equal(1, g[i]));
        Assert.Equal(2, g[2]);
    }

    [Fact]
    public void A_tie_in_carriers_goes_to_the_component_with_the_smallest_job_id()
    {
        var g = Groups([C(3, "R-2", GroupText.Sig(2), existing: 1), C(2, "R-1", GroupText.Sig(1), existing: 1)]);

        Assert.Equal(1, g[2]);
        Assert.Equal(3, g[3]);
    }

    [Fact]
    public void A_component_carrying_several_ids_keeps_the_one_most_of_its_members_carried()
    {
        var sig = GroupText.Sig(1);
        var g = Groups([C(5, "R-1", sig, existing: 3), C(6, "R-1", sig, existing: 8), C(7, "R-1", sig, existing: 8)]);

        Assert.All(g.Values, v => Assert.Equal(8, v));
    }

    [Fact]
    public void An_open_owner_left_alone_takes_a_fresh_id_when_its_mates_keep_its_old_one()
    {
        // Job 1 still open and alone; jobs 2 and 3 carry group 1 and keep it. Job 1's own id is taken, so it gets
        // the next id above every job and group id of the recompute.
        var g = Groups([C(1, "R-1", GroupText.Sig(1), existing: 1), C(2, "R-2", GroupText.Sig(2), existing: 1), C(3, "R-2", GroupText.Sig(2), existing: 1)]);

        Assert.Equal(1, g[2]);
        Assert.Equal(1, g[3]);
        Assert.Equal(4, g[1]);
    }

    [Fact]
    public void Ids_are_assigned_across_partitions_together()
    {
        // Review probe P4 in pure form: a retitled member (its own partition, listed first) and the ten left behind.
        GroupMember[] retitled = [new(10, 1)];
        var stayers = Enumerable.Range(2, 8).Append(11).Append(12).Select(i => new GroupMember(i, 1)).ToArray();
        GroupMember[] newcomer = [new(20, null)];
        GroupMember[] merged = [new(30, 7), new(31, 5), new(32, 5)];

        var ids = PostingGrouper.AssignIds([retitled, stayers, newcomer, merged]);

        Assert.Equal([10L, 1L, 20L, 5L], ids);
    }

    [Fact]
    public void The_req_key_is_the_internal_id_for_greenhouse_and_the_requisition_id_elsewhere()
    {
        Assert.Equal("4001", GroupCandidate.ReqKeyFor("greenhouse", "R-1", "4001"));
        Assert.Equal("R-1", GroupCandidate.ReqKeyFor("greenhouse", "R-1", null));
        Assert.Equal("R-1", GroupCandidate.ReqKeyFor("greenhouse", "R-1", " "));
        Assert.Equal("R-1", GroupCandidate.ReqKeyFor("workday", "R-1", "4001"));
        Assert.Null(GroupCandidate.ReqKeyFor("lever", "", null));
    }

    // ---- reposts ----

    private static readonly uint[] Old = GroupText.Sig(7);

    private static GroupCandidate NewJob(int equal = 110, string? req = null, DateTimeOffset? firstSeen = null)
        => C(50, req, GroupText.Like(Old, equal), "new", firstSeen: firstSeen ?? Now.AddDays(-1));

    [Fact]
    public void A_repost_while_the_old_posting_is_still_open_with_one_miss_links()
    {
        var target = C(40, sig: Old, hash: "old", firstSeen: Now.AddDays(-20), misses: 1);
        var job = NewJob();

        Assert.Equal(40, PostingGrouper.FindRepostOf(job, [target, job], Now));
    }

    [Fact]
    public void A_repost_at_075_similarity_does_not_link()
    {
        var target = C(40, sig: Old, firstSeen: Now.AddDays(-20), misses: 1);

        Assert.Null(PostingGrouper.FindRepostOf(NewJob(equal: 96), [target], Now));
        Assert.Equal(40, PostingGrouper.FindRepostOf(NewJob(equal: 103), [target], Now));   // 0.805
    }

    [Fact]
    public void A_repost_of_a_posting_closed_61_days_ago_does_not_link()
    {
        var closed59 = C(40, sig: Old, firstSeen: Now.AddDays(-90), status: "closed", closedAt: Now.AddDays(-59));
        var closed61 = closed59 with { ClosedAt = Now.AddDays(-61) };

        Assert.Equal(40, PostingGrouper.FindRepostOf(NewJob(), [closed59], Now));
        Assert.Null(PostingGrouper.FindRepostOf(NewJob(), [closed61], Now));
    }

    [Fact]
    public void An_open_target_seen_in_the_latest_snapshot_is_not_a_repost_target()
    {
        var target = C(40, sig: Old, firstSeen: Now.AddDays(-20), misses: 0);

        Assert.Null(PostingGrouper.FindRepostOf(NewJob(), [target], Now));
    }

    [Fact]
    public void A_shared_req_a_target_first_seen_less_than_a_day_earlier_or_a_job_older_than_7_days_never_links()
    {
        var target = C(40, "R-1", Old, firstSeen: Now.AddDays(-20), misses: 1);
        Assert.Null(PostingGrouper.FindRepostOf(NewJob(req: "R-1"), [target], Now));
        Assert.Equal(40, PostingGrouper.FindRepostOf(NewJob(req: "R-2"), [target], Now));

        var recent = C(40, sig: Old, firstSeen: Now.AddDays(-1).AddHours(-23), misses: 1);
        Assert.Null(PostingGrouper.FindRepostOf(NewJob(), [recent], Now));

        var older = C(40, sig: Old, firstSeen: Now.AddDays(-30), misses: 1);
        Assert.Null(PostingGrouper.FindRepostOf(NewJob(firstSeen: Now.AddDays(-8)), [older], Now));
        Assert.Equal(40, PostingGrouper.FindRepostOf(NewJob(firstSeen: Now.AddDays(-7)), [older], Now));
    }

    [Fact]
    public void The_most_similar_target_wins()
    {
        var a = C(40, sig: GroupText.Like(Old, 110, salt: 3), firstSeen: Now.AddDays(-20), misses: 1);
        var b = C(41, sig: Old, firstSeen: Now.AddDays(-20), status: "closed", closedAt: Now.AddDays(-3));

        Assert.Equal(41, PostingGrouper.FindRepostOf(C(50, sig: GroupText.Like(Old, 124), firstSeen: Now.AddDays(-1)), [a, b], Now));
    }

    [Fact]
    public void The_link_is_cleared_when_the_target_returns()
    {
        var job = NewJob(equal: 122);
        var missing = C(40, sig: Old, hash: "old", firstSeen: Now.AddDays(-20), misses: 1);
        Assert.Equal(40, PostingGrouper.FindRepostOf(job, [missing, job], Now));

        var back = missing with { Misses = 0 };
        Assert.Null(PostingGrouper.FindRepostOf(job, [back, job], Now));
    }

    [Fact]
    public void A_job_linked_as_a_repost_is_not_grouped_with_its_target()
    {
        var target = C(40, sig: Old, hash: "old", firstSeen: Now.AddDays(-20), misses: 1);
        var job = NewJob(equal: 122);   // 0.95: would group by similarity

        Assert.Equal(40, Groups([target, job])[50]);
        var g = Groups([target, job], new Dictionary<long, long> { [50] = 40 });

        Assert.Equal(40, g[40]);
        Assert.Equal(50, g[50]);
    }

    [Fact]
    public void A_repost_is_not_chained_to_its_target_through_another_member()
    {
        var target = C(40, sig: Old, hash: "old", firstSeen: Now.AddDays(-20), misses: 1);
        var middle = C(45, sig: GroupText.Like(Old, 125), hash: "mid");
        var job = C(50, sig: GroupText.Like(Old, 124), hash: "new", firstSeen: Now.AddDays(-1));

        var g = Groups([target, middle, job], new Dictionary<long, long> { [50] = 40 });

        Assert.NotEqual(g[40], g[50]);
    }

    // ---- size caps ----

    private static Dictionary<long, long> Capped(IReadOnlyList<GroupCandidate> open, GroupingLimits limits, out bool degraded,
        IReadOnlyDictionary<long, long>? repostOf = null)
    {
        var components = PostingGrouper.Cluster(open, repostOf, limits, out degraded);
        var ids = PostingGrouper.AssignIds(components);
        return components.SelectMany((c, k) => c.Select(m => (m.JobId, Id: ids[k]))).ToDictionary(p => p.JobId, p => p.Id);
    }

    [Fact]
    public void The_default_caps_are_3000_open_jobs_and_2_million_candidate_pairs()
    {
        Assert.Equal(3_000, GroupingLimits.Default.MaxPartitionOpen);
        Assert.Equal(2_000_000, GroupingLimits.Default.MaxCandidatePairs);
    }

    [Fact]
    public void A_partition_over_the_open_job_cap_groups_only_by_equal_hash()
    {
        // Same req and similar text (would group), plus two equal-hash members and one short equal-hash member.
        var sig = GroupText.Sig(1);
        var jobs = new List<GroupCandidate>
        {
            C(1, "R-1", sig, "a"), C(2, "R-1", GroupText.Like(sig, 120), "b"),
            C(3, "R-2", GroupText.Sig(2), "X"), C(4, null, GroupText.Sig(3), "X"),
            C(5, null, hash: "X", length: 399),
        };

        var within = Capped(jobs, new GroupingLimits(MaxPartitionOpen: 5, MaxCandidatePairs: 100), out var degradedWithin);
        Assert.False(degradedWithin);
        Assert.Equal(1, within[2]);

        var over = Capped(jobs, new GroupingLimits(MaxPartitionOpen: 4, MaxCandidatePairs: 100), out var degraded);
        Assert.True(degraded);
        Assert.Equal(1, over[1]);
        Assert.Equal(2, over[2]);
        Assert.Equal(3, over[3]);
        Assert.Equal(3, over[4]);
        Assert.Equal(5, over[5]);
    }

    [Fact]
    public void Hitting_the_candidate_pair_cap_degrades_the_partition()
    {
        var sig = GroupText.Sig(1);
        var jobs = new List<GroupCandidate>
        {
            C(1, sig: sig, hash: "a"), C(2, sig: GroupText.Like(sig, 125), hash: "b"), C(3, sig: GroupText.Like(sig, 124, salt: 2), hash: "c"),
        };   // three linking pairs

        var exact = Capped(jobs, new GroupingLimits(MaxPartitionOpen: 10, MaxCandidatePairs: 3), out var atCap);
        Assert.False(atCap);
        Assert.All(exact.Values, v => Assert.Equal(1, v));

        var over = Capped(jobs, new GroupingLimits(MaxPartitionOpen: 10, MaxCandidatePairs: 2), out var degraded);
        Assert.True(degraded);
        Assert.Equal([1L, 2L, 3L], over.OrderBy(p => p.Key).Select(p => p.Value));
    }

    [Fact]
    public void A_degraded_partition_still_keeps_a_repost_apart_from_its_target()
    {
        var target = C(40, sig: Old, hash: "same", firstSeen: Now.AddDays(-20), misses: 1);
        var job = C(50, sig: Old, hash: "same", firstSeen: Now.AddDays(-1));
        var mate = C(45, sig: Old, hash: "same");

        var g = Capped([target, mate, job], new GroupingLimits(MaxPartitionOpen: 1, MaxCandidatePairs: 100), out var degraded,
            new Dictionary<long, long> { [50] = 40 });

        Assert.True(degraded);
        Assert.Equal(40, g[40]);
        Assert.Equal(40, g[45]);
        Assert.Equal(50, g[50]);
    }
}
