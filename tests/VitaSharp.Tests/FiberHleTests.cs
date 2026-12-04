using System.Reflection;
using System.Runtime.CompilerServices;
using VitaSharp.Core;
using VitaSharp.Core.Cpu;
using VitaSharp.Core.Hle;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Memory;

namespace VitaSharp.Tests;

/// <summary>
/// SceFiber context switching, driven on a fake current guest thread (the HLE calls rewrite its register state the
/// way the dispatcher would see it). Covers the rule libult's scheduler depends on: a fiber initialised without a
/// context area keeps no state, so every run or switch into it restarts it at its entry on the thread's stack.
/// </summary>
[Collection("guest")]
public sealed unsafe class FiberHleTests(GuestMemoryFixture fixture)
{
    private const uint ThreadSp = 0x8100_8000, ThreadLr = 0x8100_1235;
    private const uint EntryA = 0x8200_0001, EntryB = 0x8300_0001;

    private static int Call(Fiber f, string name, params object[] args) =>
        Convert.ToInt32(typeof(Fiber).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!.Invoke(f, args));

    private uint Alloc(uint size)
    {
        uint p = fixture.Memory.Alloc(size, "fiber");
        GuestMemory.Fill(p, 0, size);
        return p;
    }

    private static void SetBacking(object o, string prop, object? value) =>
        o.GetType().GetField($"<{prop}>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(o, value);

    /// <summary>An emulator with just what SceFiber uses: the kernel, guest memory, the HLE table (the stub fiber entries
    /// return to) and the code cache.</summary>
    private Emulator NewEmulator()
    {
        var emu = (Emulator)RuntimeHelpers.GetUninitializedObject(typeof(Emulator));
        SetBacking(emu, "Kernel", new VitaSharp.Core.Kernel.Kernel(emu));
        SetBacking(emu, "Memory", fixture.Memory);
        SetBacking(emu, "Code", fixture.Cache);
        SetBacking(emu, "Hle", new VitaSharp.Core.Hle.HleRegistry(emu));
        return emu;
    }

    /// <summary>Makes the test thread a guest thread with its own register file and returns that file.</summary>
    private static CpuState* EnterFakeThread(Emulator emu)
    {
        var core = (CpuCore)RuntimeHelpers.GetUninitializedObject(typeof(CpuCore));
        CpuState* s = CpuState.Allocate();
        SetBacking(core, "State", Pointer.Box(s, typeof(CpuState*)));
        var t = (GuestThread)RuntimeHelpers.GetUninitializedObject(typeof(GuestThread));
        SetBacking(t, "Core", core);
        typeof(GuestThread).GetField("t_current", BindingFlags.Static | BindingFlags.NonPublic)!.SetValue(null, t);
        return s;
    }

    private static void LeaveFakeThread() => typeof(GuestThread).GetField("t_current", BindingFlags.Static | BindingFlags.NonPublic)!.SetValue(null, null);

    /// <summary>Simulates the guest calling an HLE function from <paramref name="pc"/> (returning to pc+4 in Thumb).</summary>
    private static void CallFrom(CpuState* s, uint pc, uint sp)
    {
        s->R[14] = (pc + 4) | 1;
        s->R[13] = sp;
    }

    [Fact]
    public void ContextlessFiberRestartsAtEntryOnEverySwitch()
    {
        Emulator emu = NewEmulator();
        var f = new Fiber { Emu = emu };
        uint a = Alloc(128), b = Alloc(128), name = Alloc(32), ctxA = Alloc(0x1000);
        GuestMemory.WriteCString(name, "fib");
        Assert.Equal(0, Call(f, "_sceFiberInitializeImpl", a, name, EntryA, 0x11u, ctxA, 0x1000u));
        Assert.Equal(0, Call(f, "_sceFiberInitializeImpl", b, name, EntryB, 0x22u, 0u, 0u)); // no context area

        CpuState* s = EnterFakeThread(emu);
        try
        {
            // the thread runs the scheduler fiber B: it starts on the thread's stack
            s->R[14] = ThreadLr;
            s->R[13] = ThreadSp;
            Call(f, "sceFiberRun", b, 5u, 0u);
            Assert.Equal(EntryB & ~1u, s->R[15]);
            Assert.Equal(0x22u, s->R[0]);
            Assert.Equal(5u, s->R[1]);
            Assert.Equal(ThreadSp, s->R[13]);

            // B switches to A (own context): A starts at its entry on its context stack
            CallFrom(s, 0x8300_0100, ThreadSp - 0x40);
            Call(f, "sceFiberSwitch", a, 6u, 0u);
            Assert.Equal(EntryA & ~1u, s->R[15]);
            Assert.Equal(ctxA + 0xFF8, s->R[13]); // (addr + size - 1) & ~7

            // A switches back to B: B does not resume after its sceFiberSwitch call but starts over
            CallFrom(s, 0x8200_0200, ctxA + 0xF00);
            Call(f, "sceFiberSwitch", b, 7u, 0u);
            Assert.Equal(EntryB & ~1u, s->R[15]);
            Assert.Equal(0x22u, s->R[0]);
            Assert.Equal(7u, s->R[1]);
            Assert.Equal(ThreadSp, s->R[13]);

            // B switches to A again: A (with a context) resumes right after its own sceFiberSwitch with SCE_OK
            CallFrom(s, 0x8300_0100, ThreadSp - 0x40);
            Call(f, "sceFiberSwitch", a, 8u, 0u);
            Assert.Equal(0x8200_0204u, s->R[15]);
            Assert.Equal(0u, s->R[0]);
            Assert.Equal(ctxA + 0xF00, s->R[13]);

            // A returns to the thread, which resumes after its sceFiberRun
            CallFrom(s, 0x8200_0300, ctxA + 0xF00);
            Call(f, "sceFiberReturnToThread", 0u, 0u);
            Assert.Equal(ThreadLr & ~1u, s->R[15]);
            Assert.Equal(ThreadSp, s->R[13]);
        }
        finally
        {
            LeaveFakeThread();
            CpuState.Free(s);
        }
    }

    [Fact]
    public void AttachContextAcceptsAnyIdleFiberWithoutContextArea()
    {
        Emulator emu = NewEmulator();
        var f = new Fiber { Emu = emu };
        uint a = Alloc(128), b = Alloc(128), c = Alloc(128), name = Alloc(32), ctxA = Alloc(0x1000), ctxB = Alloc(0x800);
        GuestMemory.WriteCString(name, "fib");
        Assert.Equal(0, Call(f, "_sceFiberInitializeImpl", a, name, EntryA, 0x11u, ctxA, 0x1000u));
        Assert.Equal(0, Call(f, "_sceFiberInitializeImpl", b, name, EntryB, 0x22u, 0u, 0u));
        Assert.Equal(0, Call(f, "_sceFiberInitializeImpl", c, name, EntryB, 0x33u, 0u, 0u));
        const int ERR_ALIGNMENT = unchecked((int)0x80590002), ERR_RANGE = unchecked((int)0x80590003),
            ERR_INVALID = unchecked((int)0x80590004), ERR_PERMISSION = unchecked((int)0x80590005), ERR_STATE = unchecked((int)0x80590006);

        CpuState* s = EnterFakeThread(emu);
        try
        {
            s->R[14] = ThreadLr;
            s->R[13] = ThreadSp;
            Assert.Equal(ERR_PERMISSION, Call(f, "_sceFiberAttachContextAndSwitch", b, ctxB, 0x800u, 0u, 0u)); // not in a fiber
            // B runs on the thread stack (no context), then switches to A: B is now idle (suspended) without a context area
            Call(f, "sceFiberRun", b, 0u, 0u);
            Assert.Equal(ERR_PERMISSION, Call(f, "_sceFiberAttachContextAndRun", c, ctxB, 0x800u, 0u, 0u)); // already in one
            CallFrom(s, 0x8300_0100, ThreadSp - 0x40);
            Call(f, "sceFiberSwitch", a, 0u, 0u);
            Assert.Equal(ERR_STATE, Call(f, "_sceFiberAttachContextAndSwitch", a, 0u, 0u, 0u, 0u)); // A is running
            Assert.Equal(ERR_RANGE, Call(f, "_sceFiberAttachContextAndSwitch", b, ctxB, 0x100u, 0u, 0u));
            Assert.Equal(ERR_ALIGNMENT, Call(f, "_sceFiberAttachContextAndSwitch", b, ctxB + 4, 0x800u, 0u, 0u));
            Assert.Equal(ERR_INVALID, Call(f, "_sceFiberAttachContextAndSwitch", b, ctxB, 0x804u, 0u, 0u));
            Assert.Equal(ERR_INVALID, Call(f, "_sceFiberAttachContextAndSwitch", b, 0u, 0x800u, 0u, 0u));

            // A attaches a context to the suspended B: B starts at its entry on the new stack
            CallFrom(s, 0x8200_0200, ctxA + 0xF00);
            Assert.Equal(0x22, Call(f, "_sceFiberAttachContextAndSwitch", b, ctxB, 0x800u, 9u, 0u));
            Assert.Equal(EntryB & ~1u, s->R[15]);
            Assert.Equal(9u, s->R[1]);
            Assert.Equal(ctxB + 0x7F8, s->R[13]);

            // B (now with a context) switches to A with 0/0: a plain switch, A resumes after its call
            CallFrom(s, 0x8300_0400, ctxB + 0x700);
            Assert.Equal(0, Call(f, "_sceFiberAttachContextAndSwitch", a, 0u, 0u, 0u, 0u));
            Assert.Equal(0x8200_0204u, s->R[15]);
            Assert.Equal(ERR_INVALID, Call(f, "_sceFiberAttachContextAndSwitch", b, ctxB, 0x800u, 0u, 0u)); // B has one now
            // B keeps its state now: switching back resumes it
            Call(f, "sceFiberSwitch", b, 0u, 0u);
            Assert.Equal(0x8300_0404u, s->R[15]);
            Assert.Equal(ctxB + 0x700, s->R[13]);
        }
        finally
        {
            LeaveFakeThread();
            CpuState.Free(s);
        }
    }

    private const int ErrAlignment = unchecked((int)0x80590002), ErrInvalid = unchecked((int)0x80590004), ErrState = unchecked((int)0x80590006);

    private const uint NoMargin = 0xFFFFFFFF;

    private uint NewFiber(Fiber fibers, uint context, uint size)
    {
        uint fiber = Alloc(128);
        uint name = Alloc(32);
        GuestMemory.WriteCString(name, "margin");
        Assert.Equal(0, Call(fibers, "_sceFiberInitializeImpl", fiber, name, EntryA, 0u, context, size));
        return fiber;
    }

    private uint Margin(Fiber fibers, uint fiber)
    {
        uint info = Alloc(128);
        GuestMemory.Fill(info, 0x77, 128);
        Assert.Equal(0, Call(fibers, "sceFiberGetInfo", fiber, info));
        Assert.Equal(0x77777777u, GuestMemory.R32(info + 0x34)); // libfiber writes up to the margin
        return GuestMemory.R32(info + 0x30);
    }

    /// <summary>libfiber 3.74 (0x81000236): without the size check only the area's first word is written.</summary>
    [Fact]
    public void AFiberWithoutTheSizeCheckHasNoMargin()
    {
        var fibers = new Fiber { Emu = NewEmulator() };
        uint context = Alloc(0x200);
        GuestMemory.Fill(context, 0x33, 0x200);
        uint fiber = NewFiber(fibers, context, 0x200);
        Assert.Equal((0xEEEEEEEEu, 0x33333333u), (GuestMemory.R32(context), GuestMemory.R32(context + 4)));
        Assert.Equal(NoMargin, Margin(fibers, fiber));
        Assert.Equal(0, Call(fibers, "sceFiberStartContextSizeCheck", 0u)); // only the fibers made from now on
        Assert.Equal(NoMargin, Margin(fibers, fiber));
        Assert.Equal(NoMargin, Margin(fibers, NewFiber(fibers, 0, 0)));
        Assert.Equal(ErrAlignment, Call(fibers, "sceFiberGetInfo", fiber, Alloc(128) + 4));
    }

    /// <summary>The smallest area: the margin starts after the first 8 bytes and counts 8 at a time.</summary>
    [Fact]
    public void TheMarginIsWhatTheFiberNeverUsed()
    {
        var fibers = new Fiber { Emu = NewEmulator() };
        Assert.Equal(0, Call(fibers, "sceFiberStartContextSizeCheck", 0u));
        uint context = Alloc(0x208);
        GuestMemory.Fill(context, 0x33, 0x208);
        uint fiber = NewFiber(fibers, context, 0x200);
        Assert.Equal((0xEEEEEEEEu, 0x33333333u), (GuestMemory.R32(context + 0x1FC), GuestMemory.R32(context + 0x200)));
        Assert.Equal(0, Call(fibers, "sceFiberStopContextSizeCheck")); // the fiber keeps it
        Assert.Equal(0x1F8u, Margin(fibers, fiber));
        GuestMemory.W32(context + 0x1EC, 1);
        Assert.Equal(0x1E0u, Margin(fibers, fiber));
        GuestMemory.W32(context + 8, 1); // almost full
        Assert.Equal(0u, Margin(fibers, fiber));
        GuestMemory.Fill(context, 0xEE, 0x200);
        GuestMemory.W32(context, 1); // overflowed
        Assert.Equal(0u, Margin(fibers, fiber));
    }

    [Fact]
    public void TheSizeCheckIsTurnedOnAndOffOnce()
    {
        var fibers = new Fiber { Emu = NewEmulator() };
        Assert.Equal(ErrState, Call(fibers, "sceFiberStopContextSizeCheck"));
        Assert.Equal(ErrInvalid, Call(fibers, "sceFiberStartContextSizeCheck", 1u));
        Assert.Equal(0, Call(fibers, "sceFiberStartContextSizeCheck", 0u));
        Assert.Equal(ErrState, Call(fibers, "sceFiberStartContextSizeCheck", 0u));
        Assert.Equal(0, Call(fibers, "sceFiberStopContextSizeCheck"));
    }

    [Fact]
    public void AnAttachedAreaHasAMarginToo()
    {
        Emulator emu = NewEmulator();
        var fibers = new Fiber { Emu = emu };
        Assert.Equal(0, Call(fibers, "sceFiberStartContextSizeCheck", 0u));
        uint fiber = NewFiber(fibers, 0, 0);
        Assert.Equal(0, Call(fibers, "sceFiberStopContextSizeCheck"));
        uint context = Alloc(0x400);
        CpuState* s = EnterFakeThread(emu);
        try
        {
            Assert.Equal(0, Call(fibers, "AttachContext", fiber, context, 0x400u, false, false));
        }
        finally
        {
            LeaveFakeThread();
            CpuState.Free(s);
        }

        Assert.Equal(0x3F8u, Margin(fibers, fiber));
    }

    [Fact]
    public void EntryReturnResumesTheThreadWithErrState()
    {
        Emulator emu = NewEmulator();
        var f = new Fiber { Emu = emu };
        uint a = Alloc(128), name = Alloc(32), ctxA = Alloc(0x1000), argOnReturn = Alloc(4);
        GuestMemory.WriteCString(name, "fib");
        Assert.Equal(0, Call(f, "_sceFiberInitializeImpl", a, name, EntryA, 0x11u, ctxA, 0x1000u));
        CpuState* s = EnterFakeThread(emu);
        try
        {
            s->R[14] = ThreadLr;
            s->R[13] = ThreadSp;
            Call(f, "sceFiberRun", a, 0u, argOnReturn);
            uint lr = s->R[14];
            Assert.NotEqual(emu.Kernel.ThreadExitTrap, lr);
            // the entry returns: the stub's host function puts the thread back after its sceFiberRun with ERR_STATE
            uint svc = GuestMemory.R32(lr) & 0xFFFFFF;
            HleFunction fn = emu.Hle.GetFunction(svc);
            Assert.Equal("SceFiber:entryReturned", fn.Name);
            var ctx = new VitaSharp.Core.Hle.HleContext { Cpu = s, Thread = GuestThread.Current!, Emu = emu };
            fn.Invoke!(ctx);
            Assert.Equal(0x80590006u, s->R[0]);
            Assert.Equal(ThreadLr & ~1u, s->R[15]);
            Assert.Equal(ThreadSp, s->R[13]);
            Assert.Equal(a, GuestMemory.R32(argOnReturn));
            // the fiber is idle and starts over at its entry
            Call(f, "sceFiberRun", a, 3u, 0u);
            Assert.Equal(EntryA & ~1u, s->R[15]);
            Assert.Equal(3u, s->R[1]);
        }
        finally
        {
            LeaveFakeThread();
            CpuState.Free(s);
        }
    }

    /// <summary>
    /// A fiber suspended with its context, saved and loaded (a save state: the loaded context carries no host part of
    /// the CpuState), resumes with its guest registers while the running thread keeps its own host part (MemBase, the
    /// dispatch table, the MXCSR words, the pacing counter). 4410f211: the whole context was copied over the thread's
    /// state, MemBase became null and Ninja Gaiden Sigma 2 Plus's main thread crashed on its first memory access after
    /// a load.
    /// </summary>
    [Fact]
    public void AFiberLoadedFromASaveStateResumesWithTheThreadsHostPart()
    {
        Emulator emu = NewEmulator();
        var f = new Fiber { Emu = emu };
        uint a = Alloc(128), b = Alloc(128), name = Alloc(32), ctxA = Alloc(0x1000);
        GuestMemory.WriteCString(name, "fib");
        Assert.Equal(0, Call(f, "_sceFiberInitializeImpl", a, name, EntryA, 0x11u, ctxA, 0x1000u));
        Assert.Equal(0, Call(f, "_sceFiberInitializeImpl", b, name, EntryB, 0x22u, 0u, 0u));
        CpuState* s = EnterFakeThread(emu);
        try
        {
            byte* memBase = (byte*)0x1234_0000;
            s->MemBase = memBase;
            s->DispatchTable = 0x5678;
            s->MxcsrHost = 0x1F80;
            s->MxcsrGuest = 0x9FC0;
            s->CycleAcc = 77;
            s->R[14] = ThreadLr;
            s->R[13] = ThreadSp;
            Call(f, "sceFiberRun", a, 0u, 0u);
            // A saves its callee-saved registers and switches to B: A is suspended with its context
            for (int i = 4; i <= 11; i++)
            {
                s->R[i] = 0xA000u + (uint)i;
            }

            s->D[8] = 0x4008_0000_0000_0000UL;
            CallFrom(s, 0x8200_0200, ctxA + 0xF00);
            Call(f, "sceFiberSwitch", b, 0u, 0u);
            CallFrom(s, 0x8300_0300, ThreadSp - 0x40);
            Call(f, "sceFiberReturnToThread", 0u, 0u);
            Assert.Equal(ThreadLr & ~1u, s->R[15]);

            var w = new VitaSharp.Core.SaveState.SnapshotWriter();
            ((VitaSharp.Core.SaveState.ISnapshotState)f).SaveState(w);
            var loaded = new Fiber { Emu = emu };
            var r = new VitaSharp.Core.SaveState.SnapshotReader(w.Data.ToArray());
            ((VitaSharp.Core.SaveState.ISnapshotState)loaded).LoadState(r);
            Assert.True(r.AtEnd, $"{r.Remaining} bytes of the fiber state were not read back");

            // the thread (another host state now: a new session) runs the loaded A: it resumes after its switch
            for (int i = 4; i <= 11; i++)
            {
                s->R[i] = 0;
            }

            s->D[8] = 0;
            s->R[14] = ThreadLr;
            s->R[13] = ThreadSp;
            Call(loaded, "sceFiberRun", a, 0u, 0u);
            Assert.Equal(0x8200_0204u, s->R[15]);
            Assert.Equal(ctxA + 0xF00, s->R[13]);
            Assert.Equal(0u, s->R[0]);
            for (int i = 4; i <= 11; i++)
            {
                Assert.Equal(0xA000u + (uint)i, s->R[i]);
            }

            Assert.Equal(0x4008_0000_0000_0000UL, s->D[8]);
            // the host part is the thread's, not the loaded context's (which has none)
            Assert.True(s->MemBase == memBase, "MemBase was replaced by the fiber context's");
            Assert.Equal((nint)0x5678, s->DispatchTable);
            Assert.Equal(0x1F80u, s->MxcsrHost);
            Assert.Equal(0x9FC0u, s->MxcsrGuest);
        }
        finally
        {
            LeaveFakeThread();
            CpuState.Free(s);
        }
    }
}
