using HotChocolate;
using JobRadar.Api.GraphQL.Types;
using JobRadar.App.Actions;

namespace JobRadar.Api.GraphQL;

/// <summary>
/// The web app's only writes: triage of the inbox and shortlist. Every one is safe to repeat (a double tap or a retried request).
/// Every other change to tracker data is made through Claude's connector.
/// </summary>
public sealed class Mutation
{
    [GraphQLDescription(
        "Marks the job interested and captures its posting. Repeating it changes nothing; so does marking a job already on the " +
        "shortlist through a true copy (undoToken is then null).")]
    public async Task<MarkResult> MarkInterested(long jobId, [Service] ActionService actions, CancellationToken ct)
        => MarkResult.Of(await actions.MarkInterestedAsync(jobId, ct));

    [GraphQLDescription(
        "Passes on the job, and on every interested mark covering it (its own or a true copy's), so it leaves the shortlist for good; " +
        "with excludeCompany the company is never shown again.")]
    public async Task<MarkResult> Pass(long jobId, bool excludeCompany, [Service] ActionService actions, CancellationToken ct)
        => MarkResult.Of(await actions.PassAsync(jobId, excludeCompany, ct));

    [GraphQLDescription(
        "Undoes the action that returned undoToken, and only the rows it wrote: an interested mark a pass replaced comes back, a mark " +
        "the action created is removed, with the company exclude it created. A second undo with the same token changes nothing.")]
    public Task<UndoResult> UndoAction(long jobId, string undoToken, [Service] ActionService actions, CancellationToken ct)
        => Guid.TryParse(undoToken, out var token)
            ? actions.UndoAsync(jobId, token, ct)
            : throw new ArgumentException("The undo token is not valid.", nameof(undoToken));

    [GraphQLDescription("A pass without excluding the company.")]
    public async Task<MarkResult> NotForMe(long jobId, [Service] ActionService actions, CancellationToken ct)
        => MarkResult.Of(await actions.NotForMeAsync(jobId, ct));
}
