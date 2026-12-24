using FFmpeg.AutoGen;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Media;

/// <summary>
/// Locates the FFmpeg shared libraries (avcodec/avformat/avutil). They ship next to the executable in "ffmpeg/"
/// (Windows and Linux, downloaded at build time by build/FFmpeg.targets) or come from the system: Homebrew on macOS,
/// the distribution's packages on Linux. Without them, video playback and the MP3/AAC audio decoders report
/// "no media" instead of failing. A build can have FFmpeg's decoders linked into VitaSharp itself (<see cref="Inside"/>): they
/// come first, but for a folder named in VITASHARP_FFMPEG, and then only the H.264 encoder is taken from those places.
/// </summary>
public static class FFmpegLoader
{
    private static readonly object s_lock = new();
    private static bool? s_available;
    private static IFunctionResolver? s_encoderLibraries;
    private static bool s_encoderLibrariesLookedFor;

    /// <summary><see cref="Loaded"/>'s folder when FFmpeg is <see cref="Inside"/>.</summary>
    public const string InsideVitaSharp = "inside VitaSharp";

    /// <summary>The address of a function linked into VitaSharp itself, by its name (0: there is none), for a build that has
    /// FFmpeg inside. Used only when every function is there: two FFmpegs never share a picture or a decoder. Null: nothing
    /// is inside. Set it before the first use.</summary>
    public static Func<string, nint>? Inside { get; set; }

    /// <summary>Where the "ffmpeg" folder is when it is not next to the executable: a library in another program (the
    /// libretro core) has its native libraries next to itself, and that program may have another FFmpeg. Set it before the
    /// first use.</summary>
    public static string? LibraryFolder { get; set; }

    /// <summary>The libraries in use: avcodec's version and the folder they came from ("" for the system's search,
    /// <see cref="InsideVitaSharp"/>); null before the first use and when there are none.</summary>
    public static (string Version, string Folder)? Loaded { get; private set; }

    /// <summary>FFmpeg was looked for: a game (or the capture's reader) played or decoded something.</summary>
    public static bool WasAskedFor
    {
        get
        {
            lock (s_lock)
            {
                return s_available != null;
            }
        }
    }

    public static bool Available
    {
        get
        {
            lock (s_lock)
            {
                return s_available ??= Init();
            }
        }
    }

    /// <summary>The libraries for <see cref="H264Encoder"/>, null when there are none. They are the ones in use, but an FFmpeg
    /// that is <see cref="Inside"/> has no H.264 encoder: then they are those of the folders, which the encoder uses for
    /// everything it does.</summary>
    internal static IFunctionResolver? EncoderLibraries
    {
        get
        {
            if (!Available)
            {
                return null;
            }

            if (Loaded?.Folder != InsideVitaSharp)
            {
                return DynamicallyLoadedBindings.FunctionResolver;
            }

            lock (s_lock)
            {
                if (!s_encoderLibrariesLookedFor)
                {
                    s_encoderLibrariesLookedFor = true;
                    s_encoderLibraries = Places().Where(place => place != InsideVitaSharp).Select(TryOpenForEncoder).FirstOrDefault(libraries => libraries != null);
                    if (s_encoderLibraries == null)
                    {
                        Log.Warn("The FFmpeg inside VitaSharp has no H.264 encoder and there is no other FFmpeg: camera videos disabled");
                    }
                }

                return s_encoderLibraries;
            }
        }
    }

    private static bool Init()
    {
        foreach (string place in Places())
        {
            if (place == InsideVitaSharp ? TryInside(new FFmpegInside(Inside!)) : TryLoad(place))
            {
                return true;
            }
        }

        Log.Warn(MissingMessage(MediaPlayers.Backend != null, VideoDecoders.Backend is not FFmpegVideoBackend, Mp4Demuxers.Backend != null,
            AudioFrameDecoders.AacBackend != null, AudioFrameDecoders.Mp3Backend != null));
        return false;
    }

    /// <summary>The places with an FFmpeg to try, in order: the folder that the person named in VITASHARP_FFMPEG,
    /// <see cref="InsideVitaSharp"/>, then the other folders; "" is the system's search.</summary>
    private static IEnumerable<string> Places()
    {
        IReadOnlyList<string> folders = SearchFolders(Environment.GetEnvironmentVariable(EnvVars.Ffmpeg),
            LibraryFolder ?? AppContext.BaseDirectory, OperatingSystem.IsMacOS());
        for (int i = 0; i < folders.Count; i++)
        {
            if (i == 1 && Inside != null) // after VITASHARP_FFMPEG's
            {
                yield return InsideVitaSharp;
            }
            // "avcodec-62.dll" on Windows, "libavcodec.so.62" on Linux, "libavcodec.62.dylib" on macOS
            if (folders[i].Length > 0 && HasAvcodec(folders[i]))
            {
                yield return folders[i];
            }
        }
        // Linux: the distribution's FFmpeg, found by the dynamic loader's default search path
        if (OperatingSystem.IsLinux())
        {
            yield return "";
        }
    }

