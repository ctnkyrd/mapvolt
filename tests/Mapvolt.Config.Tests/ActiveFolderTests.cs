namespace Mapvolt.Config.Tests;

/// <summary>
/// A folder with the name <c>active</c> is damage that only the operator can repair, by removing it. So the store tells it
/// apart from other damage.
/// </summary>
public sealed class ActiveFolderTests
{
    [Theory]
    [InlineData("missing", false, false)]
    [InlineData("file", false, false)]
    [InlineData("empty file", false, true)]
    [InlineData("folder", true, true)]
    [InlineData("folder with a file", true, true)]
    public void Only_a_folder_is_a_folder(string what, bool isFolder, bool isDamaged)
    {
        using var folder = new RevisionFolder();
        var active = folder.File("active");
        if (what == "file")
        {
            folder.WriteRevision(1, null, RevisionFolder.Text("one"));
        }
        Action make = what switch
        {
            "file" => () => folder.Write("active", "1\n"),
            "empty file" => () => folder.Write("active", ""),
            "folder" => () => Directory.CreateDirectory(active),
            "folder with a file" => () => folder.Write("active/1", "1\n"),
            _ => () => { },
        };
        make();
        Check(folder, isFolder, isDamaged);
    }

    /// <summary>A link counts as what it leads to, as for the reader.</summary>
    [Theory]
    [InlineData("a folder", true)]
    [InlineData("a file", false)]
    [InlineData("nothing", false)]
    [InlineData("itself", false)]
    public void A_link_is_what_it_leads_to(string target, bool isFolder)
    {
        if (!RevisionFolder.HasModes)
        {
            Assert.Skip("Windows makes links only with a special right.");
        }

        using var folder = new RevisionFolder();
        folder.WriteRevision(1, null, RevisionFolder.Text("one"));
        folder.Write("a file", "1\n");
        Directory.CreateDirectory(folder.File("a folder"));
        File.CreateSymbolicLink(folder.File("active"), target == "itself" ? "active" : target);

        Check(folder, isFolder, isDamaged: target != "a file");
    }

    [Fact]
    public void Without_a_data_directory_there_is_no_folder() =>
        Assert.False(new RevisionStore(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString())).ActiveIsFolder());

    /// <summary>
    /// It needs no right to what <c>active</c> is, and it never throws. Without the right to enter the data directory
    /// nobody can know, and <see cref="RevisionStore.ReadActive"/> is the one that says so.
    /// </summary>
    [Theory]
    [InlineData("active", true, true)]
    [InlineData("active", false, false)]
    [InlineData("", true, false)]
    public void A_missing_right_is_no_exception(string closed, bool makeFolder, bool isFolder)
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("Windows has no file modes.");
        }

        Assert.False(Environment.IsPrivilegedProcess, "Run this test as a normal user: root may read everything.");
        using var folder = new RevisionFolder();
        if (makeFolder)
        {
            Directory.CreateDirectory(folder.File("active"));
        }
        else
        {
            folder.Write("active", "1\n");
        }
        var path = Path.Combine(folder.Path, closed);
        SetMode(path, UnixFileMode.None);
        try
        {
            Assert.Equal(isFolder, folder.Open().ActiveIsFolder());
        }
        finally
        {
            SetMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public void The_answer_is_always_that_of_now()
    {
        using var folder = new RevisionFolder();
        var store = folder.Open();
        Directory.CreateDirectory(folder.File("active"));
        Assert.True(store.ActiveIsFolder());

        Directory.Delete(folder.File("active"));
        Assert.False(store.ActiveIsFolder());
        folder.ApplyMany("one");
        Assert.False(store.ActiveIsFolder());
    }

    private static void SetMode(string path, UnixFileMode mode)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, mode);
        }
    }

    private static void Check(RevisionFolder folder, bool isFolder, bool isDamaged)
    {
        Assert.Equal(isFolder, folder.Open().ActiveIsFolder());
        Assert.Equal(isDamaged, folder.Open().ReadActive().IsDamaged);
    }
}
