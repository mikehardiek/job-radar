using JobRadar.App.Inbox;

namespace JobRadar.Api.GraphQL.Types;

/// <summary>The inbox filters; every field is optional and <c>flags</c> must all be present on a job.</summary>
public sealed record InboxFilterInput(bool? NewOnly, bool? HasPay, bool? StackHit, string? EmployerType, IReadOnlyList<string>? Flags)
{
    public static InboxFilter ToFilter(InboxFilterInput? input) => new(
        input?.NewOnly ?? false, input?.HasPay ?? false, input?.StackHit ?? false, input?.EmployerType, input?.Flags ?? []);
}
