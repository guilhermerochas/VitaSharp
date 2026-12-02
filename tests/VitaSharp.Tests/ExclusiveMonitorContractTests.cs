using VitaSharp.Core.Cpu;
using VitaSharp.Core.Memory;

namespace VitaSharp.Tests;

/// <summary>
/// The LDREX/STREX contract of ARMv7-A (ARM DDI 0406C, A3.4 "Synchronization and semaphores") against
/// <see cref="Arm"/>'s exclusive monitor, with two guest contexts interleaved by hand (no host threads, no clock):
/// <list type="bullet">
/// <item>another core's exclusive store to the reserved location between our LDREX and STREX fails our STREX, also
/// when it put the value we read back (ABA), and a plain store of another value fails it too;</item>
/// <item>a STREX to another address leaves the local monitor in Open Access (A3.4.1), so a later STREX to the
/// reserved address fails;</item>
/// <item>a context switch between the LDREX and the STREX clears the monitor (the OS does a CLREX on every switch,
/// A3.4.4 "Context switch support"), so the preempted thread's STREX fails and it retries.</item>
/// </list>
/// Known divergence kept on purpose (as dynarmic, Vita3K's CPU): a plain store that writes back the very value the
/// LDREX read does not fail our STREX (the hardware's global monitor would), since every plain store would have to
/// touch the monitor.
/// </summary>
[Collection("guest")]
public sealed unsafe class ExclusiveMonitorContractTests(GuestMemoryFixture fixture)
{
    private const uint DataBase = 0x0030_0000;
    private const uint CodeBase = 0x0031_0000;

    private uint Word(uint offset)
    {
        if (fixture.Memory.FindBlock(DataBase) == null)
        {
            fixture.Memory.MapFixed(DataBase, 0x1000, "exclusive monitor data");
        }

        return DataBase + offset;
    }

    private static void Ldrex(CpuState* s, uint addr)
    {
        Arm.ReserveExclusive(s, addr);
        Arm.SetExclusive(s, addr, GuestMemory.R32(addr));
    }

    private static (nint A, nint B) Two()
    {
        CpuState* a = CpuState.Allocate();
        CpuState* b = CpuState.Allocate();
        a->MemBase = GuestMemory.Base;
        b->MemBase = GuestMemory.Base;
        return ((nint)a, (nint)b);
    }

    private static void Free((nint A, nint B) pair)
    {
        CpuState.Free((CpuState*)pair.A);
        CpuState.Free((CpuState*)pair.B);
    }

    [Fact]
    public void AnotherCoresExclusiveStoreBetweenFailsOurs()
    {
        uint x = Word(0x100);
        (nint pa, nint pb) = Two();
        try
        {
            var a = (CpuState*)pa;
            var b = (CpuState*)pb;
            GuestMemory.Write(x, 5u);
            Ldrex(a, x);
            Ldrex(b, x);
            Assert.True(Arm.StoreExclusive32(b, x, 6));
            Assert.False(Arm.StoreExclusive32(a, x, 7));
            Assert.Equal(6u, GuestMemory.R32(x));
        }
        finally
        {
            Free((pa, pb));
        }
    }

    [Fact]
    public void AnotherCoresExclusiveStoresBackToTheSameValueStillFailOurs()
    {
        uint x = Word(0x108);
        (nint pa, nint pb) = Two();
        try
        {
            var a = (CpuState*)pa;
            var b = (CpuState*)pb;
            GuestMemory.Write(x, 5u);
            Ldrex(a, x);
            Ldrex(b, x);
            Assert.True(Arm.StoreExclusive32(b, x, 6));
            Ldrex(b, x);
            Assert.True(Arm.StoreExclusive32(b, x, 5)); // A -> B -> A
            Assert.False(Arm.StoreExclusive32(a, x, 7));
            Assert.Equal(5u, GuestMemory.R32(x));
        }
        finally
        {
            Free((pa, pb));
        }
    }

    [Fact]
    public void APlainStoreOfAnotherValueBetweenFailsOurs()
    {
        uint x = Word(0x110);
        (nint pa, nint pb) = Two();
        try
        {
            var a = (CpuState*)pa;
            GuestMemory.Write(x, 5u);
            Ldrex(a, x);
            GuestMemory.Write(x, 9u); // another core's STR
            Assert.False(Arm.StoreExclusive32(a, x, 7));
            Assert.Equal(9u, GuestMemory.R32(x));
        }
        finally
        {
            Free((pa, pb));
        }
    }

    [Fact]
    public void AStoreExclusiveToAnotherAddressOpensTheLocalMonitor()
    {
        uint x = Word(0x120);
        uint y = Word(0x180);
        (nint pa, nint pb) = Two();
        try
        {
            var a = (CpuState*)pa;
            GuestMemory.Write(x, 5u);
            GuestMemory.Write(y, 1u);
            Ldrex(a, x);
            Assert.False(Arm.StoreExclusive32(a, y, 2)); // not the reserved address: fails, monitor -> Open Access
            Assert.Equal(1u, GuestMemory.R32(y));
            Assert.False(Arm.StoreExclusive32(a, x, 7)); // nothing reserved any more
            Assert.Equal(5u, GuestMemory.R32(x));
        }
        finally
        {
            Free((pa, pb));
        }
    }

    [Fact]
    public void ClrexBetweenFailsTheStore()
    {
        uint x = Word(0x130);
        (nint pa, nint pb) = Two();
        try
        {
            var a = (CpuState*)pa;
            GuestMemory.Write(x, 5u);
            Ldrex(a, x);
            A32.Clrex(a, 0xF57FF01F, 0);
            Assert.False(Arm.StoreExclusive32(a, x, 7));
        }
        finally
        {
            Free((pa, pb));
        }
    }

    /// <summary>The thread is preempted (its core asked to yield) right after the LDREX block: the switch clears the
    /// monitor, so the STREX run after it resumes fails, as on the Vita.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void APreemptionBetweenLdrexAndStrexFailsTheStore(bool preempted)
    {
        uint x = Word(0x140);
        if (fixture.Memory.FindBlock(CodeBase) == null)
        {
            fixture.Memory.MapFixed(CodeBase, 0x1000, "exclusive monitor code");
        }

        uint[] program =
        [
            0xE1901F9F, // 00 ldrex r1, [r0]
            0xEAFFFFFF, // 04 b 08 (ends the block: the core checks for a preemption here)
            0xE1802F91, // 08 strex r2, r1, [r0]
            0xEF000000, // 0C svc 0
        ];
        for (int i = 0; i < program.Length; i++)
        {
            GuestMemory.Write(CodeBase + (uint)(i * 4), program[i]);
        }

        string oldMode = Jit.Mode;
        try
        {
            Assert.True(Jit.Select("interp"));
            using var core = new CpuCore(new BlockCache());
            CpuState* s = core.State;
            GuestMemory.Write(x, 5u);
            s->R[0] = x;
            s->R[2] = 0xFF;
            s->R[15] = CodeBase;
            s->Thumb = 0;
            if (preempted)
            {
                core.InterruptRequested = true;
                Assert.Equal(ExitReason.Yield, core.Run());
                Assert.Equal(CodeBase + 8, s->R[15]);
            }

            Assert.Equal(ExitReason.Svc, core.Run());
            Assert.Equal(preempted ? 1u : 0u, s->R[2]);
        }
        finally
        {
            Jit.Select(oldMode);
        }
    }
}
