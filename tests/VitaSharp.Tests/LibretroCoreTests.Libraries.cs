using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using VitaSharp.Libretro;
using VitaSharp.Renderer.Vulkan;

namespace VitaSharp.Tests;

public sealed unsafe partial class LibretroCoreTests
{
    /// <summary>The frontend's log says, once for each native library, its version and where it came from, and never the
    /// user's name.</summary>
    [Fact]
    public void TheLogHasEachLibraryAndItsOrigin()
    {
        Call("retro_init");

        string[] lines = [.. s_log.Where(line => line.Contains("libretro: library: ", StringComparison.Ordinal))];
        Assert.Equal(2, lines.Length);
        Assert.Matches(@"SQLite 3\.\d+\.\d+, from (next to the core|the system)", lines[0]);
        Assert.Matches(@"shaderc (\(SPIR-V \d\.\d revision \d+\), from (next to the core|the system)|.*missing)|shaderc, missing", lines[1]);
        Assert.DoesNotContain(s_log, line => line.Contains("shaderc", StringComparison.Ordinal)
            && Regex.IsMatch(line, $@"\b{Regex.Escape(System.Environment.UserName)}\b", RegexOptions.IgnoreCase));
    }

    [Fact]
    public void AMissingLibraryIsInTheLogToo()
    {
        Assert.Equal("libretro: library: SQLite, missing", CoreLibraries.Describe("SQLite", () => throw new DllNotFoundException(), () => "the system"));
        Assert.Equal("libretro: library: SQLite 3, from the system", CoreLibraries.Describe("SQLite", () => "3", () => "the system"));
    }

    [Fact]
    public void TheLogSaysThatShadercIsInsideTheCore()
    {
        Assert.Equal("inside the core", CoreLibraries.ShadercOrigin(ShadercLoader.InsideVitaSharp));
        Assert.Equal("the system", CoreLibraries.ShadercOrigin(ShadercLoader.SystemSearch));
    }

    /// <summary>A test that gives the core a folder leaves the next tests of the process their own shaderc.</summary>
    [Fact]
    public void TheCoresFolderEndsWithItsTest()
    {
        string? before = ShadercLoader.LibraryFolder;
        using (var test = new LibretroCoreTests(_fixture))
        {
            s_libretroPath = Marshal.StringToCoTaskMemUTF8(Path.Combine(test._root, "vitasharp_libretro"));
            Call("retro_init");
            Marshal.FreeCoTaskMem(s_libretroPath);
            s_libretroPath = 0;
            VitaSharp.Core.Media.FFmpegLoader.LibraryFolder = null; // the tests' own copy
            Assert.Equal(test._root, ShadercLoader.LibraryFolder);
        }

        Assert.Equal(before, ShadercLoader.LibraryFolder);
    }

    /// <summary>A game's calls to the console's SQLite work in the core.</summary>
    [Fact]
    public void AGameUsesSqlite()
    {
        Call("retro_init");
        Assert.True(LoadGame(Path.Combine(SyntheticTitle.InstallSqlite(Path.Combine(_root, "VitaSharp", "fs")), "eboot.bin")), string.Join('\n', s_log));
        RunUntil(SyntheticTitle.Idle);
    }
}
