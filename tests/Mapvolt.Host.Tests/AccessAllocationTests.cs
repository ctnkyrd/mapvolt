using System.Net.Sockets;
using System.Text;
using Mapvolt.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using static Mapvolt.Host.Tests.AccessHost;

namespace Mapvolt.Host.Tests;

/// <summary>Tests that count the bytes of the whole process. Nothing else may run at the same time.</summary>
[CollectionDefinition(nameof(HostAlone), DisableParallelization = true)]
public sealed class HostAlone;

/// <summary>
/// Finding the client of a valid key allocates nothing. Measured over HTTP: a request with the key against the same
/// request without one, to a route with the mark whose module does nothing, so only the access step differs.
/// </summary>
[Collection(nameof(HostAlone))]
public sealed class AccessAllocationTests
{
    private const int Requests = 1_000;
    private const int Rounds = 7;

    /// <summary>Bytes per request [target]. One string of the key alone would be about 120.</summary>
    private const double MostBytesPerRequest = 8;

    [Theory]
    [InlineData("Bearer")]
    [InlineData("Basic")]
    public async Task A_request_with_a_valid_key_allocates_no_more_than_one_without_a_key(string scheme)
    {
        await using var host = await StartAsync(app =>
            app.MapGet(
                    "/probe",
                    (RequestDelegate)(
                        context =>
                        {
                            context.Response.StatusCode = StatusCodes.Status204NoContent;
                            return Task.CompletedTask;
                        }
                    )
                )
                .WithMetadata(new AsksRights())
        );
        host.Activate(host.Restricted());
        var credential = scheme == "Bearer" ? Bearer(host.PlanningKey) : Basic(host.PlanningKey);
        var known = await host.GetAsync(WmsCapabilities, credential);
        Assert.True(
            known.Body.Contains("parcels", StringComparison.Ordinal),
            $"The host does not know the key of planning, so its cost cannot be measured: {known}"
        );

        using var keyed = new Connection(host.Port, $"Authorization: {credential}\r\n");
        using var plain = new Connection(host.Port, "");
        for (var i = 0; i < 3 * Requests; i++)
        {
            keyed.RoundTrip();
            plain.RoundTrip();
        }

        var more = new double[Rounds];
        for (var round = 0; round < Rounds; round++)
        {
            var start = GC.GetTotalAllocatedBytes(precise: true);
            for (var i = 0; i < Requests; i++)
            {
                plain.RoundTrip();
            }
            var middle = GC.GetTotalAllocatedBytes(precise: true);
            for (var i = 0; i < Requests; i++)
            {
                keyed.RoundTrip();
            }
            var end = GC.GetTotalAllocatedBytes(precise: true);
            more[round] = ((end - middle) - (middle - start)) / (double)Requests;
        }

        Array.Sort(more);
        Assert.True(
            more[Rounds / 2] <= MostBytesPerRequest,
            $"A request with a valid key by {scheme} allocated {more[Rounds / 2]:0.0} bytes more than one without "
                + $"(median of {Rounds} rounds of {Requests}; all: {string.Join(", ", more.Select(m => m.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)))})."
        );
    }

    /// <summary>One kept connection that sends the same request again and again, and allocates nothing itself.</summary>
    private sealed class Connection : IDisposable
    {
        private readonly Socket _socket = new(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        private readonly byte[] _request;
        private readonly byte[] _answer = new byte[4096];

        public Connection(int port, string header)
        {
            _socket.Connect("127.0.0.1", port);
            _request = Encoding.ASCII.GetBytes($"GET /probe HTTP/1.1\r\nHost: maps\r\n{header}\r\n");
        }

        public void RoundTrip()
        {
            _socket.Send(_request);
            var filled = 0;
            while (_answer.AsSpan(0, filled).IndexOf("\r\n\r\n"u8) < 0)
            {
                var read = _socket.Receive(_answer.AsSpan(filled));
                if (read == 0)
                {
                    throw new InvalidOperationException("The server closed the connection.");
                }
                filled += read;
            }
            if (!_answer.AsSpan(0, filled).StartsWith("HTTP/1.1 204"u8))
            {
                throw new InvalidOperationException(Encoding.ASCII.GetString(_answer, 0, filled));
            }
        }

        public void Dispose() => _socket.Dispose();
    }
}
