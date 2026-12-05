using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using VitaSharp.Core;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Memory;
using VitaSharp.Core.SaveState;
using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>The frontend's "Save State" and "Load State", through the exported functions.</summary>
public sealed unsafe partial class LibretroCoreTests
{
    /// <summary>The frontend asks the size when it likes, and it may never grow.</summary>
    [Fact]
    public void TheSizeOfAStateIsAlwaysTheSame()
    {
        nuint size = StateSize();
        Assert.NotEqual((nuint)0, size);
        string eboot = InstallTitle();
        Call("retro_init");
        Assert.Equal(size, StateSize());
        Assert.True(LoadGame(eboot), string.Join('\n', s_log));
        Assert.Equal(size, StateSize());
        Call("retro_run");
        Assert.Equal(size, StateSize());
        Call("retro_unload_game");
        Assert.Equal(size, StateSize());
    }

    /// <summary>A dialog cannot be saved, so a state never has one: the one on the screen goes when a state is loaded, or it
    /// would stay over the game for ever.</summary>
    [Fact]
    public void ADialogIsGoneAfterAStateIsLoaded()
    {
        string eboot = InstallTitle();
        using var state = new StateBuffer(StateSize());
        Call("retro_init");
        Assert.True(LoadGame(eboot), string.Join('\n', s_log));
        RunUntil(SyntheticTitle.Idle);
        Assert.True(state.Save(), string.Join('\n', s_log));

        VitaSharp.Libretro.RetroCore.Services!.MessageDialog!.Open(new VitaSharp.Core.Host.MessageDialogRequest("Saving", []), _ => { });
        Call("retro_run");
        Assert.Equal(960u, s_picture.Width);
        Assert.True(state.Load(), string.Join('\n', s_log));
        Call("retro_run");
        Assert.Equal((uint)SyntheticTitle.Width, s_picture.Width);
    }

    /// <summary>A game that shows its frames through the display queue has a thread in a callback that waits for a vblank
    /// the frontend has not given yet, nearly always. It is saved and goes back to the state, as often as the player
    /// likes: the same memory and the same guest time, and the frames go on from there.</summary>
    [Fact]
    public void AStateIsTakenAndLoadedWhileACallbackWaitsForAVblank()
    {
        string eboot = Path.Combine(SyntheticTitle.InstallDisplayQueue(Path.Combine(_root, "VitaSharp", "fs")), "eboot.bin");
        using var state = new StateBuffer(StateSize());
        var restored = new List<(uint Frame, long Microseconds, ulong Memory)>();
        void OnRestored(Emulator emulator)
        {
            restored.Add((GuestMemory.R32(SyntheticTitle.FrameNumber), GuestClock.Microseconds, MemoryHash()));
        }

        SaveStates.Restored += OnRestored;
        try
        {
            Call("retro_init");
            Assert.True(LoadGame(eboot), string.Join('\n', s_log));
            RunUntilFrame(10);

            (uint Frame, long Microseconds) before = (GuestMemory.R32(SyntheticTitle.FrameNumber), GuestClock.SnapshotMicroseconds);
            Assert.True(state.Save(), string.Join('\n', s_log));
            (uint Frame, long Microseconds) after = (GuestMemory.R32(SyntheticTitle.FrameNumber), GuestClock.SnapshotMicroseconds);
            for (int load = 1; load <= 3; load++)
            {
                RunUntilFrame(after.Frame + 20);
                Assert.True(state.Load(), string.Join('\n', s_log));
                Assert.Equal(load, restored.Count);
                Assert.Equal(restored[0], restored[^1]);
                Assert.InRange(restored[^1].Frame, before.Frame, after.Frame);
                Assert.InRange(restored[^1].Microseconds, before.Microseconds - 1, after.Microseconds);

                // each frame is one vblank again, from the state's time on
                long loaded = VBlank.Count;
                Assert.Equal(restored[0].Microseconds * 59.94 / 1_000_000, loaded, 1.0);
                for (int frame = 1; frame <= 5; frame++)
                {
                    Call("retro_run");
                    Assert.Equal(loaded + frame, VBlank.WaitFor(loaded + frame));
                }
            }

            RunUntilFrame(after.Frame + 20);
            Assert.DoesNotContain("shutdown", s_calls);
            Assert.Contains(s_log, line => line.Contains("libretro: state saved:", StringComparison.Ordinal));
            Assert.Contains(s_log, line => line.Contains("libretro: state loaded:", StringComparison.Ordinal));
        }
        finally
        {
            SaveStates.Restored -= OnRestored;
        }
    }

