using System.Diagnostics;

namespace Mapvolt.Host.Tests;

/// <summary>
/// A file that holds another text at each read, as when an operator writes it at the wrong moment. It is a named pipe,
/// and the next pipe takes its place before the reader gets its text, so no read can see two texts.
/// </summary>
internal sealed class ChangingFile : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("mapvolt-changing-").FullName;
    private readonly Thread _writer;
    private volatile bool _over;
    private int _reads;

    /// <param name="text">The text of a read, the first one has the number 1.</param>
    public ChangingFile(Func<int, string> text)
    {
        Path = System.IO.Path.Combine(_folder, "connection");
        MakePipe(Path);
        _writer = new Thread(() =>
        {
            while (true)
            {
                // Waits here until somebody opens the file to read it.
                using var pipe = new FileStream(Path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite, 0);
                if (_over)
                {
                    return;
                }
                MakePipe(Path + ".next");
                File.Move(Path + ".next", Path, overwrite: true);
                pipe.Write(System.Text.Encoding.UTF8.GetBytes(text(Interlocked.Increment(ref _reads))));
            }
        })
        {
            IsBackground = true,
        };
        _writer.Start();
    }

    public string Path { get; }

    public int Reads => Volatile.Read(ref _reads);

    public void Dispose()
    {
        _over = true;
        File.ReadAllText(Path); // frees the writer
        _writer.Join();
        Directory.Delete(_folder, recursive: true);
    }

    private static void MakePipe(string path)
    {
        using var made = Process.Start("mkfifo", [path]);
        made.WaitForExit();
        Assert.Equal(0, made.ExitCode);
    }
}
