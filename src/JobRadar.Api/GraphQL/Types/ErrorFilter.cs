using HotChocolate;
using HotChocolate.Execution;
using JobRadar.App.Applications;

namespace JobRadar.Api.GraphQL.Types;

/// <summary>
/// Turns the services' exceptions into errors the app can show: a missing row is <c>NOT_FOUND</c>, refused input is
/// <c>BAD_INPUT</c> with the service's message, a tracker rule refusal is <c>REFUSED</c> with its message. Anything else stays the generic
/// error without details.
/// </summary>
public sealed class ErrorFilter : IErrorFilter
{
    public const string NotFound = "NOT_FOUND";
    public const string BadInput = "BAD_INPUT";
    public const string Refused = "REFUSED";

    public IError OnError(IError error) => error.Exception switch
    {
        TrackerRuleException e => error.WithMessage(e.Message).WithCode(Refused),
        KeyNotFoundException e => error.WithMessage(e.Message).WithCode(NotFound),
        ArgumentException e => error.WithMessage(MessageOf(e)).WithCode(BadInput),
        _ => error,
    };

    /// <summary>The message without the " (Parameter 'name')" suffix .NET appends.</summary>
    private static string MessageOf(ArgumentException e)
        => e.ParamName is { } name ? e.Message.Replace($" (Parameter '{name}')", "", StringComparison.Ordinal) : e.Message;
}
