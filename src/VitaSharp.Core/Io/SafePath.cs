namespace VitaSharp.Core.Io;

/// <summary>
/// The one rule for a host path made with text that a guest program, a package or a save state gives: it stays in the
/// folder it was meant for. Only the text is looked at (no disk access, nothing allocated for an ordinary name), so a
/// link the user put inside the data folder is followed as before.
/// </summary>
public static class SafePath
{
    /// <summary>
    /// <paramref name="relative"/> names something inside the folder it is joined to: no ".." (nor the spellings Windows
    /// reads as one, dots and spaces), no ':' (a second device on the Vita; a drive or an alternate stream on Windows) and
    /// no Windows device (NUL, CON...) where this Windows would open the device.
    /// </summary>
    public static bool IsInside(string relative) => !relative.Contains(':') && !Leaves(relative) && !IsHostDevice(relative);

    /// <summary>One folder or file name (a title ID, a communication ID): inside, with no separator and not empty.</summary>
    public static bool IsName(string name) =>
        name.AsSpan().Trim(" .").Length > 0 && name.AsSpan().IndexOfAny('/', '\\') < 0 && IsInside(name);

    /// <summary>
    /// A part of a path leaves its folder on this host. A ':' does only on Windows: elsewhere it is an ordinary character
    /// of a folder name the user may have.
    /// </summary>
    public static bool Leaves(string part)
    {
        if (OperatingSystem.IsWindows() && part.Contains(':'))
        {
            return true;
        }

        ReadOnlySpan<char> rest = part;
        while (true)
        {
            int separator = rest.IndexOfAny('/', '\\');
            ReadOnlySpan<char> segment = separator < 0 ? rest : rest[..separator];
            if (segment.Length > 0 && segment is not "." && segment.Trim(" .").Length == 0)
            {
                return true;
            }

            if (separator < 0)
            {
                return false;
            }

            rest = rest[(separator + 1)..];
        }
    }

    /// <summary>Throws when <paramref name="part"/> would leave the folder it is joined to.</summary>
    public static void Require(string part)
    {
        if (Leaves(part))
        {
            throw new InvalidDataException($"\"{part}\" leaves the folder it belongs to");
        }
    }

    /// <summary>Windows opens a device, not a file, for some names in any folder. Which ones depends on its version, so
    /// for those names Windows is asked how it reads the path (text only).</summary>
    private static bool IsHostDevice(string relative)
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        ReadOnlySpan<char> name = relative.AsSpan(relative.AsSpan().LastIndexOfAny('/', '\\') + 1);
        int dot = name.IndexOf('.');
        ReadOnlySpan<char> stem = (dot < 0 ? name : name[..dot]).TrimEnd(' ');
        bool reserved = stem.Length switch
        {
            3 => Is(stem, "CON") || Is(stem, "NUL") || Is(stem, "AUX") || Is(stem, "PRN"),
            4 => Is(stem[..3], "COM") || Is(stem[..3], "LPT"),
            6 => Is(stem, "CONIN$"),
            7 => Is(stem, "CONOUT$"),
            _ => false,
        };
        return reserved && Path.GetFullPath(@"C:\folder\" + relative).StartsWith(@"\\.\", StringComparison.Ordinal);
    }

    private static bool Is(ReadOnlySpan<char> name, string device) => name.Equals(device, StringComparison.OrdinalIgnoreCase);
}
