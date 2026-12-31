using System.Net;
using System.Text.Json;
using JobRadar.Screening;

namespace JobRadar.Tests.Screening;

public sealed class AnthropicResponseTests
{
    private const string Model = "claude-haiku-5-5";

    private static ModelRequest Request() =>
        new("role", ScreeningPrompts.Role, true, "<posting>\nTitle: Engineer\n</posting>", ScreeningPrompts.RoleSchema, "low", 4000);

    private static AnthropicScreeningModel Adapter(HttpMessageHandler handler, TimeSpan? timeout = null) =>
        new("test-key", Model, timeout ?? TimeSpan.FromSeconds(30), handler);

    private static StubHandler Status(HttpStatusCode status, string type = "api_error") =>
        StubHandler.Json(status, $$$"""{"type":"error","error":{"type":"{{{type}}}","message":"stub"}}""");

    private static string Message(string stopReason, string text) => $$$"""
        {"id":"msg_test","type":"message","role":"assistant","model":"{{{Model}}}",
         "content":[{"type":"text","text":{{{JsonSerializer.Serialize(text)}}}}],
         "stop_reason":"{{{stopReason}}}","stop_sequence":null,
         "usage":{"input_tokens":1000,"output_tokens":200,"cache_creation_input_tokens":3000,"cache_read_input_tokens":500}}
        """;

    [Fact]
    public async Task Response_maps_text_usage_and_stop_reason()
    {
        var handler = StubHandler.Json(HttpStatusCode.OK, Message("end_turn", """{"role_family":"other"}"""));
        var model = Adapter(handler);

        var result = await model.CallAsync(Request(), TestContext.Current.CancellationToken);

        Assert.Null(result.Error);
        Assert.Equal("end_turn", result.StopReason);
        Assert.Equal("""{"role_family":"other"}""", result.Text);
        Assert.True(result.UsageKnown);
        Assert.Equal(1000, result.InputTokens);
        Assert.Equal(200, result.OutputTokens);
        Assert.Equal(3000, result.CacheWriteTokens);
        Assert.Equal(500, result.CacheReadTokens);
        Assert.Equal(ModelPricing.Cost(FakeScreeningModel.Prices, 1000, 200, 3000, 500), result.CostUsd);
        Assert.Equal(Model, model.ModelId);
        Assert.Contains("\"claude-haiku-5-5\"", Assert.Single(handler.Bodies));
    }

    [Fact]
    public async Task Max_tokens_response_maps_to_max_tokens()
    {
        var model = Adapter(StubHandler.Json(HttpStatusCode.OK, Message("max_tokens", "{\"role_")));

        var result = await model.CallAsync(Request(), TestContext.Current.CancellationToken);

        Assert.Equal("max_tokens", result.StopReason);
        Assert.Null(result.Error);
        Assert.True(result.UsageKnown);
    }

    [Fact]
    public async Task Refusal_response_maps_to_refusal()
    {
        var model = Adapter(StubHandler.Json(HttpStatusCode.OK, Message("refusal", "")));

        var result = await model.CallAsync(Request(), TestContext.Current.CancellationToken);

        Assert.Equal("refusal", result.StopReason);
    }

    [Fact]
    public async Task Server_error_maps_to_error()
    {
        var handler = StubHandler.Json(HttpStatusCode.InternalServerError, """{"type":"error","error":{"type":"api_error","message":"boom"}}""");
        var model = Adapter(handler);

        var result = await model.CallAsync(Request(), TestContext.Current.CancellationToken);

        Assert.False(string.IsNullOrEmpty(result.Error));
        Assert.Equal("error", result.StopReason);
        Assert.False(result.UsageKnown);
        Assert.Null(result.Text);
        Assert.Single(handler.Bodies);
    }

    [Fact]
    public async Task Transport_failure_maps_to_error_without_throwing()
    {
        var model = Adapter(new StubHandler(_ => throw new HttpRequestException("no route")));

        var result = await model.CallAsync(Request(), TestContext.Current.CancellationToken);

        Assert.False(string.IsNullOrEmpty(result.Error));
        Assert.Equal("error", result.StopReason);
        Assert.False(result.UsageKnown);
    }

    [Fact]
    public async Task Malformed_body_maps_to_error_without_throwing()
    {
        var model = Adapter(StubHandler.Json(HttpStatusCode.OK, "not json"));

        var result = await model.CallAsync(Request(), TestContext.Current.CancellationToken);

        Assert.Equal("error", result.StopReason);
        Assert.False(result.UsageKnown);
        Assert.False(string.IsNullOrEmpty(result.Error));
    }

