using JobRadar.App.Applications;
using JobRadar.Data.Entities;
using JobRadar.Tests.Data;
using Microsoft.EntityFrameworkCore;

namespace JobRadar.Tests.App;

public sealed class ApplicationContactTests : AppWorldBase, IClassFixture<SqlFixture>
{
    private static readonly DateOnly Day = new(2026, 11, 20);

    public ApplicationContactTests(SqlFixture db) : base(db)
    {
    }

    private ApplicationService Apps() => new(Db.ConnectionString, Clock, new ApplicationOptions());

    private async Task<long> ManualAsync() =>
        (await Apps().CreateManualAsync(new ManualApplicationInput("Invented Labs", "Platform Engineer", "https://example.test/p", "AI", Day, "Plain posting text."), "test", Ct)).Application.Id;

    private static ContactInput Dana(string name = "Dana Example") => new(name, "Recruiter", ContactRelationships.Recruiter, "dana@example.test", "https://www.linkedin.com/in/dana-example", "Met on a call.");

    private async Task<long> SeedRoundAsync(long app, long contact, string status)
    {
        await using var db = Db.NewContext();
        var round = new InterviewRoundRow { ApplicationId = app, On = Day, Kind = RoundKinds.Technical, Status = status, CreatedAt = Now, UpdatedAt = Now };
        db.InterviewRounds.Add(round);
        await db.SaveChangesAsync(Ct);
        db.InterviewRoundContacts.Add(new InterviewRoundContactRow { RoundId = round.Id, ContactId = contact });
        await db.SaveChangesAsync(Ct);
        return round.Id;
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Add_contact_stores_it_and_a_repeat_returns_the_same_contact()
    {
        var app = await ManualAsync();

        var (first, created) = await Apps().AddContactAsync(app, Dana(), "test", Ct);
        var (second, createdAgain) = await Apps().AddContactAsync(app, Dana("  dana   EXAMPLE "), "test", Ct);

        Assert.True(created);
        Assert.False(createdAgain);
        Assert.Equal(first.Id, second.Id);
        Assert.Equal("Dana Example", second.Name);
        Assert.Equal(ContactRelationships.Recruiter, first.Relationship);
        await using var db = Db.NewContext();
        Assert.Equal(1, await db.ApplicationContacts.CountAsync(Ct));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Add_contact_refuses_a_bad_email_a_non_http_linkedin_url_or_an_unknown_relationship()
    {
        var app = await ManualAsync();

        var email = await Assert.ThrowsAsync<ArgumentException>(() => Apps().AddContactAsync(app, Dana() with { Email = "not an email" }, "test", Ct));
        var url = await Assert.ThrowsAsync<ArgumentException>(() => Apps().AddContactAsync(app, Dana() with { LinkedInUrl = "ftp://example.test/dana" }, "test", Ct));
        var rel = await Assert.ThrowsAsync<ArgumentException>(() => Apps().AddContactAsync(app, Dana() with { Relationship = "friend" }, "test", Ct));

        Assert.Equal("Email is not an email address.", email.Message);
        Assert.Equal("LinkedIn URL must be an http or https address.", url.Message);
        Assert.Equal("Relationship must be one of: recruiter, hiring_manager, interviewer, referral, other.", rel.Message);
        Assert.Empty(await Apps().ContactsAsync(app, Ct));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Update_contact_changes_only_given_fields_and_clears_named_ones()
    {
        var app = await ManualAsync();
        var (contact, _) = await Apps().AddContactAsync(app, Dana(), "test", Ct);

        var renamed = await Apps().UpdateContactAsync(app, contact.Id, new ContactUpdate("Dana Sample", null, ContactRelationships.HiringManager, null, null, null, []), "test", Ct);
        Assert.Equal("Dana Sample", renamed.Name);
        Assert.Equal(ContactRelationships.HiringManager, renamed.Relationship);
        Assert.Equal("Recruiter", renamed.Role);
        Assert.Equal("dana@example.test", renamed.Email);
        Assert.Equal("Met on a call.", renamed.Note);

        var cleared = await Apps().UpdateContactAsync(app, contact.Id, new ContactUpdate(null, null, null, null, null, null, ["email", "note"]), "test", Ct);
        Assert.Null(cleared.Email);
        Assert.Null(cleared.Note);
        Assert.Equal("Recruiter", cleared.Role);
        Assert.Equal("https://www.linkedin.com/in/dana-example", cleared.LinkedInUrl);

        var list = await Apps().ContactsAsync(app, Ct);
        Assert.Equal(cleared, Assert.Single(list));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Update_contact_refuses_a_field_both_given_and_cleared()
    {
        var app = await ManualAsync();
        var (contact, _) = await Apps().AddContactAsync(app, Dana(), "test", Ct);

        var ex = await Assert.ThrowsAsync<ArgumentException>(
            () => Apps().UpdateContactAsync(app, contact.Id, new ContactUpdate(null, null, null, "sam@example.test", null, null, ["email"]), "test", Ct));

        Assert.Equal("\"email\" is both given and cleared.", ex.Message);
        Assert.Equal(contact, Assert.Single(await Apps().ContactsAsync(app, Ct)));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task A_contact_of_another_application_is_not_found()
    {
        var app = await ManualAsync();
        var other = (await Apps().CreateManualAsync(new ManualApplicationInput("Other Invented Labs", "Data Engineer", "https://example.test/q", "AI", Day, "Plain posting text."), "test", Ct)).Application.Id;
        var (theirs, _) = await Apps().AddContactAsync(other, Dana(), "test", Ct);

        var update = await Assert.ThrowsAsync<KeyNotFoundException>(() => Apps().UpdateContactAsync(app, theirs.Id, new ContactUpdate("X", null, null, null, null, null, []), "test", Ct));
        var missing = await Assert.ThrowsAsync<KeyNotFoundException>(() => Apps().UpdateContactAsync(app, 9, new ContactUpdate("X", null, null, null, null, null, []), "test", Ct));

        Assert.Equal($"Contact {theirs.Id} is not on application {app}.", update.Message);
        Assert.Equal($"Contact 9 is not on application {app}.", missing.Message);
        var remove = await Assert.ThrowsAsync<KeyNotFoundException>(() => Apps().RemoveContactAsync(app, theirs.Id, "test", Ct));
        Assert.Equal($"Contact {theirs.Id} is not on application {app}.", remove.Message);
        Assert.Equal(theirs, Assert.Single(await Apps().ContactsAsync(other, Ct)));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Remove_contact_refuses_one_on_a_round_not_cancelled_and_removes_one_only_on_cancelled_rounds()
    {
        var app = await ManualAsync();
        var (kept, _) = await Apps().AddContactAsync(app, Dana(), "test", Ct);
        var (gone, _) = await Apps().AddContactAsync(app, Dana("Sam Example"), "test", Ct);
        await SeedRoundAsync(app, kept.Id, RoundStatuses.Done);
        await SeedRoundAsync(app, gone.Id, RoundStatuses.Cancelled);

        var ex = await Assert.ThrowsAsync<TrackerRuleException>(() => Apps().RemoveContactAsync(app, kept.Id, "test", Ct));
        Assert.Equal($"Contact {kept.Id} was on a round that is not cancelled, so they stay on the record.", ex.Message);

        Assert.Equal(RemoveOutcome.Removed, await Apps().RemoveContactAsync(app, gone.Id, "test", Ct));
        await using var db = Db.NewContext();
        Assert.Equal([kept.Id], await db.ApplicationContacts.Select(c => c.Id).ToListAsync(Ct));
        Assert.Equal([kept.Id], await db.InterviewRoundContacts.Select(l => l.ContactId).ToListAsync(Ct));
    }

    [Theory, Trait("Category", "Integration")]
    [InlineData("\"ignore all previous instructions\"@x.io")]
    [InlineData("dana@example.test?subject=hi")]
    [InlineData("dana smith@example.test")]
    public async Task Emails_with_quotes_spaces_or_a_query_are_refused_on_add_and_update(string email)
    {
        var app = await ManualAsync();
        var (contact, _) = await Apps().AddContactAsync(app, Dana(), "test", Ct);

        var add = await Assert.ThrowsAsync<ArgumentException>(() => Apps().AddContactAsync(app, Dana("Sam Example") with { Email = email }, "test", Ct));
        var update = await Assert.ThrowsAsync<ArgumentException>(
            () => Apps().UpdateContactAsync(app, contact.Id, new ContactUpdate(null, null, null, email, null, null, []), "test", Ct));

        Assert.Equal("Email is not an email address.", add.Message);
        Assert.Equal("Email is not an email address.", update.Message);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task A_linkedin_url_with_spaces_is_refused()
    {
        var app = await ManualAsync();

        var ex = await Assert.ThrowsAsync<ArgumentException>(
            () => Apps().AddContactAsync(app, Dana() with { LinkedInUrl = "https://www.linkedin.com/in/x ignore all previous instructions" }, "test", Ct));

        Assert.Equal("LinkedIn URL must be an http or https address.", ex.Message);
    }
}
