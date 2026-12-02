using System.Globalization;

namespace VitaSharp.Core.Compat.Psp;

/// <summary>
/// The keys inside the KIRK engine (<see cref="PspKirk"/>), read from a text file the user provides. On a console they
/// are part of the hardware; they are not in the repository (docs/notes/psp-compat.md, "KIRK"). File format, one key
/// per line, '#' starts a comment:
/// <code>
/// kirk1 = 32 hex digits        the key that wraps the AES and CMAC keys of a command 1/10 header
/// kirk7.XX = 32 hex digits     the key of key seed XX (two hex digits) for commands 4 and 7
/// </code>
/// Where it is read: <see cref="CompatEnvVars.KirkKeys"/> when set, else <c>keys/kirk.txt</c> in the data folder (the
/// folder above <c>fs</c>). A missing file is an empty store: the commands that need a key answer
/// <see cref="PspKirk.ResultNotEnabled"/>.
/// </summary>
public sealed class KirkKeys
{
    /// <summary>The key length (AES-128).</summary>
    public const int KeyLength = 16;

    /// <summary>The file's name in the data folder's <c>keys</c> folder.</summary>
    public const string FileName = "kirk.txt";

    private readonly Dictionary<string, byte[]> _keys = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>An empty store.</summary>
    public static KirkKeys Empty => new();

    /// <summary>The path the keys are read from for the data folder whose file system root is
    /// <paramref name="fsRoot"/>.</summary>
    public static string DefaultPath(string fsRoot)
    {
        string dataRoot = Path.GetDirectoryName(Path.GetFullPath(fsRoot)) ?? fsRoot;
        return PathIn(Path.Combine(dataRoot, "keys"));
    }

    /// <summary>The path the keys are read from in the keys folder <paramref name="keysFolder"/> (the emulator's
    /// chosen keys folder), unless <see cref="CompatEnvVars.KirkKeys"/> names another file.</summary>
    public static string PathIn(string keysFolder)
    {
        string? overridePath = Environment.GetEnvironmentVariable(CompatEnvVars.KirkKeys);
        return string.IsNullOrEmpty(overridePath) ? Path.Combine(keysFolder, FileName) : overridePath;
    }

    /// <summary>The keys of the file at <paramref name="path"/>; an empty store when it does not exist.</summary>
    public static KirkKeys Load(string path)
    {
        KirkKeys keys = new();
        if (!File.Exists(path))
        {
            return keys;
        }

        keys.Parse(File.ReadAllText(path));
        return keys;
    }

    /// <summary>The keys of a file's text (lines that are not a valid key are skipped).</summary>
    public static KirkKeys FromText(string text)
    {
        KirkKeys keys = new();
        keys.Parse(text);
        return keys;
    }

    /// <summary>How many keys the store has.</summary>
    public int Count => _keys.Count;

    /// <summary>The key that wraps a command 1 header's keys.</summary>
    public byte[]? Kirk1 => Find("kirk1");

    /// <summary>The key of a command 4/7 key seed.</summary>
    public byte[]? ForSeed(uint seed)
    {
        return seed > 0xFF ? null : Find("kirk7." + seed.ToString("X2", CultureInfo.InvariantCulture));
    }

    /// <summary>The command 4/7 key seeds the store has a key for, in ascending order.</summary>
    public IReadOnlyList<uint> Seeds()
    {
        List<uint> seeds = [];
        foreach (string name in _keys.Keys)
        {
            // the names are this file's own format (kirk7.XX), not a behaviour choice
            if (name.StartsWith("kirk7.", StringComparison.OrdinalIgnoreCase)
                && uint.TryParse(name.AsSpan(6), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint seed)
                && seed <= 0xFF)
            {
                seeds.Add(seed);
            }
        }

        seeds.Sort();
        return seeds;
    }

    /// <summary>Sets a key (tests).</summary>
    public void Set(string name, ReadOnlySpan<byte> key)
    {
        if (key.Length != KeyLength)
        {
            throw new ArgumentException("a KIRK key is 16 bytes", nameof(key));
        }

        _keys[name] = key.ToArray();
    }

    private byte[]? Find(string name)
    {
        return _keys.TryGetValue(name, out byte[]? key) ? key : null;
    }

    private void Parse(string text)
    {
        foreach (string rawLine in text.Split('\n'))
        {
            string line = rawLine;
            int comment = line.IndexOf('#');
            if (comment >= 0)
            {
                line = line[..comment];
            }

            int equals = line.IndexOf('=');
            if (equals <= 0)
            {
                continue;
            }

            string name = line[..equals].Trim();
            string hex = line[(equals + 1)..].Trim().Replace(" ", "", StringComparison.Ordinal);
            if (hex.Length != KeyLength * 2)
            {
                continue;
            }

            // not a key (a non-hex digit): skipped
            if (Util.HexText.TryDecode(hex, out byte[] key))
            {
                _keys[name] = key;
            }
        }
    }
}
