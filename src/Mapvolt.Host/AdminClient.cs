using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Mapvolt.Config;

namespace Mapvolt.Host;

/// <summary>
/// A command for a running server: asks the server of the data directory, once, on a connection whose other end was
/// looked at before anything was sent. What comes back is printed whole or not at all.
/// </summary>
internal sealed class AdminClient(CommandLine line, TextWriter output, TextWriter error)
{
    private static readonly TimeSpan ConnectTime = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan AnswerTime = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan HistoryTime = TimeSpan.FromSeconds(60); // every revision is read for it

    // A history grows with the revisions. The other answers hold one document at most.
    private const int MostOfAnAnswer = 16 * 1024 * 1024;
    private const int MostOfAHistory = 64 * 1024 * 1024;

    private const string Ended =
        "The connection to the server ended, or it took too long to answer. This command changes nothing. Try again.";

    private readonly string _directory = Path.GetFullPath(line.DataDirectory);
    private readonly ProgramName _program = new(line.IsDataDirectoryGiven ? line.DataDirectory : null);

    /// <summary>Ends the command with exit code 1 and this message.</summary>
    private sealed class Refusal(string message) : Exception(message);

    /// <param name="document">Where <c>show</c> writes the bytes. Null: to a terminal.</param>
    public async Task<int> RunAsync(Stream? document = null)
    {
        try
        {
            switch (line.Command)
            {
                case CommandKind.Show:
                    await ShowAsync(document).ConfigureAwait(false);
                    break;
                case CommandKind.History:
                    await PrintAsync("/v1/revisions", HistoryTime, AdminText.History).ConfigureAwait(false);
                    break;
                default:
                    await PrintAsync("/v1/status", AnswerTime, AdminText.Status).ConfigureAwait(false);
                    break;
            }
            return 0;
        }
        catch (Refusal refusal)
        {
            await error.WriteLineAsync($"mapvolt: {refusal.Message}").ConfigureAwait(false);
            return 1;
        }
    }

    private async Task PrintAsync(string path, TimeSpan time, Func<JsonElement, ProgramName, string> text)
    {
        var (code, body) = await AskAsync(path, time).ConfigureAwait(false);
        var printed = code switch
        {
            200 => Read(body, root => text(root, _program)),
            409 when line.Command == CommandKind.History => throw new Refusal(
                $"The revisions cannot be listed: {Read(body, root => AdminText.Text(root, "error"))}."
            ),
            _ => throw Failed(code),
        };
        await output.WriteAsync(printed).ConfigureAwait(false);
    }

    private async Task ShowAsync(Stream? document)
    {
        var (code, body) = await AskAsync($"/v1/revisions/{line.Revision?.ToString() ?? "active"}", AnswerTime)
            .ConfigureAwait(false);
        switch (code)
        {
            case 200:
                await WriteAsync(body, document).ConfigureAwait(false);
                break;
            case 404 when line.Revision is null:
                throw new Refusal(
                    $"No revision is active, so there is nothing to show. {_program.Of("history")} lists the stored ones."
                );
            case 404:
                throw new Refusal($"There is no revision {line.Revision}. List them with {_program.Of("history")}.");
            case 409:
                throw new Refusal(Read(body, root => AdminText.NotShown(root, _program)));
            default:
                throw Failed(code);
        }
    }

    /// <summary>Into a file or a pipe the bytes of the document, so that it has the same hash there.</summary>
    private async Task WriteAsync(byte[] body, Stream? document)
    {
        if (document is null)
        {
            var lines = Encoding.UTF8.GetString(body).Split('\n').Select(l => Draft.Visible(l.TrimEnd('\r')));
            await output.WriteAsync(string.Join('\n', lines)).ConfigureAwait(false);
            return;
        }
        try
        {
            await document.WriteAsync(body).ConfigureAwait(false);
            await document.FlushAsync().ConfigureAwait(false);
        }
        catch (Exception) // .NET does not report every failed write with an IOException
        {
            throw new Refusal(
                "The document could not be written to standard output, so what arrived is incomplete. Do not use it."
            );
        }
    }

    private Refusal Failed(int code) =>
        code == 503
            ? new Refusal("Another command is running on this server. Try again in a moment. Nothing was changed.")
            : Defect();

