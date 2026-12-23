using System.Globalization;
using System.Net.Sockets;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Mapvolt.Host;

/// <summary>
/// The commands of a running server, on a server of its own that listens on one Unix socket and shares nothing with the
/// public one, so no address of the network leads to it. Only the user of this process, or root, is heard. Where there
/// can be no socket the maps are served without it, unless nothing is active: then nobody could ever apply a revision.
/// </summary>
internal sealed partial class AdminServer(
    StartChoice choice,
    ChangeDesk desk,
    AdminAnswers answers,
    ILogger<AdminServer> logger
) : IHostedLifecycleService, IAsyncDisposable
{
    private const int MostConnections = 8;
    private const int MostOfARequest = 8 * 1024; // its line, and its headers
    private static readonly TimeSpan HeaderTime = TimeSpan.FromSeconds(5);

    private WebApplication? _app;

    private string DataDirectory => choice.DataDirectory!;

    /// <exception cref="StartupRefusedException">There can be no socket, and no revision is active.</exception>
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (await OpenAsync(cancellationToken).ConfigureAwait(false) is not { } reason)
        {
            return;
        }
        if (choice.IsUnreadable)
        {
            NothingToServe(new OperatorText(reason));
        }
        else if (choice.Revision == SnapshotLoader.NotStored)
        {
            throw new StartupRefusedException([
                $"The server did not start: no revision is active, and no command could reach it to apply one: {reason}.",
            ]);
        }
        else
        {
            Unreachable(new OperatorText(reason));
        }
    }

    // Before the public server ends its requests, and long before the lock of the directory is given up: the next
    // server may take the directory as soon as the lock is free, and its socket must not be removed by this one.
    // The desk first: a client whose document is being checked still reads that the server stops.
    public async Task StoppingAsync(CancellationToken cancellationToken)
    {
        try
        {
            await desk.StopAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await CloseAsync().ConfigureAwait(false);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => CloseAsync();

    public async ValueTask DisposeAsync() => await CloseAsync().ConfigureAwait(false); // also after a failed start

    public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Null: commands reach this server. Else the reason, and nothing is left open.</summary>
    private async Task<string?> OpenAsync(CancellationToken ct)
    {
        // The folder first: under a mask of the shell that takes the rights of the owner away, asking for the own user
        // fails too, and the log would give the wrong reason.
        if (AdminPlace.Prepare(DataDirectory) is { } reason)
        {
            return reason;
        }
        if (PeerUser.Own() is not { } own)
        {
            AdminPlace.Remove(DataDirectory);
            return AdminPlace.NoUser;
        }
        try
        {
            _app = Make(own);
            await _app.StartAsync(ct).ConfigureAwait(false);

            // Some mounted folders take a socket that nobody can connect to.
            using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(1));
            var endpoint = new UnixDomainSocketEndPoint(AdminPlace.Socket(DataDirectory));
            await socket.ConnectAsync(endpoint, limit.Token).ConfigureAwait(false);
            if (PeerUser.Of(socket) == own)
            {
                return null;
            }
            reason = AdminPlace.NoUser;
        }
        catch (Exception error)
            when (error is IOException or SocketException or UnauthorizedAccessException or OperationCanceledException
                && !ct.IsCancellationRequested
            )
        {
            reason = AdminPlace.NoSocket;
        }
        await CloseAsync().ConfigureAwait(false);
        return reason;
    }

    private async Task CloseAsync()
    {
        if (Interlocked.Exchange(ref _app, null) is not { } app)
        {
            return; // never opened, so what lies there is not ours
        }
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            await app.StopAsync(limit.Token).ConfigureAwait(false);
        }
        finally
        {
            await app.DisposeAsync().ConfigureAwait(false);
            AdminPlace.Remove(DataDirectory);
        }
    }

    private WebApplication Make(uint own)
    {
        // The empty builder reads no setting, no variable and no file, so nothing can add an address.
        var builder = WebApplication.CreateEmptyBuilder(
            new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory }
        );
        builder
            .WebHost.UseKestrelCore()
            .ConfigureKestrel(server =>
            {
                server.AddServerHeader = false;
                server.Limits.MaxConcurrentConnections = MostConnections;
                server.Limits.MaxRequestLineSize = MostOfARequest;
                server.Limits.MaxRequestHeadersTotalSize = MostOfARequest;
                server.Limits.MaxRequestBufferSize = 2 * MostOfARequest;
                server.Limits.MaxRequestBodySize = 0;
                server.Limits.RequestHeadersTimeout = HeaderTime;
                server.Limits.KeepAliveTimeout = HeaderTime; // the wait for the first byte of a request
                server.ListenUnixSocket(AdminPlace.Socket(DataDirectory), listen =>
                    listen.Use(next =>
                        connection => IsHeard(connection, own) ? next(connection) : Task.CompletedTask // closed
                    )
                );
            });
        builder.Services.AddRoutingCore();
        var app = builder.Build();
        // One route for all, so that every answer has the version, and an error its JSON.
        app.Map("{*path}", HandleAsync);
        return app;
    }

    /// <summary>Asked before anything of the connection is interpreted. Where the folder keeps nobody out, only this does.</summary>
    private static bool IsHeard(ConnectionContext connection, uint own) =>
        connection.Features.Get<IConnectionSocketFeature>()?.Socket is { } socket
        && PeerUser.Of(socket) is { } user
        && (user == own || user == 0);

    private async Task HandleAsync(HttpContext context)
    {
        context.Response.Headers["Mapvolt-Version"] = MapvoltHost.Version;
        try
        {
            await SendAsync(context, await AnswerAsync(context).ConfigureAwait(false)).ConfigureAwait(false);
        }
        catch (Exception error) when (!context.RequestAborted.IsCancellationRequested)
        {
            CommandFailed(error);
            if (!context.Response.HasStarted)
            {
                var answer = AdminAnswer.Error(500, "The command failed. The log of the server says why.");
                await SendAsync(context, answer).ConfigureAwait(false);
            }
        }
    }

    private async Task<AdminAnswer> AnswerAsync(HttpContext context)
    {
        var request = context.Request;
        if (HttpMethods.IsPost(request.Method) && request.Path == "/v1/plan")
        {
            return await WithDocumentAsync(context, answers.PlanAsync).ConfigureAwait(false);
        }
        if (HttpMethods.IsPost(request.Method) && request.Path == "/v1/apply")
        {
            var number = NumberOf(request, "base");
            return number is null && request.Query.ContainsKey("base")
                ? AdminAnswer.Error(400, "base is not the number of a revision.")
                : await WithDocumentAsync(context, (document, ct) => answers.ApplyAsync(document, number, ct))
                    .ConfigureAwait(false);
        }
        // No other command has a body, and none is read.
        if (request.ContentLength > 0 || request.Headers.TransferEncoding.Count > 0)
        {
            return AdminAnswer.Error(413, "A command has no body.");
        }
        if (HttpMethods.IsPost(request.Method) && request.Path == "/v1/rollback")
        {
            return NumberOf(request, "to") is { } to
                ? await answers.RollbackAsync(to, context.RequestAborted).ConfigureAwait(false)
                : AdminAnswer.Error(400, "to is not the number of a revision.");
        }
        var path = HttpMethods.IsGet(request.Method) ? request.Path.Value : null;
        var ct = context.RequestAborted;
        return path switch
        {
            "/v1/status" => answers.Status(),
            "/v1/revisions" => await answers.HistoryAsync(ct).ConfigureAwait(false),
            "/v1/revisions/active" => await answers.ShowAsync(null, ct).ConfigureAwait(false),
            _ when NumberIn(path) is { } number => await answers.ShowAsync(number, ct).ConfigureAwait(false),
            _ => AdminAnswer.Error(404, "There is no such command."),
        };
    }

    /// <summary>The body is the document. Only here may a request have one.</summary>
    private static async Task<AdminAnswer> WithDocumentAsync(
        HttpContext context,
        Func<string, CancellationToken, Task<AdminAnswer>> answer
    )
    {
        context.Features.GetRequiredFeature<IHttpMaxRequestBodySizeFeature>().MaxRequestBodySize =
            ConfigFile.LargestChars;
        string document;
        try
        {
            using var body = new StreamReader(context.Request.Body, new UTF8Encoding(false, true)); // as ConfigFile
            document = await body.ReadToEndAsync(context.RequestAborted).ConfigureAwait(false);
        }
        catch (DecoderFallbackException)
        {
            return AdminAnswer.Error(400, "The document is not UTF-8 text.");
        }
        catch (BadHttpRequestException refused)
        {
            var tooLarge = refused.StatusCode == StatusCodes.Status413PayloadTooLarge;
            return AdminAnswer.Error(
                refused.StatusCode,
                tooLarge ? "The document is larger than 4 MB." : "The document did not arrive."
            );
        }
        return await answer(document, context.RequestAborted).ConfigureAwait(false);
    }

    /// <summary>A number is all that is ever taken from a path.</summary>
    private static long? NumberIn(string? path) =>
        path is not null && path.StartsWith("/v1/revisions/", StringComparison.Ordinal)
            ? Number(path.AsSpan("/v1/revisions/".Length))
            : null;

    /// <summary>Null: it is missing, wrong or given twice.</summary>
    private static long? NumberOf(HttpRequest request, string name) =>
        request.Query[name] is [{ } text] ? Number(text) : null;

    private static long? Number(ReadOnlySpan<char> text) =>
        long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0 ? n : null;

    private static async Task SendAsync(HttpContext context, AdminAnswer answer)
    {
        context.Response.StatusCode = answer.Code;
        context.Response.ContentType = answer.Type;
        context.Response.ContentLength = answer.Body.Length;
        await context.Response.Body.WriteAsync(answer.Body, context.RequestAborted).ConfigureAwait(false);
    }

    [LoggerMessage(LogLevel.Warning, "Commands cannot reach this server: {Reason}. Maps are served as usual.")]
    private partial void Unreachable(OperatorText reason);

    [LoggerMessage(
        LogLevel.Warning,
        "Commands cannot reach this server: {Reason}. It serves no layers, because the active revision cannot be read. Restore the files from a backup and restart the server."
    )]
    private partial void NothingToServe(OperatorText reason);

    [LoggerMessage(LogLevel.Error, "A command could not be answered.")]
    private partial void CommandFailed(Exception error);
}
