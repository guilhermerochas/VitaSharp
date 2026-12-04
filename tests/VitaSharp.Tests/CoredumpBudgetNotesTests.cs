using System.Text;
using VitaSharp.Core.Capture;
using VitaSharp.Core.Hle;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Loader;
using VitaSharp.Core.Loader.Self;
using VitaSharp.Core.Memory;
using Xunit;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// The notes only a system program's .psp2dmp has (SceCoredump 3.74, 0x81010058, 0x81010194 and 0x8100999c) and the data
/// behind them: processmgr's budgets with their physical partitions, and the application manager's two functions in the
/// system root. Before, the budgets had no partitions and the functions answered 0 without writing anything.
/// </summary>
[Collection("guest")]
public sealed class CoredumpBudgetNotesTests(GuestMemoryFixture fixture) : IDisposable
{
    private const uint Main = 0x0C20D060, Contiguous = 0x0C80D060, Dialog = 0x0CA0D060, Cdram = 0x09408060;

    private readonly HleHarness _harness = new(fixture, "coredumpbudget");

    public void Dispose() => _harness.Dispose();

    private void MakeSystemProgram() => _harness.Emu.Access = ProgramAccess.Of(0, fromSystemSoftware: true, retailApplication: false);

    private void Allocate(uint type, uint size) =>
        _harness.OnGuest(_ => Assert.True(Call(_harness.Module<SysMem>(), "sceKernelAllocMemBlock", "budget", type, size, 0u) > 0));

    private List<(string Name, uint Type, byte[] Descriptor)> Notes()
    {
        VshBridge bridge = _harness.Module<VshBridge>();
        string folder = Path.Combine(_harness.Root, "cores-budget");
        if (Directory.Exists(folder))
        {
            Directory.Delete(folder, true);
        }

        bridge.CoredumpDirectory = folder;
        uint request = _harness.Alloc(0x40);
        GuestMemory.W32(request, 0x34);
        Assert.Equal(0, Call(bridge, "ksceCoredump_A7D214A7", 0, 0u, _harness.Alloc(0x10), request));
        bridge.WaitForCoredumps();
        return VshBridge.ReadCoreNotes(File.ReadAllBytes(Assert.Single(Directory.GetFiles(folder, "psp2core-*.psp2dmp"))));
    }

    /// <summary>The note's bytes after its version word, 6 in all three.</summary>
    private static byte[] Body(List<(string Name, uint Type, byte[] Descriptor)> notes, string name, uint type)
    {
        (string Name, uint Type, byte[] Descriptor) note = Assert.Single(notes, n => n.Type == type);
        Assert.Equal(name, note.Name);
        Assert.Equal(6u, BitConverter.ToUInt32(note.Descriptor));
        return note.Descriptor[4..];
    }

    private static byte[] Text(string text, int size)
    {
        byte[] bytes = new byte[size];
        Encoding.ASCII.GetBytes(text).CopyTo(bytes, 0);
        return bytes;
    }

    private static byte[] Words(params int[] words) => words.SelectMany(BitConverter.GetBytes).ToArray();

    private int Partition(string name) => _harness.Emu.Vita.Objects.FindByName<KernelData>(name)!.Uid;

    /// <summary>A partition of one chunk as the note has it.</summary>
    private byte[] PartitionRecord(string name, int flags, int address, int size, int inUse) =>
    [
        .. Words(0, Partition(name)), .. Text(name, 0x20), .. Words(flags, 1, 0, address, size, size, inUse, 0),
        .. new byte[0x210 - 0x48],
    ];

    [Fact]
    public void BudgetInfo()
    {
        MakeSystemProgram();
        Allocate(Main, 0x4000);
        Allocate(Contiguous, 0x100000);
        Allocate(Cdram, 0x40000);
        byte[] body = Body(Notes(), "BUDGET_INFO", 0x101F);
        int kernelSize = (int)(GuestMemory.KernelEnd - GuestMemory.KernelStart);
        int kernelAddress = BitConverter.ToInt32(body, 4 + 0x2C + 0x34); // where the kernel's pool put it
        byte[] expected =
        [
            .. Words(3),
            .. Words(0, 0x10059), .. Text("SceProcessmgrKernelBudget", 0x20), .. Words(1),
            .. PartitionRecord("ScePhyMemPartKD", 0x10000, kernelAddress, kernelSize, 0),
            .. Words(0, 0x1005B), .. Text("SceProcessmgrShellBudget", 0x20), .. Words(2),
            .. PartitionRecord("ScePhyMemPartShell", 0x10002, 0x4CE00000, 0x3200000, 0x104000),
            .. PartitionRecord("ScePhyMemPartShellCdram", 0x30002, 0x27000000, 0x1000000, 0x40000),
            .. Words(0, 0x1005D), .. Text("SceProcessmgrFullGameBudget", 0x20), .. Words(4),
            .. PartitionRecord("ScePhyMemPartGame", 0x10004, 0x50000000, 0x10000000, 0),
            .. PartitionRecord("ScePhyMemPartGameCDialog", 0x10064, 0x4C500000, 0x900000, 0),
            .. PartitionRecord("ScePhyMemPartPhyCont", 0x10005, 0x4A300000, 0x1A00000, 0),
            .. PartitionRecord("ScePhyMemPartGameCdram", 0x30004, 0x20000000, 0x7000000, 0),
            .. new byte[0x420],
        ];
        Assert.Equal(expected, body);
    }

