namespace VitaSharp.Mobile.Core.Storage;

/// <summary>What a start found before it: the game process that was leaving (null: none) and how long it took to end.</summary>
public sealed record GameLaunchWaited(GameProcessInfo? Previous, long Milliseconds, bool Ended)
{
    /// <summary>The line of the log and of the F8 capture; empty when nothing was waited for.</summary>
    public string Line => Previous is not { } previous
        ? ""
        : $"waited {Milliseconds} ms for the previous game process (pid {previous.Pid}, {previous.TitleId}) {(Ended ? "to end" : "and it is still there")}";
}

/// <summary>
/// The screens' side of a start: every game has a process of its own, and Android puts a new game screen in the old
/// process for as long as it lives. The process of a game just left takes seconds to end (it saves its caches), so a
/// start waits until that process is gone. A game that is running and not leaving is not waited for: Android brings its
/// screen back (singleTask).
/// </summary>
public static class GameLaunchWait
{
    /// <summary>Longest wait, as long as a capture may take to be completed. The start is given up then: the process may
    /// still be saving and is never killed.</summary>
    public const int LimitMs = 300_000;

    public const int PollMs = 50;

    /// <param name="read">The marker of the live game process (<see cref="GameProcessMarker.Read"/>).</param>
    /// <param name="clockMs">A clock in milliseconds.</param>
    /// <param name="delay">Waits that many milliseconds.</param>
    /// <param name="waiting">Called once when there is something to wait for (the notice on the screen).</param>
    public static async Task<GameLaunchWaited> ForLeavingGameAsync(Func<GameProcessInfo?> read, Func<long> clockMs, Func<int, Task> delay, Action waiting)
    {
        if (read() is not { Leaving: true } previous || previous.Pid > 0)
        {
            return new GameLaunchWaited(null, 0, true);
        }

        long start = clockMs();
        waiting();
        while (read() is { Leaving: true })
        {
            if (clockMs() - start >= LimitMs)
            {
                return new GameLaunchWaited(previous, clockMs() - start, false);
            }

            await delay(PollMs);
        }

        return new GameLaunchWaited(previous, clockMs() - start, true);
    }
}
