using System.Reflection;
using System.Runtime.InteropServices;
using VitaSharp.Core;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Gxm.Shader;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>
/// A guest memory access looks the thread's address space up (four calls on Android) only while some thread works in
/// another space than the first process's: the kernel process's space exists in every game, and nobody is left in it
/// after the boot. And the other way round: whoever works in another space always reads that one, whatever the other
/// threads do at that moment.
/// </summary>
[Collection("guest")]
public sealed unsafe class ThreadSpacesTests : IDisposable
{
    private readonly GuestMemoryFixture _fixture;
    private readonly bool _switch = ThreadSpaces.Enabled;

    public ThreadSpacesTests(GuestMemoryFixture fixture)
    {
        _fixture = fixture;
        ThreadSpaces.Enabled = true;
    }

    public void Dispose() => ThreadSpaces.Enabled = _switch;

    private const uint RangeSize = 0x10000;
    private static readonly TimeSpan s_hang = TimeSpan.FromSeconds(30); // a bound against a hang only

    /// <summary>Whether the calling thread (in the first space) reads guest memory without its thread static: the static
    /// holds an address that is no space's, and the base does not come from it.</summary>
    private bool ReadsWithoutLookup()
    {
        byte* decoy = (byte*)NativeMemory.AllocZeroed(16);
        byte* saved = GuestMemory.t_base;
        GuestMemory.t_base = decoy;
        try
        {
            return GuestMemory.Base == _fixture.Memory.Primary.Base;
        }
        finally
        {
            GuestMemory.t_base = saved;
            NativeMemory.Free(decoy);
        }
    }

    /// <summary>The same, once the threads earlier tests left behind have ended.</summary>
    private bool ComesToReadWithoutLookup() => SpinWait.SpinUntil(ReadsWithoutLookup, s_hang);

    private AddressSpace? Second(string label) => _fixture.Memory.SeparateSpaces ? _fixture.Memory.CreateSpace(label) : null;

    /// <summary>The kernel process's case: the space exists and no thread works in it.</summary>
    [Fact]
    public void ASpaceNobodyWorksInCostsNoLookup()
    {
        if (Second("nobody") is not { } second)
        {
            return; // this host has one space for all
        }

        try
        {
            Assert.True(ComesToReadWithoutLookup(), "a guest access looks the thread's space up although every thread works in the first one");
            using (AddressSpace.Use(second))
            {
                Assert.True(GuestMemory.Base == second.Base);
                Assert.Same(second, AddressSpace.Current);
            }

            Assert.True(ReadsWithoutLookup(), "the lookup stayed on after the thread came back");
            Assert.Same(_fixture.Memory.Primary, AddressSpace.Current);
        }
        finally
        {
            _fixture.Memory.ReleaseSpace(second);
        }
    }

    /// <summary>Without the thread spaces (the desktop) every access looks the space up once a second one exists, also with nobody
    /// in it, and reads the same memory.</summary>
    [Fact]
    public void WithTheSwitchOffTheLookupStaysFromTheSecondSpaceOn()
    {
        if (Second("switch off") is not { } second)
        {
            return;
        }

        try
        {
            Assert.True(ComesToReadWithoutLookup());
            ThreadSpaces.Enabled = false;
            Assert.False(ReadsWithoutLookup());
            Assert.True(GuestMemory.Base == _fixture.Memory.Primary.Base);
            using (AddressSpace.Use(second))
            {
                Assert.True(GuestMemory.Base == second.Base);
            }

            Assert.False(ReadsWithoutLookup());
            Assert.True(GuestMemory.Base == _fixture.Memory.Primary.Base);
            Assert.Same(_fixture.Memory.Primary, AddressSpace.Current);
        }
        finally
        {
            _fixture.Memory.ReleaseSpace(second);
        }
    }

