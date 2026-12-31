using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace JobRadar.Tests.Api;

/// <summary>Posts GraphQL operations the way the front end does (POST, JSON, the preflight header from the client).</summary>
internal static class GraphQLClient
{
    public static Task<HttpResponseMessage> PostAsync(HttpClient client, string query, object? variables = null, CancellationToken ct = default)
        => client.PostAsJsonAsync("/graphql", new { query, variables }, ct);

    /// <summary>The response's JSON root; fails when the status is not 200.</summary>
    public static async Task<JsonElement> RunAsync(HttpClient client, string query, object? variables = null, CancellationToken ct = default)
    {
        var response = await PostAsync(client, query, variables, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{(int)response.StatusCode}: {body}");
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    /// <summary>The <c>data</c> of an operation that must succeed without errors.</summary>
    public static async Task<JsonElement> DataAsync(HttpClient client, string query, object? variables = null, CancellationToken ct = default)
    {
        var root = await RunAsync(client, query, variables, ct);
        Assert.False(root.TryGetProperty("errors", out var errors), errors.ToString());
        return root.GetProperty("data");
    }

    /// <summary>The errors of an operation that must fail (any status); the body is JSON either way.</summary>
    public static async Task<JsonElement> ErrorsAsync(HttpClient client, string query, object? variables = null, CancellationToken ct = default)
    {
        var response = await PostAsync(client, query, variables, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        var root = JsonDocument.Parse(body).RootElement.Clone();
        Assert.True(root.TryGetProperty("errors", out var errors), body);
        Assert.NotEqual(0, errors.GetArrayLength());
        return errors;
    }

    public static string Codes(JsonElement errors)
        => string.Join(",", errors.EnumerateArray().Select(e =>
            e.TryGetProperty("extensions", out var x) && x.TryGetProperty("code", out var c) ? c.GetString() : null));

    public static string Messages(JsonElement errors)
        => string.Join(" | ", errors.EnumerateArray().Select(e => e.GetProperty("message").GetString()));
}
