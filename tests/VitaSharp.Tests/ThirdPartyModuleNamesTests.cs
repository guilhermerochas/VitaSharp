using System.Text.RegularExpressions;
using VitaSharp.Core;
using VitaSharp.Core.Capture;
using VitaSharp.Core.Loader;
using VitaSharp.Core.Memory;

namespace VitaSharp.Tests;

/// <summary>
/// Logs and captures name a third-party module by its index and hash (<see cref="LoadedModule.PluginLabel"/>). The name
/// still came out through its memory blocks (named after its file: "Code cache: code region ..."), the threads the
/// emulator starts for it, the code addresses in reports and the capture's module list.
/// </summary>
[Collection("guest")]
public sealed partial class ThirdPartyModuleNamesTests(GuestMemoryFixture fixture) : IDisposable
{
    private const string FileName = "syntheticfile";
    private const string ModuleName = "SyntheticName";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "vitasharp-modulenames-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static void AssertAnonymous(string? text)
    {
        Assert.NotNull(text);
        Assert.DoesNotContain(FileName, text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(ModuleName, text, StringComparison.OrdinalIgnoreCase);
    }

    private Emulator NewEmulator()
    {
        string configuration = Path.Combine(_root, "fs", "ur0", "tai");
        Directory.CreateDirectory(configuration);
        File.WriteAllBytes(Path.Combine(configuration, FileName + ".skprx"), new SceModuleBuilder(ModuleName).Start(0).Build());
        File.WriteAllText(Path.Combine(configuration, "config.txt"), $"*KERNEL\nur0:tai/{FileName}.skprx\n");
        return new Emulator(new EmulatorOptions
        {
            FsRoot = Path.Combine(_root, "fs"),
            Memory = fixture.Memory,
            EnableJit = false,
            CpuBackend = "interp",
            KernelPlugins = true,
        });
    }

    [Fact]
    public void APluginsMemoryAddressesAndCaptureLinesShowItsLabelOnly()
    {
        using Emulator emu = NewEmulator();
        emu.LoadPluginsIfEnabled();
        LoadedModule module = Assert.Single(HleHarness.KernelModules(emu).Values, m => m.Name == ModuleName);
        Assert.Matches(@"^plugin \d+ \(kernel, [0-9a-f]{8}\)$", module.PluginLabel);
        uint address = module.Segments[0].Address;

        string? block = fixture.Memory.FindBlock(address)?.Name;
        AssertAnonymous(block);
        Assert.Equal(module.PluginLabel + ":seg0", block);

        string place = emu.Vita.KernelProcess!.Kernel.Symbolize(address);
        AssertAnonymous(place);
        Assert.Contains(module.PluginLabel, place);

        string capture = string.Join('\n', CaptureIdentity.Describe(emu));
        AssertAnonymous(capture);
        Assert.Contains($"{module.PluginLabel} at 0x{address:X8} hash {module.ImageHash:X16}", capture);
    }

    /// <summary>The neighbour: what the guest asks for is the module's own name and path, and any other module keeps its
    /// name in the logs.</summary>
    [Fact]
    public void TheGuestStillSeesTheNameAndOtherModulesKeepTheirs()
    {
        using Emulator emu = NewEmulator();
        emu.LoadPluginsIfEnabled();
        LoadedModule module = Assert.Single(HleHarness.KernelModules(emu).Values, m => m.Name == ModuleName);
        Assert.Equal($"ur0:tai/{FileName}.skprx", module.Path);

        var other = new LoadedModule { Name = "SceLibKernel", Path = "vs0:sys/external/libkernel.suprx" };
        Assert.Equal("SceLibKernel", other.DisplayName);
        Assert.Equal("vs0:sys/external/libkernel.suprx", other.DisplayPath);
        Assert.Equal("SceLibKernel (vs0:sys/external/libkernel.suprx)", other.Description);
    }

    /// <summary>A module's Name or Path written into a text.</summary>
    [GeneratedRegex(@"\{[A-Za-z_.]*[mM]odule\.(Name|Path)\b", RegexOptions.CultureInvariant)]
    private static partial Regex OwnNameInText();

    /// <summary>No text of the core is made with a module's own name: <see cref="LoadedModule.DisplayName"/>,
    /// <see cref="LoadedModule.DisplayPath"/> and <see cref="LoadedModule.Description"/> are the only ways. Left out: the
    /// title's main module, which is never a plugin, the names' own definition with the module checks of a save state
    /// (they test the label first), and a report whose modules are not loaded ones.</summary>
    [Fact]
    public void NoTextOfTheCoreUsesAModulesOwnName()
    {
        string sources = Path.Combine(TestRepoRoot.Get(), "src", "VitaSharp.Core");
        string[] exempt = ["CompatCoverageReport.cs", "KernelSnapshot.cs"];
        var found = new List<string>();
        foreach (string file in Directory.EnumerateFiles(sources, "*.cs", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(sources, file);
            string[] folders = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (folders.Contains("obj") || folders.Contains("bin") || exempt.Contains(Path.GetFileName(file)))
            {
                continue;
            }

            foreach (Match match in OwnNameInText().Matches(File.ReadAllText(file)))
            {
                if (!match.Value.Contains("MainModule", StringComparison.Ordinal))
                {
                    found.Add($"{relative}: {match.Value}");
                }
            }
        }

        Assert.Empty(found);
    }
}
