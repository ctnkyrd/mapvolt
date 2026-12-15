using System.Buffers;
using System.Globalization;
using Mapvolt.Core;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;

namespace Mapvolt.Host;

/// <summary>The mark of a route that reads no key: the health checks and the start page.</summary>
internal sealed class ReadsNoKey;

/// <summary>What the access step found for one request, for the answer and for the module that asks.</summary>
internal sealed class AccessFinding
{
    /// <summary>The client of a valid key, or null.</summary>
    public string? Client { get; init; }

    /// <summary>Two headers, another scheme, a broken or unknown key, an expired or revoked one, or a key in the address.</summary>
    public bool NoValidKey { get; init; }

    /// <summary>An Authorization header or a key parameter: a cache of the client may store the request headers.</summary>
    public bool Credential { get; init; }

    /// <summary>The snapshot at the step had clients.</summary>
    public bool ClientsAtStep { get; init; }
}

/// <summary>
/// Finds out who asks, before routing is finished with the request: one <c>Authorization</c> header, <c>Basic</c> or
/// <c>Bearer</c>, at most 1,024 characters, decoded on the stack and looked up in the file of keys. It only notes what
/// it found. The module takes its own snapshot and asks <see cref="ClientOf"/>, so no answer here can come from another
/// snapshot than the one the module uses. The step also adds the headers that keep a cache from storing a key or an
/// answer meant for one client, and it refuses to serve a route that does not say whether it asks.
/// </summary>
internal sealed partial class AccessStep
{
    /// <summary>The one text for a request that has no valid key. It never repeats what was sent.</summary>
    public const string NoValidKey =
        "The request has no valid access key. Send one key as the password of HTTP Basic or as a Bearer token, "
        + "in one Authorization header of at most 1,024 characters, never in the address.";

    private const int LongestHeader = 1024;

    // Base64 of 1,024 characters, with the scheme in front, is at most 768 bytes.
    private const int LongestDecoded = 768;

    private static readonly SearchValues<char> StandardBase64 = SearchValues.Create(
        "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/"
    );

    // Both are always sent: QGIS asks for a name and a password only if it sees Basic.
    private static readonly StringValues Challenges = new([
        "Basic realm=\"Mapvolt\", charset=\"UTF-8\"",
        "Bearer realm=\"Mapvolt\"",
    ]);

    private readonly ServerState _state;
    private readonly ILogger _logger;
    private readonly Func<object, Task> _start;

    public AccessStep(ServerState state, ILogger logger)
    {
        _state = state;
        _logger = logger;
        _start = Start;
    }

    public RequestDelegate Wrap(RequestDelegate next) => context => Invoke(context, next);

    /// <summary>
    /// The client that the step found, for <c>WmsOptions.Client</c> and <c>WfsOptions.Client</c>: null for nobody.
    /// </summary>
    /// <exception cref="MapvoltException">The request has no valid key.</exception>
    public string? ClientOf(HttpContext context) =>
        context.Features.Get<AccessFinding>() switch
        {
            null => null,
            { NoValidKey: true } => throw new MapvoltException(ErrorKind.Unauthenticated, NoValidKey),
            var finding => finding.Client,
        };

    private Task Invoke(HttpContext context, RequestDelegate next)
    {
        var request = context.Request;
        var endpoint = context.GetEndpoint();
        var open = endpoint?.Metadata.GetMetadata<ReadsNoKey>() is not null;
        var clients = _state.Current?.Clients.Count > 0;
        var header = request.Headers.Authorization;
        var inAddress = NoteKeyInAddress(request.QueryString, open);
        // Whether the answer needs the headers is decided again when it starts, for the snapshot of that moment.
        context.Response.OnStarting(_start, context);

        if (header.Count > 0 || inAddress || clients)
        {
            string? client = null;
            // Every credential is looked up, whatever the snapshot says: the snapshot of the module may be another.
            var noValidKey = !open && (inAddress || (header.Count > 0 && !TryRead(header, out client)));
            context.Features.Set(
                new AccessFinding
                {
                    Client = client,
                    NoValidKey = noValidKey,
                    Credential = header.Count > 0 || inAddress,
                    ClientsAtStep = clients,
                }
            );
        }

        // Only a route of the application can be unmarked: the 405 of the framework is not a RouteEndpoint.
        if (clients && !open && endpoint is RouteEndpoint route && route.Metadata.GetMetadata<AsksRights>() is null)
        {
            Unmarked(request.Method, route.RoutePattern.RawText ?? route.DisplayName ?? "");
            context.Response.StatusCode = StatusCodes.Status500InternalServerError;
            context.Response.ContentLength = 0;
            return Task.CompletedTask;
        }
        return next(context);
    }

    /// <summary>
    /// The name <c>key</c> in any letter case is reserved: a key in the address would be kept by proxies and logs. If the
    /// value is a key of the file, valid or not, one warning names its id.
    /// </summary>
    private bool NoteKeyInAddress(QueryString query, bool open)
    {
        var rest = query.Value.AsSpan();
        var found = false;
        var warned = open;
        while (!rest.IsEmpty)
        {
            var end = rest.IndexOf('&');
            var pair = end < 0 ? rest : rest[..end];
            rest = end < 0 ? default : rest[(end + 1)..];
            if (pair.StartsWith("?"))
            {
                pair = pair[1..];
            }
            var equals = pair.IndexOf('=');
            if (!IsKeyName(equals < 0 ? pair : pair[..equals]))
            {
                continue;
            }
            found = true;
            if (
                !warned
                && equals >= 0
                && _state.Keys is { } keys
                && keys.TryKnow(pair[(equals + 1)..], out var id, out var who)
            )
            {
                warned = true;
                KeyInAddress(id, who);
            }
        }
        return found;
    }

