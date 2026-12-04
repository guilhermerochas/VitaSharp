using SQLitePCL;

namespace VitaSharp.Tests;

/// <summary>The SQLite that build/build-sqlite makes for the libretro core is the one every other build has: the version and
/// the options of the package. A package update fails here until the scripts follow.</summary>
public sealed class SqliteBuildTests
{
    private static readonly ISQLite3Provider s_package = new SQLite3Provider_e_sqlite3();

    [Theory]
    [InlineData("build-sqlite.ps1", "$version = '{0}'")]
    [InlineData("build-sqlite.sh", "VERSION='{0}'")]
    [InlineData("Sqlite.targets", "<SqliteVersion>{0}</SqliteVersion>")]
    public void TheVersionIsThePackages(string file, string line)
    {
        string text = File.ReadAllText(Path.Combine(TestRepoRoot.Get(), "build", file));
        Assert.Contains(string.Format(null, line, s_package.sqlite3_libversion().utf8_to_string()), text, StringComparison.Ordinal);
    }

    [Fact]
    public void ThePackageHasEveryOption()
    {
        string[] options = [.. File.ReadAllLines(Path.Combine(TestRepoRoot.Get(), "build", "sqlite-options.txt")).Where(line => line.Length > 0)];
        Assert.NotEmpty(options);
        foreach (string option in options)
        {
            // a package option with the value 1 is listed without it
            string name = option.EndsWith("=1", StringComparison.Ordinal) ? option[..^2] : option;
            Assert.True(s_package.sqlite3_compileoption_used(utf8z.FromString(name)) == 1, option);
        }
    }
}
