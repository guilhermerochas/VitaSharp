using System.Reflection;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Loader;
using VitaSharp.Core.Util;
using Xunit;

namespace VitaSharp.Tests;

/// <summary>
/// Who answers SceNpMessage (FW 3.74): np_message.suprx is the console's local message store (an embedded SQLite
/// messages.db on the mounts 102/201), loaded by sceSysmoduleLoadModule(0x26). With the firmware installed the program
/// takes the module, as the console does; without it, or when the HLE modules option asks for it, the HLE stand-in
/// (Np.cs) answers as before. The F8 "sysmodule:" line says which one and why.
/// </summary>
[Collection("guest")]
public sealed class NpMessageSysmoduleTests : IDisposable
{
    private const uint NpMessageSysmodule = 0x26;
    private const int SysmoduleFatal = unchecked((int)0x805A10FF);
    private const string ModulePath = "vs0:sys/external/np_message.suprx";

    private readonly HleHarness _harness;

    public NpMessageSysmoduleTests(GuestMemoryFixture fixture) => _harness = new HleHarness(fixture, "npmsg");

    public void Dispose() => _harness.Dispose();

    private SystemMisc Sysmodule => _harness.Module<SystemMisc>();

    private string External()
    {
        string folder = Path.Combine(_harness.Root, "vs0", "sys", "external");
        Directory.CreateDirectory(folder);
        return folder;
    }

    /// <summary>A file at the module's place that is not a module: loading it fails, so the result tells whether the
    /// sysmodule tried the firmware's np_message.</summary>
    private void PutUnloadableModule() => File.WriteAllBytes(Path.Combine(External(), "np_message.suprx"), [0x4E, 0x4F, 0x54, 0x41, 0x4D, 0x4F, 0x44]);

    private int LoadNpMessage()
    {
        int result = 0;
        _harness.OnGuest(_ => result = HleHarness.Call(Sysmodule, "sceSysmoduleLoadModule", NpMessageSysmodule));
        return result;
    }

    [Fact]
    public void WithTheModuleInstalledTheLoadTakesIt()
    {
        PutUnloadableModule();
        Assert.Equal(SysmoduleFatal, LoadNpMessage()); // it tried the firmware's module (the HLE would have answered 0)
        Assert.Equal([$"sysmodule: np_message: firmware module {ModulePath} failed to load"], Sysmodule.SysmoduleRouteLines());
    }

    [Fact]
    public void WithoutTheFirmwareTheHleAnswers()
    {
        Assert.Equal(0, LoadNpMessage());
        NpSocial np = _harness.Module<NpSocial>();
        Assert.Equal(0, HleHarness.Call(np, "sceNpMessageInit"));
        Assert.True(np.MessageInited);
        Assert.Equal(0, HleHarness.Call(np, "sceNpMessageTerm"));
        Assert.Equal(["sysmodule: np_message: HLE (no module installed)"], Sysmodule.SysmoduleRouteLines());
    }

    [Fact]
    public void TheHleModulesOptionKeepsTheHle()
    {
        PutUnloadableModule();
        typeof(SystemMisc).GetField("_hleModules", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(Sysmodule, new HashSet<string>(["np_message"], StringComparer.OrdinalIgnoreCase));
        Assert.Equal(0, LoadNpMessage());
        Assert.Equal(["sysmodule: np_message: HLE (HLE modules option)"], Sysmodule.SysmoduleRouteLines());
    }

    /// <summary>
    /// The firmware's own Init (FUN_81000068 of np_message 3.74): outside development mode it reads the process's
    /// NP_COMMUNICATION_ID (sceAppMgrAppParamGetString 7) and, without one, refuses with 0x80551E08. The HLE stand-in
    /// answered 0 to any program.
    /// </summary>
    [NpMessageFirmwareFact]
    public void TheFirmwareModuleRefusesAProgramWithoutCommunicationId()
    {
        File.Copy(NpMessageFirmware.ModulePath!, Path.Combine(External(), "np_message.suprx"));
        Assert.Equal(0, LoadNpMessage());
        LoadedModule module = Assert.Single(_harness.Emu.Kernel.Modules.Values, m => m.Path == ModulePath);
        Assert.Equal([$"sysmodule: np_message: firmware module {ModulePath} (LLE)"], Sysmodule.SysmoduleRouteLines());

        Assert.True(_harness.Emu.Linker.TryGetFunctionExport(NpMessageFirmware.LibraryNid, NpMessageFirmware.InitNid, out uint init));
        Assert.Contains(module.Segments.Values, segment => init >= segment.Address && init < segment.Address + segment.Size);
        int result = 0;
        _harness.OnGuest(thread => result = (int)thread.CallGuest(init, 1));
        Assert.Equal(unchecked((int)0x80551E08), result);
    }

    /// <summary>The other NP sysmodules keep their rule with the real firmware: the HLE knows their libraries.</summary>
    [NpMessageFirmwareFact]
    public void TheOtherNpSysmodulesStayOnTheHle()
    {
        string source = Path.GetDirectoryName(NpMessageFirmware.ModulePath)!;
        foreach (string file in new[] { "np_basic", "np_common", "np_manager", "np_trophy" })
        {
            File.Copy(Path.Combine(source, file + ".suprx"), Path.Combine(External(), file + ".suprx"));
        }

        Assert.Empty(Sysmodule.PublicSysmoduleModules(0x12));
        Assert.Empty(Sysmodule.PublicSysmoduleModules(0x15));
        Assert.Empty(Sysmodule.PublicSysmoduleModules(0x25));
    }
}

/// <summary>The firmware's np_message.suprx, next to libSceJson.suprx (<see cref="JsonFirmware"/>), or null.</summary>
internal static class NpMessageFirmware
{
    /// <summary>SceNpMessage's library NID and sceNpMessageInit's (np_message 3.74 exports).</summary>
    public const uint LibraryNid = 0x8134120B, InitNid = 0x258DA4AC;

    private static readonly Lazy<string?> s_path = new(() =>
        JsonFirmware.ModulePath is { } json && Path.Combine(Path.GetDirectoryName(json)!, "np_message.suprx") is var p && File.Exists(p) ? p : null);

    public static string? ModulePath => s_path.Value;
}

public sealed class NpMessageFirmwareFactAttribute : FactAttribute
{
    public NpMessageFirmwareFactAttribute()
    {
        if (NpMessageFirmware.ModulePath == null)
        {
            Skip = $"np_message.suprx not found (set {EnvVars.FirmwareDir} to a Vita3K data folder or vs0, or {EnvVars.FirmwarePup})";
        }
    }
}
