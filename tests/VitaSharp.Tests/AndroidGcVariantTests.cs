using System.Runtime.CompilerServices;
using System.Xml.Linq;
using VitaSharp.AndroidApkCheck;

namespace VitaSharp.Tests;

/// <summary>
/// The GC variants of the Android Native AOT build (-p:VitaSharpGcVariant, VitaSharp.Android.csproj): the phone's young
/// GCs spend 7-18 ms scanning cards and 10-25 ms after the marking because Native AOT's write barrier marks a card for
/// every reference store while the regions GC makes the ephemeral range the whole heap. "server" splits the scan over two
/// GC threads on the big cores; "clrgc" loads the segments GC of dotnet/runtime (libclrgc.so), whose ephemeral range is
/// gen0+gen1. The GC is chosen when the runtime starts, before our code runs, so these are build properties; the default
/// build (no property) must stay exactly the runtime's workstation GC. Native AOT 10.0 reads GCName only from the
/// environment (nativeaot/Runtime/clrgc.enabled.cpp), so the clrgc build sets DOTNET_GCName through AndroidEnvironment,
/// which .NET for Android applies (Os.setenv) before it loads the app's library.
/// </summary>
public class AndroidGcVariantTests
{
    private const string ClrgcCondition = "'$(VitaSharpGcVariant)' == 'clrgc'";
    private const string ServerCondition = "'$(VitaSharpGcVariant)' == 'server'";

    private static string ProjectFolder([CallerFilePath] string source = "")
    {
        for (DirectoryInfo? directory = new(Path.GetDirectoryName(source)!); directory != null; directory = directory.Parent)
        {
            string path = Path.Combine(directory.FullName, "src", "VitaSharp.Android");
            if (File.Exists(Path.Combine(path, "VitaSharp.Android.csproj")))
            {
                return path;
            }
        }

        throw new FileNotFoundException("src/VitaSharp.Android/VitaSharp.Android.csproj");
    }

    private static XDocument Project() => XDocument.Load(Path.Combine(ProjectFolder(), "VitaSharp.Android.csproj"));

    /// <summary>The element's own condition and those of its parents, joined.</summary>
    private static string Conditions(XElement element) =>
        string.Join(" and ", element.AncestorsAndSelf().Select(e => (string?)e.Attribute("Condition")).Where(c => c != null));

    private static IEnumerable<XElement> Under(XDocument project, string condition) =>
        project.Root!.Elements().Where(group => ((string?)group.Attribute("Condition") ?? "").Contains(condition, StringComparison.Ordinal)).Elements();

    [Fact]
    public void ClrgcVariantLinksTheLoaderPackagesTheLibraryAndNamesItBeforeTheRuntimeStarts()
    {
        XDocument project = Project();
        List<XElement> clrgc = Under(project, ClrgcCondition).ToList();

        Assert.Contains(clrgc, e => e.Name.LocalName == "IlcStandaloneGCSupport" && e.Value == "true");
        XElement library = Assert.Single(clrgc, e => e.Name.LocalName == "AndroidNativeLibrary");
        Assert.Equal("$(VitaSharpClrgcArm64)", (string?)library.Attribute("Include"));
        Assert.Equal("arm64-v8a", (string?)library.Attribute("Abi"));
        string path = project.Descendants("VitaSharpClrgcArm64").Single().Value;
        Assert.EndsWith(@"third_party\android-clrgc\libs\arm64-v8a\libclrgc.so", path);

        XElement environment = Assert.Single(clrgc, e => e.Name.LocalName == "AndroidEnvironment");
        string file = Path.Combine(ProjectFolder(), ((string)environment.Attribute("Include")!).Replace('\\', Path.DirectorySeparatorChar));
        Assert.Contains("DOTNET_GCName=libclrgc.so", File.ReadAllLines(file));
    }

    [Fact]
    public void ServerVariantRunsTwoHeapsOnTheBigCoresWithoutDynamicAdaptation()
    {
        XDocument project = Project();
        List<XElement> server = Under(project, ServerCondition).ToList();

        Assert.Contains(server, e => e.Name.LocalName == "ServerGarbageCollection" && e.Value == "true");
        Assert.Equal(["--runtimeopt:GCDynamicAdaptationMode=0", "--runtimeopt:GCHeapAffinitizeMask=0xC0", "--runtimeopt:GCHeapCount=2"],
            server.Where(e => e.Name.LocalName == "IlcArg").Select(e => (string)e.Attribute("Include")!).Order(StringComparer.Ordinal));
    }

