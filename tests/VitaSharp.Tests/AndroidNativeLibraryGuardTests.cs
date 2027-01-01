using System.Runtime.CompilerServices;
using System.Xml.Linq;

namespace VitaSharp.Tests;

/// <summary>
/// The app project packages libadrenotools only when it exists, so the project must warn (not stay silent) when it is
/// missing. No other native library of ours goes into the APK.
/// </summary>
public class AndroidNativeLibraryGuardTests
{
    private static XDocument Project([CallerFilePath] string source = "")
    {
        for (DirectoryInfo? directory = new(Path.GetDirectoryName(source)!); directory != null; directory = directory.Parent)
        {
            string path = Path.Combine(directory.FullName, "src", "VitaSharp.Android", "VitaSharp.Android.csproj");
            if (File.Exists(path))
            {
                return XDocument.Load(path);
            }
        }

        throw new FileNotFoundException("src/VitaSharp.Android/VitaSharp.Android.csproj");
    }

    private static IEnumerable<XElement> Targets(XDocument project) => project.Descendants("Target");

    private static XElement Target(string name) =>
        Targets(Project()).Single(target => (string?)target.Attribute("Name") == name);

    [Fact]
    public void MissingAdrenotoolsWarnsInsteadOfStayingSilent()
    {
        XElement target = Target("_VitaSharpWarnAdrenotools");
        XElement warning = Assert.Single(target.Elements("Warning"));
        string text = (string)warning.Attribute("Text")!;

        Assert.Contains("libadrenotools.so", text);
        Assert.Contains("build-android-adrenotools", text);
        Assert.Contains("!Exists('$(VitaSharpAdrenotoolsArm64)')", (string)target.Attribute("Condition")!);
    }

    /// <summary>The app's own native libraries: libadrenotools with its hooks, the validation layer of a diagnostic
    /// build and the standalone GC of the clrgc GC variant (AndroidGcVariantTests: only under that build property). The
    /// build asks for no other one.</summary>
    [Fact]
    public void TheAppPackagesAndAsksForNoOtherLibrary()
    {
        XDocument project = Project();
        Assert.Equal(["$(VitaSharpClrgcArm64)", "$(VitaSharpValidationLayer)", @"..\..\third_party\android-adrenotools\libs\arm64-v8a\*.so"],
            project.Descendants("AndroidNativeLibrary").Select(item => (string)item.Attribute("Include")!).Order(StringComparer.Ordinal));
        Assert.DoesNotContain(Targets(project).Elements("Error"), error => (string?)error.Attribute("Code") == "VITASHARP001");
    }
}
