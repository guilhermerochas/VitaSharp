using System.Reflection;

namespace VitaSharp.Tests;

/// <summary>
/// The repository-root lookup of the script/doc tests works for a suite built with <c>-o</c> outside the repository:
/// the build records the root in the assembly, VITASHARP_REPO_ROOT overrides it, the walk up remains the last resort.
/// </summary>
public class TestRepoRootTests : IDisposable
{
    private readonly string _fakeRoot = Path.Combine(Path.GetTempPath(), "vs-reporoot-" + Guid.NewGuid().ToString("N"));
    private readonly string _outsideOutput = Path.Combine(Path.GetTempPath(), "vs-reporoot-out-" + Guid.NewGuid().ToString("N"), "bin");

    public TestRepoRootTests()
    {
        Directory.CreateDirectory(_fakeRoot);
        File.WriteAllText(Path.Combine(_fakeRoot, "VitaSharp.sln"), string.Empty);
        Directory.CreateDirectory(_outsideOutput);
    }

    public void Dispose()
    {
        Directory.Delete(_fakeRoot, true);
        Directory.Delete(Path.GetDirectoryName(_outsideOutput)!, true);
    }

    [Fact]
    public void BuildRecordsTheRepositoryRootInTheAssembly()
    {
        string? recorded = typeof(TestRepoRootTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(attribute => attribute.Key == TestRepoRoot.MetadataKey)?.Value;

        Assert.False(string.IsNullOrEmpty(recorded));
        Assert.True(File.Exists(Path.Combine(recorded!, "VitaSharp.sln")), "recorded root has no VitaSharp.sln: " + recorded);
        Assert.Equal(Path.GetFullPath(recorded!).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), TestRepoRoot.Get());
    }

    [Fact]
    public void AssemblyOutsideTheRepositoryFindsTheRootThroughTheMetadata()
    {
        // a -o build: the assembly folder has no VitaSharp.sln in any parent
        string root = TestRepoRoot.Find(_fakeRoot + Path.DirectorySeparatorChar, null, _outsideOutput);

        Assert.Equal(_fakeRoot, root);
    }

    [Fact]
    public void AssemblyOutsideTheRepositoryFindsTheRootThroughTheEnvironmentVariable()
    {
        string root = TestRepoRoot.Find(null, _fakeRoot, _outsideOutput);

        Assert.Equal(_fakeRoot, root);
    }

    [Fact]
    public void MetadataWinsOverTheEnvironmentAndAStaleMetadataFallsThrough()
    {
        string other = Path.Combine(_fakeRoot, "other");
        Directory.CreateDirectory(other);
        File.WriteAllText(Path.Combine(other, "VitaSharp.sln"), string.Empty);

        Assert.Equal(_fakeRoot, TestRepoRoot.Find(_fakeRoot, other, _outsideOutput));
        Assert.Equal(other, TestRepoRoot.Find(Path.Combine(_fakeRoot, "gone"), other, _outsideOutput));
    }

    [Fact]
    public void WalkUpIsTheLastResort()
    {
        string nested = Path.Combine(_fakeRoot, "a", "b");
        Directory.CreateDirectory(nested);

        Assert.Equal(_fakeRoot, TestRepoRoot.Find(null, null, nested));
    }

    [Fact]
    public void FailureSaysExactlyWhatWasTried()
    {
        string missing = Path.Combine(_outsideOutput, "nowhere");

        InvalidOperationException failure = Assert.Throws<InvalidOperationException>(() => TestRepoRoot.Find(missing, "  ", _outsideOutput));

        Assert.Contains("assembly metadata RepoRoot = " + Path.GetFullPath(missing), failure.Message);
        Assert.Contains("environment variable VITASHARP_REPO_ROOT: not set", failure.Message);
        Assert.Contains("walk up from " + _outsideOutput, failure.Message);
    }
}
