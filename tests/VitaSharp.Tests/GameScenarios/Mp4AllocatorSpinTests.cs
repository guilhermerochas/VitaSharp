using VitaSharp.Core.Hle;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Loader;
using VitaSharp.Core.Memory;
using Xunit;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests.GameScenarios;

/// <summary>
/// Game scenario (catalogue: .claude/banco-jogos/cenarios.md, "MGS2", PCSE00020): the movie after "Start Game" is
/// opened with sceMp4OpenFile and the game's own file callbacks {arg, open, close, readOffset, size}. The game's
/// readOffset gets its buffer from the game's allocator, which spins with no wait: lock the allocator's lwmutex, look
/// for a free block, unlock, again (the F8 "busy loop" line of the capture: sceKernelLockLwMutex /
/// sceKernelUnlockLwMutex2 in a loop, since-hle 0). Memory comes back only when another thread of the game frees it,
/// and that happens only after sceMp4OpenFile has returned to its caller. On the console (libscemp4 3.74) OpenFile
/// calls only `open` on the caller's thread and creates the "avPlayer FileStreaming" thread, which calls size /
/// readOffset in blocks of 0x10000; so OpenFile returns, the game frees, and the spinning reader gets its memory. Reading
/// inside OpenFile on the caller's thread never ended (the game stayed on the logo).
/// Here readOffset is guest ARM code that spins on a real lwmutex through HLE calls with no wait; the memory is freed
/// by a separate guest thread once the caller is back from OpenFile. A read on the caller's thread gives up with -1 (it
/// would spin forever: nobody else can free) so the bug fails the test instead of hanging it.
/// Fix frozen: 5bc00711 (open on the caller, reads on "avPlayer FileStreaming"), with the reader of c93a7217 (blocks of
/// 0x10000, at most three ahead, an empty read retried). No game data: the movie is a byte pattern.
/// </summary>
[Collection("guest")]
public sealed class Mp4AllocatorSpinTests(GuestMemoryFixture fixture)
{
    private const uint OpenFileNid = 0x05474AF0, CloseFileNid = 0x920623C8;
    private const uint LockLwMutexNid = 0x46E7BE7B, UnlockLwMutexNid = 0x91FA6614, GetThreadIdNid = 0x0FB972F9;
    private const uint StateFreed = 32, StateCaller = 36, StateGaveUp = 40, StateSpins = 44, StateSize = 64;

    public static TheoryData<string> Backends => new() { "interp", "il", "native" };

    private static byte Pattern(long offset) => (byte)((offset * 13) + 5);

    /// <summary>Guest words at a fresh address.</summary>
    private static uint Words(HleHarness harness, params uint[] words)
    {
        uint at = harness.Alloc((uint)(4 * words.Length + 16));
        for (int i = 0; i < words.Length; i++)
        {
            GuestMemory.W32(at + (uint)(4 * i), words[i]);
        }

        harness.Emu.Code.Invalidate(at, (uint)(4 * words.Length));
        return at;
    }

