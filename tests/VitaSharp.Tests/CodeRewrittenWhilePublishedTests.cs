using VitaSharp.Core.Cpu;
using VitaSharp.Core.Cpu.Backends;
using VitaSharp.Core.Cpu.Native;
using VitaSharp.Core.Memory;

namespace VitaSharp.Tests;

/// <summary>
/// The guest rewrites code and drops its translations (<see cref="BlockCache.Invalidate"/>) at the moment another thread
/// makes the translation of the old code reachable (<see cref="NativeRuntime.Publish"/>): afterwards neither the
/// indirect-exit table nor an exit may lead to the old code, whichever came first. Each order is forced with the two test
/// points (<see cref="NativeRuntime.Publishing"/>, <see cref="BlockCache.NoCodeSeen"/>); no test depends on timing.
/// </summary>
[Collection("guest")]
public sealed unsafe class CodeRewrittenWhilePublishedTests(GuestMemoryFixture fixture)
{
    private const uint AddOne = 0xE2800001; // add r0, r0, #1
    private const uint AddTwo = 0xE2800002; // add r0, r0, #2
    private const uint ReturnToCaller = 0xE12FFF1E; // bx lr
    private const uint NeighbourOffset = 0x20;
    private const uint CallerOffset = 0x40;

    /// <summary>The invalidation runs whole between the publisher's check and its write to the table.</summary>
    [NativeFact]
    public void CodeRewrittenWhileItsBlockIsPublishedIsNotReached()
    {
        WithNative((code, cache) =>
        {
            Block block = Translated(cache, code);
            WhilePublishing(block, () => Rewrite(cache, code), () => Assert.True(Jit.ActivateAhead(block)));

            Assert.True(block.Invalidated);
            Assert.Equal(0, CodeInTable(cache, code));
            Assert.Equal(4u * 2, CallFourTimes(cache, code));
        });
    }

    /// <summary>The same when the dispatcher gives a block its entry back after a collision in the table.</summary>
    [NativeFact]
    public void CodeRewrittenWhileItsEntryIsGivenBackIsNotReached()
    {
        WithNative((code, cache) =>
        {
            Block block = Published(cache, code);
            EmptyEntry(cache, code);
            WhilePublishing(block, () => Rewrite(cache, code), () => NativeRuntime.Instance.Republish(block));

            Assert.Equal(0, CodeInTable(cache, code));
            Assert.Equal(4u * 2, CallFourTimes(cache, code));
        });
    }

    /// <summary>The IL backend takes the block over at that moment: an entry without code would be jumped to.</summary>
    [NativeFact]
    public void ABlockThatTiersUpWhileItsEntryIsGivenBackLeavesNoEntry()
    {
        WithNative((code, cache) =>
        {
            Block block = Published(cache, code);
            EmptyEntry(cache, code);
            WhilePublishing(block, () => NativeRuntime.Retire(block), () => NativeRuntime.Instance.Republish(block));

            Assert.False(InTable(cache, code));
        });
    }

    /// <summary>The other order: the invalidation saw a block without native code, and a JIT worker installs, publishes and
    /// links it before the block is marked. Every way a block leaves the cache, the load of a save state included.</summary>
    [NativeTheory]
    [InlineData("invalidate")]
    [InlineData("clear")]
    [InlineData("save state")]
    public void CodeInstalledWhileItsBlockIsDroppedIsNotReached(string how)
    {
        WithNative((code, cache) =>
        {
            Block block = cache.Get(code, false);
            nint* slot = NativeRuntime.Instance.AllocateSlots(1);
            int installs = 0;
            cache.NoCodeSeen = dropped =>
            {
                if (ReferenceEquals(dropped, block))
                {
                    installs++;
                    OnAnotherThread(() =>
                    {
                        Jit.Compile(block);
                        NativeRuntime.Link((nint)slot, block);
                    });
                    Assert.NotEqual(0, *slot);
                    Assert.Equal(block.NativeEntry, CodeInTable(cache, code));
                }
            };
            GuestMemory.W32(code, AddTwo);
            switch (how)
            {
                case "invalidate":
                    cache.Invalidate(code, 4);
                    break;
                case "clear":
                    cache.Clear();
                    break;
                default:
                    Assert.Equal(1, cache.Revalidate().Dropped);
                    break;
            }

            cache.NoCodeSeen = null;
            Assert.Equal(1, installs);
            Assert.True(block.Invalidated);
            Assert.Equal(0, CodeInTable(cache, code));
            Assert.Equal(0, *slot);
            Assert.Equal(4u * 2, CallFourTimes(cache, code));
        });
    }