    /// <summary>The name after decoding percent escapes, which the module also does.</summary>
    private static bool IsKeyName(ReadOnlySpan<char> name)
    {
        // Three letters, each at most three characters when escaped.
        if (name.Length is < 3 or > 9)
        {
            return false;
        }
        Span<char> plain = stackalloc char[3];
        var count = 0;
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (c == '%')
            {
                if (
                    i + 2 >= name.Length
                    || !byte.TryParse(
                        name.Slice(i + 1, 2),
                        NumberStyles.AllowHexSpecifier,
                        CultureInfo.InvariantCulture,
                        out var b
                    )
                )
                {
                    return false;
                }
                c = (char)b;
                i += 2;
            }
            if (count == plain.Length)
            {
                return false;
            }
            plain[count++] = c;
        }
        return count == 3 && SameLetters(plain, "key");
    }

    /// <summary>ASCII letters only: the case rule of the scheme names is not that of any culture.</summary>
    private static bool SameLetters(ReadOnlySpan<char> text, ReadOnlySpan<char> lower)
    {
        if (text.Length != lower.Length)
        {
            return false;
        }
        for (var i = 0; i < text.Length; i++)
        {
            if ((text[i] | 0x20) != lower[i])
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// <c>Basic</c> or <c>Bearer</c>, then one or more spaces, then one token and nothing after it. Bearer: the token is the
    /// key. Basic: the password, everything after the first colon, is the key. Nothing here allocates.
    /// </summary>
    private bool TryRead(StringValues header, out string? client)
    {
        client = null;
        if (header.Count != 1 || header[0] is not { Length: <= LongestHeader } value || _state.Keys is not { } keys)
        {
            return false;
        }
        var text = value.AsSpan();
        var space = text.IndexOf(' ');
        if (space < 0)
        {
            return false;
        }
        var token = text[space..].TrimStart(' ');
        if (token.IsEmpty || token.IndexOfAny(' ', '\t') >= 0)
        {
            return false;
        }
        var scheme = text[..space];
        if (SameLetters(scheme, "bearer"))
        {
            client = keys.ClientOf(token);
        }
        else if (SameLetters(scheme, "basic"))
        {
            Span<char> key = stackalloc char[AccessKey.Length];
            client = PasswordOf(token, key) ? keys.ClientOf(key) : null;
        }
        return client is not null;
    }

    /// <summary>
    /// Standard Base64, padded to a multiple of 4. White space is refused before decoding, because the decoder skips it.
    /// </summary>
    private static bool PasswordOf(ReadOnlySpan<char> token, Span<char> key)
    {
        var body = token.TrimEnd('=');
        if (token.Length % 4 != 0 || token.Length - body.Length > 2 || body.ContainsAnyExcept(StandardBase64))
        {
            return false;
        }
        Span<byte> bytes = stackalloc byte[LongestDecoded];
        if (!Convert.TryFromBase64Chars(token, bytes, out var written))
        {
            return false;
        }
        var decoded = bytes[..written];
        var colon = decoded.IndexOf((byte)':');
        return colon >= 0
            && decoded.Length - colon - 1 == key.Length
            && System.Text.Ascii.ToUtf16(decoded[(colon + 1)..], key, out _) == OperationStatus.Done;
    }

    /// <summary>
    /// Only makes a cache rule stricter. A credential: no-store. Clients: the answer depends on Authorization. No-store
    /// is always with <c>Expires: 0</c>, for a cache that ignores Cache-Control.
    /// </summary>
    private Task Start(object state)
    {
        var context = (HttpContext)state;
        var finding = context.Features.Get<AccessFinding>();
        var credential = finding?.Credential == true;
        var clients = finding?.ClientsAtStep == true || _state.Current?.Clients.Count > 0;
        if (!credential && !clients)
        {
            return Task.CompletedTask;
        }

        var response = context.Response;
        var headers = response.Headers;
        headers["Referrer-Policy"] = "no-referrer";
        if (clients && !Has(headers.Vary, "Authorization"))
        {
            headers.Append("Vary", "Authorization");
        }
        if (credential && !Has(headers.CacheControl, "no-store"))
        {
            headers.CacheControl = "no-store";
        }
        if (Has(headers.CacheControl, "no-store"))
        {
            headers.Expires = "0";
        }
        if (response.StatusCode == StatusCodes.Status401Unauthorized)
        {
            headers.WWWAuthenticate = Challenges;
        }
        return Task.CompletedTask;
    }

    private static bool Has(StringValues values, string token) =>
        values.Count > 0 && values.ToString().Contains(token, StringComparison.OrdinalIgnoreCase);

    [LoggerMessage(
        LogLevel.Warning,
        "access: the key {Id} of client {Client} was sent in the address of a request. Proxies and access logs on the way "
            + "may now hold it: revoke it, and send keys only in the Authorization header."
    )]
    private partial void KeyInAddress(string id, string client);

    [LoggerMessage(
        LogLevel.Error,
        "access: the route {Method} {Pattern} is neither open nor marked AsksRights, so it is answered with 500 while "
            + "clients exist."
    )]
    private partial void Unmarked(string method, string pattern);
}
