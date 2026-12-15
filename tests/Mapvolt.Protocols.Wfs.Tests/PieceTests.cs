using System.Buffers;
using System.IO.Pipelines;
using System.Reflection;
using Mapvolt.Core;
using static Mapvolt.Protocols.Wfs.Tests.Samples;

namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>How an answer of shared pieces is sent, and that one request reads one snapshot.</summary>
public sealed class PieceTests
{
    private const int Piece = 32 * 1024;

    /// <summary>
    /// Through reflection, because HTTP does not show when the server flushes, nor whether it stops for a client that
    /// has left. A loop that never ends fails after the time limit.
    /// </summary>
    [Fact]
    public async Task Random_pieces_arrive_whole_and_are_flushed_after_each_32_KB()
    {
        var copy = typeof(WfsHandler).GetMethod("CopyAsync", BindingFlags.Static | BindingFlags.NonPublic)!;
        var random = new Random(20261215);
        for (var i = 0; i < 500; i++)
        {
            ReadOnlyMemory<byte>[] body = [.. Enumerable.Range(0, random.Next(30)).Select(_ => Bytes(random))];
            var (whole, gone) = (new Target(), new Target(flushesUntilGone: 2));

            await Task.Run(
                    async () =>
                    {
                        await (ValueTask)copy.Invoke(null, [body, whole, CancellationToken.None])!;
                        await (ValueTask)copy.Invoke(null, [body, gone, CancellationToken.None])!;
                    },
                    TestContext.Current.CancellationToken
                )
                .WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

            Assert.True(whole.Written.SequenceEqual(body.SelectMany(piece => piece.ToArray()).ToArray()));
            Assert.Equal((0, true), (whole.Waiting, whole.Most <= Piece));
            Assert.True(gone.Written.Length <= 2 * Piece, "It went on after the client had left.");
        }
    }

    /// <summary>Each read of the snapshot gives the other one, so a second read would mix two documents.</summary>
    [Theory]
    [InlineData(TestServer.DescribeFeatureType)]
    [InlineData(TestServer.DescribeFeatureType + "&TYPENAMES=l2,l0")]
    [InlineData(TestServer.GetCapabilities)]
    public async Task A_request_reads_the_snapshot_once(string query)
    {
        await using var server = TestServer.Start();
        var (first, second) = (Document(17, "first"), Document(18, "second"));
        var expected = new Dictionary<string, string>();
        foreach (var snapshot in new[] { first, second })
        {
            server.Snapshots.Current = snapshot;
            expected[$"{snapshot.Revision}"] = await server.Client.GetStringAsync(
                $"/wfs?{query}",
                TestContext.Current.CancellationToken
            );
        }
        var reads = 0;
        server.Snapshots.AfterRead = () => server.Snapshots.Current = ++reads % 2 == 0 ? first : second;

        for (var i = 0; i < 4; i++)
        {
            using var response = await server.GetAsync(query);

            var revision = response.Headers.GetValues("Mapvolt-Revision").Single();
            Assert.Equal(
                expected[revision],
                await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)
            );
        }
    }

    private static Snapshot Document(long revision, string column) =>
        Snapshot(
            null,
            [
                .. Enumerable
                    .Range(0, 3)
                    .Select(i => Layer($"l{i}", title: column).Table([new($"{column}{i}", AttributeType.Text)])),
            ]
        ) with
        {
            Revision = revision,
        };

    private static ReadOnlyMemory<byte> Bytes(Random random)
    {
        var bytes = new byte[
            random.Next(7) switch
            {
                0 => 0,
                1 => Piece,
                2 => Piece - 1,
                3 => Piece + 1,
                4 => random.Next(5 * Piece),
                _ => random.Next(300),
            }
        ];
        random.NextBytes(bytes);
        return bytes;
    }

    /// <summary>Keeps what is written, and how much waits for a flush. After some flushes the client is gone.</summary>
    private sealed class Target(int flushesUntilGone = int.MaxValue) : PipeWriter
    {
        private readonly ArrayBufferWriter<byte> _written = new();
        private int _flushes;

        public ReadOnlySpan<byte> Written => _written.WrittenSpan;
        public int Waiting { get; private set; }
        public int Most { get; private set; }

        public override Memory<byte> GetMemory(int sizeHint = 0) => _written.GetMemory(sizeHint);

        public override Span<byte> GetSpan(int sizeHint = 0) => _written.GetSpan(sizeHint);

        public override void Advance(int bytes)
        {
            _written.Advance(bytes);
            Waiting += bytes;
            Most = Math.Max(Most, Waiting);
        }

        public override ValueTask<FlushResult> FlushAsync(CancellationToken cancellationToken = default)
        {
            Waiting = 0;
            return new(new FlushResult(isCanceled: false, isCompleted: ++_flushes >= flushesUntilGone));
        }

        public override void CancelPendingFlush() { }

        public override void Complete(Exception? exception = null) { }
    }
}
