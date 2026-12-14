using System.Net;
using Mapvolt.Core;
using Microsoft.AspNetCore.Http;

namespace Mapvolt.Protocols.Wms;

/// <summary>
/// The address under which clients reach the server, without a slash at the end. Section 1.2:
/// <c>public_url</c>, then the forwarded headers of a trusted proxy, then the request itself.
/// </summary>
public static class PublicAddress
{
    private const int LongestHost = 261; // a name of 255 characters, a colon and a port
    private const int LongestPrefix = 256;

    public static string Of(HttpContext context, ServerSettings server)
    {
        if (server.PublicUrl is { } configured)
        {
            return configured.GetLeftPart(UriPartial.Path).TrimEnd('/');
        }

        var request = context.Request;
        var scheme = request.Scheme;
        var host = request.Host.Value;
        var prefix = "";
        if (IsTrusted(context.Connection.RemoteIpAddress, server))
        {
            // What cannot be an address is passed over, as if the header were missing.
            scheme = Last(request, "X-Forwarded-Proto") is { } proto && IsScheme(proto) ? proto : scheme;
            host = Last(request, "X-Forwarded-Host") is { } forwarded && IsHost(forwarded) ? forwarded : host;
            prefix = Last(request, "X-Forwarded-Prefix") is { } path && IsPath(path) ? path.TrimEnd('/') : prefix;
        }
        if (host is null || !IsHost(host))
        {
            host = LocalHost(context.Connection);
        }
        return $"{scheme.ToLowerInvariant()}://{host}{prefix}{request.PathBase.ToUriComponent().TrimEnd('/')}";
    }

    private static bool IsTrusted(IPAddress? sender, ServerSettings server)
    {
        if (sender is null || server.TrustedProxies.IsDefaultOrEmpty)
        {
            return false;
        }
        var address = sender.IsIPv4MappedToIPv6 ? sender.MapToIPv4() : sender;
        return server.TrustedProxies.Any(network => network.Contains(address));
    }

    /// <summary>
    /// Some proxies add their value behind the one they received. Only the last one certainly comes from the
    /// trusted proxy; everything before it may have been sent by the client.
    /// </summary>
    private static string? Last(HttpRequest request, string header)
    {
        var values = request.Headers[header];
        return values.Count == 0 ? null : values[^1]?.Split(',')[^1].Trim();
    }

    private static bool IsScheme(string text) =>
        text.Equals("http", StringComparison.OrdinalIgnoreCase)
        || text.Equals("https", StringComparison.OrdinalIgnoreCase);

    private static bool IsHost(string text) =>
        text.Length is > 0 and <= LongestHost
        && text.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or ':' or '[' or ']')
        && Uri.TryCreate($"http://{text}/", UriKind.Absolute, out _);

    private static bool IsPath(string text) =>
        text.Length is > 0 and <= LongestPrefix
        && text[0] == '/'
        && text.All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '.' or '-' or '_' or '~' or '%');

    private static string LocalHost(ConnectionInfo connection) =>
        connection.LocalIpAddress is { } address
            ? new IPEndPoint(address, connection.LocalPort).ToString()
            : "localhost";
}
