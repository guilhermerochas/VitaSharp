using VitaSharp.Core.Util;

namespace VitaSharp.Core.Host.ArCards;

/// <summary>
/// The emulator option "Ativar cartas VR" (--ar-cards=on), shared by the desktop launcher and the Android app: OFF by
/// default, globally and per game. Off, nothing changes in any game (the cameras and motion sensors keep their own
/// settings, untouched). On, the Vita's rear camera and motion sensors come from the <see cref="ArEnvironment"/> (a table
/// with cards seen by a virtual Vita the player moves).
/// </summary>
public static class ArCardsOption
{
    /// <summary>The run option: <c>--ar-cards=on</c>.</summary>
    public const string Option = "--ar-cards";

    /// <summary>The background behind the table at start: <c>--ar-cards-background=dark|room|webcam</c> (the setting
    /// "Fundo das cartas VR"; dark by default).</summary>
    public const string BackgroundOption = "--ar-cards-background";

    /// <summary>"Cliques e toques so para o jogo" at start (the panel's switch, saved per game):
    /// <c>--ar-cards-touch-only=on</c>. Off by default: the mouse drives the virtual Vita and the cards.</summary>
    public const string TouchOnlyOption = "--ar-cards-touch-only";

    /// <summary>The setting's value of a background ("" = dark, the default).</summary>
    public static string BackgroundValue(ArBackground background) => background switch
    {
        ArBackground.Room => "room",
        ArBackground.Webcam => "webcam",
        _ => "",
    };

    /// <summary>The background of a setting value or option ("room", "webcam"; anything else = dark).</summary>
    public static ArBackground ParseBackground(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "room" => ArBackground.Room,
        "webcam" => ArBackground.Webcam,
        _ => ArBackground.Dark,
    };

    /// <summary>Off unless the player turns it on.</summary>
    public const bool DefaultEnabled = false;

    /// <summary>The folder of the data folder that holds the player's own card pictures, named by the card's number:
    /// 1.png ... 6.png (or .jpg/.jpeg).</summary>
    public const string CardFolderName = "ar-cards";

    /// <summary>The card folder of a data folder (desktop: Program.DataRoot; Android: the app's data folder).</summary>
    public static string CardFolder(string dataRoot) => Path.Combine(dataRoot, CardFolderName);

    /// <summary>Creates the (empty) card folder so the player finds where the pictures go; false when it cannot be made.</summary>
    public static bool EnsureCardFolder(string folder)
    {
        try
        {
            Directory.CreateDirectory(folder);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Log.Warn($"AR cards: the card folder {folder} could not be created: {e.Message}");
            return false;
        }
    }

    /// <summary>One line: which cards came from the folder and which use the generic marker.</summary>
    public static string DescribeCards(IReadOnlyCollection<int> fromFolder, string folder)
    {
        var missing = Enumerable.Range(1, ArScene.CardCount).Where(n => !fromFolder.Contains(n)).ToList();
        string own = fromFolder.Count > 0 ? string.Join(", ", fromFolder) : "none";
        string generic = missing.Count > 0 ? string.Join(", ", missing) : "none";
        return $"cards from {folder}: {own}; missing there (generic marker, which games do not recognise): {generic}";
    }

    /// <summary>What a game runs with: its own choice (null = none) over the global setting.</summary>
    public static bool Resolve(bool global, bool? game) => game ?? global;

    /// <summary>The run option for an effective setting: <c>--ar-cards=on</c>, or nothing when off (off adds no option,
    /// so a game's command line stays as it was before the option existed).</summary>
    public static IEnumerable<string> RunOptions(bool enabled)
    {
        if (enabled)
        {
            yield return Option + "=on";
        }
    }

    /// <summary>A new environment with the player's card pictures from <paramref name="cardFolder"/> (created, empty,
    /// so the player finds where they go), if any.</summary>
    public static ArEnvironment CreateEnvironment(string? cardFolder, ICameraSource? front = null, ArBackground background = ArBackground.Dark)
    {
        var scene = new ArScene { Background = background };
        if (cardFolder != null)
        {
            EnsureCardFolder(cardFolder);
            List<int> own = scene.LoadUserCards(cardFolder);
            Log.Info("AR cards: " + DescribeCards(own, cardFolder) + " (put the cards 1 to 6 there as 1.png ... 6.png)");
        }

        return new ArEnvironment(scene, front);
    }

    /// <summary>
    /// The option as a switch the player can flip while the game runs (the in-game panel): the host's camera and
    /// motion sources are wrapped by an <see cref="ArCardsSwitch"/>, on or off from <paramref name="enabled"/>. Off and
    /// never switched, the game reads exactly what it read without it.
    /// </summary>
    public static ArCardsSwitch Install(HostServices host, bool enabled, string? cardFolder, ArBackground background = ArBackground.Dark, bool touchOnly = false)
    {
        if (!enabled)
        {
            Capture.CaptureContext.RearCameraInfo = null;
        }

        var cardsSwitch = new ArCardsSwitch(host.Camera, host.Motion, () => CreateEnvironment(cardFolder, null, background), enabled, touchOnly);
        host.Camera = cardsSwitch;
        host.Motion = cardsSwitch;
        if (enabled)
        {
            Log.Info("AR cards: on (Ativar cartas VR) - " + cardsSwitch.Environment.Describe());
        }

        return cardsSwitch;
    }

    /// <summary>
    /// Applies the option to the host services: off returns null and leaves <paramref name="host"/> exactly as it was;
    /// on, the rear camera and the motion sensors become a new <see cref="ArEnvironment"/> (the front camera keeps its
    /// source) with the player's card pictures from <paramref name="cardFolder"/>, if any.
    /// </summary>
    public static ArEnvironment? Apply(HostServices host, bool enabled, string? cardFolder = null)
    {
        if (!enabled)
        {
            Capture.CaptureContext.RearCameraInfo = null;
            return null;
        }

        ICameraSource? front = host.Camera is FacingCameras facing ? facing[CameraFacing.Front] : host.Camera;
        ArEnvironment environment = CreateEnvironment(cardFolder, front);
        environment.BackdropCamera = host.Camera is FacingCameras facingBack ? facingBack[CameraFacing.Back] : host.Camera;
        host.Camera = environment;
        host.Motion = environment;
        Capture.CaptureContext.RearCameraInfo = environment.Describe;
        Log.Info("AR cards: on (Ativar cartas VR) - " + environment.Describe());
        return environment;
    }
}
