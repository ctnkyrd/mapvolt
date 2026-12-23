using System.Collections.Immutable;
using Mapvolt.Config;
using Microsoft.Extensions.Logging;

namespace Mapvolt.Host;

/// <summary>
/// What the server serves, chosen once before the port opens: the document of <c>--config</c>, or the active revision of
/// the data directory. Without <c>--config</c> it holds the lock of the directory until it is disposed. The directory is
/// read here and never again, and no other revision than the active one is ever taken.
/// </summary>
internal sealed partial class StartChoice : IDisposable
{
    /// <summary>Empty without <c>--config</c>, if nothing is active or the active revision cannot be read.</summary>
    public required ConfigurationDocument Document { get; init; }

    /// <summary><see cref="SnapshotLoader.NotStored"/> for everything that is not a stored revision.</summary>
    public long Revision { get; private init; } = SnapshotLoader.NotStored;

    /// <summary>What lines about the document begin with: the file of <c>--config</c>, or <c>revision 42</c>.</summary>
    public string Label { get; private init; } = "";

    public bool IsUnreadable { get; private init; }

    /// <summary>
    /// Why no layers are served, if the active revision cannot be read. The number is the one that <c>active</c> gave.
    /// With <c>Pointer</c>, <c>damaged</c> or <c>folder</c>, it is the file <c>active</c> that is at fault.
    /// </summary>
    public (long? Number, string Reason, string? Pointer)? Fault { get; private init; }

    /// <summary>The data directory as a full path. Null with <c>--config</c>: no command reaches such a server.</summary>
    public string? DataDirectory { get; private set; }

    /// <summary>
    /// Holds the lock of the data directory, and only it can change what is active. Null with <c>--config</c>. Whoever uses
    /// it does not dispose it: the lock goes last, with this object.
    /// </summary>
    public RevisionWriter? Writer { get; private set; }

    /// <summary>Of the active revision, if the server starts with it.</summary>
    public RevisionFacts? Facts { get; private init; }

    /// <summary>What the log says about the directory, in this order. No logger exists yet when they are found.</summary>
    public ImmutableArray<Action<ILogger>> Lines { get; private init; } = [];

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
            (choice.Writer, choice.DataDirectory) = (writer, directory);
            return choice;
        }
        catch
        {
            writer.Dispose(); // whatever failed, the next start must find the directory free
            throw;
        }
    }

    public void Dispose() => Writer?.Dispose();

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

    /// <summary>
    /// Every path is shown with its signs made visible: a folder can have any name. The log shows the folder as it is, also
    /// when a database has a name that is in it. A reason is a text of others and is cleaned.
    /// </summary>
    private static StartChoice Read(RevisionStore store, string directory)
    {
        var shown = new OperatorText(Draft.Visible(directory));
        var lines = ImmutableArray.CreateBuilder<Action<ILogger>>();

        long? number = null;
        string? pointer = null;

        // The status says the same as the log, unless the log has lines above it that the status does not have.
        StartChoice Unreadable(string reason, string? toStatus = null)
        {
            lines.Add(log => NotRead(log, shown, Draft.Visible(reason)));
            return new()
            {
                Document = Empty(),
                IsUnreadable = true,
                Fault = (number, toStatus ?? reason, pointer),
                Lines = lines.ToImmutable(),
            };
        }

        try
        {
            foreach (var folder in new[] { directory, Path.Combine(directory, "revisions") })
            {
                if (!OperatingSystem.IsWindows() && File.GetUnixFileMode(folder).HasFlag(UnixFileMode.OtherWrite))
                {
                    lines.Add(log => OpenToAll(log, new OperatorText(Draft.Visible(folder))));
                }
            }

            var active = store.ReadActive();
            if (active.IsDamaged)
            {
                pointer = store.ActiveIsFolder() ? "folder" : "damaged";
                return Unreadable(
                    "The file 'active' is damaged or missing, so it is not known which revision is live."
                );
            }
            if ((number = active.Number) is null)
            {
                lines.Add(log => NoneActive(log, shown));
                return new() { Document = Empty(), Lines = lines.ToImmutable() };
            }

            var (revision, error) = store.Read(number.Value);
            if (revision is null)
            {
                return Unreadable(error!.Message);
            }
            var label = $"revision {number}";
            var parsed = ConfigurationDocument.Parse(revision.Text);
            if (parsed.Document is not { } document)
            {
                lines.AddRange(
                    parsed.Errors.Select(e =>
                        (Action<ILogger>)(log => WrongDocument(log, Draft.Visible(ConfigFile.Line(label, e))))
                    )
                );
                return Unreadable(
                    HasErrors(number.Value, parsed.Errors.Length, "above"),
                    HasErrors(number.Value, parsed.Errors.Length, "in the log of the server")
                );
            }
            lines.Add(log => ActiveRevision(log, shown, revision.Facts.Number));
            return new()
            {
                Document = document,
                Revision = number.Value,
                Label = label,
                Facts = revision.Facts,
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

    /// <summary>The reason for a stored document that this version cannot read. <paramref name="where"/> has the errors.</summary>
    internal static string HasErrors(long number, int errors, string where) =>
        $"Revision {number} has {DraftWords.Counted(errors, "error")}, listed {where}.";

    [LoggerMessage(LogLevel.Information, "Revisions: {Folder}, active revision {Revision}.")]
    private static partial void ActiveRevision(ILogger logger, OperatorText folder, long revision);

    [LoggerMessage(
        LogLevel.Information,
        "Revisions: {Folder}. No revision is active yet, so the server has no layers."
    )]
    private static partial void NoneActive(ILogger logger, OperatorText folder);

    [LoggerMessage(
        LogLevel.Warning,
        "Revisions: {Folder} can be changed by every user of this machine, so anyone could replace a revision. Allow only the user of the server, for example with chmod 700."
    )]
    private static partial void OpenToAll(ILogger logger, OperatorText folder);

    [LoggerMessage(
        LogLevel.Error,
        "Revisions: {Folder}. The active revision cannot be read: {Reason} The server serves no layers and is not ready. It does not choose another revision by itself. Restore the files from a backup, then restart the server."
    )]
    private static partial void NotRead(ILogger logger, OperatorText folder, string reason);

    [LoggerMessage(LogLevel.Error, "{Line}")]
    private static partial void WrongDocument(ILogger logger, string line);

    private static StartupRefusedException Refused(string line) => new([line]);

    /// <summary>The defaults of section 1.2, from a document that says nothing but its version.</summary>
    private static ConfigurationDocument Empty() =>
        ConfigurationDocument.Parse("version: 1\n").Document
        ?? throw new InvalidOperationException("The built-in empty document is refused by the configuration reader.");
}
