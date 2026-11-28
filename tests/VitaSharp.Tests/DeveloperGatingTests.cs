using System.Reflection;

namespace VitaSharp.Tests;

/// <summary>
/// The developer tooling (namespaces *.Developer, the renderer's Dev* bench hooks) is compiled only with
/// -p:VitaSharpDeveloper=true (Directory.Build.props): a normal build has none of it. build/check-dev-gating.* checks
/// a packaged APK or desktop folder the same way.
/// </summary>
public class DeveloperGatingTests
{
    private static readonly Assembly[] s_assemblies = [typeof(Core.Gpu.GpuDumpReader).Assembly, typeof(Renderer.Vulkan.VulkanRenderer).Assembly, typeof(Mobile.Core.Settings.StartupViews).Assembly];

    [Fact]
    public void NormalBuildHasNoDeveloperTooling()
    {
        var types = s_assemblies.SelectMany(a => a.GetTypes()).Where(t => t.Namespace?.EndsWith(".Developer", StringComparison.Ordinal) == true).Select(t => t.FullName).ToList();
        var hooks = typeof(Renderer.Vulkan.VulkanRenderer).GetMembers(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
            .Where(m => m.Name.StartsWith("Dev", StringComparison.Ordinal) && !m.Name.StartsWith("Device", StringComparison.Ordinal)).Select(m => m.Name).ToList();
#if VITASHARP_DEVELOPER
        Assert.NotEmpty(types);
        Assert.NotEmpty(hooks);
#else
        Assert.Empty(types);
        Assert.Empty(hooks);
#endif
    }

    /// <summary>The developer hooks outside the *.Developer namespaces (the automatic captures' port list and switch)
    /// are compiled out of a normal build too: no member, no field, nothing per frame.</summary>
    [Fact]
    public void NormalBuildHasNoDeveloperHooksOutsideTheDeveloperNamespaces()
    {
        const BindingFlags All = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        bool openPorts = typeof(Core.Util.AudioDiagnostics).GetMember("OpenPorts", All).Length > 0;
        bool autoCaptureSwitch = typeof(Core.Util.EnvVars).GetField("AutoCapture", All) != null;
#if VITASHARP_DEVELOPER
        Assert.True(openPorts);
        Assert.True(autoCaptureSwitch);
#else
        Assert.False(openPorts);
        Assert.False(autoCaptureSwitch);
#endif
    }
}
