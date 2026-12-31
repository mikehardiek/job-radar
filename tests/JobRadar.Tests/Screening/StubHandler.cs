using System.Net;
using System.Text;

namespace JobRadar.Tests.Screening;

/// <summary>Answers every HTTP request from a function so no test reaches the network; records request bodies.</summary>
internal sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
{
    private readonly List<string> bodies = [];

    public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : this((r, _) => Task.FromResult(respond(r)))
    {
    }

    public IReadOnlyList<string> Bodies
    {
        get { lock (bodies) return [.. bodies]; }
    }

    public static StubHandler Json(HttpStatusCode status, string body) =>
        new(_ => new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
        lock (bodies) bodies.Add(body);
        return await respond(request, cancellationToken);
    }
}
