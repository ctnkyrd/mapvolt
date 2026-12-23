using System.Diagnostics;
using System.Text;
using Mapvolt.Config;
using Mapvolt.Sources.PostGis;
using static Mapvolt.Host.Tests.DraftWordsRig;
using static Mapvolt.Sources.PostGis.TableProblemKind;

namespace Mapvolt.Host.Tests;

/// <summary>What a run of <c>init</c> tells, where the draft goes, and the exit code.</summary>
[Trait("Package", "Draft")]
public sealed class InitOutputTests : IDisposable
{
    private const string Found10 =
        "Found {n} tables and views with a geometry or geography column. Checking them as the server does at its start. init only sends reads.";
    private const string Rights =
        "The user of the connection has rights that a reader does not need (BYPASSRLS, pg_read_all_data or pg_maintain). "
        + "With BYPASSRLS or pg_read_all_data, closed tables and rows can end up in public layers. A view that somebody "
        + "else made can also read them during init and pass them on. Better use a user with SELECT on only what may be public.";

    private readonly InitRig _rig = new();

    public void Dispose() => _rig.Dispose();

    private string ToOutput => InitRig.NextSteps(_rig.Reference);

    private string Wrote => InitRig.NextSteps(_rig.Reference, _rig.Output);

    private string WroteNothing => $"Wrote {_rig.Output}. It has no layers: read the comments in it for what to do.";

    private static Survey Of(params SurveyedTable[] tables) => new([.. tables], 0, false);

    private static string Found(int n) => Found10.Replace("{n}", $"{n}", StringComparison.Ordinal);

    /// <summary>The bytes of the draft that the words and the writer give for this survey.</summary>
    private byte[] DraftOf(Survey survey, string? schema = null)
    {
        var words = DraftWords.Of(survey, schema, _rig.Reference);
        return Encoding.UTF8.GetBytes(Draft.Write(_rig.Reference, words.Header, words.Layers, words.LeftOut)!);
    }

    private async Task TellsAsync(Survey survey, int code, string[] expected, params string[] args)
    {
        var run = await _rig.RunAsync(survey, args);

        Assert.Equal(expected.Select(l => $"mapvolt: {l}"), run.Lines);
        Assert.Equal(code, run.Code);
    }

    [Fact]
    public async Task The_draft_goes_to_standard_output_and_every_message_to_the_error_stream()
    {
        var survey = Of(
            Layer("public", "yapı"),
            Layer("osm", "roads"),
            LeftOut(OtherSrid, "s", "a"),
            LeftOut(Other, "s", "b")
        );

        var run = await _rig.RunAsync(survey);

        Assert.Equal(DraftOf(survey), run.Draft); // UTF-8, without a mark at the start
        string[] expected =
        [
            Found(4),
            "The draft has 2 layers. 2 tables are left out, with the reason at the end of the draft: 1 in another SRID, 1 for other reasons.",
            ToOutput,
        ];
        Assert.Equal(expected.Select(l => $"mapvolt: {l}"), run.Lines);
        Assert.Equal(0, run.Code);
        Assert.Equal(new SurveyOptions(), _rig.Asked); // all schemas, with the limits of the survey
        // The survey plans as the server will: with the source that the server reads from this draft.
        var document = ConfigurationDocument.Parse(Encoding.UTF8.GetString(run.Draft)).Document!;
        Assert.Equal(Assert.Single(document.Sources), _rig.Source);
    }

    /// <summary>Takes so many bytes and then fails, as a full disk behind a shell does.</summary>
    private sealed class FullDisk(int bytes, Exception error) : MemoryStream
    {
        public override void Write(byte[] buffer, int offset, int count)
        {
            var most = Math.Min(count, bytes - (int)Length);
            base.Write(buffer, offset, most);
            _ = most == count ? 0 : throw error;
        }

        public override void Flush() => throw error;
    }

    /// <summary>Another tool may take a part of a draft for the whole, so nothing here may sound like success.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(500)]
    [InlineData(int.MaxValue)] // only the flush fails
    public async Task A_draft_that_does_not_arrive_is_no_success(int bytes)
    {
        const string Failed =
            "mapvolt: The draft could not be written to standard output, so it is missing or incomplete. Do not use what "
            + "arrived. Free space or check the program that reads the output, or write a new file with --output <file>.";
        var survey = Of(Layer("s", "a"), LeftOut(TimedOut, "s", "b"));
        // .NET gives the second one when a file may not grow any more.
        foreach (var error in new Exception[] { new IOException("full"), new ArgumentOutOfRangeException() })
        {
            _rig.StandardOutput = () => new FullDisk(bytes, error);

            var run = await _rig.RunAsync(survey);

            Assert.Equal([$"mapvolt: {Found(2)}", Failed], run.Lines);
            Assert.Equal((1, Math.Min(bytes, DraftOf(survey).Length)), (run.Code, run.Draft.Length));
            var file = Path.Combine(_rig.Folder, error.GetType().Name);
            Assert.Equal(0, (await _rig.RunAsync(survey, "--output", file)).Code); // it does not touch standard output
        }
    }

