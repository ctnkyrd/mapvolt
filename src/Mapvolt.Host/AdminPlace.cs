using System.Text;

namespace Mapvolt.Host;

/// <summary>
/// The place of the socket for commands: <c>admin/socket</c> in the data directory, and no other. The folder
/// <c>admin</c> belongs to the user of the server and is closed to others. Nothing that is not ours is deleted or
/// changed, and no mode is set after the fact, so no link is followed. Every reason ends a sentence.
/// </summary>
internal static class AdminPlace
{
    public const string NoSocket = "the data directory does not allow a socket. In Docker, use a named volume";

    public const string NoUser = "this system cannot say who uses a socket, which commands need";

    private const string InTheWay = "'admin' in the data directory is not the folder of a server. Remove it";

    private const string NotMade =
        "the server cannot make the folder 'admin' in the data directory. Check free space, and that the user of the server may write there (user 1654 in the image)";

    private const string NoRight =
        "the server made the folder 'admin' but has no right to use it. Start the server with umask 0077 or 0022";

    private const UnixFileMode Owner = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    // The nine rights, without the bits for the user and the group of new entries. A folder below one that hands on
    // its group gets such a bit, and it gives nobody a right.
    private const UnixFileMode Rights = (UnixFileMode)0x1FF;

    public static string Folder(string directory) => Path.Combine(directory, "admin");

    public static string Socket(string directory) => Path.Combine(directory, "admin", "socket");

    /// <summary>
    /// Why there can be no socket in this directory, as far as the server and a command both see it, without touching
    /// anything. Null: nothing speaks against it.
    /// </summary>
    /// <exception cref="UnauthorizedAccessException">This user may not look into the directory.</exception>
    public static string? Against(string directory)
    {
        // The system takes 104 bytes for the path of a socket on macOS and 108 on Linux, with the final zero, and
        // "/admin/socket" takes 13 of them.
        var most = OperatingSystem.IsMacOS() ? 90 : 94;
        var bytes = Encoding.UTF8.GetByteCount(directory);
        if (bytes > most)
        {
            return $"the path of the data directory is too long for a socket ({bytes} bytes, at most {most}). Use a shorter one with --data-dir or MAPVOLT_DATA_DIR";
        }
        var folder = Folder(directory);
        return new FileInfo(folder).LinkTarget is not null || File.Exists(folder) ? InTheWay : null;
    }

    /// <summary>
    /// For the server, while it holds the lock of the directory, so that whatever is there was left by a server that is
    /// gone. Removes that and makes the folder. Null: done. Else the reason, and nothing of ours is left.
    /// </summary>
    public static string? Prepare(string directory)
    {
        if (OperatingSystem.IsWindows())
        {
            return NoUser;
        }
        if (Against(directory) is { } reason)
        {
            return reason;
        }
        var folder = Folder(directory);
        if (Directory.Exists(folder) && !Remove(directory))
        {
            return InTheWay;
        }
        try
        {
            Directory.CreateDirectory(folder, Owner);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return NotMade;
        }

        // The call also succeeds for a folder or a link that somebody else made meanwhile, and the mask of the shell
        // takes rights away. So the folder is looked at.
        var made = new DirectoryInfo(folder);
        if (made.LinkTarget is not null)
        {
            return InTheWay;
        }
        var rights = made.UnixFileMode & Rights;
        if (rights == Owner)
        {
            return null;
        }
        Remove(directory);
        return (rights & Owner) == Owner ? NoSocket : NoRight;
    }

    /// <summary>Deletes the socket, then the folder if nothing else is in it. False: something is left.</summary>
    public static bool Remove(string directory)
    {
        var folder = Folder(directory);
        try
        {
            if (new FileInfo(folder).LinkTarget is not null)
            {
                return false; // the socket behind a link is not ours
            }
            File.Delete(Socket(directory)); // a link goes, never what it leads to
            Directory.Delete(folder);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
