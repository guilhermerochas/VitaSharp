using VitaSharp.Core;

namespace VitaSharp.Tests;

/// <summary>
/// The emulator option "Enable Kernel Plugins" (<see cref="EmulatorOptions.KernelPlugins"/>): off, the default, the pure
/// firmware runs and nothing loads even with a plugin configuration; on, the emulator reads the Vita's configuration
/// (ux0:tai, else ur0:tai), read where it is and never moved, else the one of its own plugin folder (ur0:kernel_plugins,
/// next to ur0:tai; paths relative to it), and loads and starts the *KERNEL modules it lists. What
/// earlier versions moved (the Vita's configuration into the folder, a plugin into the folder, their folder next to fs)
/// goes back. The plugins are synthetic kernel modules.
/// </summary>
[Collection("guest")]
public sealed class KernelPluginOptionTests(GuestMemoryFixture fx) : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "vitasharp-pluginoption-" + Guid.NewGuid().ToString("N"));

    /// <summary>The Vita's file system inside the test's data folder, as in the emulator's data folder.</summary>
    private string Fs => Path.Combine(_root, "fs");

    private string Tai => Path.Combine(Fs, "ur0", "tai");

    /// <summary>The default plugin folder: ur0:kernel_plugins.</summary>
    private string Folder => Path.Combine(Fs, "ur0", "kernel_plugins");

    /// <summary>The folder of earlier versions: kernel_plugins next to fs in the data folder.</summary>
    private string LegacyFolder => Path.Combine(_root, "kernel_plugins");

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

    private static byte[] Probe(string name) => new SceModuleBuilder(name).Start(0).Build();

    /// <summary>A module that exports a plugin framework function (the user's copy of the framework).</summary>
    private static byte[] FrameworkCopy()
    {
        var builder = new SceModuleBuilder("FrameworkCopy");
        int function = builder.ReturnConstant(0);
        return builder.Export("PluginLib", 0x12345678, 0x0001, (0x6E931197u, function)).Start(0).Build();
    }

    private Emulator NewEmulator(bool? kernelPlugins)
    {
        return new Emulator(new EmulatorOptions
        {
            FsRoot = Fs,
            Memory = fx.Memory,
            EnableJit = false,
            CpuBackend = "interp",
            KernelPlugins = kernelPlugins,
        });
    }

    /// <summary>The Vita's configuration in ur0:tai listing one kernel plugin there.</summary>
    private void VitaConfiguration()
    {
        Directory.CreateDirectory(Tai);
        File.WriteAllBytes(Path.Combine(Tai, "probe.skprx"), Probe("PluginProbe"));
        File.WriteAllText(Path.Combine(Tai, "config.txt"), "*KERNEL\nur0:tai/probe.skprx\n");
    }

    [Fact]
    public void OffLoadsNoPluginAndMovesNothing()
    {
        VitaConfiguration();
        using Emulator emu = NewEmulator(false);
        Assert.False(emu.KernelPluginsEnabled);
        Assert.Empty(emu.LoadPluginsIfEnabled());
        Assert.DoesNotContain(HleHarness.KernelModules(emu).Values, m => m.IsKernel);
        Assert.True(File.Exists(Path.Combine(Tai, "config.txt")));
        Assert.False(Directory.Exists(Folder));
    }

    [Fact]
    public void OffIsTheDefault()
    {
        if (Environment.GetEnvironmentVariable(VitaSharp.Core.Util.EnvVars.KernelPlugins) == "1")
        {
            return;
        }

        VitaConfiguration();
        using Emulator emu = NewEmulator(null);
        Assert.False(emu.KernelPluginsEnabled);
        Assert.Empty(emu.LoadPluginsIfEnabled());
    }

    [Fact]
    public void TheSwitchesAreOffByDefaultAndReachTheCommandLine()
    {
        var settings = new VitaSharp.Desktop.Launcher.LauncherSettings();
        Assert.False(settings.KernelPlugins);
        Assert.Contains("--kernel-plugins=off", settings.RunOptions());
        settings.KernelPlugins = true;
        Assert.Contains("--kernel-plugins=on", settings.RunOptions());
        Assert.False(new VitaSharp.Mobile.Core.Settings.AppPreferences().KernelPlugins);

        // the command line's on/off, as the runner reads it
        System.Reflection.MethodInfo onOff = typeof(VitaSharp.Desktop.Runner).GetMethod("OnOff",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        Assert.Equal(true, onOff.Invoke(null, [new[] { "--kernel-plugins=on" }, "--kernel-plugins"]));
        Assert.Equal(false, onOff.Invoke(null, [new[] { "--kernel-plugins=off" }, "--kernel-plugins"]));
        Assert.Null(onOff.Invoke(null, [Array.Empty<string>(), "--kernel-plugins"]));
    }

    [Fact]
    public void TheFoldersConfigurationLoadsItsPluginsAndSkipsAMissingOne()
    {
        Directory.CreateDirectory(Folder);
        File.WriteAllBytes(Path.Combine(Folder, "probe.skprx"), Probe("PluginProbe"));
        File.WriteAllText(Path.Combine(Folder, "config.txt"), "*KERNEL\nmissing.skprx\nprobe.skprx\n");
        using Emulator emu = NewEmulator(true);
        List<string> results = emu.LoadPluginsIfEnabled();
        Assert.Equal(2, results.Count);
        Assert.StartsWith("missing.skprx: not loaded", results[0]);
        Assert.Equal("probe.skprx: loaded and started (plugin)", PluginLabels.Anon(results[1]));
        Assert.Single(HleHarness.KernelModules(emu).Values, m => m.IsKernel && m.Name == "PluginProbe");
    }

    [Fact]
    public void WithoutTheFoldersConfigurationTheVitasIsRead()
    {
        VitaConfiguration();
        using Emulator emu = NewEmulator(true);
        // the loader alone (no move): the Vita's configuration and path
        Assert.Equal(["ur0:tai/probe.skprx: loaded and started (plugin)"], PluginLabels.Anon(emu.LoadPlugins()));
    }

    /// <summary>The Vita's configuration is read where it is, as the console's plugin loader reads it: nothing in
    /// ur0:tai / ux0:tai moves or changes, and no folder is made. Before, the first run moved it into
    /// ur0:kernel_plugins (a user's file changed by the emulator).</summary>
    [Fact]
    public void TheVitasConfigurationIsReadWhereItIsAndNeverMoved()
    {
        VitaConfiguration();
        File.WriteAllBytes(Path.Combine(Tai, "framework.skprx"), FrameworkCopy());
        File.WriteAllText(Path.Combine(Tai, "probe.cfg"), "plugin data");
        string original = "# plugins\n*KERNEL\nur0:tai/framework.skprx\nur0:tai/probe.skprx\n*ALL\nux0:tai/user.suprx\n";
        File.WriteAllText(Path.Combine(Tai, "config.txt"), original);
        for (int run = 0; run < 2; run++)
        {
            using Emulator emu = NewEmulator(true);
            List<string> results = emu.LoadPluginsIfEnabled();
            Assert.Equal(["ur0:tai/framework.skprx: not loaded (the emulator provides its libraries)", "ur0:tai/probe.skprx: loaded and started (plugin)"],
                PluginLabels.Anon(results.Where(r => !r.StartsWith("ux0:", StringComparison.Ordinal))));
            Assert.Equal(original, File.ReadAllText(Path.Combine(Tai, "config.txt")));
            Assert.True(File.Exists(Path.Combine(Tai, "probe.skprx")));
            Assert.True(File.Exists(Path.Combine(Tai, "framework.skprx")));
            Assert.Equal("plugin data", File.ReadAllText(Path.Combine(Tai, "probe.cfg")));
            Assert.False(Directory.Exists(Folder));
        }
    }

    /// <summary>ux0:tai/config.txt wins over ur0:tai/config.txt (the plugin loader's order), and neither moves.</summary>
    [Fact]
    public void Ux0TaiIsReadBeforeUr0TaiAndNeitherMoves()
    {
        VitaConfiguration();
        string ux0Tai = Path.Combine(Fs, "ux0", "tai");
        Directory.CreateDirectory(ux0Tai);
        File.WriteAllBytes(Path.Combine(ux0Tai, "other.skprx"), Probe("Ux0Probe"));
        File.WriteAllText(Path.Combine(ux0Tai, "config.txt"), "*KERNEL\nux0:tai/other.skprx\n");
        using Emulator emu = NewEmulator(true);
        Assert.Equal(["ux0:tai/other.skprx: loaded and started (plugin)"], PluginLabels.Anon(emu.LoadPluginsIfEnabled()));
        Assert.Equal("*KERNEL\nux0:tai/other.skprx\n", File.ReadAllText(Path.Combine(ux0Tai, "config.txt")));
        Assert.Equal("*KERNEL\nur0:tai/probe.skprx\n", File.ReadAllText(Path.Combine(Tai, "config.txt")));
        Assert.False(Directory.Exists(Folder));
    }

    /// <summary>The Vita configuration an earlier version moved into ur0:kernel_plugins (with its .bak copy) goes back
    /// to the Vita when the Vita has none: ur0:tai, or ux0:tai when more of its lines name ux0:; the emptied folder
    /// goes.</summary>
    [Theory]
    [InlineData("*KERNEL\nur0:tai/probe.skprx\n", "ur0")]
    [InlineData("*KERNEL\nur0:tai/probe.skprx\n*ALL\nux0:tai/a.suprx\nux0:tai/b.suprx\n", "ux0")]
    public void AConfigurationAnEarlierVersionMovedGoesBackToTheVita(string configuration, string device)
    {
        Directory.CreateDirectory(Folder);
        Directory.CreateDirectory(Tai);
        File.WriteAllBytes(Path.Combine(Tai, "probe.skprx"), Probe("PluginProbe"));
        File.WriteAllText(Path.Combine(Folder, "config.txt"), configuration);
        File.WriteAllText(Path.Combine(Folder, "config.txt.bak"), configuration);
        using Emulator emu = NewEmulator(true);
        Assert.Contains("ur0:tai/probe.skprx: loaded and started (plugin)", PluginLabels.Anon(emu.LoadPluginsIfEnabled()));
        Assert.Equal(configuration, File.ReadAllText(Path.Combine(Fs, device, "tai", "config.txt")));
        Assert.False(Directory.Exists(Folder));
    }

    /// <summary>A Vita configuration written after the earlier move stays as it is, and the moved one stays in the
    /// folder.</summary>
    [Fact]
    public void AMovedConfigurationNeverOverwritesTheVitas()
    {
        VitaConfiguration();
        Directory.CreateDirectory(Folder);
        File.WriteAllText(Path.Combine(Folder, "config.txt"), "*KERNEL\nur0:tai/old.skprx\n");
        File.WriteAllText(Path.Combine(Folder, "config.txt.bak"), "*KERNEL\nur0:tai/old.skprx\n");
        using Emulator emu = NewEmulator(true);
        emu.LoadPluginsIfEnabled();
        Assert.Equal("*KERNEL\nur0:tai/probe.skprx\n", File.ReadAllText(Path.Combine(Tai, "config.txt")));
        Assert.Equal("*KERNEL\nur0:tai/old.skprx\n", File.ReadAllText(Path.Combine(Folder, "config.txt")));
    }

    /// <summary>The Vita's configuration is the one the plugin loader reads (ux0:tai, else ur0:tai): a configuration in
    /// the emulator's folder (here the copy an earlier version left, the same as its .bak, without the plugin the Vita's
    /// lists) does not hide it. The Vita's plugin loads, the folder's plugin does not, and the folder's files stay as
    /// they are.</summary>
    [Theory]
    [InlineData("ur0")]
    [InlineData("ux0")]
    public void TheVitasConfigurationWinsOverTheFolders(string device)
    {
        string tai = Path.Combine(Fs, device, "tai");
        Directory.CreateDirectory(tai);
        File.WriteAllBytes(Path.Combine(tai, "probe.skprx"), Probe("PluginProbe"));
        File.WriteAllText(Path.Combine(tai, "config.txt"), $"*KERNEL\n{device}:tai/probe.skprx\n");
        Directory.CreateDirectory(Folder);
        File.WriteAllBytes(Path.Combine(Folder, "old.skprx"), Probe("OldProbe"));
        File.WriteAllText(Path.Combine(Folder, "config.txt"), "*KERNEL\nold.skprx\n");
        File.WriteAllText(Path.Combine(Folder, "config.txt.bak"), "*KERNEL\nold.skprx\n");
        using Emulator emu = NewEmulator(true);
        Assert.Equal([$"{device}:tai/probe.skprx: loaded and started (plugin)"], PluginLabels.Anon(emu.LoadPluginsIfEnabled()));
        Assert.DoesNotContain(HleHarness.KernelModules(emu).Values, m => m.Name == "OldProbe");
        Assert.Equal("*KERNEL\nold.skprx\n", File.ReadAllText(Path.Combine(Folder, "config.txt")));
        Assert.Equal("*KERNEL\nold.skprx\n", File.ReadAllText(Path.Combine(Folder, "config.txt.bak")));
        Assert.True(File.Exists(Path.Combine(Folder, "old.skprx")));
    }

    [Fact]
    public void APluginAnEarlierVersionMovedGoesBackToItsVitaPath()
    {
        // the layout an earlier version left: the plugin in the folder, its line rewritten, the original in the .bak
        Directory.CreateDirectory(Folder);
        Directory.CreateDirectory(Tai);
        File.WriteAllBytes(Path.Combine(Folder, "probe.skprx"), Probe("PluginProbe"));
        File.WriteAllText(Path.Combine(Folder, "config.txt"), "*KERNEL\nprobe.skprx\n");
        File.WriteAllText(Path.Combine(Folder, "config.txt.bak"), "*KERNEL\nur0:tai/probe.skprx\n");
        using Emulator emu = NewEmulator(true);
        Assert.Equal(["ur0:tai/probe.skprx: loaded and started (plugin)"], PluginLabels.Anon(emu.LoadPluginsIfEnabled()));
        Assert.True(File.Exists(Path.Combine(Tai, "probe.skprx")));
        Assert.False(File.Exists(Path.Combine(Folder, "probe.skprx")));
        // its line names the Vita path again, so the whole configuration goes back to the Vita
        Assert.Equal("*KERNEL\nur0:tai/probe.skprx\n", File.ReadAllText(Path.Combine(Tai, "config.txt")));
        Assert.False(Directory.Exists(Folder));
    }

    /// <summary>The plugin folder is ur0:kernel_plugins, inside the Vita's file system (fs/ur0/kernel_plugins), on every
    /// system. Before, it was kernel_plugins next to fs in the data folder.</summary>
    [Fact]
    public void TheFolderIsUr0KernelPlugins()
    {
        using Emulator emu = NewEmulator(true);
        Assert.Equal(Path.GetFullPath(Folder), Path.GetFullPath(emu.KernelPluginsFolder));
        Assert.Equal(Path.GetFullPath(Folder), Path.GetFullPath(emu.Vfs.Resolve("ur0:kernel_plugins")!));
    }

    /// <summary>The folder of earlier versions (kernel_plugins next to fs) moves once into ur0:kernel_plugins with the
    /// option on: config.txt, its .bak and the files the configuration names without a device; the old folder, empty, is
    /// deleted, and the plugins load from the new place. With the option off nothing moves.</summary>
    [Fact]
    public void TheFolderOfEarlierVersionsMovesIntoUr0()
    {
        Directory.CreateDirectory(LegacyFolder);
        Directory.CreateDirectory(Tai);
        File.WriteAllText(Path.Combine(LegacyFolder, "config.txt"), "*KERNEL\nprobe.skprx\n");
        File.WriteAllText(Path.Combine(LegacyFolder, "config.txt.bak"), "*KERNEL\nprobe.skprx\n");
        File.WriteAllBytes(Path.Combine(LegacyFolder, "probe.skprx"), Probe("PluginProbe"));
        using (Emulator off = NewEmulator(false))
        {
            Assert.Empty(off.LoadPluginsIfEnabled());
        }

        Assert.True(File.Exists(Path.Combine(LegacyFolder, "config.txt")));
        using Emulator emu = NewEmulator(true);
        Assert.Equal(["probe.skprx: loaded and started (plugin)"], PluginLabels.Anon(emu.LoadPluginsIfEnabled()));
        Assert.Equal("*KERNEL\nprobe.skprx\n", File.ReadAllText(Path.Combine(Folder, "config.txt")));
        Assert.True(File.Exists(Path.Combine(Folder, "config.txt.bak")));
        Assert.True(File.Exists(Path.Combine(Folder, "probe.skprx")));
        Assert.False(Directory.Exists(LegacyFolder));
    }

    /// <summary>An entry of the old folder whose name is already in ur0:kernel_plugins stays where it is (nothing is
    /// overwritten), and so does the old folder holding it.</summary>
    [Fact]
    public void AnOldEntryNeverOverwritesTheNewFolder()
    {
        Directory.CreateDirectory(LegacyFolder);
        Directory.CreateDirectory(Folder);
        File.WriteAllText(Path.Combine(LegacyFolder, "config.txt"), "*KERNEL\nold.skprx\n");
        File.WriteAllText(Path.Combine(LegacyFolder, "notes.txt"), "mine");
        File.WriteAllText(Path.Combine(Folder, "config.txt"), "*KERNEL\n");
        using Emulator emu = NewEmulator(true);
        emu.LoadPluginsIfEnabled();
        Assert.Equal("*KERNEL\n", File.ReadAllText(Path.Combine(Folder, "config.txt")));
        Assert.Equal("*KERNEL\nold.skprx\n", File.ReadAllText(Path.Combine(LegacyFolder, "config.txt")));
        Assert.Equal("mine", File.ReadAllText(Path.Combine(Folder, "notes.txt")));
    }
}
