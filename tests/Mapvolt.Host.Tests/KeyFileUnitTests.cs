using Mapvolt.Config.Tests;

namespace Mapvolt.Host.Tests;

/// <summary>
/// Cases that the acceptance tests of the file of keys leave out: the path of a lookup, a stop, and a file system
/// that fails.
/// </summary>
public sealed class KeyFileUnitTests
{
    private static readonly Random Seed = new(1216);
    private static readonly TestKey K = TestKey.Make(Seed);

    [Fact]
    public void A_lookup_of_a_valid_key_allocates_nothing_and_so_does_an_unknown_key()
    {
        using var rig = new KeyRig();
        rig.Applies(KeyRig.Content(K.Line(more: ",\"expires\":\"2027-06-30\"")));
        var unknown = TestKey.Make(Seed).Key;

        // The compiler may allocate on this thread while it optimises the code, once, during a round. A lookup that
        // allocates does so in every round: so the least of several rounds is what the lookup itself allocates.
        var least = long.MaxValue;
        for (var round = 0; round < 8; round++)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            var found = 0;
            for (var i = 0; i < 2_000; i++)
            {
                found += rig.File.ClientOf(K.Key) is null ? 0 : 1;
                found += rig.File.ClientOf(unknown) is null ? 0 : 1;
            }
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Equal(2_000, found);
            least = Math.Min(least, allocated);
        }

        Assert.Equal(0, least);
    }

    [Fact]
    public async Task Dispose_stops_the_thread_also_while_it_waits_and_leaves_the_first_result_open()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new ManualClock();
        var files = new Counting();
        var file = new KeyFile(KeyRig.Path, files, clock, new Logs());
        file.Start();
        file.Start(); // a second start changes nothing
        await Until(() => files.Reads == 1, ct);

        var stopped = System.Diagnostics.Stopwatch.StartNew();
        file.Dispose();
        file.Dispose(); // twice is no harm
        clock.Advance(KeyFile.CheckEvery);
        await Task.Delay(50, ct);

        Assert.True(stopped.Elapsed < KeyFile.CheckEvery, "Dispose waited for a thread that was not stopped.");
        Assert.Equal(1, files.Reads);
        Assert.False(file.FirstResult.IsCompleted);
    }

    [Fact]
    public void A_file_system_that_throws_gives_no_key_and_the_check_does_not_throw()
    {
        using var rig = new KeyRig();
        rig.Applies(KeyRig.Content(K.Line()));
        Assert.Equal("planning", rig.File.ClientOf(K.Key));
        using var failing = new KeyFile(KeyRig.Path, new Throwing(), rig.Clock, rig.Logs);

        failing.Check();
        failing.Check();

        Assert.True(failing.FirstResult.IsCompletedSuccessfully);
        Assert.Null(failing.ClientOf(K.Key));
        Assert.NotNull(failing.Problem);
    }

    private static async Task Until(Func<bool> condition, CancellationToken ct)
    {
        var limit = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < limit, "The condition did not hold within 5 s.");
            await Task.Delay(1, ct);
        }
    }

    private sealed class Counting : IKeyFileSystem
    {
        private int _reads;

        public int Reads => Volatile.Read(ref _reads);

        public KeyFileRead Read(string path)
        {
            Interlocked.Increment(ref _reads);
            return ScriptedFiles.Text(KeyRig.Content());
        }

        public string? MountInfo() => null;

        public string? LinkTarget(string path) => null;
    }

    private sealed class Throwing : IKeyFileSystem
    {
        public KeyFileRead Read(string path) => throw new InvalidOperationException("no");

        public string? MountInfo() => throw new IOException("no");

        public string? LinkTarget(string path) => throw new IOException("no");
    }
}
