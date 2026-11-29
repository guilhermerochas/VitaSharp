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
/// Where it is read: <see cref="Util.EnvVars.KirkKeys"/> when set, else <c>keys/kirk.txt</c> in the data folder (the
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
        string? overridePath = Environment.GetEnvironmentVariable(Util.EnvVars.KirkKeys);
        if (!string.IsNullOrEmpty(overridePath))
        {
            return overridePath;
        }

        string dataRoot = Path.GetDirectoryName(Path.GetFullPath(fsRoot)) ?? fsRoot;
        return Path.Combine(dataRoot, "keys", FileName);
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

            try
            {
                _keys[name] = Convert.FromHexString(hex);
            }
            catch (FormatException)
            {
                // not a key: skipped
            }
        }
    }
}
