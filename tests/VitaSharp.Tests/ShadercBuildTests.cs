using Silk.NET.Core.Native;
using Silk.NET.Shaderc;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Xml.Linq;
using VitaSharp.Libretro;
using VitaSharp.Renderer.Vulkan;

namespace VitaSharp.Tests;

/// <summary>The shaderc that build/build-shaderc makes for the libretro core: the version every other build has, with every
/// function the code calls.</summary>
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

    /// <summary>A function that is not exported is missing only in the core with shaderc inside, when it is called.</summary>
    [Fact]
    public void EveryFunctionTheCodeCallsIsExported()
    {
        string[] exported = [.. XDocument.Parse(Read("Shaderc.targets")).Descendants("ShadercFunction").Select(element => (string)element.Attribute("Include")!)];
        IEnumerable<string> called = CalledFunctions(typeof(ShadercLoader).Assembly).Concat(CalledFunctions(typeof(CoreLibraries).Assembly));
        Assert.Equal(called.Distinct().Order(StringComparer.Ordinal), exported.Order(StringComparer.Ordinal));
    }

    /// <summary>The native names of the functions of <see cref="Shaderc"/> that the assembly's code refers to.</summary>
    private static IEnumerable<string> CalledFunctions(Assembly assembly)
    {
        HashSet<string> names = ReferredMembers(assembly, nameof(Shaderc));
        return [.. typeof(Shaderc).GetMethods().Where(method => names.Contains(method.Name))
            .Select(method => method.GetCustomAttribute<NativeApiAttribute>()?.EntryPoint).OfType<string>().Distinct()];
    }

    /// <summary>The names of the members of another assembly's type that the assembly's code refers to.</summary>
    internal static HashSet<string> ReferredMembers(Assembly assembly, string type)
    {
        using FileStream file = File.OpenRead(assembly.Location);
        using var executable = new PEReader(file);
        MetadataReader metadata = executable.GetMetadataReader();
        var names = new HashSet<string>();
        foreach (MemberReferenceHandle handle in metadata.MemberReferences)
        {
            MemberReference member = metadata.GetMemberReference(handle);
            if (member.Parent.Kind == HandleKind.TypeReference
                && metadata.GetString(metadata.GetTypeReference((TypeReferenceHandle)member.Parent).Name) == type)
            {
                names.Add(metadata.GetString(member.Name));
            }
        }

        return names;
    }

    private static string Read(string file)
    {
        return File.ReadAllText(Path.Combine(TestRepoRoot.Get(), "build", file));
    }
}