    [Fact]
    public async Task Cancellation_during_call_throws()
    {
        using var cts = new CancellationTokenSource();
        var model = Adapter(new StubHandler(_ =>
        {
            cts.Cancel();
            throw new TaskCanceledException("cancelled mid call");
        }));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => model.CallAsync(Request(), cts.Token));
    }

    [Fact]
    public async Task Timeout_without_caller_cancel_maps_to_error()
    {
        var model = Adapter(new StubHandler(_ => throw new TaskCanceledException("timed out")));

        var result = await model.CallAsync(Request(), TestContext.Current.CancellationToken);

        Assert.False(string.IsNullOrEmpty(result.Error));
        Assert.Equal("error", result.StopReason);
        Assert.False(result.UsageKnown);
    }

    [Fact]
    public async Task Long_error_is_truncated()
    {
        var body = $$$"""{"type":"error","error":{"type":"api_error","message":"{{{new string('x', 2000)}}}"}}""";
        var model = Adapter(StubHandler.Json(HttpStatusCode.InternalServerError, body));

        var result = await model.CallAsync(Request(), TestContext.Current.CancellationToken);

        Assert.NotNull(result.Error);
        Assert.Equal(500, result.Error!.Length);
    }

    [Theory]
    [InlineData("")]
    [InlineData("x")]
    public async Task Truncated_error_never_ends_in_half_an_emoji(string pad)
    {
        // One of the two pads puts the 500-char cut inside an emoji, whatever the exception's type name is.
        var message = pad + string.Concat(Enumerable.Repeat("\U0001F600", 400));
        var body = $$$"""{"type":"error","error":{"type":"api_error","message":"{{{message}}}"}}""";
        var model = Adapter(StubHandler.Json(HttpStatusCode.InternalServerError, body));

        var result = await model.CallAsync(Request(), TestContext.Current.CancellationToken);

        Assert.NotNull(result.Error);
        Assert.InRange(result.Error!.Length, AnthropicScreeningModel.MaxErrorLength - 1, AnthropicScreeningModel.MaxErrorLength);
        Assert.False(char.IsHighSurrogate(result.Error[^1]));
    }

    [Fact]
    public async Task Caller_cancellation_throws()
    {
        var model = Adapter(StubHandler.Json(HttpStatusCode.OK, Message("end_turn", "{}")));
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => model.CallAsync(Request(), cts.Token));
    }

    [Fact]
    public async Task Status_400_is_rejected()
    {
        var result = await Adapter(Status(HttpStatusCode.BadRequest, "invalid_request_error")).CallAsync(Request(), TestContext.Current.CancellationToken);

        Assert.Equal(("error", FailureKind.Rejected, (int?)400), (result.StopReason, result.Failure, result.HttpStatus));
    }

    [Fact]
    public async Task Status_529_is_rejected()
    {
        var result = await Adapter(Status((HttpStatusCode)529, "overloaded_error")).CallAsync(Request(), TestContext.Current.CancellationToken);

        Assert.Equal((FailureKind.Rejected, (int?)529), (result.Failure, result.HttpStatus));
    }

    [Fact]
    public async Task Status_502_is_maybe_billed()
    {
        var result = await Adapter(Status(HttpStatusCode.BadGateway)).CallAsync(Request(), TestContext.Current.CancellationToken);

        Assert.Equal((FailureKind.MaybeBilled, (int?)502), (result.Failure, result.HttpStatus));
    }

    [Fact]
    public async Task Status_200_with_bad_body_is_maybe_billed()
    {
        var result = await Adapter(StubHandler.Json(HttpStatusCode.OK, "not json")).CallAsync(Request(), TestContext.Current.CancellationToken);

        Assert.Equal(("error", FailureKind.MaybeBilled, (int?)200), (result.StopReason, result.Failure, result.HttpStatus));
        Assert.False(result.UsageKnown);
    }

    [Fact]
    public async Task Timeout_is_maybe_billed()
    {
        var handler = new StubHandler(async (_, token) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new InvalidOperationException("unreachable");
        });

        var result = await Adapter(handler, TimeSpan.FromMilliseconds(200)).CallAsync(Request(), TestContext.Current.CancellationToken);

        Assert.Equal(("error", FailureKind.MaybeBilled, (int?)null), (result.StopReason, result.Failure, result.HttpStatus));
        Assert.Single(handler.Bodies);
    }

    [Fact]
    public async Task Connection_error_is_not_sent()
    {
        var handler = new StubHandler(_ => throw new HttpRequestException(HttpRequestError.ConnectionError, "refused"));

        var result = await Adapter(handler).CallAsync(Request(), TestContext.Current.CancellationToken);

        Assert.Equal(("error", FailureKind.NotSent, (int?)null), (result.StopReason, result.Failure, result.HttpStatus));
    }

    [Fact]
    public async Task Bad_schema_is_not_sent()
    {
        var handler = StubHandler.Json(HttpStatusCode.OK, Message("end_turn", "{}"));

        var result = await Adapter(handler).CallAsync(Request() with { SchemaJson = "not json" }, TestContext.Current.CancellationToken);

        Assert.Equal(("error", FailureKind.NotSent), (result.StopReason, result.Failure));
        Assert.Empty(handler.Bodies);
    }

    [Fact]
    public async Task Sdk_does_not_retry()
    {
        var handler = Status(HttpStatusCode.InternalServerError);

        var result = await Adapter(handler).CallAsync(Request(), TestContext.Current.CancellationToken);

        Assert.Equal((FailureKind.MaybeBilled, (int?)500), (result.Failure, result.HttpStatus));
        Assert.Single(handler.Bodies);
    }

    [Fact]
    public async Task Retry_after_is_recorded()
    {
        var handler = new StubHandler(_ =>
        {
            var limited = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent("""{"type":"error","error":{"type":"rate_limit_error","message":"slow down"}}""",
                    System.Text.Encoding.UTF8, "application/json"),
            };
            limited.Headers.TryAddWithoutValidation("retry-after", "7");
            return limited;
        });

        var result = await Adapter(handler).CallAsync(Request(), TestContext.Current.CancellationToken);

        Assert.Equal((FailureKind.Rejected, (int?)429, (TimeSpan?)TimeSpan.FromSeconds(7)), (result.Failure, result.HttpStatus, result.RetryAfter));
        Assert.Single(handler.Bodies);
    }

    [Fact]
    public async Task Answer_has_no_failure()
    {
        var result = await Adapter(StubHandler.Json(HttpStatusCode.OK, Message("end_turn", "{}"))).CallAsync(Request(), TestContext.Current.CancellationToken);

        Assert.Equal((FailureKind.None, (int?)200, (TimeSpan?)null), (result.Failure, result.HttpStatus, result.RetryAfter));
    }
}