    private async Task<(int Code, byte[] Body)> AskAsync(string path, TimeSpan time)
    {
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await ConnectAsync(socket).ConfigureAwait(false);

        using var handler = new SocketsHttpHandler
        {
            UseProxy = false, // a proxy is for the network
            AllowAutoRedirect = false,
            // Only the connection that was looked at. The handler is for one request.
            ConnectCallback = (_, _) => ValueTask.FromResult<Stream>(new NetworkStream(socket, ownsSocket: true)),
        };
        using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        try
        {
            using var limit = new CancellationTokenSource(time);
            using var answer = await client
                .GetAsync(new Uri("http://mapvolt" + path), HttpCompletionOption.ResponseHeadersRead, limit.Token)
                .ConfigureAwait(false);
            var code = (int)answer.StatusCode;
            // An older server has not every command. A server that is not ours may not say its version.
            if (
                code == 404
                && answer.Headers.TryGetValues("Mapvolt-Version", out var said)
                && string.Join(',', said) is var version
                && version != MapvoltHost.Version
            )
            {
                throw OtherVersion(Draft.Visible(version));
            }
            var most = line.Command == CommandKind.History ? MostOfAHistory : MostOfAnAnswer;
            await answer.Content.LoadIntoBufferAsync(most, limit.Token).ConfigureAwait(false);
            return (code, await answer.Content.ReadAsByteArrayAsync(limit.Token).ConfigureAwait(false));
        }
        catch (HttpRequestException large) when (large.HttpRequestError == HttpRequestError.ConfigurationLimitExceeded)
        {
            throw NotReadable();
        }
        // macOS gives the bare socket error for a connection that the server closed at once.
        catch (Exception ended)
            when (ended is HttpRequestException or IOException or SocketException or OperationCanceledException)
        {
            throw new Refusal(Ended);
        }
    }

    /// <summary>Connects to the server of the directory, if one is there and belongs to the right user.</summary>
    private async Task ConnectAsync(Socket socket)
    {
        var shown = Draft.Visible(_directory);
        // On macOS the own user is found through a temporary socket, which a long TMPDIR or a umask can prevent.
        var own = PeerUser.Own()
            ?? throw new Refusal(
                "This system cannot say who runs the server, so the command was not sent. Nothing was changed. Commands work on Linux and macOS."
                    + (OperatingSystem.IsMacOS() ? " Check TMPDIR and the umask." : "")
            );
        try
        {
            if (AdminPlace.Against(_directory) is { } reason)
            {
                throw new Refusal(
                    $"No command can reach a server in the data directory {shown}: {reason}. Nothing was changed."
                );
            }
            using var limit = new CancellationTokenSource(ConnectTime);
            var endpoint = new UnixDomainSocketEndPoint(AdminPlace.Socket(_directory));
            await socket.ConnectAsync(endpoint, limit.Token).ConfigureAwait(false);
        }
        catch (Exception refused)
            when (refused is UnauthorizedAccessException
                || refused is SocketException { SocketErrorCode: SocketError.AccessDenied }
            )
        {
            throw new Refusal(
                $"You have no right to open the folder 'admin' in the data directory {shown}. Run the command as the user that runs the server. Nothing was changed."
            );
        }
        catch (Exception none) when (none is SocketException or IOException or OperationCanceledException)
        {
            throw new Refusal(
                $"No running server answers for the data directory {shown}. Nothing was changed.\n"
                    + "Start the server, with the same --data-dir or MAPVOLT_DATA_DIR. In a container, run this command inside it with docker exec. If the log of the server says \"Commands cannot reach this server\", the reason stands there.\n"
                    + "A server that was started with --config takes no commands: see \"From --config to revisions\" in the README."
            );
        }

        // A false server must not be sent anything, and nothing of its answer must be believed.
        var user = PeerUser.Of(socket) ?? throw new Refusal(Ended); // closed before it could be asked
        if (user == own)
        {
            return;
        }
        if (!Environment.IsPrivilegedProcess)
        {
            throw new Refusal(
                $"The server of this data directory runs as another user (user id {user}). Nothing was sent, so nothing changed. Run the command as that user."
            );
        }
        await error.WriteLineAsync($"mapvolt: note: the server runs as user id {user}.").ConfigureAwait(false);
    }

    private Refusal OtherVersion(string server) =>
        new(
            $"The running server is version {server} and this command is version {MapvoltHost.Version}. Restart the server with version {MapvoltHost.Version}. Run {_program.Of("status")} to see what is active."
        );

    private Refusal Defect() =>
        new(
            $"The server could not do this because of an error in Mapvolt. Its log says more. Run {_program.Of("status")} before you do anything else."
        );

    private string Read(byte[] body, Func<JsonElement, string> print)
    {
        try
        {
            using var json = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 16 });
            return print(json.RootElement);
        }
        catch (Exception wrong)
            when (wrong is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            throw NotReadable();
        }
    }

    private Refusal NotReadable() =>
        new(
            $"The answer of the server is too large or cannot be read. Nothing was printed. Run {_program.Of("status")} to see what is active."
        );
}
