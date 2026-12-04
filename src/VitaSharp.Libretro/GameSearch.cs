using VitaSharp.Core.Localization;
using VitaSharp.Core.RetroArch;
using VitaSharp.Core.Util;

namespace VitaSharp.Libretro;

/// <summary>The core started without a game: it puts the installed games, and the packages in the frontend's content folder
/// and the folders directly in it, in the frontend's list, says how many there are and ends.</summary>
internal sealed class GameSearch(string systemDirectory, string fsRoot)
{
    // RETRO_ENVIRONMENT_*
    public const uint EnvironmentSetSupportNoGame = 18;
    public const uint EnvironmentGetFileBrowserStartDirectory = 80;

    /// <summary>Frames the result is on the screen before the core ends.</summary>
    internal const int ResultFrames = 240;

    private int _framesLeft = ResultFrames;
    private bool _done;

    /// <summary>The result was on the screen long enough.</summary>
    public bool Ended => _framesLeft == 0;

    /// <summary>Tells the frontend that the core starts without a game.</summary>
    public static unsafe void Declare()
    {
        byte supported = 1;
        if (RetroCore.Environment != null)
        {
            RetroCore.Environment(EnvironmentSetSupportNoGame, &supported);
        }
    }

    /// <summary>Frontend's thread, every frame: reads some packages, so a large folder does not stop the frontend.</summary>
    public void Update()
    {
        if (_done)
        {
            _framesLeft--;
            return;
        }

        string? folder = RetroCore.EnvironmentPath(EnvironmentGetFileBrowserStartDirectory);
        bool searches = Directory.Exists(folder);
        GameListUpdate? update = GameList.Update(systemDirectory, fsRoot, searches ? [folder!, .. Subfolders(folder!)] : []);
        if (update is { IsComplete: false } unfinished)
        {
            RetroMessage.Progress(Loc.Format("CoreGamesListed", unfinished.Games + unfinished.Packaged, RetroArchGames.ListName), -1);
            return;
        }

        _done = true;
        RetroMessage.Warn(update is { } result
            ? Loc.Format("CoreGamesListed", result.Games + result.Packaged, RetroArchGames.ListName) : Loc.Get("CoreGamesNotListed"));
        if (!searches)
        {
            Log.Info("libretro: the frontend has no content folder: only the installed games are listed");
            RetroMessage.Warn(Loc.Get("CoreNoContentFolder"));
        }
    }

    private static string[] Subfolders(string folder)
    {
        return Directory.GetDirectories(folder, "*", new EnumerationOptions { IgnoreInaccessible = true });
    }
}
