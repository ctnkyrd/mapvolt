using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;

namespace Mapvolt.Host.Tests;

/// <summary>The file of keys as the system gives it, and one run with a real file and clock.</summary>
public sealed class KeyFileSystemTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("mapvolt-keys-").FullName;

    private static KeyFileRead Read(string path) => KeyFileSystem.Instance.Read(path);

    private string Write(string name, int bytes, UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite)
    {
        var path = Path.Combine(_folder, name);
        File.WriteAllBytes(path, Encoding.ASCII.GetBytes(new string('x', bytes)));
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, mode);
        }
        return path;
    }

    [Fact]
    public void A_file_is_read_whole_and_a_larger_one_is_refused()
    {
        var file = Write("keys", 900_000);
        Assert.Equal(File.ReadAllBytes(file), Read(file).Content);
        Assert.Equal(KeyFileFault.None, Read(file).Fault);

        Assert.Equal(KeyFileRead.Failed(KeyFileFault.TooLarge), Read(Write("huge", 1024 * 1024 + 1)));
        Assert.Equal(KeyFileRead.Failed(KeyFileFault.Missing), Read(Path.Combine(_folder, "none")));
        Assert.Null(Read(_folder).Content);
        Assert.NotEqual(KeyFileFault.None, Read(_folder).Fault);
    }

    [Fact]
    public void Group_write_is_allowed_and_write_for_others_is_refused_also_through_a_link()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix modes only.");
        const UnixFileMode Rw = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead;
        var group = Write("664", 10, Rw | UnixFileMode.GroupWrite | UnixFileMode.OtherRead);
        var others = Write("666", 10, Rw | UnixFileMode.GroupWrite | UnixFileMode.OtherRead | UnixFileMode.OtherWrite);
        var plain = Write("644", 10, Rw | UnixFileMode.OtherRead);

        Assert.NotNull(Read(group).Content);
        Assert.Equal(KeyFileRead.Failed(KeyFileFault.WritableByOthers), Read(others));
        Assert.Equal(
            KeyFileRead.Failed(KeyFileFault.WritableByOthers),
            Read(File.CreateSymbolicLink(Path.Combine(_folder, "l666"), others).FullName)
        );
        var link = File.CreateSymbolicLink(Path.Combine(_folder, "l644"), plain).FullName;
        Assert.NotNull(Read(link).Content);
        Assert.Equal(plain, KeyFileSystem.Instance.LinkTarget(link));
        Assert.Null(KeyFileSystem.Instance.LinkTarget(plain));
    }

    [Fact]
    public void A_file_that_cannot_be_read_gives_no_content()
    {
        Assert.SkipWhen(
            OperatingSystem.IsWindows() || Environment.UserName == "root",
            "Unix modes, and root reads all."
        );
        Assert.Null(Read(Write("000", 10, UnixFileMode.None)).Content);
    }

    [Fact]
    public void Mountinfo_is_read_where_it_exists()
    {
        var text = KeyFileSystem.Instance.MountInfo();
        Assert.Equal(File.Exists("/proc/self/mountinfo"), text is not null);
        Assert.True(text is null || text.Contains(" / ", StringComparison.Ordinal));
    }

    /// <summary>
    /// A layout as Kubernetes makes it: keys -> ..data/keys, ..data -> ..g1. Each revocation keeps size and time of
    /// the file, and must be seen within 3 s: by an edit in place, by a rename over the file, and by a new link.
    /// </summary>
    [Fact]
    public async Task One_run_with_a_real_file_sees_each_revocation_within_3_s()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Links as on Linux.");
        var ct = TestContext.Current.CancellationToken;
        var random = new Random(77);
        TestKey[] keys = [TestKey.Make(random), TestKey.Make(random), TestKey.Make(random), TestKey.Make(random)];
        string Content(int revoked) =>
            KeyRig.Content([
                .. keys.Select(
                    (k, i) =>
                        k.Line(
                            more: i < revoked
                                ? ",\"revoked\":\"2020-01-01\",\"note\":\"xxxxxxx\""
                                : $",\"note\":\"{new string('x', 30)}\""
                        )
                ),
            ]);
        Assert.Equal(Content(0).Length, Content(3).Length);
        var time = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        void Put(string path, int revoked)
        {
            File.WriteAllText(path, Content(revoked));
            File.SetLastWriteTimeUtc(path, time);
        }
        Directory.CreateDirectory(Path.Combine(_folder, "..g1"));
        Directory.CreateDirectory(Path.Combine(_folder, "..g2"));
        var inPlace = Path.Combine(_folder, "..g1", "keys");
        Put(inPlace, 0);
        File.CreateSymbolicLink(Path.Combine(_folder, "..data"), "..g1");
        var path = File.CreateSymbolicLink(Path.Combine(_folder, "keys"), Path.Combine("..data", "keys")).FullName;

        using var file = new KeyFile(path, KeyFileSystem.Instance, TimeProvider.System, NullLogger.Instance);
        file.Start();
        await file.FirstResult.WaitAsync(TimeSpan.FromSeconds(3), ct);
        Assert.All(keys, k => Assert.Equal("planning", file.ClientOf(k.Key)));

        Put(inPlace, 1);
        await Refused(file, keys[0], ct);

        Put(inPlace + ".new", 2);
        File.Move(inPlace + ".new", inPlace, overwrite: true);
        await Refused(file, keys[1], ct);

        Put(Path.Combine(_folder, "..g2", "keys"), 3);
        File.CreateSymbolicLink(Path.Combine(_folder, "..data.new"), "..g2");
        // rename(2) over the link, as the kubelet does. File.Move refuses a link to a folder.
        string[] mv =
        [
            OperatingSystem.IsMacOS() ? "-fh" : "-fT",
            Path.Combine(_folder, "..data.new"),
            Path.Combine(_folder, "..data"),
        ];
        using (var move = Process.Start("mv", mv))
        {
            await move.WaitForExitAsync(ct);
            Assert.Equal(0, move.ExitCode);
        }
        await Refused(file, keys[2], ct);

        Assert.Equal("planning", file.ClientOf(keys[3].Key));
    }

    private static async Task Refused(KeyFile file, TestKey key, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        while (file.ClientOf(key.Key) is not null)
        {
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(3), "The revocation was not seen within 3 s.");
            await Task.Delay(10, ct);
        }
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);
}
