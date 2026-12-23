using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace Mapvolt.Host;

/// <summary>
/// Who is at the other end of a Unix socket, as the system says it. The numbers and the layouts of the answers are those
/// of Linux (<c>SO_PEERCRED</c>) and macOS (<c>LOCAL_PEERCRED</c>). Another system gives no answer.
/// </summary>
internal static class PeerUser
{
    /// <summary>The user at the other end of a connected Unix socket. Null: nobody can say.</summary>
    public static uint? Of(Socket socket)
    {
        // The answer of macOS has 76 bytes, the one of Linux 12. In both the user is at byte 4.
        Span<byte> answer = stackalloc byte[76];
        try
        {
            if (OperatingSystem.IsLinux())
            {
                return socket.GetRawSocketOption(1, 17, answer[..12]) == 12 ? UserIn(answer) : null;
            }
            // The first number of macOS is the version of the layout, which has to be 0.
            return
                OperatingSystem.IsMacOS()
                && socket.GetRawSocketOption(0, 1, answer) >= 8
                && MemoryMarshal.Read<uint>(answer) == 0
                ? UserIn(answer)
                : null;
        }
        catch (SocketException)
        {
            return null; // for example, the other end is gone
        }
        // Linux says that nobody is there with the number that no user can have.
        static uint? UserIn(ReadOnlySpan<byte> answer) =>
            MemoryMarshal.Read<uint>(answer[4..]) is var user and not uint.MaxValue ? user : null;
    }

    /// <summary>
    /// The user of this process, asked at the connecting end of a connection to itself. Whoever else connects to the
    /// name is at the accepting end. On Linux the name has no file; on macOS it lies in a private folder for a moment.
    /// Null: this system cannot say.
    /// </summary>
    public static uint? Own()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            return null;
        }
        DirectoryInfo? folder = null;
        try
        {
            folder = OperatingSystem.IsMacOS() ? Directory.CreateTempSubdirectory("mapvolt-") : null;
            var name = folder is null ? $"\0mapvolt-{Guid.NewGuid():N}" : Path.Combine(folder.FullName, "s");
            using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            listener.Bind(new UnixDomainSocketEndPoint(name));
            listener.Listen(1);
            using var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            client.Connect(new UnixDomainSocketEndPoint(name));
            return Of(client);
        }
        catch (Exception error)
            when (error is SocketException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null; // also a path of the temporary folder that is too long for a socket
        }
        finally
        {
            folder?.Delete(recursive: true);
        }
    }
}
