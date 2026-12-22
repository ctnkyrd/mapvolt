using System.Buffers;
using System.Collections.Concurrent;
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

    private static readonly TimeSpan LineEvery = TimeSpan.FromMinutes(1);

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

    private readonly Func<ServerState> _active;
    private readonly ILogger _logger;
    private readonly Func<object, Task> _start;
    private readonly TimerCallback _writeFailures;

    // Requests refused for want of a valid key since the last line, and whether a timer waits to write it.
    private int _failed;
    private int _armed;
    private int _stopped;
    private ITimer? _timer;

    // The routes that the guard has named, one line each.
    private readonly ConcurrentDictionary<Endpoint, byte> _named = new();

    // Key id to the time of its last line and the requests counted since. Only ids of the applied key state, and it is
    // emptied when a new state is published, so it never holds more ids than one file has lines.
    private readonly Lock _lines = new();
    private readonly Dictionary<string, (long Time, int Count)> _last = new(StringComparer.Ordinal);
    private object? _lastFor;

    /// <param name="active">
    /// The state of the active configuration. A request may see two of them if a switch comes in between: that is safe,
    /// because the module asks for rights in its own snapshot.
    /// </param>
    public AccessStep(Func<ServerState> active, ILogger logger)
    {
        _active = active;
        _logger = logger;
        _start = Start;
        _writeFailures = WriteFailures;
    }

    public RequestDelegate Wrap(RequestDelegate next) => context => Invoke(context, next);

    /// <summary>
    /// The client that the step found, for <c>WmsOptions.Client</c> and <c>WfsOptions.Client</c>: null for nobody.
    /// </summary>
    /// <exception cref="MapvoltException">The request has no valid key.</exception>
    public string? ClientOf(HttpContext context)
    {
        switch (context.Features.Get<AccessFinding>())
        {
            case null:
                return null;
            case { NoValidKey: true }:
                CountFailure();
                throw new MapvoltException(ErrorKind.Unauthenticated, NoValidKey);
            case var finding:
                return finding.Client;
        }
    }

    /// <summary>
    /// A request that a module refused for want of a valid key. The first one after a line starts a timer of a minute;
    /// the line says how many came, and a minute with none writes nothing. No count is lost, also when no request follows.
    /// </summary>
    private void CountFailure()
    {
        Interlocked.Increment(ref _failed);
        if (Volatile.Read(ref _stopped) == 0 && Interlocked.CompareExchange(ref _armed, 1, 0) == 0)
        {
            var clock = _active().Keys?.Clock ?? TimeProvider.System;
            _timer = clock.CreateTimer(_writeFailures, null, LineEvery, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>At a stop: the pending count is written once, and no timer writes after it.</summary>
    public void Stop()
    {
        Volatile.Write(ref _stopped, 1);
        _timer?.Dispose();
        WriteFailures(null);
    }

    private void WriteFailures(object? unused)
    {
        // Open to the next failure first: one that comes now arms a timer of its own, and this line may count it too.
        Volatile.Write(ref _armed, 0);
        if (Interlocked.Exchange(ref _failed, 0) is var count and > 0)
        {
            var problem = _active().Keys is { IsStale: true } stale ? stale.Problem : null;
            FailedKeys(count, problem is null ? "" : " " + problem);
        }
    }

    private Task Invoke(HttpContext context, RequestDelegate next)
    {
        var request = context.Request;
        var endpoint = context.GetEndpoint();
        var open = endpoint?.Metadata.GetMetadata<ReadsNoKey>() is not null;
        var clients = _active().Current?.Clients.Count > 0;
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

        // No route: a branch or a middleware after this step would answer without having asked for rights.
        if (clients && endpoint is null)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return Task.CompletedTask;
        }

        // Only a route of the application can be unmarked: the 405 of the framework is not a RouteEndpoint.
        if (clients && !open && endpoint is RouteEndpoint route && route.Metadata.GetMetadata<AsksRights>() is null)
        {
            if (_named.TryAdd(route, 0))
            {
                // What the route offers, never what the client sent.
                var methods = route.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods;
                Unmarked(
                    methods is { Count: > 0 } ? string.Join(", ", methods) : "ANY",
                    route.RoutePattern.RawText ?? route.DisplayName ?? ""
                );
            }
            context.Response.StatusCode = StatusCodes.Status500InternalServerError;
            context.Response.ContentLength = 0;
            return Task.CompletedTask;
        }
        return next(context);
    }

    /// <summary>
    /// The name <c>key</c> in any letter case is reserved: a key in the address would be kept by proxies and logs. Only
    /// the first such parameter is looked up; if its value is a key of the file, valid or not, a line names its id.
    /// </summary>
    private bool NoteKeyInAddress(QueryString query, bool open)
    {
        var rest = query.Value.AsSpan();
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
            if (
                !open
                && equals >= 0
                && _active().Keys is { } keys
                && keys.TryKnow(pair[(equals + 1)..], out var id, out var who)
            )
            {
                Exposed(keys, id, who);
            }
            return true;
        }
        return false;
    }

    /// <summary>
    /// At most one line a minute for each key id. The first request of an id writes at once; later ones are counted into
    /// the next line, which counts the request that writes it.
    /// </summary>
    private void Exposed(KeyFile keys, string id, string client)
    {
        var now = keys.Clock.GetTimestamp();
        int count;
        lock (_lines)
        {
            if (!ReferenceEquals(_lastFor, keys.State))
            {
                _last.Clear();
                _lastFor = keys.State;
            }
            if (_last.TryGetValue(id, out var last))
            {
                if (keys.Clock.GetElapsedTime(last.Time, now) < LineEvery)
                {
                    _last[id] = (last.Time, last.Count + 1);
                    return;
                }
                count = last.Count + 1;
            }
            else
            {
                count = 1;
            }
            _last[id] = (now, 0);
        }
        KeyInAddress(id, client, count);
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
        if (header.Count != 1 || header[0] is not { Length: <= LongestHeader } value || _active().Keys is not { } keys)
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
        var clients = finding?.ClientsAtStep == true || _active().Current?.Clients.Count > 0;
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

    /// <summary>A token of a list, not a part of one: <c>Proxy-Authorization</c> is not <c>Authorization</c>.</summary>
    private static bool Has(StringValues values, string token)
    {
        foreach (var value in values)
        {
            var rest = value.AsSpan();
            while (!rest.IsEmpty)
            {
                var comma = rest.IndexOf(',');
                var part = (comma < 0 ? rest : rest[..comma]).Trim();
                rest = comma < 0 ? default : rest[(comma + 1)..];
                if (part.Equals(token, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }
        return false;
    }

    [LoggerMessage(
        LogLevel.Warning,
        "access: the key {Id} of client {Client} was sent in the address of {Count} request(s) since the last line about "
            + "it. Proxies and access logs on the way may now hold it: revoke it, and send keys only in the "
            + "Authorization header."
    )]
    private partial void KeyInAddress(string id, string client, int count);

    [LoggerMessage(
        LogLevel.Warning,
        "access: {Count} request(s) had no valid access key since the last line about them.{Reason}"
    )]
    private partial void FailedKeys(int count, string reason);

    [LoggerMessage(
        LogLevel.Error,
        "access: the route {Methods} {Pattern} is neither open nor marked AsksRights, so it is answered with 500 while "
            + "clients exist."
    )]
    private partial void Unmarked(string methods, string pattern);
}