    /// <summary>Two processes at one address: each thread reads its own, while the other works, after one of them has
    /// come back, and when one switches space in the middle of its work (an HLE call writing for another process).</summary>
    [Fact]
    public void EveryThreadReadsItsOwnSpaceWhileOthersComeAndGo()
    {
        if (Second("own") is not { } second)
        {
            return;
        }

        uint start = _fixture.FreeUserRange(RangeSize);
        using var away = new ManualResetEventSlim();
        using var goOn = new ManualResetEventSlim();
        uint seenAway = 0, seenAgain = 0, seenNested = 0, seenBack = 0;
        var thread = new Thread(() =>
        {
            using (AddressSpace.Use(second))
            {
                seenAway = GuestMemory.R32(start);
                away.Set();
                goOn.Wait(s_hang);
                seenAgain = GuestMemory.R32(start); // the main thread went away and came back meanwhile
                using (AddressSpace.Use(_fixture.Memory.Primary))
                {
                    seenNested = GuestMemory.R32(start);
                }

                GuestMemory.W32(start + 4, 0xBBBB_0002);
            }

            seenBack = GuestMemory.R32(start);
        });
        try
        {
            Assert.Equal(start, _fixture.Memory.TryAllocAt(start, RangeSize, "first"));
            GuestMemory.W32(start, 0xAAAA_0001);
            using (AddressSpace.Use(second))
            {
                Assert.Equal(start, _fixture.Memory.TryAllocAt(start, RangeSize, "second", exclusive: false));
                GuestMemory.W32(start, 0xBBBB_0001);
            }

            thread.Start();
            Assert.True(away.Wait(s_hang));
            Assert.Equal(0xAAAA_0001u, GuestMemory.R32(start));
            using (AddressSpace.Use(second))
            {
                Assert.Equal(0xBBBB_0001u, GuestMemory.R32(start));
            }

            Assert.Equal(0xAAAA_0001u, GuestMemory.R32(start));
            goOn.Set();
            Assert.True(thread.Join(s_hang));
            Assert.Equal((0xBBBB_0001u, 0xBBBB_0001u, 0xAAAA_0001u, 0xAAAA_0001u), (seenAway, seenAgain, seenNested, seenBack));
            Assert.Equal(0u, GuestMemory.R32(start + 4)); // the other space's write
            using (AddressSpace.Use(second))
            {
                Assert.Equal(0xBBBB_0002u, GuestMemory.R32(start + 4));
            }

            Assert.True(ComesToReadWithoutLookup());
        }
        finally
        {
            goOn.Set();
            using (AddressSpace.Use(second))
            {
                _fixture.Memory.Free(start);
            }

            _fixture.Memory.Free(start);
            _fixture.Memory.ReleaseSpace(second);
        }
    }

    /// <summary>Host threads a process's code starts (file reads, decoders, the background translator) work in its space
    /// without choosing one, and stop counting when they end.</summary>
    [Fact]
    public void HostThreadsStartedInASpaceWorkThereAndLeaveWithTheirEnd()
    {
        if (Second("host threads") is not { } second)
        {
            return;
        }

        try
        {
            nint inThread = 0, inTask = 0;
            Thread thread;
            using var taskRan = new ManualResetEventSlim();
            using (AddressSpace.Enter(second))
            {
                thread = new Thread(() => inThread = (nint)GuestMemory.Base);
                thread.Start();
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    inTask = (nint)GuestMemory.Base;
                    taskRan.Set();
                });
            }

