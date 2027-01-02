using VitaSharp.Core.Hle;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Loader;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;
using Xunit;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// The plugin framework libraries the emulator offers with the option "Enable Kernel Plugins" on
/// (<see cref="PluginFramework"/>): module information by name, a module's exports and segment offsets, data
/// injections and their release, the framework's error codes; with the option off every call does nothing. The module
/// looked at is a synthetic kernel module.
/// </summary>
[Collection("guest")]
public sealed class PluginFrameworkTests(GuestMemoryFixture fixture) : IDisposable
{
    private const int ErrorSystem = unchecked((int)0x90010000), ErrorNotFound = unchecked((int)0x90010002),
        ErrorInvalidArgs = unchecked((int)0x90010003), ErrorPatchExists = unchecked((int)0x90010005);

    private const uint ProbeLibNid = 0x0BADF00D, ProbeFunctionNid = 0x13572468;

    private HleHarness? _harness;

    public void Dispose() => _harness?.Dispose();

    private HleHarness Harness(bool enabled)
    {
        _harness = new HleHarness(fixture, "kplugfw", enabled);
        return _harness;
    }

    private static LoadedModule LoadProbe(HleHarness harness, out int function)
    {
        var builder = new SceModuleBuilder("ProbeModule");
        function = builder.ReturnConstant(7);
        byte[] elf = builder.Export("ProbeLib", ProbeLibNid, 0x0001, (ProbeFunctionNid, function)).Build();
        string dir = Path.Combine(harness.Root, "ur0", "tai");
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, "probe.skprx"), elf);
        return harness.Emu.LoadModule("ur0:tai/probe.skprx", kernel: true);
    }

    private static uint Info(HleHarness harness, uint size)
    {
        uint info = harness.Alloc(0x40);
        GuestMemory.Fill(info, 0xEE, 0x40);
        GuestMemory.W32(info, size);
        return info;
    }

    /// <summary>The NIDs the framework offers come from the compile-time HLE table; they are exactly the NIDs of its
    /// [Hle] declarations, as the reflection over its methods that built the set before gave.</summary>
    [Fact]
    public void OfferedNidsAreTheNidsOfTheHleDeclarations()
    {
        var declared = new HashSet<uint>();
        foreach (System.Reflection.MethodInfo method in typeof(PluginFramework).GetMethods(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic))
        {
            foreach (HleAttribute attribute in method.GetCustomAttributes(typeof(HleAttribute), false).Cast<HleAttribute>())
            {
                declared.Add(attribute.Nid);
            }
        }

        Assert.Equal(34, declared.Count);
        Assert.True(declared.SetEquals(PluginFramework.OfferedNids), $"declared {declared.Count}, offered {PluginFramework.OfferedNids.Count}");
        HleHarness harness = Harness(false);
        PluginFramework framework = harness.Module<PluginFramework>();
        foreach (uint nid in declared)
        {
            Assert.True(framework.Provides(nid), $"0x{nid:X8}");
        }

        Assert.False(framework.Provides(ProbeFunctionNid));
    }

    [Fact]
    public void ModuleInformationByName()
    {
        HleHarness harness = Harness(true);
        PluginFramework framework = harness.Module<PluginFramework>();
        LoadedModule probe = LoadProbe(harness, out _);
        uint info = Info(harness, 0x38);
        Assert.Equal(0, Call(framework, "GetModuleInfoForKernel", KernelSpace.KernelPid, harness.Str("ProbeModule"), info));
        Assert.Equal((uint)probe.Uid, GuestMemory.R32(info + 4));
        Assert.Equal(probe.ModuleNid, GuestMemory.R32(info + 8));
        Assert.Equal("ProbeModule", GuestMemory.ReadCString(info + 0xC));
        Assert.Equal(probe.ExportsStart, GuestMemory.R32(info + 0x28));
        Assert.Equal(probe.ExportsEnd, GuestMemory.R32(info + 0x2C));
        Assert.Equal(probe.ImportsStart, GuestMemory.R32(info + 0x30));
        Assert.Equal(probe.ImportsEnd, GuestMemory.R32(info + 0x34));

        // by name and module NID; a wrong NID, an unknown name and a short record are refused
        uint byNid = Info(harness, 0x38);
        Assert.Equal(0, Call(framework, "ModuleGetByNameNid", KernelSpace.KernelPid, harness.Str("ProbeModule"), probe.ModuleNid, byNid));
        Assert.Equal((uint)probe.Uid, GuestMemory.R32(byNid + 4));
        Assert.Equal(ErrorNotFound, Call(framework, "ModuleGetByNameNid", KernelSpace.KernelPid, harness.Str("ProbeModule"), ~probe.ModuleNid, byNid));
        Assert.Equal(ErrorNotFound, Call(framework, "GetModuleInfoForKernel", KernelSpace.KernelPid, harness.Str("NoSuchModule"), info));
        Assert.Equal(ErrorSystem, Call(framework, "GetModuleInfoForKernel", KernelSpace.KernelPid, harness.Str("ProbeModule"), Info(harness, 0x34)));

        // no name: the oldest module of the process (the probe is the kernel's only module here)
        uint oldest = Info(harness, 0x38);
        Assert.Equal(0, Call(framework, "GetModuleInfoForKernel", KernelSpace.KernelPid, 0u, oldest));
        Assert.Equal((uint)probe.Uid, GuestMemory.R32(oldest + 4));
    }

    private static LoadedModule LoadUser(HleHarness harness, string file, string name, uint moduleNid)
    {
        SceModuleBuilder builder = new SceModuleBuilder(name).ModuleNid(moduleNid);
        builder.ReturnConstant(0);
        string dir = Path.Combine(harness.Root, "ur0", "data");
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, file), builder.Build());
        return harness.Emu.LoadModule($"ur0:data/{file}");
    }

    /// <summary>
    /// The search walks the module manager's list from its end: the module manager links each module it loads at the
    /// head of the process's list (FW 3.74 SceKernelModulemgr), so the oldest match is found first. No name and any NID
    /// (the framework's "main module" name) is the main module, the process's first; a name two modules share is the older one. Before, the
    /// search went newest first and a plugin asking for the main module got the newest plugin (the test game's
    /// testumod hooked its own imports instead of the program's).
    /// </summary>
    [Fact]
    public void TheSearchFindsTheOldestModuleFirstSoNoNameIsTheMainModule()
    {
        HleHarness harness = Harness(true);
        PluginFramework framework = harness.Module<PluginFramework>();
        LoadedModule main = LoadUser(harness, "main.suprx", "MainProgram", 0x11111111);
        LoadedModule firstTwin = LoadUser(harness, "twin1.suprx", "TwinPlugin", 0x22222222);
        LoadedModule secondTwin = LoadUser(harness, "twin2.suprx", "TwinPlugin", 0x33333333);
        LoadedModule newest = LoadUser(harness, "newest.suprx", "NewestPlugin", 0x44444444);
        Assert.True(main.Uid < newest.Uid);

        uint info = Info(harness, 0x38);
        Assert.Equal(0, Call(framework, "GetModuleInfoForUser", 0u, info));
        Assert.Equal((uint)main.Uid, GuestMemory.R32(info + 4));
        Assert.Equal("MainProgram", GuestMemory.ReadCString(info + 0xC, 27));

        uint twin = Info(harness, 0x38);
        Assert.Equal(0, Call(framework, "GetModuleInfoForUser", harness.Str("TwinPlugin"), twin));
        Assert.Equal((uint)firstTwin.Uid, GuestMemory.R32(twin + 4));

        // a name and a module NID: the twin with that NID, whatever its age
        uint byNid = Info(harness, 0x38);
        Assert.Equal(0, Call(framework, "ModuleGetByNameNid", harness.Emu.Pid, harness.Str("TwinPlugin"), 0x33333333u, byNid));
        Assert.Equal((uint)secondTwin.Uid, GuestMemory.R32(byNid + 4));

        // no name and a module NID: that module
        uint onlyNid = Info(harness, 0x38);
        Assert.Equal(0, Call(framework, "ModuleGetByNameNid", harness.Emu.Pid, 0u, 0x44444444u, onlyNid));
        Assert.Equal((uint)newest.Uid, GuestMemory.R32(onlyNid + 4));

        // the kernel call on the process without a name: the main module too
        uint kernelCall = Info(harness, 0x38);
        Assert.Equal(0, Call(framework, "ModuleGetByNameNid", harness.Emu.Pid, 0u, 0xFFFFFFFFu, kernelCall));
        Assert.Equal((uint)main.Uid, GuestMemory.R32(kernelCall + 4));

        // a hook without a module name names the main module it searched in the log and the recordings (F8)
        uint args = harness.Alloc(0x14);
        GuestMemory.W32(args, 0x14);
        GuestMemory.W32(args + 4, 0);
        GuestMemory.W32(args + 8, 0x0BADF00Du);
        GuestMemory.W32(args + 0xC, 0x13572468u);
        GuestMemory.W32(args + 0x10, 0x81000001u);
        Assert.Equal(ErrorNotFound, Call(framework, "HookFunctionImportForUser", harness.Word(0), args));
        Assert.Contains(PluginFramework.HookContextLines(harness.Emu),
            l => l.Contains("(import of the main module MainProgram)", StringComparison.Ordinal) && l.Contains("refused", StringComparison.Ordinal));
    }

    [Fact]
    public void ExportsAndSegmentOffsets()
    {
        HleHarness harness = Harness(true);
        PluginFramework framework = harness.Module<PluginFramework>();
        LoadedModule probe = LoadProbe(harness, out int function);
        uint codeBase = probe.Segments[0].Address;
        uint result = harness.Word(0);
        Assert.Equal(0, Call(framework, "ModuleGetExportFunc", KernelSpace.KernelPid, harness.Str("ProbeModule"), ProbeLibNid, ProbeFunctionNid, result));
        Assert.Equal(SceModuleBuilder.FunctionAddress(codeBase, function), GuestMemory.R32(result));
        Assert.Equal(0, Call(framework, "ModuleGetExportFunc", KernelSpace.KernelPid, harness.Str("ProbeModule"), 0xFFFFFFFFu, ProbeFunctionNid, result));
        Assert.Equal(ErrorNotFound, Call(framework, "ModuleGetExportFunc", KernelSpace.KernelPid, harness.Str("ProbeModule"), ProbeLibNid, 0x1u, result));

        Assert.Equal(0, Call(framework, "ModuleGetOffset", KernelSpace.KernelPid, probe.Uid, 0, 0x10u, result));
        Assert.Equal(codeBase + 0x10, GuestMemory.R32(result));
        Assert.Equal(ErrorInvalidArgs, Call(framework, "ModuleGetOffset", KernelSpace.KernelPid, probe.Uid, 4, 0u, result));
        Assert.Equal(ErrorInvalidArgs, Call(framework, "ModuleGetOffset", KernelSpace.KernelPid, probe.Uid, 0, probe.Segments[0].Size + 1, result));
    }

    [Fact]
    public void InjectionsReplaceTheBytesUntilReleased()
    {
        HleHarness harness = Harness(true);
        PluginFramework framework = harness.Module<PluginFramework>();
        LoadedModule probe = LoadProbe(harness, out int function);
        uint target = SceModuleBuilder.FunctionAddress(probe.Segments[0].Address, function);
        uint original = GuestMemory.R32(target & ~1u);
        uint data = harness.Word(0x47702009); // movs r0, #9; bx lr
        harness.OnGuest(t =>
        {
            Assert.Equal(7u, t.CallGuest(target));
            int uid = Call(framework, "InjectDataForKernel", KernelSpace.KernelPid, probe.Uid, 0, (target & ~1u) - probe.Segments[0].Address, data, 4u);
            Assert.True(uid > 0, $"inject returned 0x{uid:X8}");
            Assert.Equal(9u, t.CallGuest(target));
            Assert.Equal(ErrorPatchExists, Call(framework, "InjectAbsForKernel", KernelSpace.KernelPid, (target & ~1u) + 2, data, 4u));
            Assert.Equal(0, Call(framework, "InjectReleaseForKernel", uid));
            Assert.Equal(original, GuestMemory.R32(target & ~1u));
            Assert.Equal(7u, t.CallGuest(target));
            Assert.Equal(ErrorSystem, Call(framework, "InjectReleaseForKernel", uid));
        });
    }

    [Fact]
    public void WithTheOptionOffNothingHappens()
    {
        HleHarness harness = Harness(false);
        PluginFramework framework = harness.Module<PluginFramework>();
        LoadProbe(harness, out _);
        uint info = Info(harness, 0x38);
        Assert.Equal(0, Call(framework, "GetModuleInfoForKernel", KernelSpace.KernelPid, harness.Str("ProbeModule"), info));
        Assert.Equal(0xEEEEEEEEu, GuestMemory.R32(info + 4));
    }

    [Fact]
    public void TheLoaderStartsPluginsThatImportTheFrameworkAndSkipsAModuleThatExportsIt()
    {
        HleHarness harness = Harness(true);
        string dir = Path.Combine(harness.Root, "ur0", "tai");
        Directory.CreateDirectory(dir);
        // a plugin importing a framework function (module information) starts
        SceModuleBuilder user = new SceModuleBuilder("FrameworkUser").Import("PluginLib", 0x12345678, 0x6E931197u).Start(0);
        user.CallImport(0, 0);
        File.WriteAllBytes(Path.Combine(dir, "user.skprx"), user.Build());
        // a module that exports the framework's functions is the user's copy of the framework: not loaded
        var provider = new SceModuleBuilder("FrameworkCopy");
        int fn = provider.ReturnConstant(0);
        File.WriteAllBytes(Path.Combine(dir, "copy.skprx"), provider.Export("PluginLib", 0x12345678, 0x0001, (0x6E931197u, fn)).Start(0).Build());
        File.WriteAllText(Path.Combine(dir, "config.txt"), "*KERNEL\nur0:tai/copy.skprx\nur0:tai/user.skprx\n");
        List<string> results = harness.Emu.LoadPluginsIfEnabled();
        Assert.Equal(["ur0:tai/copy.skprx: not loaded (the emulator provides its libraries)", "ur0:tai/user.skprx: loaded and started (plugin)"], PluginLabels.Anon(results));
        Assert.DoesNotContain(HleHarness.KernelModules(harness.Emu).Values, m => m.Name == "FrameworkCopy");
    }

    private sealed class CollectingSink : ILogSink
    {
        public readonly List<string> Messages = [];

        public void Write(LogLevel level, string thread, string message)
        {
            lock (Messages)
            {
                Messages.Add(message);
            }
        }
    }

    /// <summary>
    /// The user call's record is the framework's module information (size 0x38: size, module id, module NID, name[27],
    /// exports start/end, imports start/end; the module NID is the kernel module object's +0x30, which the module
    /// manager takes from the file's SceModuleInfo+0x34) and the module NID is the file's, whatever it is: an
    /// extension that accepts only some NIDs of a system library (the FIFA Street 2 port's shader-compiler extension
    /// said "module NID is not as expected", 01/01/2027) gets from the emulator the NID of the file it loaded, as on the
    /// console. The log says the NID handed out, once per module, so the next log shows it without the file.
    /// </summary>
    [Fact]
    public void TheUserRecordHasTheFilesModuleNidAndTheLogSaysIt()
    {
        HleHarness harness = Harness(true);
        PluginFramework framework = harness.Module<PluginFramework>();
        LoadedModule compiler = LoadUser(harness, "compiler.suprx", "SceShaccCg", 0xEE15880D);
        LoadedModule other = LoadUser(harness, "other.suprx", "OtherLib", 0x6C3C7547);
        var sink = new CollectingSink();
        ILogSink? saved = Log.Sink;
        Log.Sink = sink;
        try
        {
            uint info = Info(harness, 0x38);
            Assert.Equal(0, Call(framework, "GetModuleInfoForUser", harness.Str("SceShaccCg"), info));
            Assert.Equal(0x38u, GuestMemory.R32(info));
            Assert.Equal((uint)compiler.Uid, GuestMemory.R32(info + 4));
            Assert.Equal(0xEE15880Du, GuestMemory.R32(info + 8));
            Assert.Equal("SceShaccCg", GuestMemory.ReadCString(info + 0xC, 27));
            Assert.Equal(compiler.ExportsStart, GuestMemory.R32(info + 0x28));
            Assert.Equal(compiler.ExportsEnd, GuestMemory.R32(info + 0x2C));
            Assert.Equal(compiler.ImportsStart, GuestMemory.R32(info + 0x30));
            Assert.Equal(compiler.ImportsEnd, GuestMemory.R32(info + 0x34));
            Assert.Equal(0xEEEEEEEEu, GuestMemory.R32(info + 0x38)); // nothing past the record

            uint again = Info(harness, 0x38);
            Assert.Equal(0, Call(framework, "GetModuleInfoForUser", harness.Str("SceShaccCg"), again));
            uint second = Info(harness, 0x38);
            Assert.Equal(0, Call(framework, "GetModuleInfoForUser", harness.Str("OtherLib"), second));
            Assert.Equal(0x6C3C7547u, GuestMemory.R32(second + 8));
            Assert.Equal((uint)other.Uid, GuestMemory.R32(second + 4));
        }
        finally
        {
            Log.Sink = saved;
        }

        List<string> lines;
        lock (sink.Messages)
        {
            lines = sink.Messages.Where(m => m.StartsWith("Module information asked for", StringComparison.Ordinal)).ToList();
        }

        Assert.Equal(2, lines.Count); // once per module
        Assert.Contains(lines, l => l.Contains("'SceShaccCg'", StringComparison.Ordinal) && l.Contains("module NID 0xEE15880D", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.Contains("'OtherLib'", StringComparison.Ordinal) && l.Contains("module NID 0x6C3C7547", StringComparison.Ordinal));
    }
}
