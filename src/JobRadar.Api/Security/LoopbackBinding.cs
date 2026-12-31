using System.Net;

namespace JobRadar.Api.Security;

/// <summary>
/// The one address Kestrel listens on: <c>Web:Url</c> (default <see cref="DefaultUrl"/>). Only plain http on a loopback
/// host (127.0.0.1, ::1 or localhost) is accepted; phone access goes through <c>tailscale serve</c>, which proxies to it.
/// </summary>
public static class LoopbackBinding
{
    public const string Key = "Web:Url";
    public const string DefaultUrl = "http://127.0.0.1:5080";

    /// <summary>The configured URL, or an <see cref="InvalidOperationException"/> when it is not http on a loopback host.</summary>
    public static Uri Resolve(IConfiguration configuration)
    {
        var raw = configuration[Key];
        var text = string.IsNullOrWhiteSpace(raw) ? DefaultUrl : raw.Trim();
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttp)
        {
            throw new InvalidOperationException($"{Key} must be an http URL on a loopback address (127.0.0.1, ::1 or localhost); got '{text}'.");
        }

        var loopback = uri.IsLoopback
                       && (string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase)
                           || (IPAddress.TryParse(uri.Host.Trim('[', ']'), out var ip) && IPAddress.IsLoopback(ip)));
        if (!loopback || uri.AbsolutePath != "/")
        {
            throw new InvalidOperationException($"{Key} must be an http URL on a loopback address (127.0.0.1, ::1 or localhost) with no path; got '{text}'.");
        }

        return uri;
    }

    /// <summary>Kestrel listens on exactly the resolved address; nothing else is bound.</summary>
    public static void Listen(Microsoft.AspNetCore.Server.Kestrel.Core.KestrelServerOptions kestrel, Uri uri)
    {
        if (string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            kestrel.ListenLocalhost(uri.Port);
        }
        else
        {
            kestrel.Listen(IPAddress.Parse(uri.Host.Trim('[', ']')), uri.Port);
        }
    }

    /// <summary>
    /// Checked after the server starts: every address it actually bound must be loopback (and there must be one), whatever
    /// hosting setting produced it. Throws <see cref="InvalidOperationException"/> otherwise.
    /// </summary>
    public static void EnsureAllLoopback(IEnumerable<string> addresses)
    {
        var all = addresses.ToList();
        if (all.Count == 0)
        {
            throw new InvalidOperationException("The server reported no bound address; expected one loopback address.");
        }

        var wide = all.Where(a => !IsLoopbackAddress(a)).ToList();
        if (wide.Count > 0)
        {
            throw new InvalidOperationException($"The server bound a non-loopback address ({string.Join(", ", wide)}); only loopback is allowed.");
        }
    }

    private static bool IsLoopbackAddress(string address)
        => Uri.TryCreate(address, UriKind.Absolute, out var uri)
           && (string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase)
               || (IPAddress.TryParse(uri.Host.Trim('[', ']'), out var ip) && IPAddress.IsLoopback(ip)));
}