    /// <summary>The GPU holds the next scene until the display left its buffer, which takes a vblank the frontend has not
    /// given, and a save waits for both. The guest's time goes on while it does, however long the host sleeps: the display
    /// releases the buffer (its time limit is off here), and no scene renders into the buffer on screen.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ASaveWaitsForTheDisplayToReleaseAHeldScene(bool secondThread)
    {
        string eboot = Path.Combine(SyntheticTitle.InstallScenes(Path.Combine(_root, "VitaSharp", "fs"), secondThread: secondThread), "eboot.bin");
        using var state = new StateBuffer(StateSize());
        var restored = new List<(uint Frame, long Microseconds, ulong Memory)>();
        void OnRestored(Emulator emulator)
        {
            restored.Add((GuestMemory.R32(SyntheticTitle.FrameNumber), GuestClock.Microseconds, MemoryHash()));
        }

        SaveStates.Restored += OnRestored;
        try
        {
            Call("retro_init");
            Assert.True(LoadGame(eboot), string.Join('\n', s_log));
            GpuQueue gpu = VitaSharp.Libretro.RetroCore.Emulator!.Gpu;
            gpu.DisplayHoldTimeoutMs = int.MaxValue;
            RunUntilFrame(10);
            for (int round = 0; round < 3; round++)
            {
                var order = new SceneOrder(gpu.Backend!);
                gpu.Backend = order;
                RunUntilFrame(GuestMemory.R32(SyntheticTitle.FrameNumber) + 10);
                Assert.True(SpinWait.SpinUntil(() => GuestClock.AtLimit && gpu.WaitsForDisplay, TimeSpan.FromMinutes(1)), gpu.DescribeWorkerWait(Stopwatch.GetTimestamp()));
                bool stuck = false;
                GuestClock.HostSleepForTest = milliseconds =>
                {
                    // a host that sleeps until the held scene could run
                    int begun = order.Scenes;
                    stuck |= !SpinWait.SpinUntil(() => !gpu.WaitsForDisplay || order.Scenes != begun, TimeSpan.FromSeconds(stuck ? 0 : 20));
                    Thread.Sleep(milliseconds);
                };
                bool saved = state.Save();
                Assert.False(stuck, "the guest's time stood still while the save slept, so the display never released the buffer");
                Assert.True(saved, string.Join('\n', s_log));
                GuestClock.HostSleepForTest = null;
                Assert.Empty(order.IntoTheScreen);
                Assert.Contains(s_log, line => line.Contains("until the safe point", StringComparison.Ordinal));

                restored.Clear();
                for (int load = 0; load < 2; load++)
                {
                    RunUntilFrame(GuestMemory.R32(SyntheticTitle.FrameNumber) + 10);
                    Assert.True(state.Load(), string.Join('\n', s_log));
                    Call("retro_run");
                    Call("retro_run");
                    Assert.Contains(s_picture.FirstPixel & 0xFFFFFF, new uint[] { 0xFF1000, 0xFF2000 });
                }

                Assert.Equal(restored[0], restored[1]);
            }
        }
        finally
        {
            GuestClock.HostSleepForTest = null;
            SaveStates.Restored -= OnRestored;
        }
    }

    /// <summary>A game with one buffer renders into the screen: no flip ever releases it, and only the time limit lets its
    /// scenes run. It is saved and loaded all the same.</summary>
    [Fact]
    public void AGameWithOneBufferIsSavedAndLoaded()
    {
        string eboot = Path.Combine(SyntheticTitle.InstallScenes(Path.Combine(_root, "VitaSharp", "fs"), buffers: 1), "eboot.bin");
        using var state = new StateBuffer(StateSize());
        Call("retro_init");
        Assert.True(LoadGame(eboot), string.Join('\n', s_log));
        VitaSharp.Libretro.RetroCore.Emulator!.Gpu.DisplayHoldTimeoutMs = 1;
        RunUntilFrame(10);
        Assert.True(state.Save(), string.Join('\n', s_log));
        uint saved = GuestMemory.R32(SyntheticTitle.FrameNumber);
        RunUntilFrame(saved + 20);
        Assert.True(state.Load(), string.Join('\n', s_log));
        Assert.InRange(GuestMemory.R32(SyntheticTitle.FrameNumber), 10u, saved + 19);
        RunUntilFrame(saved + 20);
    }

