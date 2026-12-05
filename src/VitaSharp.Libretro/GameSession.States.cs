using System.Buffers.Binary;
using System.Diagnostics;
using VitaSharp.Core;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.SaveState;
using VitaSharp.Core.Util;

namespace VitaSharp.Libretro;

/// <summary>The game's states in the frontend's buffer: the length of the state, the state (<see cref="SaveStateFile"/>),
/// and zeros.</summary>
internal sealed partial class GameSession
{
    /// <summary>Saves the state into <paramref name="buffer"/>; throws <see cref="SnapshotException"/> when it cannot be
    /// taken now or does not fit.</summary>
    public void SaveState(Span<byte> buffer)
    {
        long start = Stopwatch.GetTimestamp();
        using var state = new MemoryStream();
        _pace.Enter();
        try
        {
            WaitForRendererChange();
            SaveStates.Save(_emulator, state);
        }
        finally
        {
            _pace.CatchUp();
            _pictureWait.Forget(Volatile.Read(ref Display.FramesPresented), Pictures.Published); // pictures in flight may be gone with the renderer
            _pace.Leave();
        }

        if (state.Length + sizeof(long) > buffer.Length)
        {
            throw new SnapshotException($"it takes {Megabytes(state.Length)} and the frontend has room for {Megabytes(buffer.Length)}");
        }

        BinaryPrimitives.WriteInt64LittleEndian(buffer, state.Length);
        Span<byte> room = buffer[sizeof(long)..];
        state.GetBuffer().AsSpan(0, (int)state.Length).CopyTo(room);
        room[(int)state.Length..].Clear(); // the frontend compresses the whole buffer
        Log.Info($"libretro: state saved: {Megabytes(state.Length)} of the {Megabytes(buffer.Length)} offered, the game stopped for {SaveStates.LastStop.HeldMs:F0} ms, {Stopwatch.GetElapsedTime(start).TotalMilliseconds:F0} ms in all");
    }

    /// <summary>Loads the state in the <paramref name="length"/> bytes at <paramref name="buffer"/>; throws when it cannot,
    /// and the game goes on from where it was.</summary>
    public unsafe void LoadState(byte* buffer, long length)
    {
        long start = Stopwatch.GetTimestamp();
        long size = length < sizeof(long) ? 0 : BinaryPrimitives.ReadInt64LittleEndian(new ReadOnlySpan<byte>(buffer, sizeof(long)));
        if (size <= 0 || size > length - sizeof(long))
        {
            throw new SnapshotException("the frontend's data is not a whole state");
        }

        using var state = new UnmanagedMemoryStream(buffer + sizeof(long), size);
        _pace.Enter();
        SaveStates.Restored += GoOnFromState;
        try
        {
            WaitForRendererChange();
            SaveStates.Load(_emulator, state, NewDisplay);
        }
        finally
        {
            SaveStates.Restored -= GoOnFromState;
            _pace.CatchUp();
            _pictureWait.Forget(Volatile.Read(ref Display.FramesPresented), Pictures.Published); // pictures in flight may be gone with the renderer
            _pace.Leave();
        }

        Log.Info($"libretro: state loaded: {Megabytes(size)} in {Stopwatch.GetElapsedTime(start).TotalMilliseconds:F0} ms");
    }

    /// <summary>The clock reads the state's time and the game has not run yet: the frames and their sound go on from there.</summary>
    private void GoOnFromState(Emulator emulator)
    {
        _pace.Start();
        _sound.StartAt(_pace.PeriodStart);
        _dialogs.CloseAny(); // none was open when the state was saved
    }

    private static string Megabytes(long bytes) => FormattableString.Invariant($"{bytes / (1024.0 * 1024):F1} MB");
}
