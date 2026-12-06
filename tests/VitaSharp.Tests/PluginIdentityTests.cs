using System.Text.RegularExpressions;
using VitaSharp.Core;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>
/// A user's plugin is named in logs and captures by its place in load order and a short hash of its file ("plugin 1
/// (kernel, a1b2c3d4)"), never by the module's own name: the load results, the log lines (and the name of the thread that
/// runs module_start) and the F8 capture's plugin lines carry no module name. A module that is not a plugin keeps its name.
/// Synthetic kernel modules.
/// </summary>
[Collection("guest")]
public sealed class PluginIdentityTests(GuestMemoryFixture fx) : IDisposable
{
    private const string SecretName = "SecretPluginModuleName";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "vitasharp-pluginidentity-" + Guid.NewGuid().ToString("N"));
    private readonly List<string> _log = [];
    private readonly ILogSink? _savedSink = Log.Sink;

    private sealed class Sink(List<string> lines) : ILogSink
    {
        public void Write(LogLevel level, string thread, string message)
        {
            lock (lines)
            {
                lines.Add(thread + "\t" + message);
            }
        }
    }

    public void Dispose()
    {
        Log.Sink = _savedSink;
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

    private Emulator NewEmulator()
    {
        string fs = Path.Combine(_root, "fs");
        Directory.CreateDirectory(Path.Combine(fs, "ur0", "tai"));
        File.WriteAllBytes(Path.Combine(fs, "ur0", "tai", "one.skprx"), new SceModuleBuilder(SecretName).Start(0).Build());
        File.WriteAllBytes(Path.Combine(fs, "ur0", "tai", "two.skprx"), new SceModuleBuilder(SecretName + "Two").Start(0).Build());
        File.WriteAllText(Path.Combine(fs, "ur0", "tai", "config.txt"), "*KERNEL\nur0:tai/one.skprx\nur0:tai/two.skprx\n");
        Log.Sink = new Sink(_log);
        return new Emulator(new EmulatorOptions { FsRoot = fs, Memory = fx.Memory, EnableJit = false, CpuBackend = "interp", KernelPlugins = true });
    }

    [Fact]
    public void LoadResultsLogsAndCaptureLinesNameAPluginByIndexAndHashOnly()
    {
        using Emulator emu = NewEmulator();
        List<string> results = emu.LoadPlugins();
        Assert.Equal(2, results.Count);
        Assert.Matches(@"^ur0:tai/one\.skprx: loaded and started \(plugin 1 \(kernel, [0-9a-f]{8}\)\)$", results[0]);
        Assert.Matches(@"^ur0:tai/two\.skprx: loaded and started \(plugin 2 \(kernel, [0-9a-f]{8}\)\)$", results[1]);

        string[] everything = [.. results, .. _log, .. PluginFramework.HookContextLines(emu)];
        Assert.DoesNotContain(everything, l => l.Contains(SecretName, StringComparison.Ordinal));
        // nor the plugin files' names: the results' keys stay the paths, but no log line and no capture line shows one
        Assert.DoesNotContain(_log.Concat(PluginFramework.HookContextLines(emu)), l => l.Contains("one.skprx", StringComparison.Ordinal) || l.Contains("two.skprx", StringComparison.Ordinal));
        // the capture's copy of the configuration keeps its sections and order, each file line shown as its label
        string[] config = [.. PluginFramework.HookContextLines(emu).Where(l => l.Contains("  | ", StringComparison.Ordinal)).Select(l => l[(l.IndexOf("| ", StringComparison.Ordinal) + 2)..])];
        Assert.Equal(3, config.Length);
        Assert.Equal("*KERNEL", config[0]);
        Assert.Matches(@"^plugin 1 \(kernel, [0-9a-f]{8}\)$", config[1]);
        Assert.Matches(@"^plugin 2 \(kernel, [0-9a-f]{8}\)$", config[2]);
        // the neighbours that stay: the plugin's load and start are still in the log, with the label
        Assert.Contains(_log, l => Regex.IsMatch(l, @"Loaded kernel module plugin 1 \(kernel, [0-9a-f]{8}\) start=0x"));
        Assert.Contains(_log, l => Regex.IsMatch(l, @"kernel plugin 1 \(kernel, [0-9a-f]{8}\): loaded and started \(plugin 1 "));
        // the F8 capture's plugin line: path, kernel, label, hash and size, result
        Assert.Contains(PluginFramework.HookContextLines(emu), l => Regex.IsMatch(l, @"module plugin 1 \(kernel, [0-9a-f]{8}\)\tkernel\tsha256 [0-9a-f]{64}, \d+ bytes\t"));
    }

    [Fact]
    public void AModuleThatIsNotAPluginKeepsItsName()
    {
        using Emulator emu = NewEmulator();
        VitaSharp.Core.Loader.LoadedModule module = emu.LoadModule("ur0:tai/one.skprx", kernel: true);
        Assert.Equal(SecretName, module.DisplayName);
        Assert.Equal("", module.PluginLabel);
    }
}
