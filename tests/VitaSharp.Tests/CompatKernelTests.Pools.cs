using VitaSharp.Core.Compat.Kernel;
using static VitaSharp.Tests.AllegrexAsm;

namespace VitaSharp.Tests;

/// <summary>The compat kernel's mutexes, message boxes and memory pools: who is served and when, what comes back as a
/// thread or the object goes away, and each call's errors.</summary>
public sealed partial class CompatKernelTests
{
    private const uint Recursive = 0x200;
    private const string Light = "Kernel_Library";

    /// <summary>An unlocked mutex goes to the first that came, or to the best priority, and so does the one of a thread
    /// that ended with it.</summary>
    [Theory]
    [InlineData(0u, 1_000_000, "AB")]
    [InlineData(0u, 777, "AB")]
    [InlineData(ByPriority, 1_000_000, "BA")]
    [InlineData(ByPriority, 777, "BA")]
    public void AMutexGoesToItsNextWaiter(uint attributes, int slice, string expected)
    {
        CompatPrxBuilder program = WithObject("sceKernelCreateMutex", attributes, 1, 0);
        StartAndYield(StartAndYield(program, "A", 0x30), "B", 0x28);
        Yield(Yield(Keep(CallObject(program, "sceKernelUnlockMutex", 1))));
        Keep(CallObject(program, "sceKernelReferMutexStatus", "status"));
        Waiter(Waiter(ExitGame(program), "A", "sceKernelLockMutex", 1, 0), "B", "sceKernelLockMutexCB", 1, 0);

        Assert.Equal([0u, 0u], RunSync(program, 2, slice));
        Assert.Equal((expected, 0u, 0u), (Output, Word(program, "result A"), Word(program, "result B")));
        Assert.Equal([56u, attributes, 1u, 0u, uint.MaxValue, 0u], new[] { 0, 9, 10, 11, 12, 13 }.Select(i => Word(program, "status", i)));
    }

    /// <summary>The mutex calls' errors, the recursive count, a timeout, cancel and delete.</summary>
    [Fact]
    public void MutexCallsAnswerTheConsolesErrors()
    {
        CompatPrxBuilder program = WithObject("sceKernelCreateMutex", Recursive, 0, 0);
        Keep(CallWith(program, "sceKernelCreateMutex", A0, "name", 0x400, 0, 0));
        Keep(CallWith(program, "sceKernelCreateMutex", A0, "name", 0, 2, 0));
        Keep(CallWith(program, "sceKernelLockMutex", A0, 9999, 1, 0));
        Keep(CallObject(program, "sceKernelUnlockMutex", 1));
        Keep(CallObject(program, "sceKernelLockMutex", 0, 0));
        Keep(CallObject(program, "sceKernelLockMutex", 2, 0));
        Keep(CallObject(program, "sceKernelTryLockMutex", 1));
        Keep(CallObject(program, "sceKernelTryLockMutex", int.MaxValue));
        Keep(CallObject(program, "sceKernelUnlockMutex", 4));
        StartAndYield(program, "A", 0x30).Set(A0, 50_000).Call(Threads, "sceKernelDelayThread");
        StartAndYield(program, "B", 0x30);
        Yield(Keep(CallObject(program, "sceKernelCancelMutex", 1, "out")));
        Keep(CallObject(program, "sceKernelUnlockMutex", 1));
        Keep(CallObject(program, "sceKernelDeleteMutex"));
        Keep(CallObject(program, "sceKernelDeleteMutex"));
        Waiter(Waiter(ExitGame(program), "A", "sceKernelLockMutex", 1, "timeout"), "B", "sceKernelLockMutex", 1, 0);

        Assert.Equal(
            [
                CompatKernelError.IllegalAttributes, CompatKernelError.IllegalCount, CompatKernelError.UnknownMutexId, CompatKernelError.MutexNotLocked,
                CompatKernelError.IllegalCount, 0, 0, CompatKernelError.MutexLockOverflow, CompatKernelError.MutexUnlockUnderflow, 0, 0, 0, CompatKernelError.UnknownMutexId,
            ],
            RunSync(program, 13));
        Assert.Equal((CompatKernelError.WaitTimeout, CompatKernelError.WaitCancelled, 1u), (Word(program, "result A"), Word(program, "result B"), Word(program, "out")));
    }