    [Fact]
    public void AppListInfo()
    {
        MakeSystemProgram();
        _harness.Emu.LaunchFlags = 0x7F0000;
        System.Reflection.PropertyInfo main = typeof(Core.Emulator).GetProperty(nameof(Core.Emulator.MainModule))!;
        main.SetValue(_harness.Emu, new LoadedModule { Name = "synthetic", Path = "vs0:synthetic.self" });
        try
        {
            int id = _harness.Emu.AppId;
            byte[] expected =
            [
                .. Words(1),
                .. Words(0, id, id, _harness.Emu.Pid, 0), .. Text(_harness.Emu.AppName, 0x20), .. Words(-1, 0x170000, 1, 0, 0, 18),
                .. Text("vs0:synthetic.self", 20), .. new byte[0xE4],
            ];
            Assert.Equal(expected, Body(Notes(), "APP_LIST_INFO", 0x1020));
        }
        finally
        {
            main.SetValue(_harness.Emu, null);
        }
    }

    /// <summary>An application in front has the sound, the picture, the sensors and the touch panels; the shell alone has the
    /// BGM, the sensors and reads the touch panels.</summary>
    [Fact]
    public void DeviceInfo()
    {
        MakeSystemProgram();
        int pid = _harness.Emu.Pid;
        int id = _harness.Emu.AppId;
        _harness.Emu.Vita.SetForeground(_harness.Emu);
        byte[] front =
        [
            .. Words(0, -1, pid, pid, -1, -1, pid, pid, -1, -1, id, pid, -1, -1, id),
            .. Words(1, pid), .. Words(1, pid), .. new byte[0x78],
        ];
        Assert.Equal(front, Body(Notes(), "DEVICE_INFO", 0x1021));

        _harness.Emu.IsShell = true;
        byte[] shell =
        [
            .. Words(0, -1, -1, pid, -1, -1, -1, pid, -1, pid, -1, -1, pid, -1, -1),
            .. Words(0), .. Words(1, pid), .. new byte[0x78],
        ];
        Assert.Equal(shell, Body(Notes(), "DEVICE_INFO", 0x1021));
    }

    /// <summary>The application that talks has the voice ports and the microphone, also while it is suspended for its
    /// dump; the system's chat is the process that declared itself.</summary>
    [Fact]
    public void DeviceInfoHasTheChat()
    {
        MakeSystemProgram();
        int pid = _harness.Emu.Pid;
        _harness.Emu.Vita.SetForeground(_harness.Emu);
        Assert.Equal(0, Call(_harness.Module<AppMgr>(), "sceAppMgrDeclareSystemChatApp"));
        int port = Call(_harness.Module<Audio>(), "sceAudioInOpenPort", 0, 256, 16000, 0);
        Assert.True(port > 0);
        byte[] body = Body(Notes(), "DEVICE_INFO", 0x1021);
        Assert.Equal((pid, pid, pid), (BitConverter.ToInt32(body, 0x10), BitConverter.ToInt32(body, 0x14), BitConverter.ToInt32(body, 0x40)));
        Assert.Contains($"audio: voice ports and microphone: pid 0x{pid:X}, system's chat pid 0x{pid:X}", CaptureContext.Describe(_harness.Emu, "stop of the recording"));
        Assert.Equal(0, Call(_harness.Module<Audio>(), "sceAudioInReleasePort", port));
        body = Body(Notes(), "DEVICE_INFO", 0x1021);
        Assert.Equal((-1, -1, pid), (BitConverter.ToInt32(body, 0x10), BitConverter.ToInt32(body, 0x14), BitConverter.ToInt32(body, 0x40)));
    }

    [Fact]
    public void AnApplicationsDumpHasNoneOfThem() => Assert.DoesNotContain(Notes(), n => n.Type is 0x101F or 0x1020 or 0x1021);

