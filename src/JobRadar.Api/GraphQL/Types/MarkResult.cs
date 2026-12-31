namespace JobRadar.Api.GraphQL.Types;

/// <summary>
/// The result of a mark: the token that undoes exactly this action (pass it to <c>undoAction</c>), or null when nothing changed.
/// </summary>
public sealed record MarkResult(string? UndoToken)
{
    public static MarkResult Of(Guid? token) => new(token?.ToString("N"));
}