    /// <summary>A light mutex lives in the title's memory, has its own errors and is served like the other.</summary>
    [Fact]
    public void ALightMutexKeepsItsStateInTheTitlesMemory()
    {
        CompatPrxBuilder program = new("sync");
        program.Address(S1, "results");
        Keep(CallWith(program, "sceKernelCreateLwMutex", A0, "area", "name", 0, 1, 0));
        program.Address(T0, "area").Code(Lw(V0, T0, 4));
        Keep(program);
        Keep(CallLight(program, "sceKernelLockLwMutex", 1, 0));
        Keep(CallLight(program, "sceKernelUnlockLwMutex", 2));
        StartAndYield(program, "A", 0x30);
        Yield(Keep(CallLight(program, "sceKernelUnlockLwMutex", 1)));
        Keep(CallLight(program, "sceKernelUnlockLwMutex", 1));
        Keep(CallLight(program, "sceKernelTryLockLwMutex_600", 1));
        Keep(CallLight(program, "sceKernelTryLockLwMutex", 1));
        Keep(CallWith(program, "sceKernelDeleteLwMutex", A0, "area"));
        Keep(CallLight(program, "sceKernelLockLwMutex", 1, 0));
        CallLight(ExitGame(program).Label("A"), "sceKernelLockLwMutex", 1, 0).Address(T0, "out").Code(Sw(V0, T0, 0));

        // it ends with the mutex: unlike the other, nobody takes it back
        program.Call(Threads, "sceKernelExitThread").Data("area", new byte[32]);

        uint[] results = RunSync(program, 10);

        Assert.Equal(0u, results[0]);
        Assert.NotEqual(0u, results[1]);
        Assert.Equal(
            [CompatKernelError.MutexAlreadyLocked + 7, CompatKernelError.IllegalCount, 0, CompatKernelError.MutexNotLocked + 7, CompatKernelError.MutexLocked + 7, CompatKernelError.MutexLocked, 0, CompatKernelError.UnknownLightMutexId],
            results[2..]);
        Assert.Equal(0u, Word(program, "out"));
    }

    /// <summary>Messages come out oldest first or best priority first; who waits gets one as it is sent.</summary>
    [Theory]
    [InlineData(0u, "first", "second")]
    [InlineData(0x400u, "second", "first")]
    public void AMessageBoxGivesItsMessagesInOrder(uint attributes, string expectedFirst, string expectedSecond)
    {
        CompatPrxBuilder program = WithObject("sceKernelCreateMbx", attributes, 0);
        StartAndYield(program, "A", 0x30);
        Yield(Keep(CallObject(program, "sceKernelSendMbx", "third")));
        Keep(CallObject(program, "sceKernelSendMbx", "first"));
        Keep(CallObject(program, "sceKernelSendMbx", "second"));
        Keep(CallObject(program, "sceKernelSendMbx", "second"));
        Keep(CallObject(program, "sceKernelReferMbxStatus", "status"));
        Keep(CallObject(program, "sceKernelReceiveMbx", "one", 0));
        Keep(CallObject(program, "sceKernelPollMbx", "two"));
        Keep(CallObject(program, "sceKernelPollMbx", "two"));
        Keep(CallObject(program, "sceKernelReceiveMbxCB", "out", "timeout"));
        StartAndYield(program, "B", 0x30);
        Yield(Keep(CallObject(program, "sceKernelCancelReceiveMbx", "timeout")));
        Keep(CallObject(program, "sceKernelDeleteMbx"));
        Keep(CallObject(program, "sceKernelSendMbx", "first"));
        Waiter(Waiter(ExitGame(program), "A", "sceKernelReceiveMbx", "out", 0), "B", "sceKernelReceiveMbx", "out", 0)
            .Data("first", [0, 0, 0, 0, 9, 0, 0, 0]).Data("second", [0, 0, 0, 0, 3, 0, 0, 0]).Data("third", new byte[8]).Data("one", new byte[4]).Data("two", new byte[4]);

        Assert.Equal(
            [0, 0, 0, CompatKernelError.DuplicateMessage, 0, 0, 0, CompatKernelError.NoMessage, CompatKernelError.WaitTimeout, 0, 0, CompatKernelError.UnknownMessageBoxId],
            RunSync(program, 12));
        Assert.Equal(FirstModule + program.OffsetOf("third"), Word(program, "out"));
        Assert.Equal((FirstModule + program.OffsetOf(expectedFirst), FirstModule + program.OffsetOf(expectedSecond)), (Word(program, "one"), Word(program, "two")));
        Assert.Equal([52u, 0u, 2u, Word(program, "one")], new[] { 0, 10, 11, 12 }.Select(i => Word(program, "status", i)));
        Assert.Equal(("AB", 0u, CompatKernelError.WaitCancelled, 1u), (Output, Word(program, "result A"), Word(program, "result B"), Word(program, "timeout")));
    }