    /// <summary>Without the property nothing changes: every GC setting of a variant sits under its condition, and no
    /// runtime option names a GC (Native AOT ignores it: GCName comes only from the environment).</summary>
    [Fact]
    public void TheDefaultBuildKeepsTheRuntimesOwnGc()
    {
        XDocument project = Project();
        string[] variantOnly = ["IlcStandaloneGCSupport", "ServerGarbageCollection", "AndroidEnvironment"];
        foreach (XElement element in project.Descendants().Where(e => variantOnly.Contains(e.Name.LocalName)
            && !(e.Name.LocalName == "AndroidEnvironment" && (string?)e.Attribute("Include") == "$(VitaSharpAndroidEnv)")))
        {
            Assert.Contains("$(VitaSharpGcVariant)", Conditions(element));
        }

        foreach (XElement arg in project.Descendants("IlcArg"))
        {
            string include = (string)arg.Attribute("Include")!;
            Assert.DoesNotContain("GCName", include);
            if (include.Contains("GCHeap", StringComparison.Ordinal) || include.Contains("GCDynamicAdaptation", StringComparison.Ordinal))
            {
                Assert.Contains(ServerCondition, Conditions(arg));
            }
        }

        Assert.Contains(project.Descendants("AndroidNativeLibrary"), e => (string?)e.Attribute("Include") == "$(VitaSharpClrgcArm64)" && Conditions(e).Contains(ClrgcCondition, StringComparison.Ordinal));
    }

    /// <summary>Each variant builds in its own obj/bin folders: the Android packaging is incremental on its own inputs,
    /// and a server build right after a default one in the same folders gave the default APK byte for byte (same
    /// SHA-256), with the relinked library left out. The default build keeps the usual folders.</summary>
    [Fact]
    public void EachVariantBuildsInItsOwnFolders()
    {
        XDocument project = Project();
        XElement group = Assert.Single(project.Root!.Elements("PropertyGroup"), g => (string?)g.Attribute("Condition") == "'$(VitaSharpGcVariant)' != ''");

        Assert.Equal(@"$(BaseIntermediateOutputPath)$(Configuration)\gc-$(VitaSharpGcVariant)\", group.Element("IntermediateOutputPath")?.Value);
        Assert.EndsWith(@"$(Configuration)\gc-$(VitaSharpGcVariant)\", group.Element("OutputPath")?.Value);
        Assert.All(project.Descendants("IntermediateOutputPath").Concat(project.Descendants("OutputPath")), e => Assert.Contains("$(VitaSharpGcVariant)", Conditions(e)));
    }

    /// <summary>A variant that cannot be built is an error, not a silent default build: an unknown name, a runtime other
    /// than Native AOT, clrgc without the library (with the script that builds it).</summary>
    [Fact]
    public void AVariantThatCannotBeBuiltIsAnError()
    {
        XElement target = Project().Descendants("Target").Single(t => (string?)t.Attribute("Name") == "_VitaSharpCheckGcVariant");
        List<string> errors = target.Elements("Error").Select(e => (string)e.Attribute("Condition")! + " => " + (string)e.Attribute("Text")!).ToList();

        Assert.Contains(errors, e => e.Contains("!= 'server' and", StringComparison.Ordinal) && e.Contains("!= 'clrgc'", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("'$(VitaSharpAndroidRuntime)' != 'nativeaot'", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("!Exists('$(VitaSharpClrgcArm64)')", StringComparison.Ordinal) && e.Contains("build-android-clrgc", StringComparison.Ordinal));
    }

    /// <summary>The APK check: a default APK that carries libclrgc.so was built wrong (it would load the runtime's own GC
    /// and ship 1 MB for nothing, or worse, a build that picks it up by accident).</summary>
    [Fact]
    public void ADefaultApkWithTheStandaloneGcIsRefused()
    {
        List<string> entries =
        [
            "lib/arm64-v8a/libVitaSharp.Android.so",
            "lib/arm64-v8a/libadrenotools.so",
            "lib/arm64-v8a/libfile_redirect_hook.so",
            "lib/arm64-v8a/libgsl_alloc_hook.so",
            "lib/arm64-v8a/libhook_impl.so",
            "lib/arm64-v8a/libmain_hook.so",
        ];
        Assert.Empty(ApkContents.Problems(entries));

        entries.Add("lib/arm64-v8a/libclrgc.so");
        Assert.Contains(ApkContents.Problems(entries), problem => problem.StartsWith("lib/arm64-v8a/libclrgc.so is there", StringComparison.Ordinal));
    }

    /// <summary>The clrgc APK is checked as such (AndroidApkCheck --gc-variant clrgc): it must carry the library, which
    /// the runtime loads from the app's native library folder, or the app stops at startup.</summary>
    [Fact]
    public void TheClrgcApkMustCarryTheStandaloneGc()
    {
        List<string> entries =
        [
            "lib/arm64-v8a/libVitaSharp.Android.so",
            "lib/arm64-v8a/libadrenotools.so",
            "lib/arm64-v8a/libfile_redirect_hook.so",
            "lib/arm64-v8a/libgsl_alloc_hook.so",
            "lib/arm64-v8a/libhook_impl.so",
            "lib/arm64-v8a/libmain_hook.so",
        ];
        Assert.Equal(["missing lib/arm64-v8a/libclrgc.so: the clrgc GC variant cannot start without it"], ApkContents.Problems(entries, standaloneGc: true));

        entries.Add("lib/arm64-v8a/libclrgc.so");
        Assert.Empty(ApkContents.Problems(entries, standaloneGc: true));
    }
}
