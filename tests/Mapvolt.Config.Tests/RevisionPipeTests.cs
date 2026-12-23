using System.Diagnostics;

namespace Mapvolt.Config.Tests;

/// <summary>
/// A pipe in the place of a file of the store. Opening one waits for a writer that may never come, so the store must not
/// open it. A pipe says that its length is 0, so an empty file is not opened either.
/// </summary>
public sealed class RevisionPipeTests : IDisposable
{
    private static readonly TimeSpan _soon = TimeSpan.FromSeconds(5);
    private readonly RevisionFolder _folder = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _folder.Dispose();

    [Theory]
    [InlineData("pipe")]
    [InlineData("link to a pipe")]
    [InlineData("empty")]
    [InlineData("link to an empty file")]
    public async Task An_active_that_is_no_file_with_content_is_damage_and_is_not_waited_for(string made)
    {
        _folder.ApplyMany("one");

        await WithAsync("active", made, () =>
            Assert.Equal(new ActiveRevision(null, true), _folder.Open().ReadActive())
        );
    }

    [Theory]
    [InlineData(".json", "pipe")]
    [InlineData(".json", "link to a pipe")]
    [InlineData(".json", "empty")]
    [InlineData(".yaml", "pipe")]
    [InlineData(".yaml", "link to a pipe")]
    [InlineData(".yaml", "empty")]
    public async Task A_revision_file_that_is_none_is_named_and_is_not_waited_for(string kind, string made)
    {
        _folder.ApplyMany("one");
        var file = kind == ".json" ? RevisionFolder.Json(1) : RevisionFolder.Yaml(1);
        var reason = $"{file} cannot be used: it is empty, a folder or a broken link.";

        await WithAsync(file, made, () =>
        {
            Assert.Equal(reason, RevisionFolder.Refused(RevisionProblem.Damaged, _folder.Open().Read(1).Error).Message);
            Assert.Equal(reason, Assert.Single(_folder.Open().List()).Error?.Message);
        });
    }

    /// <summary>Puts the thing in the place of the file, and reads with a limit of time.</summary>
    private async Task WithAsync(string file, string made, Action read)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows has no such pipe.");
        var path = _folder.File(file);
        var other = _folder.File("other");
        File.Delete(path);
        var target = made.StartsWith("link", StringComparison.Ordinal) ? other : path;
        if (made.EndsWith("pipe", StringComparison.Ordinal))
        {
            using var make = Process.Start("mkfifo", [target]);
            await make.WaitForExitAsync(Ct);
            Assert.Equal(0, make.ExitCode);
        }
        else
        {
            await File.WriteAllBytesAsync(target, [], Ct);
        }
        if (target != path)
        {
            File.CreateSymbolicLink(path, target);
        }
        try
        {
            await Task.Run(read, Ct).WaitAsync(_soon, Ct);
        }
        finally
        {
            // Whoever still waits for a writer gets one, and with it the end. For both ends, so this does not wait itself.
            using (new FileStream(target, FileMode.Open, FileAccess.ReadWrite)) { }
        }
    }
}
