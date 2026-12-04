using VitaSharp.Core.Util;
using VitaSharp.Libretro;

namespace VitaSharp.Tests;

/// <summary>The host's 1 ms timer: the core holds one request while a game is open, and none otherwise. Counted through a
/// fake request, never measured on the host's clock.</summary>
public sealed unsafe partial class LibretroCoreTests
{
    [Fact]
    public void AGameHoldsTheHostTimerUntilItCloses()
    {
        string eboot = InstallTitle();
        using var timer = new FakeHostTimer();
        Call("retro_init");
        Assert.Equal((0, 0), timer.Calls);
        for (int game = 1; game <= 2; game++)
        {
            Assert.True(LoadGame(eboot), string.Join('\n', s_log));
            Assert.Equal((game, game - 1), timer.Calls);
            Assert.Contains(s_log, line => line.Contains("PERF timer: ", StringComparison.Ordinal));
            Call("retro_run");
            Assert.Equal((game, game - 1), timer.Calls);
            Call("retro_unload_game");
            Assert.Equal((game, game), timer.Calls);
        }

        Call("retro_unload_game");
        Call("retro_deinit");
        Assert.Equal((2, 2), timer.Calls);
    }

    /// <summary>The frontend may open a game over another, restart it, or close the core with it open.</summary>
    [Fact]
    public void AGameReplacedRestartedOrClosedWithTheCoreGivesTheHostTimerBack()
    {
        string eboot = InstallTitle();
        using var timer = new FakeHostTimer();
        Call("retro_init");
        Assert.True(LoadGame(eboot), string.Join('\n', s_log));
        Assert.True(LoadGame(eboot), string.Join('\n', s_log));
        Assert.Equal((2, 1), timer.Calls);
        Call("retro_reset");
        Assert.Equal((3, 2), timer.Calls);
        Call("retro_deinit");
        Assert.Equal((3, 3), timer.Calls);
    }

    [Fact]
    public void AGameThatDoesNotOpenGivesTheHostTimerBack()
    {
        using var timer = new FakeHostTimer();
        Call("retro_init");
        string notAnExecutable = Path.Combine(_root, "other.bin");
        File.WriteAllText(notAnExecutable, "not an executable of the console");
        Assert.False(LoadGame(notAnExecutable));
        Assert.Equal((1, 1), timer.Calls);
        Call("retro_unload_game");
        Assert.Equal((1, 1), timer.Calls);
    }

    /// <summary>The core asks with the desktop's code, which does nothing outside Windows.</summary>
    [Fact]
    public void TheHostTimerIsTheDesktops()
    {
        Assert.Equal((HostTimerResolution.Begin, HostTimerResolution.End), GameSession.HostTimer);
    }

    private sealed class FakeHostTimer : IDisposable
    {
        private readonly (Action Begin, Action End) _real = GameSession.HostTimer;
        private int _begun;
        private int _ended;

        public FakeHostTimer()
        {
            GameSession.HostTimer = (() => _begun++, () => _ended++);
        }

        public (int Begun, int Ended) Calls => (_begun, _ended);

        public void Dispose()
        {
            Call("retro_deinit"); // a failed test's game ends with the timer it asked
            GameSession.HostTimer = _real;
        }
    }
}