            Assert.True(thread.Join(s_hang));
            Assert.True(taskRan.Wait(s_hang));
            Assert.Equal((nint)second.Base, inThread);
            Assert.Equal((nint)second.Base, inTask);
            Assert.True(ComesToReadWithoutLookup(), "a thread that ended still keeps the lookup on");
        }
        finally
        {
            _fixture.Memory.ReleaseSpace(second);
        }
    }

    /// <summary>A guest thread of a second process works in its space while it lives; its end (every kernel plugin's start
    /// thread, at boot) gives the others the plain read back.</summary>
    [Fact]
    public void AnEndedGuestThreadOfAnotherProcessLeavesNoLookupBehind()
    {
        for (uint address = SyntheticTitle.Base; address < SyntheticTitle.Base + 0x0010_0000; address += 0x1000)
        {
            if (_fixture.Memory.FindBlock(address) is { } leftover)
            {
                _fixture.Memory.Free(leftover.Address);
            }
        }

        using var harness = new HleHarness(_fixture, "awayend");
        Emulator shell = harness.Emu;
        shell.LoadTitle(SyntheticTitle.Install(harness.Root, "VSTS00001"));
        Emulator app = shell.SpawnProcess(SyntheticTitle.Install(harness.Root, "VSTS00002"), "eboot.bin", []);
        try
        {
            if (ReferenceEquals(app.Space, shell.Space))
            {
                return; // this host has one space for all
            }

            GuestThread thread;
            using (AddressSpace.Use(app.Space))
            {
                thread = app.Kernel.CreateThread("vs-test-loop", SyntheticTitle.Base + 0x200, 0x10000100, 0x4000, 0, 0x70000);
            }

            Assert.Equal(0, thread.Start(0, 0));
            Assert.True(SpinWait.SpinUntil(() => thread.HostTid != 0, s_hang));
            Assert.False(ReadsWithoutLookup()); // it works in the second process's space
            app.Terminate("ended by the test");
            Assert.True(ComesToReadWithoutLookup(), "the ended thread still keeps the lookup on");
        }
        finally
        {
            app.Stop();
            shell.Stop();
        }
    }

    /// <summary>The GPU worker runs each command in its process's space. After the command that says a process ended it
    /// has no business there, and neither does a worker that ends: a game opened from the shell and closed, or a session
    /// before this one, must not leave the lookup on.</summary>
    [Fact]
    public void TheGpuWorkerLeavesTheSpaceOfAProcessThatEnded()
    {
        if (Second("gpu worker") is not { } second)
        {
            return;
        }

        try
        {
            using (var queue = new GpuQueue())
            {
                queue.ReleaseScene(0x7001, second);
                queue.WaitIdle();
                Assert.True(ComesToReadWithoutLookup(), "the GPU worker stayed in the space of a process that ended");

                queue.Submit(new CallbackCommand { Action = static () => { }, Space = second });
                queue.WaitIdle();
            }

            Assert.True(ComesToReadWithoutLookup(), "a GPU worker that ended still keeps the lookup on");
        }
        finally
        {
            _fixture.Memory.ReleaseSpace(second);
        }
    }

    /// <summary>A host thread that serves every process for the rest of the app (wait timeouts, kernel timers, JIT
    /// workers, the GC pacer) is started by whichever guest thread needs it first, a kernel plugin's at boot for one:
    /// it does not work in that thread's space.</summary>
    [Fact]
    public void AProcessWideHostThreadWorksInNoProcessSpace()
    {
        if (Second("process-wide") is not { } second)
        {
            return;
        }

        try
        {
            nint seen = 0;
            var thread = new Thread(() => seen = (nint)GuestMemory.Base) { IsBackground = true };
            using (AddressSpace.Enter(second))
            {
                HostThreads.StartProcessWide(thread);
            }

            Assert.True(thread.Join(s_hang));
            Assert.Equal((nint)_fixture.Memory.Primary.Base, seen);
        }
        finally
        {
            _fixture.Memory.ReleaseSpace(second);
        }
    }

    /// <summary>The uniform layout option, read by every draw: no thread static while no shader is being translated with a
    /// renderer's own options.</summary>
    [Fact]
    public void ADrawReadsTheUniformLayoutWithoutALookup()
    {
        FieldInfo scoped = typeof(ShaderGenerator).GetField("s_threadScoped", BindingFlags.Static | BindingFlags.NonPublic)!;
        bool saved = ShaderGenerator.SplitUniformSlots;
        ShaderGenerator.SplitUniformSlots = true;
        scoped.SetValue(null, true); // this thread's own options say false: only a lookup would see them
        try
        {
            Assert.True(SpinWait.SpinUntil(() => ShaderGenerator.SplitUniformSlots, s_hang), "the option is looked up per thread with no translation running");
        }
        finally
        {
            scoped.SetValue(null, false);
            ShaderGenerator.SplitUniformSlots = saved;
        }
    }

    /// <summary>The log and the F8 capture say whether the plain read is on.</summary>
    [Fact]
    public void TheReportSaysWhatAnAccessCosts()
    {
        using var harness = new HleHarness(_fixture, "spaceline");
        string line = Assert.Single(SessionReport.PeriodicLines(harness.Emu), text => text.StartsWith("PERF address spaces: ", StringComparison.Ordinal));
        Assert.Contains("threads working in another than the first", line);
        Assert.Contains("the base of a guest access costs ", line);
    }
}
