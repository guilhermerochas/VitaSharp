using VitaSharp.Renderer.Vulkan;
using Xunit;

namespace VitaSharp.Tests;

/// <summary>
/// The NVIDIA driver's own disk cache (<see cref="DriverDiskCache"/>): replays and tests write into a folder of theirs, not
/// into the one a game of the user depends on, and the log gives its size.
/// </summary>
public sealed class DriverDiskCacheTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("vitasharp-driverdisk-").FullName;

    public void Dispose() => TempFolder.DeleteQuietly(_folder);

    [Theory]
    [InlineData("replay", true, null, true)]
    [InlineData("replay", true, "", true)]
    [InlineData("replay", true, "the user's", false)] // a folder already chosen stays
    [InlineData("replay", false, null, false)] // macOS, Android: no NVIDIA driver
    [InlineData(null, true, null, false)] // no folder of ours: the driver's own
    public void TheDriverIsGivenAFolderOnlyWhenAskedAndNoneIsSet(string? folder, bool supportedSystem, string? given, bool expected)
        => Assert.Equal(expected, DriverDiskCache.Takes(folder, supportedSystem, given));

    /// <summary>Two processes of VitaSharp get different files of the driver's folder and do not see each other's shaders:
    /// each game has its folder, in its own shader cache.</summary>
    [Fact]
    public void EachGameHasItsFolderInItsShaderCache()
    {
        string? one = DriverDiskCache.TitleFolder(_folder, "PCSC00045", nvidiaDriver: true);
        string? other = DriverDiskCache.TitleFolder(_folder, "PCSH00263", nvidiaDriver: true);
        Assert.Equal(Path.Combine(_folder, "titles", "PCSC00045", "nvidia"), one);
        Assert.Equal(Path.Combine(_folder, "titles", "PCSH00263", "nvidia"), other);
    }

    [Theory]
    [InlineData("")]
    [InlineData("unknown")]
    [InlineData("..")]
    [InlineData("a folder")]
    public void WithoutATitleIdTheDriverKeepsItsFolder(string title) => Assert.Null(DriverDiskCache.TitleFolder(_folder, title, nvidiaDriver: true));

    /// <summary>The driver's folder stays in use when ours cannot be written; the game opens as before.</summary>
    [Fact]
    public void AFolderThatCannotBeWrittenIsNotUsed()
    {
        string file = Path.Combine(_folder, "file");
        File.WriteAllBytes(file, []);
        Assert.NotNull(DriverDiskCache.WhyNotWritable(Path.Combine(file, "nvidia")));
        string writable = Path.Combine(_folder, "titles", "PCSC00045", "nvidia");
        Assert.Null(DriverDiskCache.WhyNotWritable(writable));
        Assert.Empty(Directory.GetFiles(writable));
    }

    [Theory]
    [InlineData(true, false)] // another vendor's driver
    [InlineData(false, true)] // no shader cache
    public void WithoutNvidiaOrAShaderCacheTheDriverKeepsItsFolder(bool shaderCache, bool nvidiaDriver)
        => Assert.Null(DriverDiskCache.TitleFolder(shaderCache ? _folder : null, "PCSC00045", nvidiaDriver));

    /// <summary>This process, and with it every process a test starts, has a folder: on Windows and Linux, where the driver
    /// reads the variable.</summary>
    [Fact]
    public void TheTestsDoNotUseTheUsersFolder()
    {
        string? inUse = Environment.GetEnvironmentVariable(DriverDiskCache.FolderVariable);
        Assert.Equal(OperatingSystem.IsWindows() || OperatingSystem.IsLinux(), !string.IsNullOrEmpty(inUse));
    }

    [Fact]
    public void AReplaysFolderIsATemporaryOneOutsideTheDataFolder()
    {
        string folder = Path.GetFullPath(VitaSharp.Desktop.ReplayGpu.DriverDiskCacheDir());
        Assert.StartsWith(Path.GetFullPath(Path.GetTempPath()), folder, StringComparison.OrdinalIgnoreCase);
        Assert.False(folder.StartsWith(Path.GetFullPath(VitaSharp.Desktop.Program.DataRoot), StringComparison.OrdinalIgnoreCase), folder);
    }

    [Fact]
    public void TheLogGivesTheFolderSizeForNvidiaOnly()
    {
        Directory.CreateDirectory(Path.Combine(_folder, "a", "b"));
        File.WriteAllBytes(Path.Combine(_folder, "a", "b", "one.bin"), new byte[3 << 20]);
        File.WriteAllBytes(Path.Combine(_folder, "a", "two.toc"), new byte[100]);
        Assert.Equal("NVIDIA's own disk cache: 2 files, 3 MB, the driver's folder, shared with other programs", DriverDiskCache.DescribeFolder(_folder, driversOwn: true));
        Assert.Equal("NVIDIA's own disk cache: none, folder from __GL_SHADER_DISK_CACHE_PATH", DriverDiskCache.DescribeFolder(Path.Combine(_folder, "missing"), driversOwn: false));
        string title = DriverDiskCache.TitleFolder(_folder, "PCSC00045", nvidiaDriver: true)!;
        Assert.Equal("NVIDIA's own disk cache: none, VitaSharp's folder titles/PCSC00045/nvidia", DriverDiskCache.DescribeFolder(title, driversOwn: false, title));
        Assert.NotNull(DriverDiskCache.Describe(0x10DE));
        Assert.Null(DriverDiskCache.Describe(0x1002));
    }
}
