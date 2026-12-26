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
    [InlineData(null, true, null, false)] // a game: the driver's own folder, as always
    public void TheDriverIsGivenAFolderOnlyWhenAskedAndNoneIsSet(string? folder, bool supportedSystem, string? given, bool expected)
        => Assert.Equal(expected, DriverDiskCache.Takes(folder, supportedSystem, given));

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
        Assert.NotNull(DriverDiskCache.Describe(0x10DE));
        Assert.Null(DriverDiskCache.Describe(0x1002));
    }
}
