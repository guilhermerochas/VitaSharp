using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using VitaSharp.Core;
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
