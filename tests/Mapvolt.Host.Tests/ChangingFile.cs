using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Mapvolt.Host.Tests;

/// <summary>
/// The file of a connection while an operator changes it again and again. A thread puts a new file with the next text in
/// its place without a pause, so whoever reads it twice soon gets two texts. No read sees half of one.
/// </summary>
/// <remarks>
/// No test can choose the moment between two reads. So a test reads until it has seen <see cref="Enough"/> texts: right
/// code passes always, and code that reads twice would have to be lucky each time.
/// </remarks>
internal sealed class ChangingFile : IDisposable
{
    /// <summary>So many different texts has a test to see before it ends.</summary>
    public const int Enough = 100;

    private readonly string _folder = Directory.CreateTempSubdirectory("mapvolt-changing-").FullName;
    private readonly Thread _writer;
    private volatile bool _over;

    /// <param name="text">The text with this number, the first one has the number 1.</param>
    public ChangingFile(Func<int, string> text)
    {
        Path = System.IO.Path.Combine(_folder, "connection");
        Put(1);
        _writer = new Thread(() =>
        {
            for (var i = 2; !_over; i++)
            {
                Put(i);
            }
        })
        {
            IsBackground = true,
        };
        _writer.Start();

        void Put(int number)
        {
            File.WriteAllText(Path + ".next", text(number));
            File.Move(Path + ".next", Path, overwrite: true);
        }
    }

    public string Path { get; }

    /// <summary>The names in <c>sources</c> of a document, each with this file. One document reads it many times.</summary>
    public string Sources(int count) =>
        string.Join(
            ", ",
            Enumerable.Range(0, count).Select(i => $"s{i}: {{ type: postgis, connection: \"file:{Path}\" }}")
        );

    public void Dispose()
    {
        _over = true;
        _writer.Join();
        Directory.Delete(_folder, recursive: true);
    }
}

/// <summary>Listens like a database, notes the user that a client logs in with, and closes the connection.</summary>
internal sealed class UserListener : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private volatile string? _last;

    public UserListener()
    {
        _listener.Start();
        _ = ListenAsync();
    }

    /// <summary>The start of a connection to this listener, without a user.</summary>
    public string Connection =>
        $"Host=127.0.0.1;Port={((IPEndPoint)_listener.LocalEndpoint).Port};Database=none;SSL Mode=Disable";

    /// <summary>The user of the last connection.</summary>
    public string? Last => _last;

    public void Dispose() => _listener.Dispose();

    private async Task ListenAsync()
    {
        try
        {
            while (true)
            {
                using var client = await _listener.AcceptTcpClientAsync();
                var stream = client.GetStream();
                // The first message: its length, the version, and then names and values, each with a zero at its end.
                var length = new byte[4];
                await stream.ReadExactlyAsync(length);
                var rest = new byte[BinaryPrimitives.ReadInt32BigEndian(length) - 4];
                await stream.ReadExactlyAsync(rest);
                var words = Encoding.UTF8.GetString(rest.AsSpan(4)).Split('\0');
                _last = words[Array.IndexOf(words, "user") + 1];
            }
        }
        catch (Exception over) when (over is SocketException or ObjectDisposedException)
        {
            // The test is over.
        }
    }
}
