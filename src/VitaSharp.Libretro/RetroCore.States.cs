using VitaSharp.Core.Util;

namespace VitaSharp.Libretro;

/// <summary>The frontend's "Save State" and "Load State".</summary>
internal static unsafe partial class RetroCore
{
    /// <summary>Room for any state, always the same: the API lets the size never grow while a game runs, and a state's
    /// own (compressed) size changes with the game.</summary>
    public const int StateSize = 256 << 20;

    public static bool SaveState(void* data, nuint length)
    {
        return WithGame("saved", session => session.SaveState(new Span<byte>(data, (int)Math.Min(length, int.MaxValue))));
    }

    public static bool LoadState(void* data, nuint length)
    {
        return WithGame("loaded", session => session.LoadState((byte*)data, (long)length));
    }

    private static bool WithGame(string done, Action<GameSession> action)
    {
        if (s_session is not { Ended: false } session)
        {
            Log.Warn($"libretro: no state {done}: no game is running");
            return false;
        }

        try
        {
            action(session);
            return true;
        }
        catch (Exception failure)
        {
            Log.Warn($"libretro: no state {done}: {failure.Message}");
            return false;
        }
    }
}
