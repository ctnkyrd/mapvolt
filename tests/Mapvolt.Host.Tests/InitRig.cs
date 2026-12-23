using System.Text;
using Mapvolt.Config;
using Mapvolt.Config.Tests;
using Mapvolt.Core;
using Mapvolt.Sources.PostGis;

namespace Mapvolt.Host.Tests;

/// <summary>
/// The command <c>init</c> with a clock that a test moves and a survey made by hand, in a folder of its own. The
/// connection is read from a file as usual, and no run may tell a value of it or draw a sign that a terminal obeys.
/// </summary>
internal sealed class InitRig : IDisposable
{
    public const string Usual =
        "Host=db.hidden.example;Port=5433;Username=hidden_reader;Password=hunter2;Database=hidden_city";

    private readonly string[] _secrets;

    /// <param name="connection">Of its values only the password is looked for, unless it is the usual one.</param>
    public InitRig(string connection = Usual)
    {
        _secrets = connection == Usual ? ["db.hidden.example", "hidden_reader", "hidden_city", "hunter2"] : ["hunter2"];
        File.WriteAllText(Path.Combine(Folder, "connection"), connection);
    }

    public string Folder { get; } = Directory.CreateTempSubdirectory("mapvolt-init-").FullName;

    /// <summary>What <c>--output</c> names in a test that writes a file.</summary>
    public string Output => Path.Combine(Folder, "draft.yaml");

    public string Reference => $"file:{Folder}/connection";

    /// <summary>The last message about a draft with layers, outside a container.</summary>
    /// <param name="source">The reference that <c>--source</c> names.</param>
    /// <param name="file">What <c>--output</c> names. Null: the draft went to standard output.</param>
    /// <param name="quoted">The file as a shell reads it back, if its name needs quotes.</param>
    public static string NextSteps(string source, string? file = null, string? quoted = null)
    {
        quoted ??= file;
        return (file is null ? "The draft went to standard output." : $"Wrote {file}.")
            + " Without clients every layer in it is public, so read it first. Then run mapvolt serve --config "
            + $"{quoted ?? "with the file that holds it"}. For a server that runs from a data directory, run mapvolt plan "
            + $"{quoted ?? "with that file"}: if the server can use the file, plan prints the command that applies it. "
            + $"The server reads {source} itself, so the server needs it too. If it was started with --data-dir or "
            + "MAPVOLT_DATA_DIR, give plan the same folder with --data-dir.";
    }

    public ManualClock Clock { get; } = new();

    /// <summary>Makes the standard output of each run.</summary>
    public Func<MemoryStream> StandardOutput { get; set; } = () => new MemoryStream();

    /// <summary>The first message of each run with this text does not arrive.</summary>
    public string? Lost { get; set; }

    /// <summary>What the last survey was asked for. Null: there was none.</summary>
    public SurveyOptions? Asked { get; private set; }

    /// <summary>The source that the last survey was given.</summary>
    public SourceDefinition? Source { get; private set; }

    /// <summary>Everything on the error stream so far.</summary>
    public string Messages => _error.ToString();

    private LockedWriter _error = new(null);

    /// <param name="Code">The exit code.</param>
    /// <param name="Draft">The bytes on standard output.</param>
    /// <param name="Lines">The lines of the error stream.</param>
    public sealed record Run(int Code, byte[] Draft, string[] Lines);

    public Task<Run> RunAsync(Survey found, params string[] args) =>
        RunAsync(
            tell =>
            {
                tell(0, found.Tables.Length);
                return Task.FromResult(found);
            },
            args
        );

    /// <param name="survey">Gets the function that a survey tells its progress to.</param>
    /// <param name="args">What follows <c>init --source</c> with the reference.</param>
    public async Task<Run> RunAsync(Func<Action<int, int>, Task<Survey>> survey, params string[] args)
    {
        // Variables of serve do not concern init, so a wrong address in one of them does no harm.
        var line = CommandLine.Parse(["init", "--source", Reference, .. args], _ => "no address");
        using var draft = StandardOutput();
        _error = new LockedWriter(Lost);
        Asked = null;

        var code = await InitCommand.RunAsync(line.Init!, draft, _error, Clock, AskAsync);

        var text = Messages;
        foreach (var secret in _secrets)
        {
            Assert.DoesNotContain(secret, text + Encoding.UTF8.GetString(draft.ToArray()), StringComparison.Ordinal);
        }
        Assert.StartsWith("mapvolt: ", text, StringComparison.Ordinal);
        Assert.EndsWith("\n", text, StringComparison.Ordinal);
        var lines = text[..^1].Split('\n');
        Assert.All(lines, l => Assert.Equal(Draft.Visible(l), l));
        return new Run(code, draft.ToArray(), lines);

        Task<Survey> AskAsync(
            SourceDefinition source,
            Func<string, string?> resolve,
            IProjection projection,
            SurveyOptions options,
            Action<int, int>? progress,
            CancellationToken ct
        )
        {
            Assert.Contains("hunter2", resolve(source.Connection), StringComparison.Ordinal);
            (Asked, Source) = (options, source);
            return survey(progress!);
        }
    }

    public void Dispose() => Directory.Delete(Folder, recursive: true);

    /// <summary>A test reads it while the command writes. It fails once, at the first line with <c>lost</c>.</summary>
    private sealed class LockedWriter : TextWriter
    {
        private readonly StringBuilder _text = new();

        private string? _lost;

        public LockedWriter(string? lost) => (NewLine, _lost) = ("\n", lost);

        public override Encoding Encoding => Encoding.UTF8;

        public override void Write(char value)
        {
            lock (_text)
            {
                _text.Append(value);
                if (_lost is not null && _text.ToString() is var all && all.EndsWith(_lost, StringComparison.Ordinal))
                {
                    _lost = null;
                    _text.Length = all.LastIndexOf('\n') + 1;
                    throw new IOException("hunter2");
                }
            }
        }

        public override string ToString()
        {
            lock (_text)
            {
                return _text.ToString();
            }
        }
    }
}
