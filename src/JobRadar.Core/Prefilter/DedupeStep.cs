using JobRadar.Core.Ingest;
using JobRadar.Core.Locations;

namespace JobRadar.Core.Prefilter;

/// <summary>
/// Step 3: among the survivors of one posting group, keep one copy. The current keeper is sticky while it survives,
/// unless another member has a better location class (Us &gt; CannotTell &gt; NonUs). Otherwise the order is location
/// class, then a metro or remote signal, then a usable salary, then the longer description, then the smaller JobId.
/// </summary>
public static class DedupeStep
{
    public const string RemovedBy = "dedupe";

    /// <param name="hasSignal">
    /// Whether a member has a metro or remote signal (step 2 kept it on a signal, not as "cannot tell"). When null, only
    /// the profile-free signals count: a Remote or Hybrid workplace, or a remote phrase in the description.
    /// </param>
    public static (long KeeperId, IReadOnlyList<(long JobId, string Reason)> Removed) Apply(
        IReadOnlyList<PrefilterJob> survivorsOfGroup, long? currentKeeperId, Func<PrefilterJob, bool>? hasSignal = null)
    {
        if (survivorsOfGroup.Count == 0) throw new ArgumentException("A group needs at least one survivor.", nameof(survivorsOfGroup));
        hasSignal ??= j => j.Workplace is Workplace.Remote or Workplace.Hybrid || j.RemotePhraseHit;

        var ranked = survivorsOfGroup
            .Select(j => (Job: j, Rank: Rank(EarlySteps.Classify(j).Class)))
            .ToList();
        var bestRank = ranked.Min(x => x.Rank);

        var sticky = ranked.FirstOrDefault(x => x.Job.JobId == currentKeeperId);
        long keeper;
        if (sticky.Job is not null && sticky.Rank == bestRank)
        {
            keeper = sticky.Job.JobId;
        }
        else
        {
            keeper = ranked
                .OrderBy(x => x.Rank)
                .ThenByDescending(x => hasSignal(x.Job))
                .ThenByDescending(x => SalaryStep.HasUsableBand(x.Job))
                .ThenByDescending(x => x.Job.DescriptionLength)
                .ThenBy(x => x.Job.JobId)
                .First().Job.JobId;
        }

        var removed = survivorsOfGroup
            .Where(j => j.JobId != keeper)
            .Select(j => (j.JobId, $"duplicate of job {keeper}"))
            .ToList();
        return (keeper, removed);
    }

    private static int Rank(LocationClass c) => c switch
    {
        LocationClass.Us => 0,
        LocationClass.CannotTell => 1,
        _ => 2,
    };
}