    /// <summary>The draft is there, so nothing may say that it is not. The error stream fails once, at a later line.</summary>
    [Theory]
    [InlineData("The draft has", 1)]
    [InlineData("read it first", 2)]
    public async Task An_error_after_the_draft_does_not_deny_it(string lost, int before)
    {
        var survey = Of(Layer("s", "a"));
        const string After =
            "mapvolt: init stopped on an unexpected error after it wrote the draft. The error is of the type IOException. "
            + "Read the draft before you use it. This is a bug: please report it at https://github.com/ctnkyrd/mapvolt/issues.";
        _rig.Lost = lost;

        var output = await _rig.RunAsync(survey);
        var file = await _rig.RunAsync(survey, "--output", _rig.Output);

        Assert.Equal((1, before + 1, After), (output.Code, output.Lines.Length, output.Lines[^1]));
        Assert.Equal((1, before + 1, After), (file.Code, file.Lines.Length, file.Lines[^1]));
        Assert.Equal(DraftOf(survey), output.Draft);
        Assert.Equal(DraftOf(survey), await File.ReadAllBytesAsync(_rig.Output, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task With_a_file_nothing_goes_to_standard_output()
    {
        var survey = Of(Layer("public", "yapı"), LeftOut(Geography, "s", "a"));

        var run = await _rig.RunAsync(survey, "--output", _rig.Output);

        Assert.Empty(run.Draft);
        Assert.Equal(DraftOf(survey), await File.ReadAllBytesAsync(_rig.Output, TestContext.Current.CancellationToken));
        Assert.Equal(
            "mapvolt: The draft has 1 layer. 1 table is left out, with the reason at the end of the draft: 1 with the type geography.",
            run.Lines[1]
        );
        Assert.Equal($"mapvolt: {Wrote}", run.Lines[2]);
        Assert.Equal((0, 3), (run.Code, run.Lines.Length));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(_rig.Output));
        }
    }

    [Fact]
    public async Task A_draft_without_layers_has_an_exit_code_of_its_own()
    {
        var (a, b) = (LeftOut(NoSrid, "s", "a"), LeftOut(NoRight, "s", "b"));
        const string None =
            "The draft has no layers: none of the 2 tables with a geometry or geography column became a layer (1 without an SRID, 1 that the user of the connection may not read). The end of the draft says why.";
        await TellsAsync(Of(a, b), 2, [Found(2), None]);
        await TellsAsync(Of(a, b), 2, [Found(2), None, WroteNothing], "--output", _rig.Output);
        await TellsAsync(
            Of(a),
            2,
            [
                "Found 1 table or view in schema \"s\" with a geometry or geography column. Checking it as the server does at its start. init only sends reads.",
                "The draft has no layers: the only table with a geometry or geography column did not become a layer (1 without an SRID). The end of the draft says why.",
            ],
            "--schema=s"
        );
        Assert.Equal(new SurveyOptions("s"), _rig.Asked);
        await TellsAsync(
            Of(),
            2,
            [
                "Found no table or view with a geometry or geography column.",
                $"The draft has no layers: no table or view has a geometry or geography column. Check that {_rig.Reference} names the right database.",
            ]
        );
        await TellsAsync(
            Of(),
            2,
            [
                "Found no table or view in schema \"s\" with a geometry or geography column.",
                "The draft has no layers: no table or view in schema \"s\" has a geometry or geography column. Check the name of the schema.",
            ],
            "--schema",
            "s"
        );
    }

    /// <summary>The name can be right, so the partitions come before the advice to check it, as in the draft.</summary>
    [Theory]
    [InlineData(0, "")]
    [InlineData(2, " 2 partitions are not listed, because each is part of a partitioned table.")]
    public async Task Where_only_partitions_are_found_the_message_says_so_before_its_advice(int count, string said)
    {
        var survey = Of() with { Partitions = count };
        const string None = "The draft has no layers: no table or view";
        const string Has = "a geometry or geography column.";

        await TellsAsync(
            survey,
            2,
            [
                $"Found no table or view in schema \"s\" with {Has}",
                $"{None} in schema \"s\" has {Has}{said} Check the name of the schema.",
            ],
            "--schema",
            "s"
        );
        await TellsAsync(
            survey,
            2,
            [
                $"Found no table or view with {Has}",
                $"{None} has {Has}{said} Check that {_rig.Reference} names the right database.",
            ]
        );
    }

    [Fact]
    public async Task What_was_not_checked_in_time_is_the_last_line()
    {
        const string Again =
            "in time, so the draft is not complete. Run mapvolt init again when the database is less busy, into a new file, or";
        var late = LeftOut(TimedOut, "s", "b");
        var one = Of(Layer("s", "a"), LeftOut(TimedOut, "s", "b\u200b")); // it stands under names, and counts here
        await TellsAsync(
            one with
            {
                WideRights = true,
            },
            0,
            [
                Found(2),
                Rights,
                "The draft has 1 layer. 1 table is left out, with the reason at the end of the draft: 1 with a name that needs a look.",
                Wrote,
                $"1 table was not checked {Again} with --schema for one schema at a time.",
            ],
            "--output",
            _rig.Output
        );
        var many = new Survey([.. Enumerable.Repeat(late, 1000)], 0, WideRights: true);
        var run = await _rig.RunAsync(many, "--schema", "s");
        Assert.Equal($"mapvolt: {Rights}", run.Lines[1]);
        Assert.Equal($"mapvolt: 1,000 tables were not checked {Again} add them under layers by hand.", run.Lines[^1]);
        Assert.Equal((2, 4), (run.Code, run.Lines.Length));
        await TellsAsync(
            Of(Layer("s", "a")),
            0,
            [
                Found(1).Replace("tables and views", "table or view").Replace("them", "it"),
                "The draft has 1 layer. No table is left out.",
                ToOutput,
            ]
        );
    }

    /// <summary>Every 5 s, also while no table is finished: a silent program looks dead.</summary>
    [Fact]
    public async Task Progress_is_told_every_5_seconds_until_the_end()
    {
        var tables = Enumerable.Range(0, 1500).Select(i => LeftOut(Surface, "s", $"t{i}")).ToArray();

        var run = await _rig.RunAsync(async tell =>
        {
            tell(0, 1500);
            await PassAsync(4.9, "init only sends reads.");
            await PassAsync(0.1, "mapvolt: 0 of 1,500 checked.");
            tell(1, 1500);
            tell(2, 1500);
            await PassAsync(5, "mapvolt: 2 of 1,500 checked.");
            await PassAsync(4.9, "mapvolt: 2 of 1,500 checked.");
            return Of(tables);
        });

        string[] expected =
        [
            Found(1500).Replace("1500", "1,500"),
            "0 of 1,500 checked.",
            "2 of 1,500 checked.",
            "The draft has no layers: none of the 1,500 tables with a geometry or geography column became a layer (1,500 with surfaces). The end of the draft says why.",
        ];
        Assert.Equal(expected.Select(l => $"mapvolt: {l}"), run.Lines);
        var before = _rig.Messages;
        _rig.Clock.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(before, _rig.Messages);

        // The command waits for the clock on another thread, so the test waits for it before and after.
        async Task PassAsync(double seconds, string last)
        {
            await UntilAsync(() => _rig.Clock.Waits.Length > 0, "the command waits for the clock");
            _rig.Clock.Advance(TimeSpan.FromSeconds(seconds));
            await UntilAsync(() => _rig.Messages.EndsWith(last + "\n", StringComparison.Ordinal), last);
        }

        static async Task UntilAsync(Func<bool> holds, string what)
        {
            var clock = Stopwatch.StartNew();
            while (!holds())
            {
                Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20), $"20 s and not yet: {what}");
                await Task.Delay(1, TestContext.Current.CancellationToken);
            }
        }
    }

    /// <summary>A link can lead to any file of the user, also one that does not exist yet.</summary>
    [Theory]
    [InlineData("file")]
    [InlineData("folder")]
    [InlineData("link")]
    [InlineData("link to nothing")]
    public async Task Whatever_has_the_name_of_the_file_stays_as_it_is(string what)
    {
        var target = Path.Combine(_rig.Folder, "target");
        void Plant()
        {
            if (what != "link to nothing")
            {
                File.WriteAllText(target, "mine");
            }
            _ = what switch
            {
                "file" => (FileSystemInfo)Copy(),
                "folder" => Directory.CreateDirectory(_rig.Output),
                _ => File.CreateSymbolicLink(_rig.Output, target),
            };
        }
        FileInfo Copy() => new FileInfo(target).CopyTo(_rig.Output);
        var expected =
            $"mapvolt: {_rig.Output} already exists, and init never replaces a file. Name another one with --output, or move the old one away.";

        // It appears while the survey runs, and is there at the next start.
        var during = await _rig.RunAsync(
            tell =>
            {
                Assert.False(Path.Exists(_rig.Output)); // no empty file stays if somebody stops the program
                Plant();
                tell(0, 1);
                return Task.FromResult(Of(Layer("s", "a")));
            },
            "--output",
            _rig.Output
        );
        var before = await _rig.RunAsync(Of(Layer("s", "a")), "--output", _rig.Output);

        Assert.Equal((1, 0, expected), (during.Code, during.Draft.Length, during.Lines[^1]));
        Assert.Equal((1, 0, expected), (before.Code, before.Draft.Length, Assert.Single(before.Lines)));
        Assert.Null(_rig.Asked); // the database was not asked again
        Assert.Equal(what == "link to nothing" ? null : "mine", File.Exists(target) ? File.ReadAllText(target) : null);
        Assert.Equal(what == "file", File.Exists(_rig.Output) && new FileInfo(_rig.Output).LinkTarget is null);
    }

    [Theory]
    [InlineData("missing/draft.yaml")]
    [InlineData("connection/draft.yaml")] // a file is no folder
    public async Task A_file_that_cannot_be_made_is_named(string name)
    {
        var file = Path.Combine(_rig.Folder, name);

        var run = await _rig.RunAsync(Of(Layer("s", "a")), "--output", file);

        Assert.Equal((1, 0), (run.Code, run.Draft.Length));
        Assert.Equal(
            $"mapvolt: init cannot write {file}. Check that the folder exists and that this user may write there.",
            Assert.Single(run.Lines)
        );
        Assert.Null(_rig.Asked); // a survey can take minutes, so the folder is looked for first
        Assert.False(Path.Exists(file));
    }

    [Fact]
    public async Task A_folder_that_goes_away_during_the_survey_is_named_as_well()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_rig.Folder, "short"));
        var file = Path.Combine(folder.FullName, "draft.yaml");

        var run = await _rig.RunAsync(
            _ =>
            {
                folder.Delete();
                return Task.FromResult(Of(Layer("s", "a")));
            },
            "--output",
            file
        );

        Assert.Equal((1, 0), (run.Code, run.Draft.Length));
        Assert.StartsWith($"mapvolt: init cannot write {file}. ", Assert.Single(run.Lines), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_file_without_a_folder_is_made_where_the_program_runs()
    {
        var file = $"mapvolt-init-{Guid.NewGuid():N}.yaml";
        try
        {
            Assert.Equal(0, (await _rig.RunAsync(Of(Layer("s", "a")), "--output", file)).Code);
            Assert.True(File.Exists(Path.Combine(Environment.CurrentDirectory, file)));
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public async Task Names_that_a_terminal_would_obey_are_shown_with_numbers()
    {
        var file = _rig.Output + "\u001b[2J\u202e";

        var run = await _rig.RunAsync(Of(Layer("s\u202e", "a")), "--schema", "s\u202e", "--output", file);

        Assert.Equal(0, run.Code);
        Assert.Contains(@"in schema ""s\u202E"" with", run.Lines[0], StringComparison.Ordinal);
        Assert.StartsWith($@"mapvolt: Wrote {_rig.Output}\u001B[2J\u202E. ", run.Lines[^1], StringComparison.Ordinal);
        Assert.True(File.Exists(file));
    }

    /// <summary>In double quotes a shell would put the value of a variable in the place of its name.</summary>
    [Theory]
    [InlineData("a$HOME.yaml", "'{0}a$HOME.yaml'")]
    [InlineData("it's `id`.yaml", @"'{0}it'\''s `id`.yaml'")]
    [InlineData("İlçe sınırı.yaml", "'{0}İlçe sınırı.yaml'")]
    public async Task A_shell_reads_the_name_of_the_file_back_as_it_is(string name, string quoted)
    {
        var file = Path.Combine(_rig.Folder, name);
        quoted = quoted.Replace("{0}", _rig.Folder + "/", StringComparison.Ordinal);

        var run = await _rig.RunAsync(Of(Layer("s", "a")), "--output", file);

        Assert.Equal($"mapvolt: {InitRig.NextSteps(_rig.Reference, file, quoted)}", run.Lines[^1]);
        Assert.True(File.Exists(file));
    }
}
