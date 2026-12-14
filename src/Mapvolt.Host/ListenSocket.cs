using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets;
using Microsoft.Extensions.Logging;

namespace Mapvolt.Host;

/// <summary>
/// The socket that Kestrel listens on, with a small mark for unsent bytes. Accepted connections inherit the mark.
/// </summary>
/// <remarks>
/// Linux lets a program write again only when about a third of the send buffer is free, and the buffer grows to
/// megabytes. The server then sees a steady client stand still for half a minute or more, and the rule for slow
/// clients cuts it.
/// TCP_NOTSENT_LOWAT limits the bytes that wait in the system and have not been sent at all; the program wakes when
/// half of it is left. Bytes on their way do not count, so a fast client far away loses nothing. It also keeps the
/// answers of slow clients out of the memory of the system, which counts against the container.
/// Windows has no such option: there a standstill is seen only as exactly as the send buffer allows.
/// </remarks>
internal static class ListenSocket
{
    public const int MostUnsent = 128 * 1024;

    private const int Tcp = 6; // IPPROTO_TCP, the same number on every system

    /// <summary>TCP_NOTSENT_LOWAT: linux/tcp.h, and netinet/tcp.h of macOS. Null where it does not exist.</summary>
    public static int? UnsentOption =>
        OperatingSystem.IsLinux() ? 25
        : OperatingSystem.IsMacOS() ? 0x201
        : null;

    public static Socket Create(EndPoint endpoint, ILogger logger) => Create(endpoint, UnsentOption, logger);

    /// <param name="option">Number of the option, for tests.</param>
    internal static Socket Create(EndPoint endpoint, int? option, ILogger logger)
    {
        var socket = SocketTransportOptions.CreateDefaultBoundListenSocket(endpoint);
        if (option is { } name && endpoint is IPEndPoint)
        {
            try
            {
                socket.SetRawSocketOption(Tcp, name, BitConverter.GetBytes(MostUnsent));
            }
            catch (SocketException error)
            {
                // Some sandboxes do not know it. The server works without it.
                logger.LogWarning(
                    error,
                    "The system does not accept a limit for unsent bytes. Clients with a slow connection may be disconnected too early."
                );
            }
        }
        return socket;
    }
}
