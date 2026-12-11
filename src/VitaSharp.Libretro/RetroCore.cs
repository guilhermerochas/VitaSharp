using System.Diagnostics;
using System.Runtime.InteropServices;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Host;
using VitaSharp.Core.Media;
using VitaSharp.Core.SaveState;
using VitaSharp.Core.Storage;
using VitaSharp.Core.Util;
using VitaSharp.Renderer.Vulkan;

namespace VitaSharp.Libretro;

/// <summary>
/// The core as the frontend sees it: the callbacks it gave, and the game it loaded. The API has one core per library, so
/// this is static; the frontend calls it from one thread. No exception may leave it (one that reaches the C caller ends
/// the frontend): what can fail is caught here, logged, and answered as the API defines.
/// </summary>
internal static unsafe partial class RetroCore
{
    // the frontend keeps the pointers of retro_system_info: these live as long as the library
    private static readonly byte* s_name = (byte*)Marshal.StringToCoTaskMemUTF8("VitaSharp");
    private static readonly byte* s_version = (byte*)Marshal.StringToCoTaskMemUTF8(SaveStateFile.EmulatorVersion);

    /// <summary>Packages, and the executables inside an application's folder (eboot.bin and the other SELFs).</summary>
    private static readonly byte* s_extensions = (byte*)Marshal.StringToCoTaskMemUTF8("vpk|zip|pkg|vci|psv|bin|self");

    /// <summary>The guest's speed while the frontend fast-forwards without a limit of its own, times the Vita's.</summary>
    private const double UnlimitedSpeed = 4;

    /// <summary>A frame while there is no game yet.</summary>
    private static readonly short[] s_silence = new short[800 * 2];
    private static readonly Picture s_black = new();

    /// <summary>The frontend's pad, read into the game once the guest lived its period (<see cref="GameSession.RunFrame"/>).</summary>
    private static readonly Action<GameSession> s_readInput = ReadInput;

    private static GameOpening? s_opening;
    private static GameSearch? s_search;
    private static GameSession? s_session;
    private static string? s_gamePath;
    private static bool s_shutdownAsked;

    public static delegate* unmanaged[Cdecl]<uint, void*, byte> Environment { get; set; }

    public static delegate* unmanaged[Cdecl]<void*, uint, uint, nuint, void> VideoRefresh { get; set; }

    public static delegate* unmanaged[Cdecl]<short*, nuint, nuint> AudioSampleBatch { get; set; }

    public static delegate* unmanaged[Cdecl]<void> InputPoll { get; set; }

    public static delegate* unmanaged[Cdecl]<uint, uint, uint, uint, short> InputState { get; set; }

    public static RetroSystemInfo SystemInfo => new()
    {
        LibraryName = s_name,
        LibraryVersion = s_version,
        ValidExtensions = s_extensions,
        NeedFullPath = 1,
        BlockExtract = 1,
    };

    /// <summary>The services of the running game (tests).</summary>
    internal static HostServices? Services => s_session?.Devices.Services;

    /// <summary>The capture of the running game (tests).</summary>
    internal static CoreCapture? Capture => s_session?.Capture;

    /// <summary>The running game (tests).</summary>
    internal static Core.Emulator? Emulator => s_session?.Emulator;

    /// <summary>What is installed before the chosen file can run, while it is (tests).</summary>
    internal static GameOpening? Opening => s_opening;

    public static void Init()
    {
        // the frontend closes the library after retro_deinit; the .NET runtime in it has threads that go on
        delegate* unmanaged[Cdecl]<void> ownCode = &RetroExports.Init;
        CoreLibraries.LookInside(NativeModulePin.PinModuleOf(ownCode));
        RetroLog.Install(Environment);
        string? systemDirectory = EnvironmentPath(RetroApi.EnvironmentGetSystemDirectory);
        CoreLogFile.Open(systemDirectory == null ? null : Path.Combine(systemDirectory, "VitaSharp"));
        Log.Info($"libretro: VitaSharp {SaveStateFile.EmulatorVersion}");
        CoreOptions.Declare();
        RetroPorts.Declare();
        // the native libraries of the core are next to it, not next to the frontend
        string? ownFolder = Path.GetDirectoryName(EnvironmentPath(RetroApi.EnvironmentGetLibretroPath));
        ShadercLoader.LibraryFolder = ownFolder;
        FFmpegLoader.LibraryFolder = ownFolder;
        CoreLibraries.LookIn(ownFolder);
        CoreLibraries.LogOrigins();
    }

