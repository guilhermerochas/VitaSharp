using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using VitaSharp.Core.Storage;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.RetroArch;

/// <summary>Where a RetroArch is looked for; nowhere by default, so a test only sees what it names. Nothing is searched
/// through: each place is one folder, one running program or one shortcut.</summary>
public sealed class RetroArchSearch
{
    private const string ChosenFileName = "retroarch-folder.txt";

    /// <summary>The file that keeps the folder the person chose last; null keeps none.</summary>
    public string? ChosenFile { get; init; }

    /// <summary>The programs of RetroArch that are running.</summary>
    public Func<IEnumerable<string>> Running { get; init; } = static () => [];

    /// <summary>The folders RetroArch's packages use.</summary>
    public IReadOnlyList<string> Places { get; init; } = [];

    /// <summary>The start menu's folders (Windows) or those of the .desktop files (Linux).</summary>
    public IReadOnlyList<string> Shortcuts { get; init; } = [];

    /// <summary>This computer's places. <paramref name="settingsFolder"/> is VitaSharp's, outside its data folder.
    /// VITASHARP_RETROARCH names the only folder to look at.</summary>
    public static RetroArchSearch OfThisComputer(string settingsFolder)
    {
        if (Environment.GetEnvironmentVariable(EnvVars.RetroArch) is { Length: > 0 } only)
        {
            return new RetroArchSearch { Places = [only] };
        }

        return new RetroArchSearch
        {
            ChosenFile = Path.Combine(settingsFolder, ChosenFileName),
            Running = static () => Process.GetProcessesByName("retroarch").Select(ProgramOf).OfType<string>(),
            Places = RetroArchFolders.UsualPlaces().ToList(),
            Shortcuts = OperatingSystem.IsWindows()
                ? [Environment.GetFolderPath(Environment.SpecialFolder.Programs), Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms)]
                : OperatingSystem.IsLinux()
                    ? [Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "applications"), "/usr/share/applications"]
                    : [],
        };
    }

    /// <summary>The installations found, the most likely first.</summary>
    public IEnumerable<string> All()
    {
        return Candidates().Select(static place => Path.TrimEndingDirectorySeparator(Path.GetFullPath(place)))
            .Where(static place => RetroArchFolders.ConfigOf(place) != null)
            .Distinct(OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Keeps the folder the person chose, for the next time and for the launcher.</summary>
    public void Remember(string retroArch)
    {
        if (ChosenFile != null)
        {
            DataFolder.WritePointer(ChosenFile, retroArch);
        }
    }

    /// <summary>The program a Windows shortcut opens ([MS-SHLLINK]: the header, the item list, the link's path); null when
    /// it is not on this computer.</summary>
    private static string? TargetOfShortcut(byte[] link)
    {
        int flags = BinaryPrimitives.ReadInt32LittleEndian(link.AsSpan(0x14));
        int info = 0x4C + ((flags & 1) != 0 ? 2 + BinaryPrimitives.ReadUInt16LittleEndian(link.AsSpan(0x4C)) : 0);
        if ((flags & 2) == 0 || (link[info + 8] & 1) == 0)
        {
            return null;
        }

        bool unicode = BinaryPrimitives.ReadInt32LittleEndian(link.AsSpan(info + 4)) >= 0x24;
        ReadOnlySpan<byte> text = link.AsSpan(info + BinaryPrimitives.ReadInt32LittleEndian(link.AsSpan(info + (unicode ? 0x1C : 0x10))));
        Encoding encoding = unicode ? Encoding.Unicode : CodePagesEncodingProvider.Instance.GetEncoding(0) ?? Encoding.Latin1;
        return encoding.GetString(text).Split('\0')[0];
    }

    /// <summary>The program a .desktop file opens.</summary>
    private static string? TargetOfDesktopFile(string text)
    {
        string command = text.Split('\n').FirstOrDefault(static line => line.StartsWith("Exec=", StringComparison.Ordinal))?[5..].Trim() ?? "";
        return command.StartsWith('"') ? command.Split('"')[1] : command.Split(' ')[0];
    }

    private static string? ProgramOf(Process process)
    {
        using (process)
        {
            try
            {
                return process.MainModule?.FileName;
            }
            catch (Exception e) when (e is Win32Exception or InvalidOperationException or NotSupportedException)
            {
                return null; // another user's, or it has just ended
            }
        }
    }

    /// <summary>RetroArch's shortcuts in a folder and in the one its installer makes there.</summary>
    private static IEnumerable<string> ShortcutsIn(string folder)
    {
        var options = new EnumerationOptions { MatchCasing = MatchCasing.CaseInsensitive };
        return !Directory.Exists(folder) ? []
            : Directory.EnumerateDirectories(folder, "*retroarch*", options).Prepend(folder)
                .SelectMany(place => Directory.EnumerateFiles(place, "*retroarch*", options));
    }

    private static string? TargetOf(string shortcut)
    {
        try
        {
            return Path.GetExtension(shortcut).ToUpperInvariant() switch
            {
                ".LNK" => TargetOfShortcut(File.ReadAllBytes(shortcut)),
                ".DESKTOP" => TargetOfDesktopFile(File.ReadAllText(shortcut)),
                _ => null,
            };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentOutOfRangeException or IndexOutOfRangeException)
        {
            return null; // not readable, or cut short
        }
    }

    private IEnumerable<string> Candidates()
    {
        if (DataFolder.ReadPointer(ChosenFile, out _) is { } chosen)
        {
            yield return chosen;
        }

        foreach (string folder in Running().Select(Path.GetDirectoryName).OfType<string>().Concat(Places))
        {
            yield return folder;
        }

        foreach (string? program in Shortcuts.SelectMany(ShortcutsIn).Select(TargetOf))
        {
            if (Path.IsPathFullyQualified(program ?? ""))
            {
                yield return Path.GetDirectoryName(program)!;
            }
        }
    }
}