    /// <summary>What the GPU worker runs, in its order: the scenes that render into the buffer on the screen.</summary>
    private sealed class SceneOrder(IGpuBackend display) : IGpuBackend
    {
        private int _scenes, _looks;
        private uint _shown;

        public int Scenes => Volatile.Read(ref _scenes);

        /// <summary>Times the worker had nothing to run, or looked whether a held scene may.</summary>
        public int Looks => Volatile.Read(ref _looks);

        public System.Collections.Concurrent.ConcurrentQueue<uint> IntoTheScreen { get; } = new();

        public int IdleWakeMs => display.IdleWakeMs;

        public void Execute(GpuCommand command)
        {
            if (command is PresentCommand present)
            {
                _shown = present.Frame.Address;
            }
            else if (command is BeginSceneCommand { Color: { } colour })
            {
                if (colour.Data == _shown)
                {
                    IntoTheScreen.Enqueue(colour.Data);
                }

                Interlocked.Increment(ref _scenes);
            }

            display.Execute(command);
        }

        public void Idle()
        {
            display.Idle();
            Interlocked.Increment(ref _looks);
        }

        public void Dispose() => display.Dispose();
    }

    /// <summary>The frontend's menu, where the player saves and loads, has the threads stopped.</summary>
    [Fact]
    public void AStateIsTakenAndLoadedWithTheFrontendsMenuOpen()
    {
        string eboot = InstallTitle();
        using var state = new StateBuffer(StateSize());
        Call("retro_init");
        Assert.True(LoadGame(eboot), string.Join('\n', s_log));
        RunUntil(SyntheticTitle.Idle);
        WaitForPause();
        Assert.True(state.Save(), string.Join('\n', s_log));
        WaitForPause(); // the menu is still open
        Assert.True(state.Load(), string.Join('\n', s_log));
        WaitForPause();
        s_heldButton = 0;
        RunUntil(SyntheticTitle.Pressed);
    }

    /// <summary>After a load the sound goes on from the state, whole, not from where the game was.</summary>
    [Fact]
    public void TheSoundGoesOnFromTheState()
    {
        string eboot = Path.Combine(SyntheticTitle.InstallSound(Path.Combine(_root, "VitaSharp", "fs")), "eboot.bin");
        using var state = new StateBuffer(StateSize());
        Call("retro_init");
        Assert.True(LoadGame(eboot), string.Join('\n', s_log));
        uint saved = Listen(0, 4800).Last;
        Assert.True(state.Save(), string.Join('\n', s_log));
        uint later = Listen(saved + 1, 24000).Last; // the save itself took nothing away
        Assert.True(state.Load(), string.Join('\n', s_log));
        Assert.InRange(Listen(0, 4800).First, saved, later - 12000);
    }

    /// <summary>What cannot be saved or loaded is refused with the reason in the log, nothing outside the frontend's buffer
    /// is written, and the game goes on.</summary>
    [Fact]
    public void AStateThatDoesNotFitOrIsNotWholeIsRefused()
    {
        string eboot = InstallTitle();
        using var state = new StateBuffer(StateSize());
        Call("retro_init");
        Assert.False(state.Save()); // no game
        Assert.False(state.Load());
        Assert.True(LoadGame(eboot), string.Join('\n', s_log));
        RunUntil(SyntheticTitle.Idle);

        byte[] small = new byte[4096];
        small.AsSpan().Fill(0xA5);
        fixed (byte* start = small)
        {
            Assert.Equal(0, Serialize(start, 1024));
            Assert.Equal(0, Serialize(start, 0));
        }

        Assert.DoesNotContain(small, value => value != 0xA5);
        Assert.Contains(s_log, line => line.Contains("the frontend has room for", StringComparison.Ordinal));

        Assert.True(state.Save(), string.Join('\n', s_log));
        Assert.Equal(0, Unserialize(state.Start, 4));
        Assert.Equal(0, Unserialize(state.Start, 4096));
        long size = BinaryPrimitives.ReadInt64LittleEndian(state.Bytes);
        BinaryPrimitives.WriteInt64LittleEndian(state.Bytes, size / 2); // cut
        Assert.False(state.Load());
        BinaryPrimitives.WriteInt64LittleEndian(state.Bytes, size);
        state.Bytes[8] ^= 0xFF; // no state at all
        Assert.False(state.Load());
        state.Bytes[8] ^= 0xFF;
        s_heldButton = 0;
        RunUntil(SyntheticTitle.Pressed);

        // another game's
        Call("retro_unload_game");
        s_heldButton = uint.MaxValue;
        string other = Path.Combine(SyntheticTitle.Install(Path.Combine(_root, "VitaSharp", "fs"), "VSTS00009"), "eboot.bin");
        Assert.True(LoadGame(other), string.Join('\n', s_log));
        RunUntil(SyntheticTitle.Idle);
        Assert.False(state.Load());
        Assert.Contains(s_log, line => line.Contains("no state loaded", StringComparison.Ordinal) && line.Contains("VSTS00001", StringComparison.Ordinal));
        s_heldButton = 0;
        RunUntil(SyntheticTitle.Pressed);
    }

