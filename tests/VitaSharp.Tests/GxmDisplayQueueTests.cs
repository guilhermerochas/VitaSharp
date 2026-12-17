using VitaSharp.Core.Gpu;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Memory;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// The display queue of libgxm: sceGxmDisplayQueueAddEntry returns once fewer than displayQueueMaxPendingCount entries are
/// pending, and an entry is pending until its callback has returned (firmware 3.74, libgxm_es4: the read index moves after
/// the callback); the callbacks run one at a time in the order the entries were added, each with its own copy of the data.
/// </summary>
[Collection("guest")]
public sealed class GxmDisplayQueueTests(GuestMemoryFixture fx)
{
    private sealed class NoBackend : IGpuBackend
    {
        public void Execute(GpuCommand command)
        {
        }

        public void Idle()
        {
        }

        public void Dispose()
        {
        }
    }

    /// <summary>A pending count of 1 (Jak and Daxter Collection): the second entry is accepted once the first one's
    /// callback has returned.</summary>
    [Fact]
    public void OnePendingEntryIsQueuedAndTheCallbacksKeepTheirOrder() => AtMostThePendingCountIsQueuedAndTheCallbacksKeepTheirOrder(1);

    private const int FirstCore = 0x10000;

    /// <summary>
    /// The wait for the callback is a thread manager wait of the caller (libgxm 3.74: sceKernelWaitEventFlag on
    /// "SceGxmDisplayQueueComplete"), as in Jak and Daxter Collection, whose F3DPlaybackThread (priority 129) waits there
    /// while main (160) and GOAL (140) go on: another thread on the caller's only core, made ready by the callback while
    /// the caller waits, runs during the wait whatever its priority, sees the caller waiting on that flag, and the call
    /// returns only after the callback has. Order of events: entry 2 called, the other thread ran, callback 1 returned,
    /// entry 2 returned.
    /// </summary>
    [Theory]
    [InlineData(129, 160)]
    [InlineData(160, 129)]
    public void AnotherThreadRunsWhileTheGameWaitsForTheCallbackOfAPendingCountOf1(int gamePriority, int otherPriority)
    {
        using var harness = new HleHarness(fx, "gxmdq");
        harness.Emu.Gpu.Backend = new NoBackend();
        Gxm gxm = harness.Module<Gxm>();
        var events = new List<string>();
        int otherRan = 0, callbacks = 0, entry2Returned = 0;
        VitaSharp.Core.Kernel.GuestThread? game = null;
        using var wake = new ManualResetEventSlim(false);
        void Record(string what)
        {
            lock (events)
            {
                events.Add(what);
            }
        }

        uint callback = new VitaSharp.Core.Hle.HleGuestStubs(gxm, "gxmdq").Host("display callback", c =>
        {
            uint entry = GuestMemory.R32(c.Gpr(0));
            if (entry == 1)
            {
                // once the game waits (or got past the limit, wrong), wake the other thread and hold this callback until it
                // ran: on the game's core, it runs only if the game's thread let that core go
                using (VitaSharp.Core.Kernel.Scheduler.Block())
                {
                    Until(() => Volatile.Read(ref entry2Returned) != 0 || game is { Status: VitaSharp.Core.Kernel.ThreadStatus.Waiting }, "the game to wait for this callback");
                    wake.Set();
                    Until(() => Volatile.Read(ref otherRan) != 0, "the other thread to run while the game waits");
                }
            }

            Record($"callback {entry} returned");
            Interlocked.Increment(ref callbacks);
            c.Return(0);
        });
        uint parameters = harness.Alloc(0x14), word = harness.Word(0);
        GuestMemory.W32(parameters + 4, 1);
        GuestMemory.W32(parameters + 8, callback);
        GuestMemory.W32(parameters + 12, 4);
        GuestMemory.W32(parameters + 16, 0x200000);
        Assert.Equal(0, Call(gxm, "sceGxmInitialize", parameters));
        try
        {
            Assert.Equal(0, Call(gxm, "sceGxmSyncObjectCreate", new Ptr<uint>(word)));
            uint first = GuestMemory.R32(word);
            Assert.Equal(0, Call(gxm, "sceGxmSyncObjectCreate", new Ptr<uint>(word)));
            uint second = GuestMemory.R32(word);
            uint data = harness.Word(0);
            harness.Emu.Running = true;
            string? seen = null;
            GuestRun gameRun = harness.Start(self =>
            {
                game = self;
                GuestMemory.W32(data, 1);
                Assert.Equal(0, Call(gxm, "sceGxmDisplayQueueAddEntry", first, second, data));
                // the other thread starts on this core and can only run while this one waits (or after it ended)
                GuestRun other = harness.Start(_ =>
                {
                    using (VitaSharp.Core.Kernel.Scheduler.Block())
                    {
                        wake.Wait();
                    }

                    VitaSharp.Core.Kernel.GuestThread waiting = game!;
                    seen = $"{waiting.Status} on '{waiting.WaitingOn}', {Volatile.Read(ref callbacks)} callbacks returned";
                    Record("other thread ran");
                    Volatile.Write(ref otherRan, 1);
                }, "other", otherPriority, FirstCore);
                GuestMemory.W32(data, 2);
                Record("entry 2 called");
                Assert.Equal(0, Call(gxm, "sceGxmDisplayQueueAddEntry", second, first, data));
                Record("entry 2 returned");
                Volatile.Write(ref entry2Returned, 1);
                Assert.Equal(0, Call(gxm, "sceGxmDisplayQueueFinish"));
                harness.Join(other);
            }, "game", gamePriority, FirstCore);
            harness.Join(gameRun);
            Assert.Equal("Waiting on 'eventflag SceGxmDisplayQueueComplete', 0 callbacks returned", seen);
            Assert.Equal(["entry 2 called", "other thread ran", "callback 1 returned", "entry 2 returned"], events.Where(e => e != "callback 2 returned"));
            Assert.Contains("callback 2 returned", events);
        }
        finally
        {
            harness.Emu.Running = false;
            Call(gxm, "sceGxmTerminate");
            harness.Emu.Gpu.WaitIdle();
            harness.Emu.Gpu.Backend = null;
        }
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public void AtMostThePendingCountIsQueuedAndTheCallbacksKeepTheirOrder(int limit)
    {
        using var harness = new HleHarness(fx, "gxmdq");
        harness.Emu.Gpu.Backend = new NoBackend();
        Gxm gxm = harness.Module<Gxm>();
        int total = limit + 3, calling = 0, returned = 0;
        Thread? adder = null;
        var order = new List<uint>();
        var returnedDuring = new List<int>();
        uint callback = new VitaSharp.Core.Hle.HleGuestStubs(gxm, "gxmdq").Host("display callback", c =>
        {
            order.Add(GuestMemory.R32(c.Gpr(0)));
            if (order.Count == 1)
            {
                // hold the first callback until the game got past the limit (wrong) or stays blocked in the call after it
                int blocked = 0;
                using (VitaSharp.Core.Kernel.Scheduler.Block())
                {
                    Until(() =>
                    {
                        bool waiting = Volatile.Read(ref calling) == limit + 1 && (adder!.ThreadState & ThreadState.WaitSleepJoin) != 0;
                        blocked = waiting ? blocked + 1 : 0;
                        return Volatile.Read(ref returned) > limit || blocked >= 5;
                    }, "the game to fill the display queue");
                }
            }

            returnedDuring.Add(Volatile.Read(ref returned));
            c.Return(0);
        });
        uint parameters = harness.Alloc(0x14), word = harness.Word(0);
        GuestMemory.W32(parameters + 4, (uint)limit);
        GuestMemory.W32(parameters + 8, callback);
        GuestMemory.W32(parameters + 12, 4);
        GuestMemory.W32(parameters + 16, 0x200000);
        Assert.Equal(0, Call(gxm, "sceGxmInitialize", parameters));
        try
        {
            Assert.Equal(0, Call(gxm, "sceGxmSyncObjectCreate", new Ptr<uint>(word)));
            uint first = GuestMemory.R32(word);
            Assert.Equal(0, Call(gxm, "sceGxmSyncObjectCreate", new Ptr<uint>(word)));
            uint second = GuestMemory.R32(word);
            uint data = harness.Word(0);
            harness.Emu.Running = true;
            harness.OnGuest(_ =>
            {
                adder = Thread.CurrentThread;
                for (int entry = 1; entry <= total; entry++)
                {
                    GuestMemory.W32(data, (uint)entry); // the same word for every entry: each has a copy of its own
                    Volatile.Write(ref calling, entry);
                    Assert.Equal(0, Call(gxm, "sceGxmDisplayQueueAddEntry", entry % 2 == 0 ? first : second, entry % 2 == 0 ? second : first, data));
                    Volatile.Write(ref returned, entry);
                }

                Assert.Equal(0, Call(gxm, "sceGxmDisplayQueueFinish"));
            });
            Assert.Equal(Enumerable.Range(1, total).Select(i => (uint)i), order);
            for (int i = 0; i < total; i++)
            {
                Assert.True(returnedDuring[i] <= i + limit, $"{returnedDuring[i]} entries accepted before callback {i + 1} returned, with {limit} pending at most");
            }
        }
        finally
        {
            harness.Emu.Running = false;
            Call(gxm, "sceGxmTerminate");
            harness.Emu.Gpu.WaitIdle();
            harness.Emu.Gpu.Backend = null;
        }
    }

    /// <summary>The thread of a display queue that was terminated during its last callback ends after it, and takes no entry
    /// of the queue of the next sceGxmInitialize. The test game's display_queue_2_pending_limit saw both threads deliver: 5
    /// frames in 8 vblanks instead of 10.</summary>
    [Fact]
    public void TheThreadOfATerminatedQueueTakesNoEntryOfTheNextOne()
    {
        using var harness = new HleHarness(fx, "gxmdq");
        harness.Emu.Gpu.Backend = new NoBackend();
        Gxm gxm = harness.Module<Gxm>();
        VitaSharp.Core.Kernel.GuestThread? old = null;
        using var release = new ManualResetEventSlim(false);
        uint callback = new VitaSharp.Core.Hle.HleGuestStubs(gxm, "gxmdq").Host("display callback", c =>
        {
            Volatile.Write(ref old, VitaSharp.Core.Kernel.GuestThread.Current);
            using (VitaSharp.Core.Kernel.Scheduler.Block())
            {
                release.Wait();
            }

            c.Return(0);
        });
        uint parameters = harness.Alloc(0x14), word = harness.Word(0);
        GuestMemory.W32(parameters + 4, 2);
        GuestMemory.W32(parameters + 8, callback);
        GuestMemory.W32(parameters + 12, 4);
        GuestMemory.W32(parameters + 16, 0x200000);
        Assert.Equal(0, Call(gxm, "sceGxmInitialize", parameters));
        try
        {
            Assert.Equal(0, Call(gxm, "sceGxmSyncObjectCreate", new Ptr<uint>(word)));
            uint first = GuestMemory.R32(word);
            Assert.Equal(0, Call(gxm, "sceGxmSyncObjectCreate", new Ptr<uint>(word)));
            uint second = GuestMemory.R32(word);
            harness.Emu.Running = true;
            harness.OnGuest(_ => Assert.Equal(0, Call(gxm, "sceGxmDisplayQueueAddEntry", first, second, harness.Word(1))));
            Until(() => Volatile.Read(ref old) != null, "the first callback");
            Assert.Equal(0, Call(gxm, "sceGxmTerminate"));
            Assert.Equal(0, Call(gxm, "sceGxmInitialize", parameters));
            release.Set();
            Until(() => !old!.IsLive, "the thread of the terminated queue to end");
        }
        finally
        {
            release.Set();
            harness.Emu.Running = false;
            Call(gxm, "sceGxmTerminate");
            harness.Emu.Gpu.WaitIdle();
            harness.Emu.Gpu.Backend = null;
        }
    }
}
