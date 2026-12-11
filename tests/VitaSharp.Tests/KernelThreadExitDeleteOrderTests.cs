using VitaSharp.Core;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// The end of a thread that calls sceKernelExitDeleteThread against the thread waiting for it (sceKernelWaitThreadEnd):
/// the stack and TLS go back to the allocator before the waiter wakes, so what the waiter allocates next does not
/// depend on how fast the ending host thread is. Before, the waiter was woken first and the stack went back only after
/// the end's log line; on a phone a kernel plugin's start allocated its exception data in that window, every later
/// kernel module loaded 0x8000 higher, and the save state of that boot was refused for one boot in five ("1 module(s)
/// of the state are not loaded the same way here"). The Vita (FW 3.74 threadmgr) puts an exit-deleted thread on a
/// deferred delete list and wakes the waiters; freeing first is one order the console allows, and the only one a save
/// state can rely on. The ending host thread is held right after the wake (<see cref="GuestThread.EndWokeWaiters"/>),
/// as a slow host holds it, with events and no clock.
/// </summary>
[Collection("guest")]
public sealed class KernelThreadExitDeleteOrderTests(GuestMemoryFixture fixture) : IDisposable
{
    private const uint EndingStack = 0x8000;
    private const int EndStatus = 0x55;
    private const int HangMs = 120_000;
    private readonly HleHarness _harness = new(fixture, "exitdelorder");

    public void Dispose()
    {
        GuestThread.EndWokeWaiters = null;
        _harness.Dispose();
    }

    private Emulator KernelProcess => _harness.Emu.Vita.KernelProcessFor(_harness.Emu);

    /// <summary>What the waiting thread saw: the wait's result and status word, and what it allocated after it.</summary>
    private sealed class Seen
    {
        public int WaitResult = -1;
        public int Status = -1;
        public uint Allocated;
        public uint AllocatedAfterDelete;
        public int DeleteResult = -1;
        public int SecondWaitResult;
        public uint EndingStackAddr;
    }

    private static uint AllocIn(Emulator process, MemoryRegion region, string name)
    {
        if (region == MemoryRegion.Kernel)
        {
            using ProcessScope.PidScope kernelScope = ProcessScope.Enter(KernelSpace.KernelPid);
            return process.Memory.Alloc(EndingStack, name, region);
        }

        using ProcessScope.Scope scope = ProcessScope.Enter(process);
        return process.Memory.Alloc(EndingStack, name, region);
    }

    private static void FreeIn(Emulator process, MemoryRegion region, uint address)
    {
        if (address == 0)
        {
            return;
        }

        if (region == MemoryRegion.Kernel)
        {
            using ProcessScope.PidScope kernelScope = ProcessScope.Enter(KernelSpace.KernelPid);
            process.Memory.Free(address);
            return;
        }

        using ProcessScope.Scope scope = ProcessScope.Enter(process);
        process.Memory.Free(address);
    }

    /// <summary>
    /// A creator thread of <paramref name="process"/> starts a thread with a 0x8000 stack that ends with
    /// <paramref name="delete"/> (sceKernelExitDeleteThread or sceKernelExitThread) once the creator waits for its end;
    /// the ending host thread is held after the wake until the creator has allocated 0x8000 in
    /// <paramref name="region"/>. Without delete, the creator then deletes the thread and allocates again.
    /// </summary>
    private Seen Run(Emulator process, ThreadMgr threadMgr, MemoryRegion region, bool delete, string waitName)
    {
        var seen = new Seen();
        using var creatorAllocated = new ManualResetEventSlim();
        Exception? failure = null;
        uint statusWord = AllocIn(process, region, "test:end status");
        GuestThread creator = process.Kernel.CreateThread("creator", 0, 0x10000100, 0x4000, 0, 0x70000);
        GuestThread ending = process.Kernel.CreateThread("ending", 0, 0x10000100, EndingStack, 0, 0x70000);
        seen.EndingStackAddr = ending.StackAddr;
        ending.HostBody = _ =>
        {
            // ends only once the creator waits for the end (no clock: its status)
            Until(() => creator.Status == ThreadStatus.Waiting || creatorAllocated.IsSet, "the creator's wait");
            throw new GuestThreadExitException(EndStatus, delete);
        };
        GuestThread.EndWokeWaiters = thread =>
        {
            if (ReferenceEquals(thread, ending))
            {
                creatorAllocated.Wait(HangMs);
            }
        };
        creator.HostBody = self =>
        {
            try
            {
                Assert.Equal(0, ending.Start(0, 0, self));
                seen.WaitResult = Call(threadMgr, waitName, ending.Uid, new Ptr<int>(statusWord), new Ptr<uint>(0));
                seen.Status = (int)GuestMemory.R32(statusWord);
                seen.Allocated = AllocIn(process, region, "test:after the end");
                if (!delete)
                {
                    seen.DeleteResult = Call(threadMgr, "sceKernelDeleteThread", ending.Uid);
                    seen.AllocatedAfterDelete = AllocIn(process, region, "test:after the delete");
                }
            }
            catch (Exception e)
            {
                failure = e;
            }
            finally
            {
                creatorAllocated.Set();
            }
        };

        Assert.Equal(0, creator.Start(0, 0));
        Assert.True(creator.WaitForExit(HangMs), "the creator did not finish");
        Assert.True(ending.WaitForExit(HangMs), "the ending thread did not finish");
        GuestThread.EndWokeWaiters = null;
        if (delete)
        {
            seen.SecondWaitResult = Call(threadMgr, waitName, ending.Uid, new Ptr<int>(statusWord), new Ptr<uint>(0));
        }

        process.Kernel.DeleteThread(creator);
        FreeIn(process, region, seen.Allocated);
        FreeIn(process, region, seen.AllocatedAfterDelete);
        FreeIn(process, region, statusWord);
        if (failure != null)
        {
            throw new Xunit.Sdk.XunitException(failure.ToString());
        }

        return seen;
    }