    /// <summary>
    /// The folders tried in order: VITASHARP_FFMPEG, the copy next to the executable, then on macOS Homebrew's
    /// versioned ffmpeg@8 keg before its shared lib folder. FFmpeg.AutoGen 8.1 binds the 8.x libraries (libavcodec.62);
    /// once Homebrew's plain ffmpeg formula moved to 9.x (libavcodec.63), the 8.x series is only in the keg-only
    /// ffmpeg@8 formula (opt/ffmpeg@8/lib, never linked into lib), on Apple silicon (/opt/homebrew) and Intel (/usr/local).
    /// </summary>
    internal static IReadOnlyList<string> SearchFolders(string? environmentFolder, string baseDirectory, bool macOS)
    {
        var folders = new List<string>
        {
            environmentFolder ?? "",
            Path.Combine(baseDirectory, "ffmpeg"),
            baseDirectory,
        };
        if (macOS)
        {
            folders.AddRange(["/opt/homebrew/opt/ffmpeg@8/lib", "/usr/local/opt/ffmpeg@8/lib", "/opt/homebrew/lib", "/usr/local/lib"]);
        }

        return folders;
    }

    /// <summary>
    /// The warning when FFmpeg is missing: what is really off, given the front-end's own decoders (Android installs
    /// MediaExtractor/MediaCodec ones for every FFmpeg user but G.729 and the H.264 encoder, and carries no FFmpeg on
    /// purpose: it said "videos (SceAvPlayer) ... are disabled" while the movies played through MediaCodec).
    /// </summary>
    public static string MissingMessage(bool moviePlayer, bool h264Decoder, bool mp4Demuxer, bool aacDecoder, bool mp3Decoder)
    {
        var off = new List<string>();
        var replaced = new List<string>();
        void Feature(bool hasReplacement, string name) => (hasReplacement ? replaced : off).Add(name);
        Feature(moviePlayer, "videos (SceAvPlayer)");
        Feature(h264Decoder, "H.264 decoding (SceAvcdec)");
        Feature(mp4Demuxer, "MP4 reading (SceMp4)");
        Feature(aacDecoder, "AAC decoding (SceAudiodec)");
        Feature(mp3Decoder, "MP3 decoding (SceAudiodec)");
        off.Add("G.729 decoding (SceG729)");
        off.Add("H.264 encoding (camera videos)");
        string message = $"FFmpeg libraries not found: {string.Join(", ", off)} disabled";
        return replaced.Count == 0 ? message : $"{message}; {string.Join(", ", replaced)} through this platform's own decoders";
    }

    /// <summary>Whether <paramref name="dir"/> holds an avcodec library. A folder the process may not list counts as none:
    /// under Native AOT on Android the base directory is the app_process folder (/system/bin), which an app cannot read.</summary>
    private static bool HasAvcodec(string dir)
    {
        try
        {
            return Directory.Exists(dir) && Directory.EnumerateFiles(dir, "*avcodec*").Any();
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    /// <summary>Takes the FFmpeg linked into VitaSharp when it has every function, at the version of the bindings.</summary>
    private static bool TryInside(FFmpegInside libraries)
    {
        if (libraries.Missing is { } missing)
        {
            if (missing != FFmpegInside.s_functions[0])
            {
                Log.Warn($"FFmpeg inside VitaSharp is not used: it has no {missing}");
            }

            return false;
        }

        ffmpeg.RootPath = "";
        uint version = AvcodecVersion(libraries);
        if (version >> 16 != ffmpeg.LibraryVersionMap["avcodec"])
        {
            Log.Warn($"FFmpeg inside VitaSharp is not used: its avcodec is {VersionText(version)}");
            return false;
        }

        DynamicallyLoadedBindings.FunctionResolver = libraries;
        ffmpeg.av_log_set_level(ffmpeg.AV_LOG_ERROR);
        Loaded = (VersionText(version), InsideVitaSharp);
        Log.Info($"FFmpeg avcodec {VersionText(version)} is {InsideVitaSharp}");
        return true;
    }

    /// <summary>The libraries of a folder, beside the ones inside VitaSharp; null when they do not load.</summary>
    private static IFunctionResolver? TryOpenForEncoder(string dir)
    {
        try
        {
            ffmpeg.RootPath = dir; // only for this: the functions inside need no path
            IFunctionResolver libraries = FunctionResolverFactory.Create();
            uint version = AvcodecVersion(libraries);
            libraries.GetFunctionDelegate<vectors.av_log_set_level_delegate>("avutil", "av_log_set_level", true)(ffmpeg.AV_LOG_ERROR);
            Log.Info($"FFmpeg avcodec {VersionText(version)} loaded from {Place(dir)}, for the H.264 encoder");
            return libraries;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or NotSupportedException)
        {
            return null;
        }
    }

    private static uint AvcodecVersion(IFunctionResolver libraries)
    {
        return libraries.GetFunctionDelegate<vectors.avcodec_version_delegate>("avcodec", "avcodec_version", true)();
    }

    private static string VersionText(uint version) => $"{version >> 16}.{(version >> 8) & 0xFF}.{version & 0xFF}";

    private static string Place(string dir) => dir.Length > 0 ? dir : "the system library path";

    private static bool TryLoad(string dir)
    {
        try
        {
            ffmpeg.RootPath = dir;
            string version = VersionText(ffmpeg.avcodec_version());
            ffmpeg.av_log_set_level(ffmpeg.AV_LOG_ERROR);
            Loaded = (version, dir);
            Log.Info($"FFmpeg avcodec {version} loaded from {Place(dir)}");
            return true;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or NotSupportedException)
        {
            if (dir.Length > 0)
            {
                Log.Warn($"FFmpeg in {dir} could not be loaded: {e.Message}");
            }

            return false;
        }
    }
}
