using System.Xml.Linq;

namespace VitaSharp.Tests;

/// <summary>The shaderc that build/build-shaderc makes for the libretro core: the version every other build has.</summary>
public sealed class ShadercBuildTests
{
    /// <summary>Silk.NET.Shaderc.Native 2.23.0 has shaderc 2025.3 (its repository's submodule; the other sources are the ones
    /// in shaderc's DEPS). A package update fails here until build/shaderc-sources.txt and the version follow.</summary>
    [Fact]
    public void TheSourcesAreThePackages()
    {
        var project = XDocument.Load(Path.Combine(TestRepoRoot.Get(), "src", "VitaSharp.Renderer.Vulkan", "VitaSharp.Renderer.Vulkan.csproj"));
        XElement package = project.Descendants("PackageReference").Single(element => (string?)element.Attribute("Include") == "Silk.NET.Shaderc");
        Assert.Equal("2.23.0", (string?)package.Attribute("Version"));
        Assert.Contains("https://github.com/google/shaderc 8c2e602ce440b7739c95ff3d69cecb1adf6becda", Read("shaderc-sources.txt"), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("build-shaderc.ps1", "$version = '2025.3'")]
    [InlineData("build-shaderc.sh", "VERSION='2025.3'")]
    [InlineData("Shaderc.targets", "<ShadercVersion>2025.3</ShadercVersion>")]
    public void TheVersionIsTheSameInEveryFile(string file, string line)
    {
        Assert.Contains(line, Read(file), StringComparison.Ordinal);
    }

    private static string Read(string file)
    {
        return File.ReadAllText(Path.Combine(TestRepoRoot.Get(), "build", file));
    }
}
