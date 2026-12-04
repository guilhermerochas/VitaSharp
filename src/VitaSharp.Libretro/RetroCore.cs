using System.Runtime.InteropServices;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.SaveState;
using VitaSharp.Core.Util;

namespace VitaSharp.Libretro;

/// <summary>
/// The core as the frontend sees it: the callbacks it gave, and the game it loaded. The API has one core per library, so
/// this is static; the frontend calls it from one thread. No exception may leave it (one that reaches the C caller ends
/// the frontend): what can fail is caught here, logged, and answered as the API defines.
/// </summary>
internal static unsafe class RetroCore
{
    // the frontend keeps the pointers of retro_system_info: these live as long as the library
    private static readonly byte* s_name = (byte*)Marshal.StringToCoTaskMemUTF8("VitaSharp");
    private static readonly byte* s_version = (byte*)Marshal.StringToCoTaskMemUTF8(SaveStateFile.EmulatorVersion);

    /// <summary>The executables inside an application's folder (eboot.bin and the other SELFs).</summary>
    private static readonly byte* s_extensions = (byte*)Marshal.StringToCoTaskMemUTF8("bin|self");

    private static GameSession? s_session;
    private static string? s_gamePath;
    private static bool s_shutdownAsked;

    public static delegate* unmanaged[Cdecl]<uint, void*, byte> Environment { get; set; }

    public static delegate* unmanaged[Cdecl]<void*, uint, uint, nuint, void> VideoRefresh { get; set; }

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

    /// <summary>The Vita's screen, its refresh rate and SceAudioOut's main port rate.</summary>
    public static RetroSystemAvInfo AvInfo => new()
    {
        Geometry = new RetroGameGeometry
        {
            BaseWidth = Picture.MaxWidth,
            BaseHeight = Picture.MaxHeight,
            MaxWidth = Picture.MaxWidth,
            MaxHeight = Picture.MaxHeight,
            AspectRatio = (float)Picture.MaxWidth / Picture.MaxHeight,
        },
        Timing = new RetroSystemTiming { FramesPerSecond = 1 / VBlank.PeriodSeconds, SampleRate = 48000 },
    };

    public static void Init()
    {
        // the frontend closes the library after retro_deinit; the .NET runtime in it has threads that go on
        delegate* unmanaged[Cdecl]<void> ownCode = &RetroExports.Init;
        NativeModulePin.PinModuleOf(ownCode);
        RetroLog.Install(Environment);
    }

    public static void Deinit()
    {
        UnloadGame();
        RetroLog.Remove();
    }

    /// <summary>Boots the executable at <paramref name="path"/> (inside its application's folder).</summary>
    public static bool LoadGame(string? path)
    {
        UnloadGame();
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
        {
            Log.Error("libretro: the game's file does not exist");
            return false;
        }

        if (SystemDirectory() is not { } systemDirectory)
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
            s_session = new GameSession(Path.Combine(systemDirectory, "VitaSharp", "fs"), path);
            s_gamePath = path;
            s_shutdownAsked = false;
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
        if (s_gamePath is { } path && !LoadGame(path))
        {
            AskShutdown();
        }
    }

    /// <summary>One frame: the pad's state goes in, the guest lives until its next vblank, its picture comes out.</summary>
    public static void Run()
    {
        if (InputPoll != null)
        {
            InputPoll();
        }

        if (s_session is not { } session)
        {
            return;
        }

        if (InputState != null)
        {
            session.Pad.Read(InputState);
        }

        try
        {
            session.RunFrame();
        }
        catch (Exception failure)
        {
            Log.Error($"libretro: the frame failed: {failure}");
            AskShutdown();
        }

        Picture picture = session.Pictures.Latest();
        if (VideoRefresh != null)
        {
            VideoRefresh(picture.Pixels, (uint)picture.Width, (uint)picture.Height, (nuint)picture.Width * sizeof(uint));
        }

        if (session.Ended)
        {
            AskShutdown();
        }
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

    /// <summary>The frontend's folder for firmware files, or null when it has none.</summary>
    private static string? SystemDirectory()
    {
        byte* directory = null;
        if (Environment == null || Environment(RetroApi.EnvironmentGetSystemDirectory, &directory) == 0 || directory == null)
        {
            return null;
        }

        return Marshal.PtrToStringUTF8((nint)directory);
    }
}
