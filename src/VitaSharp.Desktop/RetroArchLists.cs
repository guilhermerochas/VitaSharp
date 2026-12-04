using VitaSharp.Core.RetroArch;
using VitaSharp.Desktop.Launcher;

namespace VitaSharp.Desktop;

/// <summary>The game lists of RetroArch, updated in the background whenever the launcher reads its library (it opened, a
/// game was installed, removed or closed) and at the end of an installation from the command line.</summary>
internal static class RetroArchLists
{
    private static readonly Lock s_lock = new();
    private static Task s_work = Task.CompletedTask;
    private static (string DataRoot, bool Enabled)? s_next;

    /// <summary>Where a RetroArch is looked for; null until the real launcher opens, so a test never sees the person's.</summary>
    public static RetroArchSearch? Search { get; set; }

    /// <summary>The last update found a RetroArch that plays this VitaSharp's games.</summary>
    public static bool Found { get; internal set; }

    /// <summary>The update asked for last (tests wait for it).</summary>
    public static Task Work
    {
        get
        {
            lock (s_lock)
            {
                return s_work;
            }
        }
    }

    public static RetroArchSearch OfThisComputer()
    {
        return RetroArchSearch.OfThisComputer(Path.GetDirectoryName(DataPaths.PointerPath())!);
    }

    /// <summary>Asks for an update. One at a time; what is asked while one waits is that one.</summary>
    public static void Request(bool enabled)
    {
        if (Search is not { } search)
        {
            return;
        }

        lock (s_lock)
        {
            bool waiting = s_next != null;
            s_next = (Program.DataRoot, enabled);
            if (!waiting)
            {
                s_work = s_work.ContinueWith(_ => UpdateNext(search), TaskScheduler.Default);
            }
        }
    }

    /// <summary>After an installation from the command line.</summary>
    public static void UpdateNow()
    {
        Update(OfThisComputer(), Program.DataRoot, LauncherSettings.Load().RetroArchList);
    }

    private static void UpdateNext(RetroArchSearch search)
    {
        (string DataRoot, bool Enabled) next;
        lock (s_lock)
        {
            next = s_next!.Value;
            s_next = null;
        }

        Found = Update(search, next.DataRoot, next.Enabled);
    }

    private static bool Update(RetroArchSearch search, string dataRoot, bool enabled)
    {
        try
        {
            return RetroArchListKeeper.Update(search, dataRoot, enabled);
        }
        catch (Exception e)
        {
            // the list is never a reason to stop the launcher or an installation
            Console.Error.WriteLine($"RetroArch list: {e.Message}");
            return false;
        }
    }
}
