using System.Reflection;
using VitaSharp.Core;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Memory;
using Xunit;

namespace VitaSharp.Tests;

/// <summary>
/// sceAppUtilDrmOpen / sceAppUtilDrmClose keep the table SceAppMgr 3.74 keeps per process (SceAppMgr.c, the add-content
/// open and close): one entry per (mount point, content directory). Opening an entry that is open is 0x80010078; closing
/// one that is not open is SceAppMgr's 0x80010002, which apputil.suprx turns into 0x80100604. addcont0: and addcont1:
/// are separate entries (the add-content mount at addcont1: is not tied to them).
/// </summary>
[Collection("guest")]
public sealed class AppUtilDrmTests(GuestMemoryFixture fixture) : IDisposable
{
    private const int AlreadyOpen = unchecked((int)0x80010078);
    private const int NotOpen = unchecked((int)0x80100604);
    private const int BadArgument = unchecked((int)0x80100600);
    private const int AlreadyMounted = unchecked((int)0x80100603);
    private const string ContentName = "VSTESTDLC0000001";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "vitasharp-drm-" + Guid.NewGuid().ToString("N"));
    private Emulator? _emulator;

    private Emulator Emu()
    {
        if (_emulator != null)
        {
            return _emulator;
        }

        Directory.CreateDirectory(_root);
        return _emulator = new Emulator(new EmulatorOptions { FsRoot = _root, Memory = fixture.Memory, EnableJit = false, CpuBackend = "interp" });
    }

    private static int Call(object module, string name, params object?[] args) =>
        Convert.ToInt32(module.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!.Invoke(module, args));

    private uint Alloc(uint size)
    {
        uint address = fixture.Memory.Alloc(size, "drm-tests");
        GuestMemory.Fill(address, 0, size);
        return address;
    }

    public void Dispose()
    {
        _emulator?.Dispose();
        try
        {
            Directory.Delete(_root, true);
        }
        catch (IOException)
        {
        }
    }

    /// <summary>An AppUtil with the installed content <see cref="ContentName"/> under addcont0:, the name and two mount
    /// point strings in guest memory.</summary>
    private (AppUtil Module, uint Name, uint Point0, uint Point1) Setup()
    {
        AppUtil module = Emu().Hle.Modules.OfType<AppUtil>().Single();
        string titleDirectory = Path.Combine(_root, "ux0", "addcont", "VSTEST001");
        Directory.CreateDirectory(Path.Combine(titleDirectory, ContentName));
        Emu().Vfs.Mount("addcont0", titleDirectory);
        uint name = Alloc(20);
        uint point0 = Alloc(16);
        uint point1 = Alloc(16);
        GuestMemory.WriteCString(name, ContentName);
        GuestMemory.WriteCString(point0, "addcont0:");
        GuestMemory.WriteCString(point1, "addcont1:");
        return (module, name, point0, point1);
    }

    [Fact]
    public void ASecondOpenOfTheSameContentIsRefused()
    {
        (AppUtil module, uint name, uint point0, _) = Setup();
        Assert.Equal(0, Call(module, "sceAppUtilDrmOpen", name, 0u));
        Assert.Equal(AlreadyOpen, Call(module, "sceAppUtilDrmOpen", name, 0u));
        // NULL is addcont0:: the same entry
        Assert.Equal(AlreadyOpen, Call(module, "sceAppUtilDrmOpen", name, point0));
    }

    [Fact]
    public void Addcont0AndAddcont1AreSeparateEntries()
    {
        (AppUtil module, uint name, uint point0, uint point1) = Setup();
        Assert.Equal(0, Call(module, "sceAppUtilDrmOpen", name, point0));
        Assert.Equal(0, Call(module, "sceAppUtilDrmOpen", name, point1));
        Assert.Equal(AlreadyOpen, Call(module, "sceAppUtilDrmOpen", name, point1));
        // closing one leaves the other open
        Assert.Equal(0, Call(module, "sceAppUtilDrmClose", name, point0));
        Assert.Equal(AlreadyOpen, Call(module, "sceAppUtilDrmOpen", name, point1));
        Assert.Equal(0, Call(module, "sceAppUtilDrmOpen", name, point0));
    }

    [Fact]
    public void ClosingAnOpenContentIsZeroAndItOpensAgain()
    {
        (AppUtil module, uint name, _, _) = Setup();
        Assert.Equal(0, Call(module, "sceAppUtilDrmOpen", name, 0u));
        Assert.Equal(0, Call(module, "sceAppUtilDrmClose", name, 0u));
        Assert.Equal(0, Call(module, "sceAppUtilDrmOpen", name, 0u));
        Assert.Equal(0, Call(module, "sceAppUtilDrmClose", name, 0u));
    }

    [Fact]
    public void ClosingWithoutOpeningAndClosingTwiceAreNotOpen()
    {
        (AppUtil module, uint name, _, _) = Setup();
        Assert.Equal(NotOpen, Call(module, "sceAppUtilDrmClose", name, 0u));
        Assert.Equal(0, Call(module, "sceAppUtilDrmOpen", name, 0u));
        Assert.Equal(0, Call(module, "sceAppUtilDrmClose", name, 0u));
        Assert.Equal(NotOpen, Call(module, "sceAppUtilDrmClose", name, 0u));
    }

    /// <summary>What the first DLC tests already hold, with an entry in the table: arguments are checked before the
    /// table, a missing content fails, another content opens next to the open one.</summary>
    [Fact]
    public void TheArgumentChecksAndOtherContentStayAsTheyWere()
    {
        (AppUtil module, uint name, _, _) = Setup();
        Directory.CreateDirectory(Path.Combine(_root, "ux0", "addcont", "VSTEST001", "VSTESTDLC0000002"));
        Assert.Equal(0, Call(module, "sceAppUtilDrmOpen", name, 0u));

        uint bad = Alloc(20);
        GuestMemory.WriteCString(bad, "vstest_dlc");
        Assert.Equal(BadArgument, Call(module, "sceAppUtilDrmOpen", bad, 0u));
        Assert.Equal(BadArgument, Call(module, "sceAppUtilDrmClose", bad, 0u));
        Assert.Equal(BadArgument, Call(module, "sceAppUtilDrmOpen", 0u, 0u));
        uint badPoint = Alloc(16);
        GuestMemory.WriteCString(badPoint, "app0:");
        Assert.Equal(BadArgument, Call(module, "sceAppUtilDrmOpen", name, badPoint));
        Assert.Equal(BadArgument, Call(module, "sceAppUtilDrmClose", name, badPoint));

        GuestMemory.WriteCString(bad, "VSTESTDLC0000009");
        Assert.True(Call(module, "sceAppUtilDrmOpen", bad, 0u) < 0, "a missing content opens");
        GuestMemory.WriteCString(bad, "VSTESTDLC0000002");
        Assert.Equal(0, Call(module, "sceAppUtilDrmOpen", bad, 0u));
        Assert.Equal(0, Call(module, "sceAppUtilDrmClose", bad, 0u));
        Assert.Equal(AlreadyOpen, Call(module, "sceAppUtilDrmOpen", name, 0u));
    }

    /// <summary>The add-content mount at addcont1: is not tied to the table (the firmware's table is the open entries of
    /// sceAppUtilDrmOpen; nothing in SceAppMgr 3.74 makes the mount look at it): a game that opened content at addcont1:
    /// and then mounts still mounts, as before.</summary>
    [Fact]
    public void TheAddcontMountIsNotTiedToTheOpenEntries()
    {
        (AppUtil module, uint name, _, uint point1) = Setup();
        typeof(AppUtil).GetField("_initialized", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(module, true);
        uint title = Alloc(16);
        uint content = Alloc(32);
        GuestMemory.WriteCString(title, "PCSE00001");
        GuestMemory.WriteCString(content, "DLC1");
        Directory.CreateDirectory(Path.Combine(_root, "ux0", "addcont", "PCSE00001", "DLC1"));

        Assert.Equal(0, Call(module, "sceAppUtilDrmOpen", name, point1));
        Assert.Equal(0, Call(module, "sceAppUtilAddcontMount", title, content));
        Assert.Equal(AlreadyMounted, Call(module, "sceAppUtilAddcontMount", title, content));
        Assert.Equal(0, Call(module, "sceAppUtilDrmClose", name, point1));
    }
}
