using System.Text.RegularExpressions;
using VitaSharp.Libretro;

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
        Assert.Matches(@"SQLite 3\.\d+\.\d+, from (next to the core|the system)", Assert.Single(lines));
        Assert.DoesNotContain(lines, line => Regex.IsMatch(line, $@"\b{Regex.Escape(System.Environment.UserName)}\b", RegexOptions.IgnoreCase));
    }

    [Fact]
    public void AMissingLibraryIsInTheLogToo()
    {
        Assert.Equal("libretro: library: SQLite, missing", CoreLibraries.Describe("SQLite", () => throw new DllNotFoundException(), () => "the system"));
        Assert.Equal("libretro: library: SQLite 3, from the system", CoreLibraries.Describe("SQLite", () => "3", () => "the system"));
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
