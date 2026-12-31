using HotChocolate.Types;
using HotChocolate.Types.Descriptors;
using JobRadar.App.Applications;

namespace JobRadar.Api.GraphQL.Types;

/// <summary>
/// The application detail as the app reads it: the note list is <c>notes</c> (the imported free text stays <c>legacyNotes</c>), and
/// <c>prepHtml</c> renders the prep document only when a query asks for it.
/// </summary>
public sealed class ApplicationDetailType : ObjectType<ApplicationDetail>
{
    protected override void Configure(IObjectTypeDescriptor<ApplicationDetail> descriptor)
    {
        descriptor.Field(d => d.NoteList).Name("notes");
        // Configured fields come before inferred ones, so the fields up to prepHtml are named here to keep the schema's order.
        descriptor.Field(d => d.Summary);
        descriptor.Field(d => d.Url);
        descriptor.Field(d => d.LegacyNotes);
        descriptor.Field(d => d.Posting);
        descriptor.Field(d => d.Files);
        descriptor.Field(d => d.Answers);
        descriptor.Field(d => d.RepostedOn);
        descriptor.Field(d => d.Contacts);
        descriptor.Field(d => d.Rounds);
        // One application's document per request, like the field it replaces, so it carries no extra cost.
        descriptor.Field("prepHtml").Type<StringType>().Cost(0)
            .Resolve(async ctx => await ctx.Service<ApplicationService>().PrepHtmlAsync(ctx.Parent<ApplicationDetail>().Summary.Id, ctx.RequestAborted));
        descriptor.Field(d => d.PrepLength);
    }
}

/// <summary>A round's time of day is the string <c>HH:mm</c> (the local time as entered), not a seconds-carrying <c>LocalTime</c>.</summary>
public sealed class RoundSummaryType : ObjectType<RoundSummary>
{
    protected override void Configure(IObjectTypeDescriptor<RoundSummary> descriptor)
    {
        descriptor.Field(r => r.At).Type<StringType>().Resolve(ctx => ctx.Parent<RoundSummary>().At?.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture)).Cost(0);
    }
}
