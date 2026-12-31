using JobRadar.Core.Profiles;
using JobRadar.Core.Titles;

namespace JobRadar.Core.Prefilter;

/// <summary>Inputs of one prefilter pass. <see cref="FilteredButPresent"/> holds (ats_type, ats_id) of jobs still in their
/// slice that the ingest filter no longer passes.</summary>
public sealed record PrefilterContext(
    TitleRules Titles,
    Profile Profile,
    IReadOnlyList<Decision> Decisions,
    IReadOnlySet<(string ats, string atsId)> FilteredButPresent)
{
    /// <summary>The time posting ages are measured from (the run's clock). Null skips the age check.</summary>
    public DateTimeOffset? AsOf { get; init; }
}

/// <summary>The per-job results plus the dedupe keeper of every posting group with a survivor at step 3.</summary>
public sealed record PrefilterOutcome(IReadOnlyDictionary<long, StepResult> Results, IReadOnlySet<long> Keepers)
{
    /// <summary>
    /// Every open job's inputs for the AI rules: the best <see cref="StructuredLocation"/> class among all open
    /// members of its posting group, whatever their prefilter state, and the salary step's <see cref="SalaryStep.GroupPayBasis"/>
    /// of its group (null for a job removed before the salary step).
    /// </summary>
    public IReadOnlyDictionary<long, AiInputs> AiInputs { get; init; } = new Dictionary<long, AiInputs>();
}

/// <summary>
/// The whole prefilter over every open job, in order: the ingest filter (filtered-but-present), steps 0, 0b and 1
/// (against provisional groups), step 0c (maximum posting age, when an as-of time is given), step 2, salary (group-aware, before dedupe so it sees every member), dedupe (sticky,
/// per posting group), then decisions. A removed job keeps its first removal and the flags gathered up to it.
/// Never reads description text: only the persisted signals on <see cref="PrefilterJob"/>.
/// </summary>
public static class Prefilter
{
    public const string IngestFilterReason = "no longer matches the title terms or US filter";

    public static IReadOnlyDictionary<long, StepResult> Evaluate(IReadOnlyList<PrefilterJob> openJobs, PrefilterContext ctx)
        => EvaluateDetailed(openJobs, ctx).Results;

    public static PrefilterOutcome EvaluateDetailed(IReadOnlyList<PrefilterJob> openJobs, PrefilterContext ctx)
    {
        var results = new Dictionary<long, StepResult>(openJobs.Count);
        var flags = new Dictionary<long, List<string>>(openJobs.Count);
        var alive = new List<PrefilterJob>(openJobs.Count);

        void Remove(PrefilterJob j, StepResult r)
        {
            var all = flags[j.JobId];
            all.AddRange(r.Flags);
            results[j.JobId] = StepResult.Remove(r.RemovedBy!, r.Reason!, all);
        }

        // Ingest filter.
        foreach (var j in openJobs)
        {
            flags[j.JobId] = [];
            if (ctx.FilteredButPresent.Contains((j.AtsType, j.AtsId)))
                results[j.JobId] = StepResult.Remove("ingest_filter", IngestFilterReason);
            else
                alive.Add(j);
        }

        // Steps 0, 0b, 1 against provisional groups of the jobs still in play.
        var provisional = alive.GroupBy(j => j.ProvisionalKey, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<PrefilterJob>)g.ToList(), StringComparer.Ordinal);
        var afterEarly = new List<PrefilterJob>(alive.Count);
        foreach (var j in alive)
        {
            var r = EarlySteps.Evaluate(j, provisional[j.ProvisionalKey], ctx.Titles);
            if (r.Removed) { Remove(j, r); continue; }
            flags[j.JobId].AddRange(r.Flags);
            if (ctx.AsOf is { } asOf)
            {
                var age = FreshnessStep.Evaluate(j, ctx.Profile.Freshness.MaxPostingAgeDays, asOf);
                if (age.Removed) { Remove(j, age); continue; }
            }
            afterEarly.Add(j);
        }

        // Step 2.
        var signal = new HashSet<long>();
        var afterSignal = new List<PrefilterJob>(afterEarly.Count);
        foreach (var j in afterEarly)
        {
            var r = SignalStep.Evaluate(j, ctx.Profile);
            if (r.Removed) { Remove(j, r); continue; }
            if (r.Flags.Count == 0) signal.Add(j.JobId);   // kept on a signal, not as "cannot tell"
            flags[j.JobId].AddRange(r.Flags);
            afterSignal.Add(j);
        }

        // The structured group location of every open job, over all open members of its group.
        var groupLocation = new Dictionary<long, string>(openJobs.Count);
        foreach (var group in openJobs.GroupBy(GroupKey))
        {
            var best = StructuredLocation.Best(group.Select(j => StructuredLocation.Classify(j, ctx.Profile)));
            foreach (var j in group) groupLocation[j.JobId] = best;
        }
        var payBasis = new Dictionary<long, string>(afterSignal.Count);

        // Salary, then dedupe, per posting group (a job without a group id is its own group).
        var keepers = new HashSet<long>();
        var currentKeeper = openJobs.Where(j => j.IsGroupKeeper)
            .GroupBy(GroupKey).ToDictionary(g => g.Key, g => g.Min(j => j.JobId));
        var survivors = new List<PrefilterJob>(afterSignal.Count);
        foreach (var group in afterSignal.GroupBy(GroupKey))
        {
            var members = group.ToList();
            var salary = SalaryStep.EvaluateGroup(members, ctx.Profile.Salary, ctx.Profile.Metro);
            var basis = SalaryStep.GroupPayBasis(members, ctx.Profile.Salary, ctx.Profile.Metro);
            foreach (var j in members) payBasis[j.JobId] = basis;
            var remaining = new List<PrefilterJob>(members.Count);
            foreach (var j in members)
            {
                var r = salary[j.JobId];
                if (r.Removed) { Remove(j, r); continue; }
                flags[j.JobId].AddRange(r.Flags);
                remaining.Add(j);
            }
            if (remaining.Count == 0) continue;

            var (keeper, removed) = DedupeStep.Apply(
                remaining, currentKeeper.TryGetValue(group.Key, out var k) ? k : null, j => signal.Contains(j.JobId));
            keepers.Add(keeper);
            var removedIds = removed.ToDictionary(x => x.JobId, x => x.Reason);
            foreach (var j in remaining)
            {
                if (removedIds.TryGetValue(j.JobId, out var reason)) Remove(j, StepResult.Remove(DedupeStep.RemovedBy, reason));
                else survivors.Add(j);
            }
        }

        // Decisions.
        foreach (var j in survivors)
        {
            var r = DecisionStep.Apply(j, ctx.Decisions);
            if (r.Removed) { Remove(j, r); continue; }
            flags[j.JobId].AddRange(r.Flags);
            results[j.JobId] = StepResult.Keep([.. flags[j.JobId]]);
        }

        return new PrefilterOutcome(results, keepers)
        {
            AiInputs = openJobs.ToDictionary(j => j.JobId, j => new AiInputs(groupLocation[j.JobId], payBasis.GetValueOrDefault(j.JobId))),
        };
    }

    private static (bool HasGroup, long Id) GroupKey(PrefilterJob j)
        => j.PostingGroupId is { } g ? (true, g) : (false, j.JobId);
}
