using VitaSharp.Core.Hle;
using VitaSharp.Core.Io;

namespace VitaSharp.Core.Firmware;

/// <summary>
/// The system files of one console model. The update package carries, besides vs0, archives its installer puts over vs0
/// by model (target 0 every model, 1 the handheld, 2 the PS TV). One data folder serves both models of VitaSharp, so vs0
/// is the handheld's, and the PS TV's files that differ from it are in <see cref="PsTvFolder"/> next to it
/// (<see cref="FirmwareInstaller"/>). Only the PS TV model reads that folder, over vs0: a file that is not there is
/// vs0's. A firmware installed before the folder existed, or without PS TV archives, has none: the model then reads vs0
/// alone.
/// </summary>
public static class ModelSystemFiles
{
    /// <summary>The host folder of the PS TV's files. It is no device: nothing of the guest can name it.</summary>
    public const string PsTvFolder = "vs0_pstv";

    private const string SystemDevice = "vs0";

    /// <summary>The folder <paramref name="model"/> reads over vs0, which may not exist; null for the handheld.</summary>
    public static string? LayerOf(string fsRoot, ConsoleModel model) => model == ConsoleModel.PsTv ? Path.Combine(fsRoot, PsTvFolder) : null;

    /// <summary>The PS TV's system files are installed.</summary>
    public static bool HasPsTvFiles(string fsRoot) => Directory.Exists(Path.Combine(fsRoot, PsTvFolder));

    /// <summary>What tells the system files <paramref name="model"/> reads from another model's in the caches of what was
    /// read of them: the model's own folder when it has one, else the data folder (both models read the same files).</summary>
    internal static string CacheKey(string fsRoot, ConsoleModel model)
    {
        string root = Path.GetFullPath(fsRoot);
        return LayerOf(root, model) is { } layer && Directory.Exists(layer) ? layer : root;
    }

    /// <summary>The host folder <paramref name="hostPath"/> is one of the system partition: in vs0 or in a model's own
    /// files of it.</summary>
    public static bool Holds(string fsRoot, string hostPath) =>
        FirmwareLayout.HostToGuest(fsRoot, hostPath) is { } guest && guest.StartsWith(SystemDevice + ":", StringComparison.OrdinalIgnoreCase)
        && guest.Length > SystemDevice.Length + 1;

    /// <summary>The F8 capture's words on the PS TV model's files: how many there are, or how to have them.</summary>
    public static string Describe(string fsRoot)
    {
        string folder = Path.Combine(fsRoot, PsTvFolder);
        try
        {
            if (!Directory.Exists(folder))
            {
                return "PS TV vs0 not installed (the common one is read; installing the firmware again adds it)";
            }

            (int files, long bytes) = Measure(folder);
            return FormattableString.Invariant($"PS TV vs0 installed ({files} files, {bytes / 1024} KiB over the common one)");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return "PS TV vs0 not readable";
        }
    }

    /// <summary>The files under <paramref name="folder"/> and their size together.</summary>
    internal static (int Files, long Bytes) Measure(string folder)
    {
        int files = 0;
        long bytes = 0;
        foreach (string file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
        {
            files++;
            bytes += new FileInfo(file).Length;
        }

        return (files, bytes);
    }
}
