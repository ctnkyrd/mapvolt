using System.Net.Sockets;

namespace Mapvolt.Host.Tests;

/// <summary>The cases of the place of the socket that a running server does not reach.</summary>
[Trait("Package", "Admin")]
public sealed class AdminPlaceUnitTests : IDisposable
{
    private readonly string _data = Directory.CreateTempSubdirectory("mv").FullName;

    public void Dispose() => Directory.Delete(_data, recursive: true);

    [Fact]
    public void A_folder_is_made_again_over_an_empty_one_and_removed_with_its_socket()
    {
        Assert.Null(AdminPlace.Prepare(_data));
        File.WriteAllText(AdminPlace.Socket(_data), "left by a server that was killed");

        Assert.Null(AdminPlace.Prepare(_data));
        Assert.Empty(Directory.EnumerateFileSystemEntries(AdminPlace.Folder(_data)));

        Assert.True(AdminPlace.Remove(_data));
        Assert.Empty(Directory.EnumerateFileSystemEntries(_data));
    }

    /// <summary>The socket goes, and what is not ours stays with its folder.</summary>
    [Fact]
    public void A_folder_with_something_else_is_left_after_the_socket()
    {
        Assert.Null(AdminPlace.Prepare(_data));
        var foreign = Path.Combine(AdminPlace.Folder(_data), "notes");
        File.WriteAllText(AdminPlace.Socket(_data), "");
        File.WriteAllText(foreign, "mine");

        Assert.False(AdminPlace.Remove(_data));
        Assert.False(File.Exists(AdminPlace.Socket(_data)));
        Assert.True(File.Exists(foreign));
        Assert.NotNull(AdminPlace.Prepare(_data));
    }

    [Fact]
    public void Nothing_to_remove_and_a_directory_that_is_not_there()
    {
        Assert.False(AdminPlace.Remove(_data));
        var away = Path.Combine(_data, "away");
        Assert.Null(AdminPlace.Against(away));
        Assert.False(AdminPlace.Remove(away));
    }

    /// <summary>Both ends of a connection see the own user. A socket that is not connected has nobody at its end.</summary>
    [Fact]
    public void The_user_at_the_other_end_is_the_own_one_or_unknown()
    {
        Assert.NotNull(PeerUser.Own());
        using var unconnected = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        Assert.Null(PeerUser.Of(unconnected));
    }
}
