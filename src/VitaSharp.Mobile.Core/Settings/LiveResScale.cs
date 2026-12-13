using VitaSharp.Core.Util;

namespace VitaSharp.Mobile.Core.Settings;

/// <summary>
/// "Resolucao interna" changed in the pause menu while the game runs, as the desktop's F1: the renderer is replaced by
/// one of the new scale on a task, and the choice is saved for the game once it is in use, as the menu's MSAA is. A
/// change that was refused or failed goes back to the scale before. Choices made while a change runs are not queued: only
/// the last one is made next, so going through the list does not make a renderer of every scale on the way.
/// </summary>
/// <param name="applied">the choice in use now (<see cref="SettingsChoices.ResScales"/>).</param>
/// <param name="swap">replaces the renderer, from a choice to another: null when done, else why it was not and the
/// running renderer is untouched. An exception means the old renderer is gone and the new one was not made.</param>
/// <param name="save">saves a choice that is in use.</param>
/// <param name="refused">tells the player: the reason, or null for a failure (its reason is in the log).</param>
public sealed class LiveResScale(string applied, Func<string, string, string?> swap, Action<string> save, Action<string?> refused)
{
    private readonly object _lock = new();
    private string _applied = applied;
    private string _wanted = applied;
    private Task? _running;

    /// <summary>The choice the menu shows: the last one made, or the one in use after a refusal.</summary>
    public string Value
    {
        get
        {
            lock (_lock)
            {
                return _wanted;
            }
        }
    }

    /// <summary>Changes to <paramref name="value"/>; the task ends when the last choice is in use or was refused.</summary>
    public Task Set(string value)
    {
        lock (_lock)
        {
            _wanted = value;
            return _running ??= Task.Run(Run);
        }
    }

    private void Run()
    {
        while (true)
        {
            string from, to;
            lock (_lock)
            {
                from = _applied;
                to = _wanted;
                if (from == to)
                {
                    _running = null;
                    return;
                }
            }

            string? why = null;
            bool done = false;
            try
            {
                why = swap(from, to);
                done = why == null;
            }
            catch (Exception e)
            {
                Log.Error($"Internal resolution change failed: {e}");
                Restore(to, from);
            }

            lock (_lock)
            {
                if (done)
                {
                    _applied = to;
                }
                else
                {
                    _wanted = from;
                }
            }

            if (done)
            {
                save(to);
            }
            else
            {
                refused(why);
            }
        }
    }

    /// <summary>A renderer of the scale before, after the one of the new scale could not be made.</summary>
    private void Restore(string failed, string before)
    {
        try
        {
            if (swap(failed, before) is { } why)
            {
                Log.Error($"Internal resolution: the renderer before could not be made again: {why}");
            }
        }
        catch (Exception e)
        {
            Log.Error($"Internal resolution: the renderer before could not be made again: {e}");
        }
    }
}