    /// <summary>A load that fails after the game's threads were stopped gives the game back, with its frames and sound.</summary>
    [Fact]
    public void AStateThatFailsHalfwayGivesTheGameBack()
    {
        string eboot = Path.Combine(SyntheticTitle.InstallDisplayQueue(Path.Combine(_root, "VitaSharp", "fs")), "eboot.bin");
        using var state = new StateBuffer(StateSize());
        Call("retro_init");
        Assert.True(LoadGame(eboot), string.Join('\n', s_log));
        RunUntilFrame(10);
        Assert.True(state.Save(), string.Join('\n', s_log));
        state.MakeAModuleUnreadable();
        for (int attempt = 0; attempt < 2; attempt++)
        {
            RunUntilFrame(GuestMemory.R32(SyntheticTitle.FrameNumber) + 20);
            uint frame = GuestMemory.R32(SyntheticTitle.FrameNumber);
            Assert.False(state.Load());
            Assert.Contains(s_log, line => line.Contains("the game went back to where it was", StringComparison.Ordinal));
            Assert.InRange(GuestMemory.R32(SyntheticTitle.FrameNumber), frame, uint.MaxValue);
        }

        RunUntilFrame(GuestMemory.R32(SyntheticTitle.FrameNumber) + 20);
    }

    /// <summary>The player opens the game again another day and loads the state.</summary>
    [Fact]
    public void AStateIsLoadedAfterTheGameWasOpenedAgain()
    {
        string eboot = Path.Combine(SyntheticTitle.InstallDisplayQueue(Path.Combine(_root, "VitaSharp", "fs")), "eboot.bin");
        using var state = new StateBuffer(StateSize());
        Call("retro_init");
        Assert.True(LoadGame(eboot), string.Join('\n', s_log));
        RunUntilFrame(60);
        Assert.True(state.Save(), string.Join('\n', s_log));
        Call("retro_unload_game");
        Call("retro_deinit");

        Call("retro_init");
        Assert.True(LoadGame(eboot), string.Join('\n', s_log));
        RunUntilFrame(5);
        Assert.True(state.Load(), string.Join('\n', s_log));
        Assert.InRange(GuestMemory.R32(SyntheticTitle.FrameNumber), 60u, uint.MaxValue);
        RunUntilFrame(GuestMemory.R32(SyntheticTitle.FrameNumber) + 10);
    }

    /// <summary>The player loads a state before the game's first frame, twice in a row, and closes the game before the frame
    /// after a load. (The frontend calls the core from one thread: it cannot close the game in the middle of a load.)</summary>
    [Fact]
    public void AStateIsLoadedBeforeTheFirstFrame()
    {
        string eboot = Path.Combine(SyntheticTitle.InstallDisplayQueue(Path.Combine(_root, "VitaSharp", "fs")), "eboot.bin");
        using var state = new StateBuffer(StateSize());
        Call("retro_init");
        Assert.True(LoadGame(eboot), string.Join('\n', s_log));
        RunUntilFrame(60);
        Assert.True(state.Save(), string.Join('\n', s_log));
        Call("retro_unload_game");

        for (int opened = 0; opened < 2; opened++)
        {
            Assert.True(LoadGame(eboot), string.Join('\n', s_log));
            Assert.True(state.Load(), string.Join('\n', s_log));
            Assert.True(state.Load(), string.Join('\n', s_log));
            Assert.InRange(GuestMemory.R32(SyntheticTitle.FrameNumber), 59u, uint.MaxValue);
            if (opened == 1)
            {
                RunUntilFrame(GuestMemory.R32(SyntheticTitle.FrameNumber) + 10);
            }

            Call("retro_unload_game");
        }

        Assert.DoesNotContain("shutdown", s_calls);
    }

