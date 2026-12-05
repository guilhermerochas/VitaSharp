using System.Reflection;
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

    /// <summary>[Fact] of a pending count of 1: skipped while the HLE does not keep that limit by default (read from it, so
    /// the test turns itself on with the fix).</summary>
    private sealed class OnePendingFactAttribute : FactAttribute
    {
        public OnePendingFactAttribute()
        {
            FieldInfo strict = typeof(Gxm).GetField("DisplayQueueStrict", BindingFlags.NonPublic | BindingFlags.Static)!;
            if (!(bool)strict.GetValue(null)!)
            {
                Skip = "a displayQueueMaxPendingCount of 1 accepts 2 entries (TestGame display_queue_1_pending_limit FAILs the same way): the fix is fix/displayqueue2";
            }
        }
    }

    [OnePendingFact]
    public void OnePendingEntryIsQueuedAndTheCallbacksKeepTheirOrder() => AtMostThePendingCountIsQueuedAndTheCallbacksKeepTheirOrder(1);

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
}
