namespace Mapvolt.Host.Tests;

/// <summary>
/// Mounts: a file of keys mounted alone is warned about, a folder is not. The texts follow
/// the form of <c>/proc/self/mountinfo</c> in proc(5): the fifth field is the mount point, and a space in it is
/// written as <c>\040</c>.
/// </summary>
public sealed class KeyFileMountTests
{
    private const string Root = "1000 990 0:60 / / rw,relatime master:300 - overlay overlay rw,lowerdir=/l\n";
    private const string Proc = "1001 1000 0:62 / /proc rw,nosuid,nodev,noexec,relatime - proc proc rw\n";

    // Each case: a line of mountinfo | the path | its link target or nothing | alone?
    [Theory]
    // Docker, -v /srv/keys:/etc/mapvolt/keys, and -v /srv/conf:/etc/mapvolt
    [InlineData("1100 1000 254:1 /srv/keys /etc/mapvolt/keys ro - ext4 /dev/vda1 rw|/etc/mapvolt/keys||yes")]
    [InlineData("1100 1000 254:1 /srv/conf /etc/mapvolt ro - ext4 /dev/vda1 rw|/etc/mapvolt/keys||no")]
    // Kubernetes secret: the folder is a tmpfs, keys -> ..data/keys, ..data -> ..2026_12_14_10_00_00.1
    [InlineData(
        "1100 1000 0:70 / /etc/mapvolt ro - tmpfs tmpfs rw|/etc/mapvolt/keys|/etc/mapvolt/..2026_12_14_10_00_00.1/keys|no"
    )]
    // Kubernetes with subPath: the file alone, with optional fields
    [InlineData(
        "1100 1000 259:3 /pods/p/keys /etc/mapvolt/keys ro shared:5 master:1 - ext4 /dev/nvme0n1p3 rw|/etc/mapvolt/keys||yes"
    )]
    // Compose secret: the path links to /run/secrets/keys, which is mounted alone
    [InlineData(
        "1100 1000 254:1 /srv/keys /run/secrets/keys ro - ext4 /dev/vda1 rw|/etc/mapvolt/keys|/run/secrets/keys|yes"
    )]
    // A path with a space
    [InlineData("1100 1000 254:1 /srv/keys /srv/map\\040volt/keys ro - ext4 /dev/vda1 rw|/srv/map volt/keys||yes")]
    [InlineData("1100 1000 254:1 /srv/conf /srv/map\\040volt ro - ext4 /dev/vda1 rw|/srv/map volt/keys||no")]
    // Other files: a longer name, a shorter name, a file inside, the path only in the field of the root
    [InlineData("1100 1000 254:1 /srv/old /etc/mapvolt/keys.old ro - ext4 /dev/vda1 rw|/etc/mapvolt/keys||no")]
    [InlineData("1100 1000 254:1 /srv/keys /etc/mapvolt/key ro - ext4 /dev/vda1 rw|/etc/mapvolt/keys||no")]
    [InlineData("1100 1000 254:1 /srv/keys /etc/mapvolt/keys/x ro - ext4 /dev/vda1 rw|/etc/mapvolt/keys||no")]
    [InlineData("1100 1000 254:1 /etc/mapvolt/keys /mnt/other ro - ext4 /dev/vda1 rw|/etc/mapvolt/keys||no")]
    public void A_file_mounted_alone_is_found_from_mountinfo(string @case)
    {
        var parts = @case.Split('|');
        var target = parts[2].Length == 0 ? null : parts[2];
        Assert.Equal(parts[3] == "yes", KeyFileMount.IsAlone(Root + Proc + parts[0] + "\n", parts[1], target));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("garbage\n\n1 2 3\n- - -\n")]
    public void Without_a_readable_mountinfo_there_is_no_warning(string? mountInfo) =>
        Assert.False(KeyFileMount.IsAlone(mountInfo, "/etc/mapvolt/keys", null));
}