    private static nuint StateSize() => ((delegate* unmanaged[Cdecl]<nuint>)Function("retro_serialize_size"))();

    private static byte Serialize(byte* data, nuint length) => ((delegate* unmanaged[Cdecl]<void*, nuint, byte>)Function("retro_serialize"))(data, length);

    private static byte Unserialize(byte* data, nuint length) => ((delegate* unmanaged[Cdecl]<void*, nuint, byte>)Function("retro_unserialize"))(data, length);

    private static void WaitForPause()
    {
        Assert.True(SpinWait.SpinUntil(() => EmulationPause.IsPaused, TimeSpan.FromMinutes(3)));
    }

    /// <summary>Runs until the display queue's title makes the frame <paramref name="number"/>.</summary>
    private static void RunUntilFrame(uint number)
    {
        var hang = Stopwatch.StartNew();
        while (GuestMemory.R32(SyntheticTitle.FrameNumber) < number)
        {
            Assert.True(hang.Elapsed < TimeSpan.FromMinutes(3), $"frame {GuestMemory.R32(SyntheticTitle.FrameNumber)} of {number}\n{string.Join('\n', s_log)}");
            Call("retro_run");
        }
    }

    /// <summary>Runs until at least <paramref name="count"/> samples were heard, which follow one another from
    /// <paramref name="expected"/> on (0 = any), and returns the first and the last.</summary>
    private static (uint First, uint Last) Listen(uint expected, int count)
    {
        uint first = 0, next = expected;
        var hang = Stopwatch.StartNew();
        for (int heard = 0; heard < count;)
        {
            Assert.True(hang.Elapsed < TimeSpan.FromMinutes(3), $"{heard} samples\n{string.Join('\n', s_log)}");
            s_sound.Clear();
            Call("retro_run");
            foreach (uint sample in s_sound)
            {
                if (sample != 0)
                {
                    first = first == 0 ? sample : first;
                    Assert.True(next == 0 || sample == next, $"{sample:X} instead of {next:X}");
                    next = sample + 1;
                    heard++;
                }
            }
        }

        return (first, next - 1);
    }

    private static ulong MemoryHash()
    {
        ulong hash = 14695981039346656037;
        for (uint address = SyntheticTitle.Base; address < SyntheticTitle.Base + SyntheticTitle.GxmMemorySize; address += 4)
        {
            hash = (hash ^ GuestMemory.R32(address)) * 1099511628211;
        }

        return hash;
    }

    /// <summary>The frontend's memory for a state.</summary>
    private sealed class StateBuffer(nuint size) : IDisposable
    {
        public byte* Start { get; } = (byte*)NativeMemory.AllocZeroed(size);

        public Span<byte> Bytes => new(Start, (int)size);

        public bool Save() => Serialize(Start, size) != 0;

        public bool Load() => Unserialize(Start, size) != 0;

        /// <summary>A byte too many in a module's section: noticed only once the threads are gone.</summary>
        public void MakeAModuleUnreadable()
        {
            var sections = new List<(string Name, byte[] Data)>();
            using var reader = new SaveStateReader(new UnmanagedMemoryStream(Start + sizeof(long), BinaryPrimitives.ReadInt64LittleEndian(Bytes)));
            while (reader.Next(out string name, out _))
            {
                sections.Add((name, reader.ReadAll()));
            }

            var changed = new MemoryStream();
            using (var writer = new SaveStateWriter(changed, reader.Header))
            {
                int module = sections.FindIndex(section => section.Name.StartsWith("hle:", StringComparison.Ordinal));
                for (int i = 0; i < sections.Count; i++)
                {
                    writer.Section(sections[i].Name, i == module ? [.. sections[i].Data, 0x5A] : sections[i].Data);
                }
            }

            BinaryPrimitives.WriteInt64LittleEndian(Bytes, changed.Length);
            changed.ToArray().CopyTo(Bytes[sizeof(long)..]);
        }

        public void Dispose() => NativeMemory.Free(Start);
    }
}
