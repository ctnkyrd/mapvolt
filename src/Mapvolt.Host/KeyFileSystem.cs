namespace Mapvolt.Host;

/// <summary>The real file system.</summary>
internal sealed class KeyFileSystem : IKeyFileSystem
{
    private const int FirstBuffer = 4096;

    public static KeyFileSystem Instance { get; } = new();

    public KeyFileRead Read(string path)
    {
        byte[] buffer = [];
        var fault = ReadInto(path, ref buffer, out var length);
        return fault == KeyFileFault.None
            ? KeyFileRead.Of(buffer.AsSpan(0, length).ToArray())
            : KeyFileRead.Failed(fault);
    }

    public KeyFileFault ReadInto(string path, ref byte[] buffer, out int length)
    {
        length = 0;
        try
        {
            // Empty after links are followed: a file with no line, or one that is no regular file. A named pipe has
            // no length, and opening it to read waits for a writer, which no managed call can see beforehand. A swap
            // of a regular file for a pipe between this check and the open needs write access to the folder of the
            // file, which is outside the threat model: whoever has it can write the keys.
            var info = new FileInfo(path);
            var size = (
                info.ResolveLinkTarget(returnFinalTarget: true) is { } target ? new FileInfo(target.FullName) : info
            ).Length;
            if (size == 0)
            {
                return KeyFileFault.Unreadable;
            }
            // Links are followed. The mode is read from the open file: the mode of a link says nothing.
            using var handle = File.OpenHandle(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete
            );
            return !OperatingSystem.IsWindows() && File.GetUnixFileMode(handle).HasFlag(UnixFileMode.OtherWrite)
                ? KeyFileFault.WritableByOthers
                : ReadAll(handle, size, ref buffer, out length);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return Directory.Exists(path) ? KeyFileFault.Unreadable : KeyFileFault.Missing;
        }
        catch (Exception error)
            when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // Also a link that loops and a name that no file system accepts.
            return KeyFileFault.Unreadable;
        }
    }

    /// <summary>Reads to the end, and one byte beyond the limit: that byte says "too large" without reading more.</summary>
    private static KeyFileFault ReadAll(
        Microsoft.Win32.SafeHandles.SafeFileHandle handle,
        long size,
        ref byte[] buffer,
        out int length
    )
    {
        length = 0;
        var wanted = (int)Math.Clamp(size + 1, FirstBuffer, KeyFile.LargestBytes + 1);
        if (buffer.Length < wanted)
        {
            buffer = new byte[wanted];
        }
        while (true)
        {
            if (length == buffer.Length)
            {
                if (buffer.Length > KeyFile.LargestBytes)
                {
                    return KeyFileFault.TooLarge;
                }
                Array.Resize(ref buffer, (int)Math.Min(buffer.Length * 2L, KeyFile.LargestBytes + 1));
            }
            var read = RandomAccess.Read(handle, buffer.AsSpan(length), length);
            if (read == 0)
            {
                return length > KeyFile.LargestBytes ? KeyFileFault.TooLarge : KeyFileFault.None;
            }
            length += read;
        }
    }

    public string? MountInfo()
    {
        try
        {
            return File.Exists("/proc/self/mountinfo") ? File.ReadAllText("/proc/self/mountinfo") : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public string? LinkTarget(string path)
    {
        try
        {
            return new FileInfo(path).ResolveLinkTarget(returnFinalTarget: true)?.FullName;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }
}