    /// <summary>The case of the refused states: a kernel thread ends with sceKernelExitDeleteThread; its creator, woken
    /// from ksceKernelWaitThreadEnd, allocates kernel memory of the stack's size and gets the stack's own place, even
    /// while the ending host thread is still held after the wake.</summary>
    [Fact]
    public void AnExitDeletedKernelThreadsStackIsFreeWhenItsWaiterWakes()
    {
        Emulator kernel = KernelProcess;
        Seen seen = Run(kernel, kernel.Hle.Modules.OfType<ThreadMgr>().Single(), MemoryRegion.Kernel, delete: true, "ksceKernelWaitThreadEnd");

        Assert.Equal(SceError.OK, seen.WaitResult);
        Assert.Equal(EndStatus, seen.Status);
        Assert.True(seen.Allocated == seen.EndingStackAddr,
            $"the waiter's 0x{EndingStack:X} block is at 0x{seen.Allocated:X8}, not at the ended thread's stack 0x{seen.EndingStackAddr:X8}: the stack was still held when the waiter woke");
    }

    /// <summary>The same in a game's process (user memory, sceKernelWaitThreadEnd): the same contract.</summary>
    [Fact]
    public void AnExitDeletedUserThreadsStackIsFreeWhenItsWaiterWakes()
    {
        Seen seen = Run(_harness.Emu, _harness.Module<ThreadMgr>(), MemoryRegion.User, delete: true, "sceKernelWaitThreadEnd");

        Assert.Equal(SceError.OK, seen.WaitResult);
        Assert.Equal(EndStatus, seen.Status);
        Assert.Equal(seen.EndingStackAddr, seen.Allocated);
    }

    /// <summary>After the end the thread is gone: a second wait for it is UNKNOWN_THREAD_ID, as after any delete.</summary>
    [Fact]
    public void AnExitDeletedThreadIsUnknownToALaterWait()
    {
        Emulator kernel = KernelProcess;
        Seen seen = Run(kernel, kernel.Hle.Modules.OfType<ThreadMgr>().Single(), MemoryRegion.Kernel, delete: true, "ksceKernelWaitThreadEnd");

        Assert.Equal(SceError.UNKNOWN_THREAD_ID, seen.SecondWaitResult);
    }

    /// <summary>F8: the end's log line of an exit-deleted thread says its stack went back before the waiters woke; a
    /// thread ended without delete says nothing of it (its stack stays until sceKernelDeleteThread).</summary>
    [Fact]
    public void TheEndLineSaysWhenTheStackWasFreed()
    {
        Emulator kernel = KernelProcess;
        ThreadMgr threadMgr = kernel.Hle.Modules.OfType<ThreadMgr>().Single();
        List<string> deleted = LogCapture.Lines(LogLevel.Info, () => Run(kernel, threadMgr, MemoryRegion.Kernel, delete: true, "ksceKernelWaitThreadEnd"));
        List<string> kept = LogCapture.Lines(LogLevel.Info, () => Run(kernel, threadMgr, MemoryRegion.Kernel, delete: false, "ksceKernelWaitThreadEnd"));

        string deletedEnd = Assert.Single(deleted, line => line.StartsWith("Thread 'ending'", StringComparison.Ordinal) && line.Contains("exited", StringComparison.Ordinal));
        Assert.Contains("(deleted, stack freed before the waiters woke)", deletedEnd, StringComparison.Ordinal);
        string keptEnd = Assert.Single(kept, line => line.StartsWith("Thread 'ending'", StringComparison.Ordinal) && line.Contains("exited", StringComparison.Ordinal));
        Assert.DoesNotContain("stack freed", keptEnd, StringComparison.Ordinal);
    }

    /// <summary>What must not change: a thread that ends with sceKernelExitThread keeps its stack until it is deleted
    /// (the creator's block goes elsewhere, the waiter reads the exit status); sceKernelDeleteThread then gives it back
    /// and the next block of that size takes its place.</summary>
    [Fact]
    public void AThreadEndedWithoutDeleteKeepsItsStackUntilDeleted()
    {
        Emulator kernel = KernelProcess;
        Seen seen = Run(kernel, kernel.Hle.Modules.OfType<ThreadMgr>().Single(), MemoryRegion.Kernel, delete: false, "ksceKernelWaitThreadEnd");

        Assert.Equal(SceError.OK, seen.WaitResult);
        Assert.Equal(EndStatus, seen.Status);
        Assert.NotEqual(seen.EndingStackAddr, seen.Allocated);
        Assert.Equal(SceError.OK, seen.DeleteResult);
        Assert.Equal(seen.EndingStackAddr, seen.AllocatedAfterDelete);
    }

    /// <summary>The same in a game's process.</summary>
    [Fact]
    public void AUserThreadEndedWithoutDeleteKeepsItsStackUntilDeleted()
    {
        Seen seen = Run(_harness.Emu, _harness.Module<ThreadMgr>(), MemoryRegion.User, delete: false, "sceKernelWaitThreadEnd");

        Assert.Equal(SceError.OK, seen.WaitResult);
        Assert.Equal(EndStatus, seen.Status);
        Assert.NotEqual(seen.EndingStackAddr, seen.Allocated);
        Assert.Equal(SceError.OK, seen.DeleteResult);
        Assert.Equal(seen.EndingStackAddr, seen.AllocatedAfterDelete);
    }
}
