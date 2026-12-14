using System.Diagnostics;
using VitaSharp.Core.Cpu;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Util;
using VitaSharp.Mobile.Core.Storage;

namespace VitaSharp.Tests;

/// <summary>
/// The caches an older version left in the data folder the user chose (<see cref="CacheMigration"/>). The rule that may
/// never fail: in no sequence is a file that is not the emulator's cache removed, changed or written over. Everything is
/// in a temporary folder.
/// </summary>
public sealed class CacheMigrationTests : IDisposable
{
    private const string Pack = "VSSP pack";
    private const string Spirv = "\u0003\u0002#\a SPIR-V"; // 0x07230203, little-endian

    private readonly string _root = Path.Combine(Path.GetTempPath(), "vitasharp-cachemove-" + Guid.NewGuid().ToString("N"));
    private readonly DataLayout _layout;

    public CacheMigrationTests()
    {
        _layout = Layout("chosen");
        Directory.CreateDirectory(_layout.Root);
        Directory.CreateDirectory(_layout.InternalRoot);
    }

    public void Dispose()
    {
        // links first, so no deletion walks into a target
        foreach (string folder in Directory.GetDirectories(_root, "*", SearchOption.AllDirectories))
        {
            if (Directory.Exists(folder) && new DirectoryInfo(folder).LinkTarget != null)
            {
                Directory.Delete(folder, recursive: false);
            }
        }

        Directory.Delete(_root, recursive: true);
    }

    private DataLayout Layout(string chosen) => new(Path.Combine(_root, chosen), Path.Combine(_root, "internal"));

    private static string Write(string folder, string relative, string text)
    {
        string path = Path.GetFullPath(Path.Combine(folder, relative));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    private static Dictionary<string, string> Contents(string folder)
    {
        return Directory.GetFiles(folder, "*", SearchOption.AllDirectories)
            .ToDictionary(path => Path.GetRelativePath(folder, path).Replace('\\', '/'), File.ReadAllText, StringComparer.Ordinal);
    }

    /// <summary>Another program's files where ours would be, with our names or first bytes but never both, and the user's
    /// own around them.</summary>
    private static Dictionary<string, string> WriteOthersFiles(string root)
    {
        Write(root, "DCIM/photo.jpg", "photo");
        Write(root, "fs/ux0/user/00/savedata/PCSA00001/save.bin", "save");
        Write(root, "savestates/PCSA00001/state.bin", "state");
        Write(root, "shadercache/index.db", "index");
        Write(root, "shadercache/0123456789abcdef.spv", Spirv);
        Write(root, "shadercache/0123456789abcdef.o0.spv", Spirv);
        Write(root, "shadercache/shaders.pack", Pack);
        Write(root, "shadercache/failed/0123456789abcdef.frag", "#version 450");
        Write(root, "shadercache/failed/0123456789abcdef.gxp", "GXP\0 program");
        Write(root, "shadercache/titles/PCSA00002/shaders.pack", "somebody's");
        Write(root, "shadercache/titles/PCSA00002/shaders.pack.lock", "");
        Write(root, "shadercache/titles/PCSA00002/programs.pack", "");
        Write(root, "shadercache/titles/PCSA00002/vk_5143_43050a01.cache", "somebody's");
        Write(root, "shadercache/titles/PCSA00002/astc/00000000000000a1.astc", "somebody's");
        Write(root, "shadercache/titles/PCSA00002/astc/cover.astc", "VSAT cover");
        Write(root, "shadercache/titles/PCSA00003/Shaders.pack", Pack);
        Write(root, "shadercache/titles/PCSA00003/sub/shaders.pack", Pack);
        Write(root, "shadercache.moving/mine.txt", "mine");
        Write(root, "codecache/0123456789abcdef.vsjc", "somebody's");
        Write(root, "codecache/backup.vsjc", "VSJC backup");
        Directory.CreateDirectory(Path.Combine(root, "shadercache", "titles", "empty"));
        return Contents(root);
    }

    private static void AssertNothingLost(Dictionary<string, string> before, string root)
    {
        Dictionary<string, string> now = Contents(root);
        Assert.All(before, file => Assert.Equal(file.Value, now.GetValueOrDefault(file.Key)));
        Assert.True(Directory.Exists(Path.Combine(root, "shadercache", "titles", "empty")));
    }

    private static string[] WriteOurs(string root)
    {
        return
        [
            Write(root, "shadercache/titles/PCSA00001/pipelines.list", Pack),
            Write(root, "shadercache/titles/PCSA00001/shaders.pack", Pack),
            Write(root, "codecache/00000000000000ab.vsjc", "VSJC code"),
        ];
    }

    /// <summary>A directory link: a junction on Windows (no privilege needed), a symbolic link elsewhere.</summary>
    private static void Link(string link, string target)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(link, target);
            return;
        }

