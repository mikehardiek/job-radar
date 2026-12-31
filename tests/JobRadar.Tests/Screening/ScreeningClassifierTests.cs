using JobRadar.Data.Entities;
using JobRadar.Screening;

namespace JobRadar.Tests.Screening;

public sealed class ScreeningClassifierTests
{
    private static ModelResult Result(string? text, string stop, string? error = null) =>
        new(text, stop, 10, 5, 0, 0, 0.000001m, UsageKnown: error is null, Error: error);

    private static bool Parses(string text) => text == "good";

    [Fact]
    public void End_turn_with_parseable_text_is_ok()
    {
        Assert.Equal(new ScreeningClassification(ScreeningStates.Ok, null, true), ScreeningClassifier.Classify(Result("good", "end_turn"), Parses, true));
    }

    [Fact]
    public void End_turn_with_unparseable_text_is_an_invalid_answer()
    {
        Assert.Equal(new ScreeningClassification(ScreeningStates.Retry, "invalid answer", true),
            ScreeningClassifier.Classify(Result("bad", "end_turn"), Parses, true));
        Assert.Equal(new ScreeningClassification(ScreeningStates.Retry, "invalid answer", true),
            ScreeningClassifier.Classify(Result(null, "end_turn"), Parses, true));
    }

    [Theory]
    [InlineData("max_tokens")]
    [InlineData("refusal")]
    public void Max_tokens_and_refusal_count_even_with_parseable_text(string stop)
    {
        Assert.Equal(new ScreeningClassification(ScreeningStates.Retry, stop, true), ScreeningClassifier.Classify(Result("good", stop), Parses, true));
    }

    [Fact]
    public void Unknown_stop_reason_is_an_invalid_answer()
    {
        Assert.Equal(new ScreeningClassification(ScreeningStates.Retry, "invalid answer", true),
            ScreeningClassifier.Classify(Result("good", "pause_turn"), Parses, true));
    }

    [Fact]
    public void Error_does_not_count_and_keeps_a_short_message()
    {
        var c = ScreeningClassifier.Classify(ModelResult.Failed("HttpRequestException: connection reset", FailureKind.NotSent), Parses, true);

        Assert.Equal(new ScreeningClassification(ScreeningStates.Retry, "error: HttpRequestException: connection reset", false), c);
    }

    [Fact]
    public void Shortened_error_never_splits_an_emoji()
    {
        var max = ScreeningClassifier.MaxReasonLength - "error: ".Length;
        // The cut point falls between the two halves of the emoji.
        var c = ScreeningClassifier.Classify(ModelResult.Failed(new string('x', max - 1) + "\U0001F600" + " tail", FailureKind.NotSent), Parses, true);

        Assert.Equal("error: " + new string('x', max - 1), c.Reason);
        Assert.False(char.IsHighSurrogate(c.Reason![^1]));
    }

    [Fact]
    public void Long_or_multiline_error_is_shortened_to_one_line()
    {
        var c = ScreeningClassifier.Classify(ModelResult.Failed("first line\r\nsecond " + new string('x', 1000), FailureKind.NotSent), Parses, true);

        Assert.StartsWith("error: first line second x", c.Reason);
        Assert.DoesNotContain('\n', c.Reason!);
        Assert.True(c.Reason!.Length <= ScreeningClassifier.MaxReasonLength);
        Assert.False(c.CountsAsAttempt);
    }

    private static bool Counts(ModelResult r, bool kindHasAnswered) => ScreeningClassifier.Classify(r, Parses, kindHasAnswered).CountsAsAttempt;

    [Theory]
    [InlineData(400)]
    [InlineData(413)]
    [InlineData(422)]
    public void Rejection_counts_only_after_an_answer(int status)
    {
        var r = ModelResult.Failed("bad request", FailureKind.Rejected, status);

        Assert.False(Counts(r, kindHasAnswered: false));
        Assert.True(Counts(r, kindHasAnswered: true));
        Assert.Equal(ScreeningStates.Retry, ScreeningClassifier.Classify(r, Parses, true).State);
    }

    [Fact]
    public void Maybe_billed_without_a_status_counts_only_after_an_answer()
    {
        var r = ModelResult.Failed("timed out", FailureKind.MaybeBilled);

        Assert.False(Counts(r, kindHasAnswered: false));
        Assert.True(Counts(r, kindHasAnswered: true));
    }

    [Theory]
    [InlineData(200)]
    [InlineData(204)]
    [InlineData(302)]
    public void Maybe_billed_after_a_status_below_400_counts_before_any_answer(int status)
    {
        // A status below 400 already proves the key, the account and the request are fine.
        var r = ModelResult.Failed("unreadable body", FailureKind.MaybeBilled, status);

        Assert.True(Counts(r, kindHasAnswered: false));
        Assert.True(Counts(r, kindHasAnswered: true));
    }

    [Theory]
    [InlineData(FailureKind.Rejected, 401)]
    [InlineData(FailureKind.Rejected, 403)]
    [InlineData(FailureKind.Rejected, 408)]
    [InlineData(FailureKind.Rejected, 409)]
    [InlineData(FailureKind.Rejected, 429)]
    [InlineData(FailureKind.Rejected, 529)]
    [InlineData(FailureKind.MaybeBilled, 500)]
    [InlineData(FailureKind.MaybeBilled, 502)]
    [InlineData(FailureKind.MaybeBilled, 503)]
    [InlineData(FailureKind.NotSent, null)]
    public void Status_401_403_429_5xx_and_not_sent_never_count(FailureKind kind, int? status)
    {
        var r = ModelResult.Failed("failed", kind, status);

        Assert.False(Counts(r, kindHasAnswered: false));
        Assert.False(Counts(r, kindHasAnswered: true));
    }

    [Theory]
    [InlineData("end_turn")]
    [InlineData("max_tokens")]
    [InlineData("refusal")]
    public void Answers_count_whether_or_not_the_run_has_answered(string stop)
    {
        Assert.True(Counts(Result("good", stop), kindHasAnswered: false));
    }
}
