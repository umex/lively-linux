using lively.Core.Library;

namespace lively.Tests;

public sealed class LibraryFoldersTests : IDisposable
{
    private static readonly DateTime Old = DateTime.UtcNow.AddDays(-1);

    private readonly TempDirectory tmp = new();

    public void Dispose() => tmp.Dispose();

    private string OldFolder(params string[] parts)
    {
        var dir = tmp.CreateDirectory(parts);
        tmp.WriteFile("data", [.. parts, "file.txt"]);
        Directory.SetLastWriteTimeUtc(dir, Old);
        return dir;
    }

    [Fact]
    public void Sweep_RemovesOldWorkFoldersOnly()
    {
        var import = OldFolder("wallpapers", ".import-0123");
        var delete = OldFolder("wptmp", ".delete-4567");
        var running = tmp.CreateDirectory("wallpapers", ".import-89ab"); // written now: an import of this daemon
        var wallpaper = OldFolder("wallpapers", "rain");
        var nested = OldFolder("wallpapers", "rain", ".import-cdef");
        var otherHidden = OldFolder("wallpapers", ".imports");
        var file = tmp.WriteFile("x", "wallpapers", ".delete-file");

        var removed = LibraryFolders.SweepWorkFolders([tmp.Combine("wallpapers"), tmp.Combine("wptmp"), tmp.Combine("missing")],
            DateTime.UtcNow.AddSeconds(-2));

        Assert.Equal(2, removed);
        Assert.False(Directory.Exists(import));
        Assert.False(Directory.Exists(delete));
        Assert.True(Directory.Exists(running));
        Assert.True(Directory.Exists(wallpaper));
        Assert.True(Directory.Exists(nested));
        Assert.True(Directory.Exists(otherHidden));
        Assert.True(File.Exists(file));
    }

    [Fact]
    public void Sweep_DoesNotFollowLinks()
    {
        var target = OldFolder("elsewhere", "target");
        var linkedLeftover = tmp.Combine("wallpapers", ".delete-0123");
        Directory.CreateDirectory(tmp.Combine("wallpapers"));
        Directory.CreateSymbolicLink(linkedLeftover, target);
        var leftover = OldFolder("wallpapers", ".import-4567");
        Directory.CreateSymbolicLink(Path.Combine(leftover, "inner"), target);
        Directory.SetLastWriteTimeUtc(leftover, Old);

        var removed = LibraryFolders.SweepWorkFolders([tmp.Combine("wallpapers")], DateTime.UtcNow.AddSeconds(-2));

        Assert.Equal(2, removed);
        Assert.Empty(Directory.GetFileSystemEntries(tmp.Combine("wallpapers")));
        Assert.Equal("data", File.ReadAllText(Path.Combine(target, "file.txt")));
    }
}
