using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace VitaSharp.Tests;

/// <summary>
/// No package of the emulator (desktop, libretro core, Android app) carries shaderc or asks for it: only the tests
/// compile GLSL (<see cref="GlslCompiler"/>), and nothing that is published refers to them. The files of a real publish
/// are not looked at here; the APK's are, by build/AndroidApkCheck (<see cref="AndroidApkContentsTests"/>).
/// </summary>
public sealed class NoPackageCarriesShadercTests
{
    private const string TestsProject = "tests/VitaSharp.Tests/VitaSharp.Tests.csproj";

    /// <summary>What makes and fills the packages, outside the projects.</summary>
    private static readonly string[] s_packagingFiles =
    [
        "build/publish.sh", "build/publish.ps1", "build/libretro-zip.sh", "build/libretro-zip.ps1",
        "build/check-libretro-zip.sh", "build/check-libretro-zip.ps1",
        "build/build-android-apk.sh", "build/build-android-apk.ps1",
    ];

    private static string Root => TestRepoRoot.Get();

    /// <summary>shaderc by name, and not the shader cache or shaderClipDistance.</summary>
    private static bool NamesShaderc(string line)
    {
        return Regex.IsMatch(line, @"(?<![a-z])(lib)?shaderc(?![a-z])", RegexOptions.IgnoreCase);
    }

    private static IEnumerable<string> Files(string folder, string pattern)
    {
        return Directory.EnumerateFiles(Path.Combine(Root, folder), pattern, SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(Root, path).Replace('\\', '/'))
            .Where(path => !Regex.IsMatch(path, "/(bin|obj|bin-dev|obj-dev)/"))
            .Order(StringComparer.Ordinal);
    }

    private static string[] LinesNamingShaderc(IEnumerable<string> files)
    {
        return
        [
            .. from file in files
               from line in File.ReadLines(Path.Combine(Root, file))
               where NamesShaderc(line)
               select $"{file}: {line.Trim()}",
        ];
    }

    private static IEnumerable<string> References(string project, string element)
    {
        return XDocument.Load(Path.Combine(Root, project)).Descendants(element)
            .Select(reference => ((string?)reference.Attribute("Include") ?? "").Replace('\\', '/'));
    }

    [Theory]
    [InlineData("libshaderc_shared.so", true)]
    [InlineData("shaderc_shared.dll", true)]
    [InlineData("<PackageReference Include=\"Silk.NET.Shaderc.Native\" />", true)]
    [InlineData(@"..\..\build\Shaderc.targets", true)]
    [InlineData("build/build-android-shaderc.sh", true)]
    [InlineData("the shadercache folder", false)]
    [InlineData("ShaderClipDistance", false)]
    public void TheNameIsFoundWhereItIsTheLibrary(string line, bool expected)
    {
        Assert.Equal(expected, NamesShaderc(line));
    }

    /// <summary>A package reference of any of these projects reaches the packages of the ones that refer to it.</summary>
    [Fact]
    public void NoProjectOfTheEmulatorNamesShaderc()
    {
        string[] projects = [.. Files("src", "*.csproj"), .. Files("tools", "*.csproj")];
        Assert.Contains("src/VitaSharp.Renderer.Vulkan/VitaSharp.Renderer.Vulkan.csproj", projects);
        Assert.Contains("src/VitaSharp.Android/VitaSharp.Android.csproj", projects);
        Assert.Empty(LinesNamingShaderc(projects));
    }

    [Fact]
    public void NoPackagingScriptNamesShaderc()
    {
        Assert.Empty(LinesNamingShaderc(s_packagingFiles.Concat(Files("build/package", "*"))));
    }

    /// <summary>The files a system's package is made of, by name, in the code (RetroArchGames, CoreLibraries).</summary>
    [Fact]
    public void NoSourceOfTheEmulatorNamesTheLibraryFile()
    {
        string[] named = LinesNamingShaderc(Files("src", "*.cs"));
        Assert.DoesNotContain(named, line => line.Contains("shaderc_shared", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The compiler of the built-in shaders' GLSL is a package of the tests project itself, and no other
    /// project gets it through the tests.</summary>
    [Fact]
    public void OnlyTheTestsHaveTheCompiler()
    {
        string[] projects = [.. Files("src", "*.csproj"), .. Files("tools", "*.csproj"), .. Files("tests", "*.csproj"), .. Files("build", "*.csproj")];
        Assert.Equal([TestsProject], projects.Where(project => References(project, "PackageReference").Contains("Silk.NET.Shaderc")));
        Assert.Equal([TestsProject], projects.Where(project => References(project, "PackageReference").Contains("Silk.NET.Shaderc.Native")));
        Assert.DoesNotContain(projects, project => References(project, "ProjectReference").Any(reference => reference.EndsWith("/VitaSharp.Tests.csproj", StringComparison.Ordinal)));
    }
}