    /// <summary>A fixed pool: each block once, the freed one to who waits for it, and the memory back with the pool.</summary>
    [Fact]
    public void AFixedPoolGivesItsBlocks()
    {
        CompatPrxBuilder program = WithObject("sceKernelCreateFpl", 2, 0, 10, 2, 0);
        Keep(CallWith(program, "sceKernelCreateFpl", A0, "name", 2, 0x200, 10, 2, 0));
        Keep(CallWith(program, "sceKernelCreateFpl", A0, "name", 2, 0, 0, 2, 0));
        Keep(CallWith(program, "sceKernelCreateFpl", A0, "name", 1, 0, 10, 2, 0));
        Keep(CallObject(program, "sceKernelAllocateFpl", "one", 0));
        Keep(CallObject(program, "sceKernelTryAllocateFpl", "two"));
        Keep(CallObject(program, "sceKernelTryAllocateFpl", "two"));
        Keep(CallObject(program, "sceKernelReferFplStatus", "status"));
        StartAndYield(program, "A", 0x30);
        Yield(Keep(CallObjectWithWord(program, "sceKernelFreeFpl", "one")));
        Keep(CallObject(program, "sceKernelAllocateFpl", "two", "timeout"));
        Keep(CallObject(program, "sceKernelFreeFpl", "name"));
        Keep(CallObject(program, "sceKernelDeleteFpl"));
        Keep(CallObject(program, "sceKernelDeleteFpl"));
        Waiter(ExitGame(program), "A", "sceKernelAllocateFpl", "out", 0).Data("one", new byte[4]).Data("two", new byte[4]);

        Assert.Equal(
            [
                CompatKernelError.IllegalAttributes, CompatKernelError.IllegalMemorySize, CompatKernelError.IllegalPermission, 0, 0, CompatKernelError.NoMemory, 0, 0,
                CompatKernelError.WaitTimeout, CompatKernelError.IllegalMemoryBlock, 0, CompatKernelError.UnknownFixedPoolId,
            ],
            RunSync(program, 12));
        Assert.Equal(("A", 0u, Word(program, "one"), Word(program, "one") + 12), (Output, Word(program, "result A"), Word(program, "out"), Word(program, "two")));
        Assert.Equal([56u, 0u, 10u, 2u, 0u, 0u], new[] { 0, 9, 10, 11, 12, 13 }.Select(i => Word(program, "status", i)));
        Assert.True(_kernel.UserPartition.TryAllocateAt(Word(program, "one"), 4));
    }

    /// <summary>A variable pool: pieces from its end, 8 bytes in front of each; the first that waits holds the others
    /// back, and freed neighbours are one piece again.</summary>
    [Fact]
    public void AVariablePoolGivesItsPieces()
    {
        CompatPrxBuilder program = WithObject("sceKernelCreateVpl", 2, 0, 0x100, 0);
        Keep(CallWith(program, "sceKernelCreateVpl", A0, "name", 2, 0, 0, 0));
        Keep(CallObject(program, "sceKernelAllocateVpl", 0xE1, "one", 0));
        Keep(CallObject(program, "sceKernelAllocateVpl", 0x50, "one", 0));
        Keep(CallObject(program, "sceKernelTryAllocateVpl", 0x41, "two"));
        Keep(CallObject(program, "sceKernelTryAllocateVpl", 0x50, "out"));
        Keep(CallObject(program, "sceKernelReferVplStatus", "status"));
        StartAndYield(StartAndYield(program, "A", 0x30), "B", 0x28);
        Yield(Keep(CallObjectWithWord(program, "sceKernelFreeVpl", "one")));
        Yield(Print(program, "text m", 1));
        Yield(Keep(CallObjectWithWord(program, "sceKernelFreeVpl", "two")));
        Keep(CallObject(program, "sceKernelFreeVpl", "name"));
        Keep(CallObject(program, "sceKernelDeleteVpl"));
        Keep(CallObject(program, "sceKernelDeleteVpl"));
        Waiter(Waiter(ExitGame(program), "A", "sceKernelAllocateVpl", 0xA0, "out", 0), "B", "sceKernelAllocateVpl", 0x18, "out", 0)
            .Text("text m", "m").Data("one", new byte[4]).Data("two", new byte[4]);

        Assert.Equal(
            [
                CompatKernelError.IllegalMemorySize, CompatKernelError.IllegalMemorySize, 0, 0, CompatKernelError.NoMemory, 0, 0, 0, CompatKernelError.IllegalMemoryBlock, 0,
                CompatKernelError.UnknownVariablePoolId,
            ],
            RunSync(program, 11));
        Assert.Equal(("mBA", 0u, 0u), (Output, Word(program, "result A"), Word(program, "result B")));

        // 0x50 and 0x48 bytes with their 8 in front, from the end (the last 8 are the pool's own)
        Assert.Equal((0xA8u, 0x58u), (Word(program, "one") & 0xFF, Word(program, "two") & 0xFF));
        Assert.Equal([52u, 0u, 0xE0u, 0x38u, 0u], new[] { 0, 9, 10, 11, 12 }.Select(i => Word(program, "status", i)));
    }

    private static CompatPrxBuilder CallLight(CompatPrxBuilder program, string function, params object[] arguments)
    {
        program.Address(A0, "area");
        for (int i = 0; i < arguments.Length; i++)
        {
            program.Set(A1 + i, Convert.ToUInt32(arguments[i], null));
        }

        return program.Call(Light, function);
    }

    /// <summary>function(the object, the word at a label)</summary>
    private static CompatPrxBuilder CallObjectWithWord(CompatPrxBuilder program, string function, string label)
    {
        return program.Address(A0, "object").Address(A1, label).Code(Lw(A0, A0, 0), Lw(A1, A1, 0)).Call(Threads, function);
    }
}
