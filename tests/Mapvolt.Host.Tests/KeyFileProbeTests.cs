using System.Text;
using Microsoft.Extensions.Logging.Abstractions;

namespace Mapvolt.Host.Tests;

public sealed class KeyFileProbeTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("mapvolt-keys-probe-").FullName;

    private static (string Text, List<TestKey> Keys) Big(int bytes, Random random)
    {
        var text = new StringBuilder(KeyRig.Format);
        var keys = new List<TestKey>();
        while (true)
        {
            var key = TestKey.Make(random);
            var line = key.Line() + "\n";
            if (text.Length + line.Length > bytes)
                break;
            text.Append(line);
            keys.Add(key);
        }
        // pad the last line with a note so that the size is exact
        return (text.ToString(), keys);
    }

    [Fact]
    public void Shrink_and_grow_with_the_kept_buffer()
    {
        var path = Path.Combine(_folder, "keys");
        var random = new Random(7);
        var (text, keys) = Big(KeyFile.LargestBytes - 200, random);
        var pad = KeyFile.LargestBytes - Encoding.UTF8.GetByteCount(text);
        var extra = TestKey.Make(random);
        var padded = extra.Line(more: "");
        // exact 1 MiB: append a blank-line padding (blank lines are allowed)
        var exact = text + new string('\n', pad);
        Assert.Equal(KeyFile.LargestBytes, Encoding.UTF8.GetByteCount(exact));
        using var rig = new KeyRig(r => new KeyFile(path, KeyFileSystem.Instance, r.Clock, NullLogger.Instance));
        void Twice()
        {
            rig.Clock.Advance(rig.File.Check());
            rig.Clock.Advance(rig.File.Check());
        }

        File.WriteAllText(path, exact);
        Twice();
        Assert.Equal("planning", rig.File.ClientOf(keys[^1].Key));
        Assert.Null(rig.File.Problem);

        var small = KeyRig.Content(extra.Line());
        File.WriteAllText(path, small);
        Twice();
        Assert.Null(rig.File.ClientOf(keys[^1].Key));
        Assert.Equal("planning", rig.File.ClientOf(extra.Key));
        Assert.Null(rig.File.Problem);

        // a prefix of the old content: the kept buffer still holds the rest
        var prefix = KeyRig.Content(keys[0].Line());
        File.WriteAllText(path, prefix);
        Twice();
        Assert.Equal("planning", rig.File.ClientOf(keys[0].Key));
        Assert.Null(rig.File.ClientOf(keys[1].Key));
        Assert.Null(rig.File.Problem);

        File.WriteAllText(path, exact + "\n");
        Twice();
        Assert.Null(rig.File.ClientOf(keys[0].Key));
        Assert.Contains("larger", rig.File.Problem);

        File.WriteAllText(path, exact);
        Twice();
        Assert.Equal("planning", rig.File.ClientOf(keys[0].Key));
        Assert.Null(rig.File.Problem);

        File.WriteAllText(path, small);
        Twice();
        File.WriteAllText(path, exact);
        Twice();
        Assert.Equal("planning", rig.File.ClientOf(keys[^1].Key));
        Assert.Null(rig.File.Problem);
    }

    [Fact]
    public async Task A_link_to_a_pipe_is_unreadable_at_once()
    {
        var pipe = KeyFileHostTests.Pipe(_folder);
        var link = Path.Combine(_folder, "link");
        File.CreateSymbolicLink(link, pipe);
        var task = Task.Run(() => KeyFileSystem.Instance.Read(link));
        try
        {
            Assert.Equal(
                KeyFileFault.Unreadable,
                (await task.WaitAsync(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken)).Fault
            );
        }
        catch (TimeoutException)
        {
            KeyFileHostTests.Release(pipe);
            await task;
            throw;
        }
    }

    [Fact]
    public void A_revocation_that_applied_as_the_fifth_read_and_was_read_again_is_remembered()
    {
        var random = new Random(9);
        var (k, l) = (TestKey.Make(random), TestKey.Make(random));
        using var rig = new KeyRig();
        var revoked = KeyRig.Content(k.Line(more: ",\"revoked\":\"2026-12-15\""), l.Line());
        rig.AppliesOnce(revoked);
        rig.Reads(revoked);

        rig.Applies(KeyRig.Content(k.Line(), l.Line()));

        Assert.Null(rig.File.ClientOf(k.Key));
        Assert.Equal("planning", rig.File.ClientOf(l.Key));
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);
}