        using Process process = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
        })!;
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
    }

    /// <summary>Every format of ours, made by the code that makes it in a session (the driver's cache needs a GPU), is
    /// found in the new place with the same bytes and is no longer in the old one.</summary>
    [Fact]
    public void EveryFormatOfOursMoves()
    {
        string title = Path.Combine(_layout.Root, "shadercache", "titles", "PCSA00001");
        foreach (string name in new[] { "shaders.pack", "pipelines.list", "programs.pack" })
        {
            using BlobPack pack = BlobPack.Open(Path.Combine(title, name), 1)!;
            pack.Add(1, [1, 2, 3]);
        }

        var textures = new TranscodeDiskCache(Path.Combine(title, "astc"), 1 << 20);
        textures.Put(0xA1, 2, [1, 2, 3]);
        Assert.True(textures.Flush(TimeSpan.FromMinutes(2)));
        CodeCacheFile.Write(Path.Combine(_layout.Root, "codecache"), 0xAB, 1, []);
        Write(title, "vk_5143_43050a01.cache", "VSPC driver");
        Write(title, "vk_10005_0000_0123abcd.cache", "VSPC driver");
        KeyValuePair<string, string>[] before = Contents(_layout.Root).Where(static file => !file.Key.EndsWith(".lock", StringComparison.Ordinal)).ToArray();
        Assert.Equal(7, before.Length);

        CacheMigration.Run(_layout);

        Dictionary<string, string> moved = Contents(_layout.CacheRoot);
        Assert.All(before, file => Assert.Equal(file.Value, moved.GetValueOrDefault(file.Key)));
        Assert.All(Contents(_layout.Root).Keys, static left => Assert.EndsWith(".lock", left, StringComparison.Ordinal));
    }

    /// <summary>The root of a card with another emulator on it, alone or with our packs in the same folders: at every
    /// start, after the app was closed in a copy, with no room, and when the folder is changed back and forth.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NoFileOfAnybodyElseIsLostInAnySequence(bool oursToo)
    {
        WriteOurs(_layout.Root);
        DataLayout card = Layout("card");
        Dictionary<string, string> others = WriteOthersFiles(card.Root);
        string[] ours = oursToo ? WriteOurs(card.Root) : [];

        string noRoom = CacheMigration.Run(card, static _ => 0);
        Assert.Equal(oursToo, noRoom.Contains("stopped", StringComparison.Ordinal)); // what is not ours is not even copied
        AssertNothingLost(others, card.Root);
        Assert.All(ours, static path => Assert.True(File.Exists(path), path));
        Write(card.CacheRoot, "shadercache.moving/shaders.pack", "VS");
        foreach (DataLayout chosen in new[] { card, card, _layout, card })
        {
            CacheMigration.Run(chosen);
            AssertNothingLost(others, card.Root);
        }

        Assert.DoesNotContain(ours, File.Exists);
        Assert.Equal(3, Contents(card.CacheRoot).Keys.Count(static file => file.Contains('/', StringComparison.Ordinal)));
    }

    /// <summary>A game opened before the move, or with the move never done: its caches are in the internal folder, so it
    /// starts no pack of anybody over, and what it wrote is not replaced by the old one.</summary>
    [Fact]
    public void ASessionNeverUsesTheOldPlace()
    {
        Dictionary<string, string> others = WriteOthersFiles(_layout.Root);
        string old = WriteOurs(_layout.Root)[1];
        Assert.Equal(Path.Combine(_layout.CacheRoot, "shadercache"), _layout.ShaderCache);
        Assert.Equal(Path.Combine(_layout.CacheRoot, "codecache"), _layout.CodeCache);
        foreach (string title in new[] { "PCSA00001", "PCSA00002" })
        {
            using BlobPack pack = BlobPack.Open(Path.Combine(_layout.ShaderCache, "titles", title, "shaders.pack"), 1)!;
            pack.Add(1, [1, 2, 3]);
        }

        Dictionary<string, string> written = Contents(_layout.CacheRoot);
        CacheMigration.Run(_layout);

        AssertNothingLost(others, _layout.Root);
        Assert.Equal(Pack, File.ReadAllText(old));
        Dictionary<string, string> now = Contents(_layout.CacheRoot);
        Assert.All(written, file => Assert.Equal(file.Value, now[file.Key]));
    }

    /// <summary>The app is closed before each file in turn: the next start ends the move, and no file of ours is ever in
    /// neither place.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void AClosedAppGoesOnAtItsNextStart(int filesMoved)
    {
        Dictionary<string, string> others = WriteOthersFiles(_layout.Root);
        string[] ours = WriteOurs(_layout.Root);
        int copies = 0;
        Assert.Throws<InvalidOperationException>(() => CacheMigration.Run(_layout,
            _ => copies++ == filesMoved ? throw new InvalidOperationException("closed") : long.MaxValue));
        Assert.Equal(3 - filesMoved, ours.Count(File.Exists));
        Assert.All(ours, path => Assert.True(File.Exists(path) || File.Exists(Path.Combine(_layout.CacheRoot, Path.GetRelativePath(_layout.Root, path)))));

        CacheMigration.Run(_layout);

        Assert.DoesNotContain(ours, File.Exists);
        AssertNothingLost(others, _layout.Root);
    }

    /// <summary>Closed while it copied (this version's half file, and an older version's half folder), and closed between
    /// the copy and the removal.</summary>
    [Fact]
    public void AHalfCopyIsRemovedAndAWholeOneIsNotMadeAgain()
    {
        string[] ours = WriteOurs(_layout.Root);
        Write(_layout.CacheRoot, "shadercache.moving/shaders.pack", "VS");
        Write(_layout.CacheRoot, "codecache.moving/00000000000000ab.vsjc", "");
        Write(_layout.CacheRoot, "shadercache/titles/PCSA00001/shaders.pack", Pack);
        int copies = 0;

        CacheMigration.Run(_layout, _ =>
        {
            copies++;
            return long.MaxValue;
        });

        Assert.Equal(2, copies);
        Assert.DoesNotContain(ours, File.Exists);
        Assert.Empty(Directory.GetDirectories(_layout.CacheRoot, "*.moving"));
        Assert.Equal(Pack, File.ReadAllText(Path.Combine(_layout.ShaderCache, "titles", "PCSA00001", "shaders.pack")));
    }

    /// <summary>A file in the new place with the same size but not our header is no copy: the old one stays.</summary>
    [Fact]
    public void ADamagedCopyRemovesNothing()
    {
        string old = WriteOurs(_layout.Root)[1];
        Write(_layout.CacheRoot, "shadercache/titles/PCSA00001/shaders.pack", new string('\0', Pack.Length));

        CacheMigration.Run(_layout);

        Assert.Equal(Pack, File.ReadAllText(old));
    }

    /// <summary>No room, or the new place cannot be written: nothing is copied nor removed, the session has its internal
    /// cache all the same, and the F8 capture of any process has the reason without a path.</summary>
    [Theory]
    [InlineData(true, "MB kept free")]
    [InlineData(false, "Exception 0x")]
    public void AMoveThatCannotBeDoneLeavesEverythingAndSaysWhy(bool noRoom, string reason)
    {
        string[] ours = WriteOurs(_layout.Root);
        if (!noRoom)
        {
            Write(_layout.CacheRoot, "shadercache", "a file where the folder goes");
            Write(_layout.CacheRoot, "codecache", "a file where the folder goes");
        }

        string line = CacheMigration.Run(_layout, _ => noRoom ? CacheMigration.ReserveBytes + 1 : long.MaxValue);

        Assert.All(ours, static path => Assert.True(File.Exists(path), path));
        Assert.Empty(Directory.GetDirectories(_layout.CacheRoot));
        Assert.Equal(Path.Combine(_layout.CacheRoot, "shadercache"), _layout.ShaderCache);
        Assert.Contains(reason, line, StringComparison.Ordinal);
        Assert.DoesNotContain(Path.GetFileName(_root), line, StringComparison.Ordinal);
        Assert.Equal(line, CacheMigration.ReadNote(Layout("chosen")));
    }

    /// <summary>The line counts what stays in the old places, and goes once nothing is there.</summary>
    [Fact]
    public void TheLineSaysHowMuchStays()
    {
        WriteOurs(_layout.Root);
        string loose = Write(_layout.Root, "shadercache/0123456789abcdef.o0.spv", new string('x', 3 << 20));

        Assert.Equal("3 old cache files (0.0 MB) moved to the internal folder; 3.0 MB stay in the data folder's shadercache and codecache", CacheMigration.Run(_layout));
        Assert.Equal("3.0 MB stay in the data folder's shadercache and codecache", CacheMigration.Run(_layout));
        File.Delete(loose);
        Assert.Equal("", CacheMigration.Run(_layout));
        Assert.Equal("", CacheMigration.ReadNote(_layout));
    }

    /// <summary>What a link points to is neither copied nor removed, and the link stays: a title's folder, the textures'
    /// folder and the cache folders themselves.</summary>
    [Theory]
    [InlineData("shadercache", "titles/PCSA00001/shaders.pack", Pack)]
    [InlineData("shadercache/titles", "PCSA00001/shaders.pack", Pack)]
    [InlineData("shadercache/titles/PCSA00001", "shaders.pack", Pack)]
    [InlineData("shadercache/titles/PCSA00001/astc", "00000000000000a1.astc", "VSAT texture")]
    [InlineData("codecache", "0123456789abcdef.vsjc", "VSJC code")]
    public void LinksAreNotFollowed(string link, string file, string text)
    {
        string elsewhere = Path.Combine(_root, "elsewhere");
        string target = Write(elsewhere, file, text);
        string linkPath = Path.GetFullPath(Path.Combine(_layout.Root, link));
        Link(linkPath, elsewhere);

        CacheMigration.Run(_layout);

        Assert.True(File.Exists(target), "the link was followed");
        Assert.NotNull(new DirectoryInfo(linkPath).LinkTarget);
        Assert.DoesNotContain(text, Contents(_layout.InternalRoot).Values);
    }
}