    /// <summary>The spooled movie as it is on disk, read while the streaming thread or the demuxer may still hold the
    /// file open (they open it with FileShare.ReadWrite | Delete; File.ReadAllBytes allows only readers and failed
    /// with "being used by another process" under load).</summary>
    private static byte[] ReadShared(string path)
    {
        using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using MemoryStream copy = new();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    private static uint HleStub(HleHarness harness, uint nid, string library)
    {
        uint at = harness.Alloc(16);
        Linker.WriteHleStub(at, harness.Emu.Hle.GetHleFunctionIndex(nid, 0, library), nid);
        harness.Emu.Code.Invalidate(at, 16);
        return at;
    }

    private static uint HostStub(HleHarness harness, string name, Action<HleContext> body)
    {
        uint at = harness.Alloc(16);
        Linker.WriteHleStub(at, harness.Emu.Hle.RegisterHostFunction(name, body), 0);
        harness.Emu.Code.Invalidate(at, 16);
        return at;
    }

    /// <summary>
    /// The game's readOffset(arg, buffer, offset r2:r3, size on the stack) as ARM code: lock the allocator's lwmutex,
    /// read the "freed" word, unlock; no memory yet and on the caller of OpenFile = give up (-1), else spin again; with
    /// memory, tail-call <paramref name="copy"/> with the arguments untouched (it fills the buffer).
    /// </summary>
    private static uint GameReadOffset(HleHarness harness, uint state, uint copy)
    {
        uint lockStub = HleStub(harness, LockLwMutexNid, "SceLibKernel");
        uint unlockStub = HleStub(harness, UnlockLwMutexNid, "SceLibKernel");
        uint threadIdStub = HleStub(harness, GetThreadIdNid, "SceLibKernel");
        return Words(harness,
            0xE92D407F,  // 00 push {r0-r6, lr}            (the stack argument is at sp + 32)
            0xE59F4070,  // 04 ldr r4, [pc, #0x70]         (state)
            0xE1A00004,  // 08 loop: mov r0, r4
            0xE3A01001,  // 0C mov r1, #1
            0xE3A02000,  // 10 mov r2, #0
            0xE59FC064,  // 14 ldr r12, [pc, #0x64]        (sceKernelLockLwMutex)
            0xE12FFF3C,  // 18 blx r12
            0xE5945000 | StateFreed, // 1C ldr r5, [r4, #32]   (memory freed?)
            0xE1A00004,  // 20 mov r0, r4
            0xE3A01001,  // 24 mov r1, #1
            0xE59FC054,  // 28 ldr r12, [pc, #0x54]        (sceKernelUnlockLwMutex)
            0xE12FFF3C,  // 2C blx r12
            0xE3550000,  // 30 cmp r5, #0
            0x1A00000D,  // 34 bne got
            0xE59FC048,  // 38 ldr r12, [pc, #0x48]        (sceKernelGetThreadId)
            0xE12FFF3C,  // 3C blx r12
            0xE5941000 | StateCaller, // 40 ldr r1, [r4, #36]
            0xE1500001,  // 44 cmp r0, r1
            0x0A000003,  // 48 beq fail
            0xE5941000 | StateSpins, // 4C ldr r1, [r4, #44]
            0xE2811001,  // 50 add r1, r1, #1
            0xE5841000 | StateSpins, // 54 str r1, [r4, #44]
            0xEAFFFFEA,  // 58 b loop
            0xE3A01001,  // 5C fail: mov r1, #1
            0xE5841000 | StateGaveUp, // 60 str r1, [r4, #40]
            0xE3E00000,  // 64 mvn r0, #0
            0xE28DD010,  // 68 add sp, sp, #16
            0xE8BD8070,  // 6C pop {r4-r6, pc}
            0xE8BD407F,  // 70 got: pop {r0-r6, lr}
            0xE59FC010,  // 74 ldr r12, [pc, #0x10]        (copy)
            0xE12FFF1C,  // 78 bx r12
            state,       // 7C
            lockStub,    // 80
            unlockStub,  // 84
            threadIdStub, // 88
            copy);       // 8C
    }

    [Theory]
    [MemberData(nameof(Backends))]
    public void TheGamesReadOffsetSpinsInItsAllocatorUntilAnotherThreadFreesAfterOpenFileReturns(string backend)
    {
        using var harness = new HleHarness(fixture, "gsmgs2", cpuBackend: backend);
        const uint Total = 0x2345F;
        ThreadMgr threads = harness.Module<ThreadMgr>();
        Mp4 mp4 = harness.Module<Mp4>();
        uint state = harness.Alloc(StateSize);
        var readThreads = new HashSet<string>();
        uint copy = HostStub(harness, "gsmgs2:copy", c =>
        {
            lock (readThreads)
            {
                readThreads.Add(c.Thread.Name);
            }

            uint buffer = c.Gpr(1);
            long offset = (long)HleContext.ArgU64(c, 2);
            uint size = c.Gpr(4);
            uint count = (uint)Math.Max(0, Math.Min(size, Total - offset));
            for (uint i = 0; i < count; i++)
            {
                GuestMemory.Write(buffer + i, Pattern(offset + i));
            }

            c.Return(count);
        });
        uint read = GameReadOffset(harness, state, copy);
        uint open = HostStub(harness, "gsmgs2:open", c => c.Return(0));
        uint close = HostStub(harness, "gsmgs2:close", c => c.Return(0));
        uint size = HostStub(harness, "gsmgs2:size", c => c.Return(Total));
        uint callbacks = harness.Alloc(20);
        GuestMemory.W32(callbacks, 0x1234);
        GuestMemory.W32(callbacks + 4, open);
        GuestMemory.W32(callbacks + 8, close);
        GuestMemory.W32(callbacks + 12, read);
        GuestMemory.W32(callbacks + 16, size);
        uint openFile = HleStub(harness, OpenFileNid, "SceMp4");
        uint closeFile = HleStub(harness, CloseFileNid, "SceMp4");
        uint path = harness.Str("app0:movie/logo.mp4");
        int freeSignal = 0;
        harness.OnGuest(_ =>
        {
            Assert.Equal(0, Call(threads, "sceKernelCreateLwMutex", state, "GameAllocator", 0u, 0, 0u));
            freeSignal = Call(threads, "sceKernelCreateSema", "GameFreeSignal", 0u, 0, 1, 0u);
            Assert.True(freeSignal > 0);
        }, "setup");

        // the game's other thread: frees memory (under the allocator's lock) once the caller is back from OpenFile
        GuestRun freer = harness.Start(_ =>
        {
            Assert.Equal(0, Call(threads, "sceKernelWaitSema", freeSignal, 1, new Ptr<uint>(0)));
            Assert.Equal(0, Call(threads, "sceKernelLockLwMutex", state, 1, new Ptr<uint>(0)));
            GuestMemory.W32(state + StateFreed, 1);
            Assert.Equal(0, Call(threads, "sceKernelUnlockLwMutex", state, 1));
        }, "GameFreer");

        string? progress = null;
        bool complete = false;
        byte[] spooled = [];
        int handle = 0;
        harness.OnGuest(thread =>
        {
            GuestMemory.W32(state + StateCaller, (uint)thread.Uid);
            handle = (int)thread.CallGuest(openFile, path, callbacks, 0, 0, 0, 0, 0);
            Assert.Equal(0, Call(threads, "sceKernelSignalSema", freeSignal, 1));
            if (handle <= 0 || mp4.StreamingOf(handle) is not { } movie)
            {
                return;
            }

            complete = movie.WaitComplete();
            progress = movie.Progress();
            spooled = ReadShared(movie.TempPath);
            thread.CallGuest(closeFile, (uint)handle);
        }, "MgsMain");
        harness.Join(freer);

        Assert.True(GuestMemory.R32(state + StateGaveUp) == 0,
            "the game's readOffset ran on the thread that called sceMp4OpenFile, inside it: its allocator spins forever there "
            + $"(the only thread that frees waits for OpenFile to return; MGS2 stays on the logo); OpenFile gave 0x{handle:X8}");
        Assert.True(handle > 0, $"sceMp4OpenFile = 0x{handle:X8}");
        Assert.True(complete, progress);
        Assert.Equal((int)Total, spooled.Length);
        for (int i = 0; i < spooled.Length; i++)
        {
            if (spooled[i] != Pattern(i))
            {
                Assert.Fail($"byte 0x{i:X} of the movie is 0x{spooled[i]:X2}, expected 0x{Pattern(i):X2}");
            }
        }

        Assert.Equal([Mp4.StreamingThreadName], readThreads);
    }
}
