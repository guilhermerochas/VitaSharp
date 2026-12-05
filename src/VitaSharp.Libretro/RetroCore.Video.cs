using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Util;

namespace VitaSharp.Libretro;

/// <summary>The pictures the frontend gets, and their size: the Vita's screen times the internal resolution.</summary>
internal static unsafe partial class RetroCore
{
    /// <summary>An image is sent again after this many frames: a frontend that starts its video driver anew (full screen)
    /// loses the one it had.</summary>
    internal const int MostRepeats = 60;

    /// <summary>How many sizes of the picture are in the log.</summary>
    private const int LoggedSizes = 20;

    private static volatile int s_resolution = 1;
    private static volatile int s_largestResolution = 1;
    private static bool s_canRepeat;
    private static (Picture? Picture, int Version) s_sent;
    private static int s_repeats;
    private static (int Width, int Height) s_size;
    private static int s_sizes;

    /// <summary>The player's internal resolution, times the Vita's.</summary>
    public static int InternalResolution => s_resolution;

    /// <summary>The internal resolution of the largest picture the frontend was told of.</summary>
    public static int LargestResolution => s_largestResolution;

    /// <summary>The picture's size, the Vita's refresh rate and the rate of its sound.</summary>
    public static RetroSystemAvInfo AvInfo => Describe(s_resolution, s_largestResolution);

    /// <summary>The player chose an internal resolution while a game runs (only within retro_run). A frontend that does not take
    /// larger pictures now is told of them when it opens the next game.</summary>
    public static void ChangeResolution(int resolution)
    {
        if (resolution == s_resolution)
        {
            return;
        }

        // as Beetle PSX and Dolphin do: SET_GEOMETRY cannot raise the largest size, and SET_SYSTEM_AV_INFO may start the
        // frontend's drivers anew
        RetroSystemAvInfo info = Describe(resolution, Math.Max(resolution, s_largestResolution));
        if (resolution <= s_largestResolution)
        {
            Environment(RetroApi.EnvironmentSetGeometry, &info.Geometry);
        }
        else if (Environment(RetroApi.EnvironmentSetSystemAvInfo, &info) == 0)
        {
            Log.Warn($"libretro: the frontend takes no larger picture now: the internal resolution is {resolution}x when the game is opened again");
            return;
        }

        s_largestResolution = Math.Max(resolution, s_largestResolution);
        s_resolution = resolution;
        s_sent = default;
    }

    /// <summary>The frontend opens a game, and asks for <see cref="AvInfo"/> after it.</summary>
    private static void StartVideo()
    {
        s_largestResolution = s_resolution = CoreOptions.ResolutionFactor();
        byte canRepeat = 0;
        s_canRepeat = Environment != null && Environment(RetroApi.EnvironmentGetCanDupe, &canRepeat) != 0 && canRepeat != 0;
        s_sent = default;
        s_size = default;
        s_sizes = 0;
    }

    private static RetroSystemAvInfo Describe(int resolution, int largest) => new()
    {
        Geometry = new RetroGameGeometry
        {
            BaseWidth = (uint)(Picture.MaxWidth * resolution),
            BaseHeight = (uint)(Picture.MaxHeight * resolution),
            MaxWidth = (uint)(Picture.MaxWidth * largest),
            MaxHeight = (uint)(Picture.MaxHeight * largest),
            AspectRatio = (float)Picture.MaxWidth / Picture.MaxHeight,
        },
        Timing = new RetroSystemTiming { FramesPerSecond = 1 / VBlank.PeriodSeconds, SampleRate = SoundOutput.Rate },
    };

    /// <summary>One picture a frame; the one the frontend has is not sent again (null) where it keeps it.</summary>
    private static void Show(Picture picture)
    {
        if (VideoRefresh == null)
        {
            return;
        }

        if ((picture.Width, picture.Height) != s_size && s_sizes < LoggedSizes)
        {
            s_sizes++;
            Log.Info($"libretro: picture of {picture.Width}x{picture.Height}, internal resolution {s_resolution}x");
        }

        s_size = (picture.Width, picture.Height);
        bool isRepeat = s_canRepeat && s_sent == (picture, picture.Version) && s_repeats < MostRepeats;
        s_repeats = isRepeat ? s_repeats + 1 : 0;
        s_sent = (picture, picture.Version);
        VideoRefresh(isRepeat ? null : picture.Pixels, (uint)picture.Width, (uint)picture.Height, (nuint)picture.Width * sizeof(uint));
    }
}
