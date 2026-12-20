using System.Collections.Concurrent;
using VitaSharp.Core.Loader.Self;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Firmware;

/// <summary>
/// Data the installed firmware's user modules carry, for an HLE that has to decide the way the module does by data the
/// module holds (the HLE keeps no copy of it). Read once per module file (path, size and time) and cached.
/// </summary>
public static class FirmwareModuleData
{
    /// <summary>Length of a title ID: four capital letters and five digits ("ABCD12345").</summary>
    public const int TitleIdLength = 9;

    private static readonly ConcurrentDictionary<string, (string Stamp, string[] TitleIds)> s_titleIds = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The title IDs written as string literals in the firmware module (installed under <paramref name="fsRoot"/>)
    /// that exports <paramref name="library"/>: every NUL-terminated string of four capital letters and five digits in
    /// the decrypted module, in file order. Empty without a firmware, without a module for the library, or when it
    /// cannot be read. <paramref name="model"/>: the console model whose system files are read.
    /// </summary>
    public static IReadOnlyList<string> TitleIds(string fsRoot, string library, Hle.ConsoleModel model = Hle.ConsoleModel.Handheld)
    {
        if (FirmwareLibraries.For(fsRoot, model).Provider(library) is not { } provider)
        {
            return [];
        }

        string host = provider.HostPath;
        try
        {
            var info = new FileInfo(host);
            string stamp = $"{info.Length}\t{info.LastWriteTimeUtc.Ticks}";
            if (s_titleIds.TryGetValue(host, out (string Stamp, string[] TitleIds) known) && known.Stamp == stamp)
            {
                return known.TitleIds;
            }

            string[] found = ScanTitleIds(SelfDecryptor.ToElf(File.ReadAllBytes(host), null));
            s_titleIds[host] = (stamp, found);
            return found;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            Log.Debug($"firmware module data: {provider.VitaPath}: {e.Message}");
            return [];
        }
    }

    /// <summary>Every NUL-terminated title ID string in <paramref name="image"/> (preceded by a NUL or the start).</summary>
    public static string[] ScanTitleIds(ReadOnlySpan<byte> image)
    {
        var found = new List<string>();
        for (int i = 0; i + TitleIdLength < image.Length; i++)
        {
            if ((i > 0 && image[i - 1] != 0) || image[i + TitleIdLength] != 0 || !IsTitleId(image.Slice(i, TitleIdLength)))
            {
                continue;
            }

            found.Add(System.Text.Encoding.ASCII.GetString(image.Slice(i, TitleIdLength)));
            i += TitleIdLength;
        }

        return [.. found];
    }

    private static bool IsTitleId(ReadOnlySpan<byte> text)
    {
        for (int i = 0; i < TitleIdLength; i++)
        {
            bool ok = i < 4 ? text[i] is >= (byte)'A' and <= (byte)'Z' : text[i] is >= (byte)'0' and <= (byte)'9';
            if (!ok)
            {
                return false;
            }
        }

        return true;
    }
}
