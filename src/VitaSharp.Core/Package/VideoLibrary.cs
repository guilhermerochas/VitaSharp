using System.Globalization;
using VitaSharp.Core.Io;
using VitaSharp.Core.Media;

namespace VitaSharp.Core.Package;

/// <summary>The videos the user copied into ux0:video. The Videos application lists the rows of its database
/// (ux0:mms/video/AVContent.db, FW 3.74 NPXS10010), which the firmware's import writes (<see cref="VideoImport"/>).</summary>
public static class VideoLibrary
{
    /// <summary>The files the firmware's video import takes: the extensions fixed in its vs0:vsh/common/mms/meta_gen.suprx.</summary>
    private static readonly HashSet<string> s_extensions = new(StringComparer.OrdinalIgnoreCase) { ".mp4", ".m4v", ".mnv", ".mgv" };

    private const string RowQuery = "SELECT content_path FROM tbl_VPContent WHERE content_path IS NOT NULL";
    private const int MaxDescribed = 5;

    internal static string DatabasePath(string fsRoot) => FirmwareLayout.VideoDatabase.Host(fsRoot, MusicLibrary.DatabaseName);

    /// <summary>The videos the database has (0: not made yet, -1: it cannot be read).</summary>
    internal static int RowCount(string fsRoot) => Registered(fsRoot)?.Count ?? -1;

    /// <summary>The videos of ux0:video the Videos application does not list, or null when its database cannot be read.
    /// The system makes the database with the first video.</summary>
    public static List<(string Guest, long Size)>? Unlisted(string fsRoot)
    {
        return Registered(fsRoot) is { } registered
            ? MusicLibrary.Unlisted(fsRoot, FirmwareLayout.Video, registered, file => s_extensions.Contains(file.Extension))
            : null;
    }

    /// <summary>How many videos of ux0:video the Videos application does not list (0 when the folder cannot be read).</summary>
    public static int UnlistedCount(string fsRoot)
    {
        try
        {
            return Unlisted(fsRoot)?.Count ?? 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    private static HashSet<string>? Registered(string fsRoot)
    {
        string database = DatabasePath(fsRoot);
        return File.Exists(database) ? MusicLibrary.RegisteredPaths(database, RowQuery) : [];
    }

    /// <summary>The F8 capture's lines: each video of ux0:video with its codecs and whether the Videos application lists it
    /// (no file names).</summary>
    public static IEnumerable<string> Describe(string fsRoot)
    {
        var lines = new List<string>();
        try
        {
            string root = FirmwareLayout.Video.Host(fsRoot);
            List<(string Guest, long Size)>? unlisted = Unlisted(fsRoot);
            lines.Add($"video library: {RowCount(fsRoot)} row(s) in the Videos app's database, {(unlisted == null ? "which cannot be read" : $"{unlisted.Count} video(s) not in it")}");
            if (Directory.Exists(root))
            {
                var missing = new HashSet<string>(unlisted?.Select(video => MusicLibrary.HostPath(fsRoot, FirmwareLayout.Video, video.Guest)) ?? [], StringComparer.OrdinalIgnoreCase);
                foreach (FileInfo file in new DirectoryInfo(root).EnumerateFiles("*", SearchOption.AllDirectories).Take(MaxDescribed))
                {
                    string listed = !s_extensions.Contains(file.Extension) ? "not a type the system's import takes" : missing.Contains(file.FullName) ? "not listed" : "listed";
                    lines.Add($"video library: {Describe(file)}: {listed}");
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            lines.Add($"video library: not read ({e.GetType().Name})");
        }

        return lines;
    }

    /// <summary>A video without its name: extension, size and the codec of each of its streams.</summary>
    internal static string Describe(FileInfo file)
    {
        string codecs;
        try
        {
            using IMp4Demuxer? demuxer = Mp4Demuxers.Open(file.FullName);
            codecs = demuxer == null
                ? "codecs not read"
                : string.Join(" + ", demuxer.Streams.Select(stream => stream.Video
                    ? string.Create(CultureInfo.InvariantCulture, $"{stream.Codec} {stream.Width}x{stream.Height} {stream.FrameRate:F2} fps")
                    : string.Create(CultureInfo.InvariantCulture, $"{stream.Codec} {stream.SampleRate} Hz {stream.Channels} ch")));
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            codecs = $"codecs not read ({e.GetType().Name})";
        }

        return string.Create(CultureInfo.InvariantCulture, $"{file.Extension} of {file.Length} bytes, {codecs}");
    }
}
