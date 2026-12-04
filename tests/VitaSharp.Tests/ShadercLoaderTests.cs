using Silk.NET.Core.Contexts;
using Silk.NET.Shaderc;
using System.Runtime.InteropServices;
using VitaSharp.Renderer.Vulkan;

namespace VitaSharp.Tests;

/// <summary>Where shaderc was found is one value for the process, and other tests load it too.</summary>
[CollectionDefinition("shaderc loader", DisableParallelization = true)]
public sealed class ShadercLoaderCollection;

/// <summary>
/// <see cref="ShadercLoader"/>: shaderc loads even when Silk.NET's own search misses it. On the Ubuntu CI runner that
/// search looked for the bundled copy under runtimes/ubuntu.26.04-x64 (no fallback to linux-x64 for Ubuntu) and for
/// libshaderc_shared.so (the distribution names it libshaderc.so.1), so every renderer test was skipped there.
/// </summary>
[Collection("shaderc loader")]
public sealed class ShadercLoaderTests
{
    public ShadercLoaderTests()
    {
        ShadercLoader.LibraryFolder = null; // the libretro core's tests set it
        ShadercLoader.Inside = null;
    }

    private static Shaderc DefaultSearchMisses() =>
        throw new FileNotFoundException("Could not load from any of the possible library names!");

    [Fact]
    public void BundledCopyIsTheFirstCandidateUnderThePortableRid()
    {
        string first = ShadercLoader.Candidates().First();
        Assert.Equal(Path.Combine(AppContext.BaseDirectory, "runtimes", RuntimeInformation.RuntimeIdentifier, "native", ShadercLoader.BundledFileName), first);
        Assert.True(File.Exists(first), $"{first} is missing: restore the Silk.NET.Shaderc.Native package");
    }

    [Fact]
    public void LoadsWhenTheDefaultSearchMissesTheLibrary()
    {
        Shaderc api = ShadercLoader.Load(DefaultSearchMisses);
        unsafe
        {
            // the loaded library answers: a compiler is made (kept: glslang counts its users, see ShaderCompiler)
            Compiler* compiler = api.CompilerInitialize();
            Assert.True(compiler != null);
        }
    }

    /// <summary>The program (a libretro frontend, or the Vulkan SDK on the PATH) may have another shaderc, which the default
    /// search finds: VitaSharp's own copy comes first.</summary>
    [Fact]
    public void TheOwnCopyComesBeforeTheDefaultSearch()
    {
        const string Folder = "core's folder";
        string? before = ShadercLoader.LibraryFolder;
        var opened = new List<string>();
        try
        {
            ShadercLoader.LibraryFolder = Folder;
            ShadercLoader.Load(() => throw new InvalidOperationException("the default search was asked"), path =>
            {
                opened.Add(path);
                return 1; // a library nothing is called in
            });

            Assert.Equal([Path.Combine(Folder, ShadercLoader.BundledFileName)], opened);
            Assert.Equal(opened[0], ShadercLoader.LoadedFrom);
        }
        finally
        {
            ShadercLoader.LibraryFolder = before;
        }
    }

    /// <summary>The order: linked into VitaSharp, its own copy next to it, the system.</summary>
    [Theory]
    [InlineData(true, true, ShadercLoader.InsideVitaSharp)]
    [InlineData(false, true, "core's folder")]
    [InlineData(false, false, ShadercLoader.SystemSearch)]
    public void TheOneInsideComesFirst(bool inside, bool nextToIt, string from)
    {
        using var found = new Shaderc(new LamdaNativeContext(static _ => 0));
        var opened = new List<string>();
        try
        {
            ShadercLoader.LibraryFolder = "core's folder";
            ShadercLoader.Inside = _ => inside ? 1 : 0;
            ShadercLoader.Load(() => found, path =>
            {
                opened.Add(path);
                return nextToIt ? 1 : 0;
            });

            Assert.StartsWith(from, ShadercLoader.LoadedFrom, StringComparison.Ordinal);
            Assert.Equal(inside, opened.Count == 0); // with the one inside, no library is opened
        }
        finally
        {
            ShadercLoader.LibraryFolder = null;
            ShadercLoader.Inside = null;
        }
    }

    /// <summary>The functions come from the same place as the first one.</summary>
    [Fact]
    public unsafe void TheOneInsideIsCalled()
    {
        nint library = NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "runtimes", RuntimeInformation.RuntimeIdentifier, "native", ShadercLoader.BundledFileName));
        var asked = new List<string>();
        try
        {
            ShadercLoader.Inside = name =>
            {
                asked.Add(name);
                return NativeLibrary.TryGetExport(library, name, out nint address) ? address : 0;
            };
            uint version;
            uint revision;
            ShadercLoader.Load().GetSpvVersion(&version, &revision);

            Assert.NotEqual(0u, version);
            Assert.Contains("shaderc_get_spv_version", asked);
        }
        finally
        {
            ShadercLoader.Inside = null;
        }
    }

    /// <summary>Without a copy of its own (Android: the library is in the APK), the default search is the one, and where the
    /// library came from is not empty.</summary>
    [Fact]
    public void TheDefaultSearchIsUsedWithoutAnOwnCopy()
    {
        using var found = new Shaderc(new LamdaNativeContext(static _ => 0));

        Assert.Same(found, ShadercLoader.Load(() => found, static _ => 0));
        Assert.Equal(ShadercLoader.SystemSearch, ShadercLoader.LoadedFrom);
    }

    [Fact]
    public void LinuxAlsoTriesTheDistributionsLibraryName()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        Assert.Contains("libshaderc.so.1", ShadercLoader.Candidates());
    }

    /// <summary>The CI runners install or bundle shaderc: a skip there means the renderer is not tested on that system.</summary>
    [Fact]
    public void ShadercIsAvailableOnTheCiRunners()
    {
        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true")
        {
            return;
        }

        Assert.Null(ShadercAvailability.SkipReason);
    }
}
