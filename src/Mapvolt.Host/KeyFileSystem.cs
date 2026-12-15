namespace Mapvolt.Host;

/// <summary>The real file system.</summary>
internal sealed class KeyFileSystem : IKeyFileSystem
{
    private const int FirstBuffer = 4096;

    public static KeyFileSystem Instance { get; } = new();

    public KeyFileRead Read(string path)
    {
        try
        {
            // Links are followed. The mode is read from the open file: the mode of a link says nothing.
            using var handle = File.OpenHandle(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete
            );
            return !OperatingSystem.IsWindows() && File.GetUnixFileMode(handle).HasFlag(UnixFileMode.OtherWrite)
                ? KeyFileRead.Failed(KeyFileFault.WritableByOthers)
                : ReadAll(handle);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return KeyFileRead.Failed(KeyFileFault.Missing);
        }
        catch (Exception error)
            when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // Also a folder, a link that loops and a name that no file system accepts.
            return KeyFileRead.Failed(KeyFileFault.Unreadable);
        }
    }

    /// <summary>Reads to the end, and one byte beyond the limit: that byte says "too large" without reading more.</summary>
    private static KeyFileRead ReadAll(Microsoft.Win32.SafeHandles.SafeFileHandle handle)
    {
        var buffer = new byte[Math.Clamp(Length(handle) + 1, FirstBuffer, KeyFile.LargestBytes + 1)];
        var total = 0;
        while (true)
        {
            if (total == buffer.Length)
            {
                if (buffer.Length > KeyFile.LargestBytes)
                {
                    return KeyFileRead.Failed(KeyFileFault.TooLarge);
                }
                Array.Resize(ref buffer, (int)Math.Min(buffer.Length * 2L, KeyFile.LargestBytes + 1));
            }
            // A pipe has no offset and ignores it.
            var read = RandomAccess.Read(handle, buffer.AsSpan(total), total);
            if (read == 0)
            {
                break;
            }
            total += read;
        }
        return KeyFileRead.Of(buffer.AsSpan(0, total).ToArray());
    }

    private static int Length(Microsoft.Win32.SafeHandles.SafeFileHandle handle)
    {
        try
        {
            return (int)Math.Min(RandomAccess.GetLength(handle), KeyFile.LargestBytes);
        }
        catch (Exception error) when (error is NotSupportedException or IOException)
        {
            return 0;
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