    /// <summary>What must not change: another block's rewrite at that moment, or none, leaves the block published.</summary>
    [NativeTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void ABlockWhoseCodeStaysIsPublished(bool neighbourRewritten)
    {
        WithNative((code, cache) =>
        {
            Block neighbour = Published(cache, code + NeighbourOffset);
            Block block = Translated(cache, code);
            WhilePublishing(block, () =>
            {
                if (neighbourRewritten)
                {
                    Rewrite(cache, code + NeighbourOffset);
                }
            }, () => Assert.True(Jit.ActivateAhead(block)));

            Assert.False(block.Invalidated);
            Assert.Equal(block.NativeEntry, CodeInTable(cache, code));
            Assert.Equal(neighbourRewritten ? 0 : neighbour.NativeEntry, CodeInTable(cache, code + NeighbourOffset));
            Assert.Equal(4u, CallFourTimes(cache, code));
        });
    }

    /// <summary>The ordinary order, and a block translated ahead that is rewritten before the guest reaches it.</summary>
    [NativeTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void ARewriteAfterOrBeforeThePublicationIsSeen(bool reached)
    {
        WithNative((code, cache) =>
        {
            Block block = reached ? Published(cache, code) : Translated(cache, code);
            Rewrite(cache, code);

            Assert.True(block.Invalidated);
            Assert.False(Jit.ActivateAhead(block));
            Assert.Equal(0, CodeInTable(cache, code));
            Block again = Published(cache, code);
            Assert.NotSame(block, again);
            Assert.Equal(again.NativeEntry, CodeInTable(cache, code));
            Assert.Equal(4u * 2, CallFourTimes(cache, code));
        });
    }

    /// <summary>How often it happens in a game is in the log and the F8 report.</summary>
    [NativeFact]
    public void TheReportCountsTheBlocksRewrittenWhilePublished()
    {
        Assert.Contains("rewritten while published", NativeX64Compiler.Report());
    }

    private static Block Translated(BlockCache cache, uint code)
    {
        Block block = cache.Get(code, false);
        Assert.True(Jit.CompileAheadOne(block, 1, speculative: false));
        Assert.Equal(Jit.AheadPending, block.JitState);
        return block;
    }

    private static Block Published(BlockCache cache, uint code)
    {
        Block block = Translated(cache, code);
        Assert.True(Jit.ActivateAhead(block));
        Assert.Equal(block.NativeEntry, CodeInTable(cache, code));
        return block;
    }

    private static void Rewrite(BlockCache cache, uint code)
    {
        GuestMemory.W32(code, AddTwo);
        cache.Invalidate(code, 4);
    }

    /// <summary>Runs <paramref name="publish"/>; once, between its check and its write, <paramref name="meanwhile"/> runs
    /// from start to end on another thread. The runtime is the process's: only <paramref name="block"/> counts.</summary>
    private static void WhilePublishing(Block block, Action meanwhile, Action publish)
    {
        NativeRuntime runtime = NativeRuntime.Instance;
        int times = 0;
        runtime.Publishing = published =>
        {
            if (ReferenceEquals(published, block) && times++ == 0)
            {
                OnAnotherThread(meanwhile);
            }
        };
        try
        {
            publish();
        }
        finally
        {
            runtime.Publishing = null;
        }

        Assert.Equal(1, times);
    }

    private static void OnAnotherThread(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception e)
            {
                failure = e;
            }
        });
        thread.Start();
        thread.Join();
        Assert.Null(failure);
    }

    /// <summary>The table's entry for ARM code at <paramref name="code"/>, wherever it is; null when there is none.</summary>
    private static NativeRuntime.DispatchEntry* EntryOf(BlockCache cache, uint code)
    {
        var table = (NativeRuntime.DispatchEntry*)cache.DispatchTable;
        for (int i = 0; i < 1 << NativeRuntime.DispatchBits; i++)
        {
            if (table[i].Key == code)
            {
                return table + i;
            }
        }

        return null;
    }

    private static bool InTable(BlockCache cache, uint code) => EntryOf(cache, code) != null;

    private static nint CodeInTable(BlockCache cache, uint code)
    {
        NativeRuntime.DispatchEntry* entry = EntryOf(cache, code);
        return entry == null ? 0 : entry->Code;
    }

    /// <summary>As after another block whose address maps to the same entry took it.</summary>
    private static void EmptyEntry(BlockCache cache, uint code)
    {
        NativeRuntime.DispatchEntry* entry = EntryOf(cache, code);
        Assert.True(entry != null);
        entry->Key = NativeRuntime.NoKey;
    }

    /// <summary>Guest code that calls <paramref name="code"/> four times through a register, its own blocks compiled (the
    /// call goes through the table): R0 at the end, from 0.</summary>
    private static uint CallFourTimes(BlockCache cache, uint code)
    {
        uint caller = code + CallerOffset;
        Published(cache, caller);
        Published(cache, caller + 4);
        using var core = new CpuCore(cache);
        CpuState* state = core.State;
        state->R[0] = 0;
        state->R[4] = code;
        state->R[5] = 4;
        state->R[15] = caller;
        state->Thumb = 0;
        Assert.Equal(ExitReason.Svc, core.Run());
        return state->R[0];
    }

    private void WithNative(Action<uint, BlockCache> body)
    {
        uint code = fixture.Memory.Alloc(0x1000, "rewritten while published");
        foreach (uint function in new[] { code, code + NeighbourOffset })
        {
            GuestMemory.W32(function, AddOne);
            GuestMemory.W32(function + 4, ReturnToCaller);
        }

        GuestMemory.W32(code + CallerOffset, 0xE12FFF34); // loop: blx r4
        GuestMemory.W32(code + CallerOffset + 4, 0xE2555001); // subs r5, r5, #1
        GuestMemory.W32(code + CallerOffset + 8, 0x1AFFFFFC); // bne loop
        GuestMemory.W32(code + CallerOffset + 12, 0xEF000042); // svc #0x42

        using JitTestState.Scope jitOn = JitTestState.Enable();
        string oldMode = Jit.Mode;
        long oldRate = CpuCore.InstructionsPerSecond;
        CpuCore.InstructionsPerSecond = 0;
        try
        {
            Assert.True(Jit.Select("native"));
            body(code, new BlockCache());
        }
        finally
        {
            CpuCore.InstructionsPerSecond = oldRate;
            Jit.Select(oldMode);
            fixture.Memory.Free(code);
        }
    }
}