    public static void Deinit()
    {
        UnloadGame();
        RetroPorts.Forget();
        s_largestResolution = s_resolution = 1;
        RetroLog.Remove();
        CoreLogFile.Close();
    }

    /// <summary>Opens <paramref name="path"/>: an executable inside its application's folder, or a package. What has to be
    /// installed first is, during the next frames. Null: the games are put in the frontend's list.</summary>
    public static bool LoadGame(string? path)
    {
        StartVideo();
        return Open(path);
    }

    private static bool Open(string? path)
    {
        UnloadGame();
        if (path != null && !File.Exists(path))
        {
            Log.Error("libretro: the game's file does not exist");
            return false;
        }

        if (EnvironmentPath(RetroApi.EnvironmentGetSystemDirectory) is not { } systemDirectory)
        {
            Log.Error("libretro: the frontend has no system directory");
            return false;
        }

        int pixelFormat = RetroApi.PixelFormatXrgb8888;
        if (Environment(RetroApi.EnvironmentSetPixelFormat, &pixelFormat) == 0)
        {
            Log.Error("libretro: the frontend does not take XRGB8888 pictures");
            return false;
        }

        try
        {
            string ownFolder = Path.Combine(systemDirectory, "VitaSharp");
            string fsRoot = Path.Combine(DataRoot(ownFolder), "fs");
            s_shutdownAsked = false;
            if (path == null)
            {
                s_search = new GameSearch(systemDirectory, fsRoot);
                return true;
            }

            s_opening = new GameOpening(path, systemDirectory, ownFolder, fsRoot);
            bool opened = !s_opening.Start() || StartGame(s_opening);
            s_gamePath = opened ? path : null;
            return opened;
        }
        catch (Exception failure)
        {
            s_opening = null;
            Log.Error($"libretro: the game was not opened: {failure.Message}");
            return false;
        }
    }

    /// <summary>Everything is installed: boots the game.</summary>
    private static bool StartGame(GameOpening opening)
    {
        s_opening = null;
        opening.Dispose();
        RetroInput.Forget();
        opening.WarnOfMissingFirmware();
        GameList.Update(opening.SystemDirectory, opening.FsRoot, Path.GetDirectoryName(opening.GameFile)!);
        try
        {
            s_session = new GameSession(opening.FsRoot, Path.Combine(opening.SystemDirectory, "VitaSharp", "shadercache"), opening.Executable!);
            return true;
        }
        catch (Exception failure)
        {
            Log.Error($"libretro: the game did not start: {failure.Message}");
            return false;
        }
    }

    public static void UnloadGame()
    {
        s_search = null;
        s_opening?.Dispose();
        s_opening = null;
        GameSession? session = s_session;
        s_session = null;
        s_gamePath = null;
        try
        {
            session?.Dispose();
        }
        catch (Exception failure)
        {
            Log.Error($"libretro: the game did not end cleanly: {failure}");
        }
    }

    /// <summary>The same executable again from its start.</summary>
    public static void Reset()
    {
        if (s_opening == null && s_gamePath is { } path && !Open(path)) // the frontend does not ask for the picture's size again
        {
            AskShutdown();
        }
    }