    /// <summary>They follow EXTNL_PROC_INFO; without the application manager's function the list is empty and has no note.</summary>
    [Fact]
    public void OrderAndEmptyList()
    {
        MakeSystemProgram();
        uint[] types = Notes().Select(n => n.Type).ToArray();
        int first = Array.IndexOf(types, 0x101Eu);
        Assert.Equal([0x101Eu, 0x101Fu, 0x1020u, 0x1021u, 0x102Fu, 0x102Au], types[first..(first + 6)]);

        Invoke(_harness.Emu.KernelHost.Hle.Modules.OfType<SysmemKernel>().Single(), "SetSysrootWord", 0x3ECu, 0u);
        Assert.DoesNotContain(Notes(), n => n.Type == 0x1020);
    }

    [Fact]
    public unsafe void TheSystemRootAnswersForTheApplicationManager()
    {
        uint Ask(GuestThread thread, uint nid, uint first, uint second)
        {
            thread.Core.State->R[0] = first;
            thread.Core.State->R[1] = second;
            _harness.Emu.Hle.ImplOf(nid)!(thread.Hle);
            return thread.Core.State->R[0];
        }

        uint data = _harness.Alloc(0x144);
        _harness.OnGuest(thread =>
        {
            Assert.Equal(0u, Ask(thread, 0x6D111FA7, (uint)_harness.Emu.AppId, data));
            Assert.Equal((uint)_harness.Emu.Pid, GuestMemory.R32(data + 8));
            Assert.Equal(0x80020005u, Ask(thread, 0x6D111FA7, (uint)_harness.Emu.AppId, 0));
            Assert.Equal(0x80802012u, Ask(thread, 0x6D111FA7, 0x7FFF0001, data));
            Assert.Equal(0u, Ask(thread, 0x2A03DFA1, data, 0));
            Assert.Equal(((uint)_harness.Emu.AppId, 0xFFFFFFFFu), (GuestMemory.R32(data), GuestMemory.R32(data + 4)));
            Assert.Equal(0x80020005u, Ask(thread, 0x2A03DFA1, 0, 0));
        });
    }

    /// <summary>The other readers of the budgets: the list, one budget's sizes and the partitions.</summary>
    [Fact]
    public void ProcessmgrAnswersWithTheBudgets()
    {
        Allocate(Dialog, 0x2000);
        ProcessmgrKernel processmgr = _harness.Module<ProcessmgrKernel>();
        uint infos = _harness.Alloc(0x480 * 3);
        uint count = _harness.Alloc(4);
        Assert.Equal(2, Call(processmgr, "NID_23EF9D8E", 5u, infos, 0x480u * 2, count));
        Assert.Equal(2u, GuestMemory.R32(count));
        Assert.Equal((0x10059u, 0x1005Bu), (GuestMemory.R32(infos + 4), GuestMemory.R32(infos + 0x480 + 4)));

        GuestMemory.W32(infos, 0x480);
        Assert.Equal(0, Call(processmgr, "NID_CF9EC344", 0x1005D, 5u, infos));
        Assert.Equal(0x2000u, GuestMemory.R32(infos + 0x2C + 0xD0 + 0x20 + 0x14)); // the common dialog partition's use
        Assert.Equal((1u, (uint)_harness.Emu.Pid), (GuestMemory.R32(infos + 0x43C), GuestMemory.R32(infos + 0x440)));
        Assert.Equal(unchecked((int)0x80029006), Call(processmgr, "NID_CF9EC344", 0x7FFF0001, 5u, infos));

        GuestMemory.W32(infos, 0x88);
        Assert.Equal(0, Call(processmgr, "NID_46221964", 0x1005D, infos));
        Assert.Equal((4u, 0x50000000u, 0x10000000u), (GuestMemory.R32(infos + 4), GuestMemory.R32(infos + 8), GuestMemory.R32(infos + 0xC)));
        Assert.Equal((0x20000000u, 0x7000000u), (GuestMemory.R32(infos + 0x58), GuestMemory.R32(infos + 0x5C)));
        Assert.Equal(0x4A300000u, GuestMemory.R32(infos + 0x28));
        Assert.NotEqual(0u, (uint)Invoke(processmgr, "NID_923AF3CC", 7u)!);
    }

    [Fact]
    public void TheCaptureSaysWhatAProcessTakesOfItsBudget()
    {
        Allocate(Main, 0x4000);
        Allocate(Cdram, 0x40000);
        Assert.Contains($"process memory: pid 0x{_harness.Emu.Pid:X}: main 16 KB, common dialog 0 KB, contiguous 0 KB, CDRAM 256 KB",
            CaptureContext.Describe(_harness.Emu, "stop of the recording"));
    }
}
