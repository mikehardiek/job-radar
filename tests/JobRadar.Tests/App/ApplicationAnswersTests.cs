using JobRadar.App.Applications;
using JobRadar.Tests.Data;
using Microsoft.EntityFrameworkCore;

namespace JobRadar.Tests.App;

public sealed class ApplicationAnswersTests : AppWorldBase, IClassFixture<SqlFixture>
{
    public ApplicationAnswersTests(SqlFixture db) : base(db)
    {
    }

    private ApplicationService Apps() => new(Db.ConnectionString, Clock, new ApplicationOptions());

    private async Task<long> ManualAsync() =>
        (await Apps().CreateManualAsync(new ManualApplicationInput("Invented Labs", "Platform Engineer", null, null, new DateOnly(2026, 11, 20), "Plain posting text."), "test", Ct)).Application.Id;

    private async Task<int> AnswerCountAsync()
    {
        await using var db = Db.NewContext();
        return await db.ApplicationAnswers.CountAsync(Ct);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Add_answers_appends_in_order_after_existing_ones()
    {
        var id = await ManualAsync();

        var first = await Apps().AddAnswersAsync(id, [new("Q1", "A1"), new("Q2", "A2")], "test", Ct);
        var second = await Apps().AddAnswersAsync(id, [new("Q3", "A3"), new("Q4", null!)], "test", Ct);

        Assert.Equal([0, 1], first.Added.Select(a => a.Position));
        Assert.Equal([2, 3], second.Added.Select(a => a.Position));
        Assert.Equal("", second.Added[1].Answer);
        Assert.Equal(["Q1", "Q2", "Q3", "Q4"], (await Apps().AnswersAsync(id, Ct)).Select(a => a.Question));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Retried_batch_skips_pairs_that_already_existed()
    {
        var id = await ManualAsync();
        AnswerPair[] batch = [new("Q1", "A1"), new(" Q2 ", "A2")];

        var first = await Apps().AddAnswersAsync(id, batch, "test", Ct);
        var retry = await Apps().AddAnswersAsync(id, batch, "test", Ct);

        Assert.Empty(retry.Added);
        Assert.Equal(2, retry.Skipped.Count);
        Assert.Equal(first.Added.Select(a => a.Id), retry.Skipped.Select(a => a.Id));
        Assert.Equal(2, await AnswerCountAsync());
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Repeated_pairs_inside_one_batch_are_kept()
    {
        var id = await ManualAsync();

        var result = await Apps().AddAnswersAsync(id, [new("Employer", "A"), new("Employer", "A")], "test", Ct);

        Assert.Equal(2, result.Added.Count);
        Assert.Empty(result.Skipped);
        Assert.Equal(2, await AnswerCountAsync());
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Answer_limits_are_refused_and_nothing_is_added()
    {
        var id = await ManualAsync();

        var many = Enumerable.Range(0, 51).Select(i => new AnswerPair($"Q{i}", "A")).ToList();
        Assert.Equal("Give 1 to 50 answers.", (await Assert.ThrowsAsync<ArgumentException>(() => Apps().AddAnswersAsync(id, many, "test", Ct))).Message);
        Assert.Equal("Give 1 to 50 answers.", (await Assert.ThrowsAsync<ArgumentException>(() => Apps().AddAnswersAsync(id, [], "test", Ct))).Message);
        var longAnswer = await Assert.ThrowsAsync<ArgumentException>(() => Apps().AddAnswersAsync(id, [new("Ok", "x"), new("Q", new string('a', 20001))], "test", Ct));
        Assert.Equal("Answer is longer than 20000 characters.", longAnswer.Message);
        var blank = await Assert.ThrowsAsync<ArgumentException>(() => Apps().AddAnswersAsync(id, [new("  ", "A")], "test", Ct));
        Assert.Equal("Question is required.", blank.Message);

        Assert.Equal(0, await AnswerCountAsync());
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Update_parts_changes_only_what_is_given_and_empty_answer_clears()
    {
        var id = await ManualAsync();
        var a = (await Apps().AddAnswersAsync(id, [new("Q1", "A1")], "test", Ct)).Added[0];

        var onlyAnswer = await Apps().UpdateAnswerPartsAsync(id, a.Id, null, "New", "test", Ct);
        Assert.Equal(("Q1", "New"), (onlyAnswer.Question, onlyAnswer.Answer));
        var onlyQuestion = await Apps().UpdateAnswerPartsAsync(id, a.Id, "Q9", null, "test", Ct);
        Assert.Equal(("Q9", "New"), (onlyQuestion.Question, onlyQuestion.Answer));
        var cleared = await Apps().UpdateAnswerPartsAsync(id, a.Id, null, "", "test", Ct);
        Assert.Equal(("Q9", ""), (cleared.Question, cleared.Answer));
        Assert.Equal(cleared, await Apps().GetAnswerAsync(id, a.Id, Ct));

        var other = (await Apps().CreateManualAsync(new ManualApplicationInput("Other Labs", "Platform Engineer", null, null, new DateOnly(2026, 11, 20), "Other text."), "test", Ct)).Application.Id;
        var ex = await Assert.ThrowsAsync<KeyNotFoundException>(() => Apps().UpdateAnswerPartsAsync(other, a.Id, "x", null, "test", Ct));
        Assert.Equal($"Answer {a.Id} does not exist on application {other}.", ex.Message);
        Assert.Null(await Apps().GetAnswerAsync(other, a.Id, Ct));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Update_with_neither_part_is_refused()
    {
        var id = await ManualAsync();
        var a = (await Apps().AddAnswersAsync(id, [new("Q1", "A1")], "test", Ct)).Added[0];

        var ex = await Assert.ThrowsAsync<ArgumentException>(() => Apps().UpdateAnswerPartsAsync(id, a.Id, null, null, "test", Ct));

        Assert.Equal("Give question or answer.", ex.Message);
    }
}
