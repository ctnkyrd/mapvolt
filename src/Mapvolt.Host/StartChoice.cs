using System.Collections.Immutable;
using Mapvolt.Config;
using Microsoft.Extensions.Logging;

namespace Mapvolt.Host;

/// <summary>
/// What the server serves, chosen once before the port opens: the document of <c>--config</c>, or the active revision of
/// the data directory. Without <c>--config</c> it holds the lock of the directory until it is disposed. The directory is
/// read here and never again, and no other revision than the active one is ever taken.
/// </summary>
internal sealed class StartChoice : IDisposable
{
    private IDisposable? _lock;

    /// <summary>Empty without <c>--config</c>, if nothing is active or the active revision cannot be read.</summary>
    public required ConfigurationDocument Document { get; init; }

    /// <summary><see cref="SnapshotLoader.NotStored"/> for everything that is not a stored revision.</summary>
    public long Revision { get; private init; } = SnapshotLoader.NotStored;

    /// <summary>What lines about the document begin with: the file of <c>--config</c>, or <c>revision 42</c>.</summary>
    public string Label { get; private init; } = "";

    public bool IsUnreadable { get; private init; }

    /// <summary>What the log says about the directory, in this order.</summary>
    public ImmutableArray<(LogLevel Level, string Text)> Lines { get; private init; } = [];

    /// <exception cref="StartupRefusedException">
    /// The directory holds revisions and there is <c>--config</c>. Or, without it, the lock is held or does nothing, or
    /// the directory cannot be created or opened.
    /// </exception>
    public static StartChoice Make(CommandLine line)
    {
        var directory = Path.GetFullPath(line.DataDirectory);
        var store = new RevisionStore(directory);
        if (line.ConfigFile is { } file)
        {
            // Before the document is read: such a directory refuses it, whatever it says.
            return HoldsActive(store)
                ? throw Refused(
                    $"{Draft.Visible(directory)}: this directory holds revisions, and --config would serve another document than its active one. Start without --config or MAPVOLT_CONFIG, or set --data-dir to another folder."
                )
                : new StartChoice { Document = ConfigFile.Load(file), Label = file };
        }

        var writer = Lock(store, Draft.Visible(directory));
        try
        {
            var choice = Read(store, directory);
            choice._lock = writer;
            return choice;
        }
        catch
        {
            writer.Dispose(); // whatever failed, the next start must find the directory free
            throw;
        }
    }

    public void Dispose() => _lock?.Dispose();

    /// <summary>Something is or was active here. A directory that this user cannot read is not used.</summary>
    private static bool HoldsActive(RevisionStore store)
    {
        try
        {
            return store.ReadActive() is { Number: not null } or { IsDamaged: true };
        }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    private static RevisionWriter Lock(RevisionStore store, string shown)
    {
        try
        {
            var (writer, error) = store.TryOpenWriter();
            return writer
                ?? throw Refused(
                    error!.Kind == RevisionProblem.LocksUnavailable
                        ? $"{shown}: file locks do nothing in this directory, so a second server could use it at the same time. This server does not start. Use a local folder or a Docker volume, not a network share, and remove DOTNET_SYSTEM_IO_DISABLEFILELOCKING if it is set."
                        : $"{shown}: another process holds the lock of this directory, a server or a command that changes its revisions, so this server does not start. Stop the other one, or give this server its own directory with --data-dir. Do not delete the file 'lock': the lock goes with the process, not with the file."
                );
        }
        catch (Exception failure) when (failure is UnauthorizedAccessException or IOException)
        {
            var reason = failure is IOException ? Draft.Visible(failure.Message.TrimEnd('.')) : "no permission";
            throw Refused(
                $"{shown}: this user cannot create or open the directory of revisions: {reason}. Set --data-dir or MAPVOLT_DATA_DIR to a folder that this user can write, or start with --config. In a container, the folder must belong to user 1654."
            );
        }
    }

    /// <summary>Every path is shown with its signs made visible: a folder can have any name.</summary>
    private static StartChoice Read(RevisionStore store, string directory)
    {
        var shown = Draft.Visible(directory);
        var lines = ImmutableArray.CreateBuilder<(LogLevel, string)>();

        StartChoice Unreadable(string reason)
        {
            lines.Add(
                (
                    LogLevel.Error,
                    $"Revisions: {shown}. The active revision cannot be read: {Draft.Visible(reason)} The server serves no layers and is not ready. It does not choose another revision by itself. Restore the files from a backup, then restart the server."
                )
            );
            return new()
            {
                Document = Empty(),
                IsUnreadable = true,
                Lines = lines.ToImmutable(),
            };
        }

        try
        {
            foreach (var folder in new[] { directory, Path.Combine(directory, "revisions") })
            {
                if (!OperatingSystem.IsWindows() && File.GetUnixFileMode(folder).HasFlag(UnixFileMode.OtherWrite))
                {
                    lines.Add(
                        (
                            LogLevel.Warning,
                            $"Revisions: {Draft.Visible(folder)} can be changed by every user of this machine, so anyone could replace a revision. Allow only the user of the server, for example with chmod 700."
                        )
                    );
                }
            }

            var active = store.ReadActive();
            if (active.IsDamaged)
            {
                return Unreadable(
                    "The file 'active' is damaged or missing, so it is not known which revision is live."
                );
            }
            if (active.Number is not { } number)
            {
                lines.Add(
                    (
                        LogLevel.Information,
                        $"Revisions: {shown}. No revision is active yet, so the server has no layers."
                    )
                );
                return new() { Document = Empty(), Lines = lines.ToImmutable() };
            }

            var (revision, error) = store.Read(number);
            if (revision is null)
            {
                return Unreadable(error!.Message);
            }
            var label = $"revision {number}";
            var parsed = ConfigurationDocument.Parse(revision.Text);
            if (parsed.Document is not { } document)
            {
                lines.AddRange(parsed.Errors.Select(e => (LogLevel.Error, Draft.Visible(ConfigFile.Line(label, e)))));
                var count = DraftWords.Counted(parsed.Errors.Length, "error");
                return Unreadable($"Revision {number} has {count}, listed above.");
            }
            lines.Add((LogLevel.Information, $"Revisions: {shown}, active revision {number}."));
            return new()
            {
                Document = document,
                Revision = number,
                Label = label,
                Lines = lines.ToImmutable(),
            };
        }
        catch (UnauthorizedAccessException)
        {
            return Unreadable(
                "This user may not read the files of the directory. They must belong to the user that runs the server."
            );
        }
        catch (IOException error)
        {
            return Unreadable(error.Message);
        }
    }

    private static StartupRefusedException Refused(string line) => new([line]);

    /// <summary>The defaults of section 1.2, from a document that says nothing but its version.</summary>
    private static ConfigurationDocument Empty() =>
        ConfigurationDocument.Parse("version: 1\n").Document
        ?? throw new InvalidOperationException("The built-in empty document is refused by the configuration reader.");
}
