using System.Reflection;
using System.Runtime.CompilerServices;
using VitaSharp.Core;
using VitaSharp.Core.Hle;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>
/// The argument checks of the sync-object creates, in the order and with the codes of threadmgr 3.74 (os0:kd/threadmgr.skprx):
/// sceKernelCreateSema (0x81011f90, behind syscall 0x0D76458E): attribute (ILLEGAL_ATTR), counts (max &lt; 1, init &lt; 0,
/// init &gt; max: ILLEGAL_COUNT), opt->size &gt; 4 (ILLEGAL_SIZE); the 1.6x export (0x810121f8, syscall 0xBD06F27C):
/// attribute, opt, counts, with max 0 allowed; CreateMutex (0xFBAA026E): attribute, opt->size &gt; 8, ceiling without opt
/// (INVALID_ARGUMENT), count; CreateEventFlag (0x4336BAA4) and CreateCond (0xDB6CD34A): attribute, then opt.
/// </summary>
[Collection("guest")]
public sealed class ThreadMgrCreateChecksTests(GuestMemoryFixture fixture)
{
    private static int Call(object module, string name, params object?[] args)
    {
        MethodInfo method = module.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!;
        return Convert.ToInt32(method.Invoke(module, args));
    }

    private static ThreadMgr NewThreadMgr()
    {
        var emu = (Emulator)RuntimeHelpers.GetUninitializedObject(typeof(Emulator));
        emu.GetType().GetField("<Kernel>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(emu, new Kernel(emu));
        return new ThreadMgr { Emu = emu };
    }

    /// <summary>An opt struct whose first word (its size) is <paramref name="size"/>.</summary>
    private uint Opt(uint size)
    {
        uint opt = fixture.Memory.Alloc(16, "createchecks");
        GuestMemory.Fill(opt, 0, 16);
        GuestMemory.W32(opt, size);
        return opt;
    }

    [Fact]
    public void CreateSemaChecksTheAttributeThenTheCountsThenTheOptSize()
    {
        ThreadMgr tm = NewThreadMgr();
        uint bigOpt = Opt(8);

        // the libpsm's "scePssSemaphore": init 0, max 0
        Assert.Equal(SceError.ILLEGAL_COUNT, Call(tm, "sceKernelCreateSema", "scePssSemaphore", 0u, 0, 0, 0u));
        Assert.Equal(SceError.ILLEGAL_COUNT, Call(tm, "sceKernelCreateSema", "s", 0u, -1, 4, 0u));
        Assert.Equal(SceError.ILLEGAL_COUNT, Call(tm, "sceKernelCreateSema", "s", 0u, 5, 4, 0u));
        Assert.Equal(SceError.ILLEGAL_ATTR, Call(tm, "sceKernelCreateSema", "s", 0x1u, 1, 4, 0u));
        // the attribute before the counts, the counts before the opt size
        Assert.Equal(SceError.ILLEGAL_ATTR, Call(tm, "sceKernelCreateSema", "s", 0x1u, 0, 0, bigOpt));
        Assert.Equal(SceError.ILLEGAL_COUNT, Call(tm, "sceKernelCreateSema", "s", 0u, 0, 0, bigOpt));
        Assert.Equal(SceError.ILLEGAL_SIZE, Call(tm, "sceKernelCreateSema", "s", 0u, 1, 4, bigOpt));
        Assert.True(Call(tm, "sceKernelCreateSema", "s", 0xA080u, 1, 4, Opt(4)) > 0);
    }

    [Fact]
    public void CreateSema16xxChecksTheOptBeforeTheCountsAndAcceptsMaxZero()
    {
        ThreadMgr tm = NewThreadMgr();
        uint bigOpt = Opt(8);

        Assert.True(Call(tm, "sceKernelCreateSema_16XX", "s", 0u, 0, 0, 0u) > 0);
        Assert.Equal(SceError.ILLEGAL_COUNT, Call(tm, "sceKernelCreateSema_16XX", "s", 0u, 1, 0, 0u));
        Assert.Equal(SceError.ILLEGAL_COUNT, Call(tm, "sceKernelCreateSema_16XX", "s", 0u, 0, -1, 0u));
        Assert.Equal(SceError.ILLEGAL_SIZE, Call(tm, "sceKernelCreateSema_16XX", "s", 0u, 1, 0, bigOpt));
        Assert.Equal(SceError.ILLEGAL_ATTR, Call(tm, "sceKernelCreateSema_16XX", "s", 0x1u, 1, 0, bigOpt));
    }

    [Fact]
    public void CreateMutexChecksAttributeOptCeilingAndCount()
    {
        ThreadMgr tm = NewThreadMgr();

        Assert.Equal(SceError.ILLEGAL_ATTR, Call(tm, "sceKernelCreateMutex", "m", 0x1u, 2, Opt(16)));
        Assert.Equal(SceError.ILLEGAL_SIZE, Call(tm, "sceKernelCreateMutex", "m", 0u, 2, Opt(16)));
        Assert.Equal(SceError.INVALID_ARGUMENT, Call(tm, "sceKernelCreateMutex", "m", 0x4u, 2, 0u));
        Assert.Equal(SceError.ILLEGAL_COUNT, Call(tm, "sceKernelCreateMutex", "m", 0u, 2, 0u));
        Assert.Equal(SceError.ILLEGAL_COUNT, Call(tm, "sceKernelCreateMutex", "m", 0x2u, -1, 0u));
        Assert.True(Call(tm, "sceKernelCreateMutex", "m", 0x2u, 0, Opt(8)) > 0);
        Assert.True(Call(tm, "sceKernelCreateMutex", "m", 0x2000u, 0, 0u) > 0);
    }

    [Fact]
    public void CreateEventFlagAndCondCheckTheAttributeThenTheOptSize()
    {
        ThreadMgr tm = NewThreadMgr();
        uint bigOpt = Opt(8);

        Assert.Equal(SceError.ILLEGAL_ATTR, Call(tm, "sceKernelCreateEventFlag", "e", 0x1u, 0u, bigOpt));
        Assert.Equal(SceError.ILLEGAL_SIZE, Call(tm, "sceKernelCreateEventFlag", "e", 0x1000u, 0u, bigOpt));
        Assert.True(Call(tm, "sceKernelCreateEventFlag", "e", 0xB080u, 0u, Opt(4)) > 0);

        int mutex = Call(tm, "sceKernelCreateMutex", "m", 0u, 0, 0u);
        Assert.Equal(SceError.ILLEGAL_ATTR, Call(tm, "sceKernelCreateCond", "c", 0x1u, 0, bigOpt));
        Assert.Equal(SceError.ILLEGAL_SIZE, Call(tm, "sceKernelCreateCond", "c", 0u, 0, bigOpt));
        Assert.Equal(SceError.UNKNOWN_MUTEX_ID, Call(tm, "sceKernelCreateCond", "c", 0u, 0, 0u));
        Assert.True(Call(tm, "sceKernelCreateCond", "c", 0u, mutex, 0u) > 0);
    }

    /// <summary>The F8 capture's hle_errors.txt (and the session report) names the code a create returned and the
    /// arguments of the first such call, so a refused sceKernelCreateSema shows its counts without the game.</summary>
    [Fact]
    public void ErrorSummaryKeepsTheCodeAndTheFirstCallsArguments()
    {
        const string Function = "sceKernelCreateSema_summary_test";
        DebugMode.HleError("main", Function, unchecked((uint)SceError.ILLEGAL_COUNT), 0x81000100, 0, 0, 0, 0x81234567);
        DebugMode.HleError("main", Function, unchecked((uint)SceError.ILLEGAL_COUNT), 0x81000200, 0, 1, 1, 0x81234567);

        string? line = DebugMode.HleErrorSummaryLine(Function, unchecked((uint)SceError.ILLEGAL_COUNT));
        Assert.NotNull(line);
        Assert.Contains($"{Function} = 0x8002000F x2; first call (r0-r3) (0x81000100, 0x0, 0x0, 0x0) lr=0x81234567", line, StringComparison.Ordinal);
    }
}