    /// <summary>One frame: the guest ends the vblank period it was given, the pad's state goes in, it is given the next
    /// one, and the sound and the picture of the period that ended come out (the picture waited for a moment).</summary>
    public static void Run()
    {
        if (s_session == null)
        {
            PollInput(); // a game reads the pad when its period ends (ReadInput)
        }

        if (s_opening is { } opening)
        {
            Wait(opening);
            return;
        }

        if (s_search is { } search)
        {
            search.Update();
            SendSound(s_silence);
            Show(s_black);
            if (search.Ended)
            {
                AskShutdown();
            }

            return;
        }

        if (s_session is not { } session)
        {
            return;
        }

        long start = Stopwatch.GetTimestamp(), game = start;
        try
        {
            ReadOnlySpan<short> sound = session.RunFrame(Speed(), s_readInput);
            game = Stopwatch.GetTimestamp();
            SendSound(sound);
        }
        catch (Exception failure)
        {
            Log.Error($"libretro: the frame failed: {failure}");
            AskShutdown();
        }

        long heard = Stopwatch.GetTimestamp();
        session.AwaitPicture();
        Show(session.LatestPicture());
        session.Speed.Add(start, game, heard, Stopwatch.GetTimestamp(), session.Devices.Pad, session.Pictures, session.PictureWaits);
        if (session.Ended)
        {
            AskShutdown();
        }
    }

    private static void ReadInput(GameSession session)
    {
        PollInput();
        session.Devices.Update(RetroInput.Over(InputState), session.FrontendWasAway);
    }

    private static void PollInput()
    {
        if (InputPoll != null)
        {
            InputPoll();
        }
    }

    /// <summary>One frame of an installation; the last one starts the game.</summary>
    private static void Wait(GameOpening opening)
    {
        bool ready = opening.Update();
        SendSound(s_silence);
        Show(s_black);
        if (opening.Failed || (ready && !StartGame(opening)))
        {
            AskShutdown();
        }
    }

    private static void SendSound(ReadOnlySpan<short> samples)
    {
        if (AudioSampleBatch == null)
        {
            return;
        }

        fixed (short* first = samples)
        {
            // a frontend may take a part; one that takes nothing has no room, and gets the next frame's
            nuint sent = 0, count = (nuint)samples.Length / 2, taken = 1;
            while (sent < count && taken > 0)
            {
                taken = AudioSampleBatch(first + sent * 2, count - sent);
                sent += taken;
            }
        }
    }

    /// <summary>How fast the frontend wants the game, times the Vita's speed: fast-forward, slow motion, or a display
    /// slower than the Vita's. A frontend that does not say wants 1.</summary>
    private static double Speed()
    {
        RetroThrottleState throttle;
        if (Environment == null || Environment(RetroApi.EnvironmentGetThrottleState, &throttle) == 0)
        {
            return 1;
        }

        if (throttle.Rate > 0)
        {
            return Math.Clamp(throttle.Rate * VBlank.PeriodSeconds, 0.1, 10);
        }

        return throttle.Mode == RetroApi.ThrottleFastForward ? UnlimitedSpeed : 1;
    }

    /// <summary>Tells the frontend, once per game, that the game is over.</summary>
    private static void AskShutdown()
    {
        if (!s_shutdownAsked && Environment != null)
        {
            s_shutdownAsked = true;
            Environment(RetroApi.EnvironmentShutdown, null);
        }
    }

    /// <summary>The data folder (firmware, games, licences, saves): the core's own one, or the one named by the
    /// data-root.txt the user put in it, as the desktop's data folder is chosen.</summary>
    private static string DataRoot(string ownFolder)
    {
        DataFolderResolution data = DataFolder.Resolve(new DataFolderInputs(null, null,
            Path.Combine(ownFolder, DataFolder.PointerFileName), ownFolder));
        if (data.Warning.Length > 0)
        {
            Log.Warn($"libretro: {data.Warning}");
        }

        return data.Root;
    }

    /// <summary>The path the frontend answers to <paramref name="command"/>, or null when it has none.</summary>
    internal static string? EnvironmentPath(uint command)
    {
        byte* path = null;
        if (Environment == null || Environment(command, &path) == 0 || path == null)
        {
            return null;
        }

        return Marshal.PtrToStringUTF8((nint)path);
    }
}
