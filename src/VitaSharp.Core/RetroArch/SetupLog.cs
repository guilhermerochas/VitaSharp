using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

namespace VitaSharp.Core.RetroArch;

/// <summary>The file the person sends when something fails: what was done and the whole error, with no user name and no
/// licence in it.</summary>
public sealed class SetupLog(string file)
{
    public const string FileName = "retroarch-setup.log";

    private readonly Lock _lock = new();
    private readonly List<string> _secrets = [];

    public string File { get; } = file;

    /// <summary>A text that never gets into the log (a licence pasted as text is part of the error about it).</summary>
    public void Hide(string? secret)
    {
        if (!string.IsNullOrWhiteSpace(secret))
        {
            _secrets.Add(secret);
        }
    }

    public void Start()
    {
        string? version = typeof(SetupLog).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        Write($"---- VitaSharp {version}, {RuntimeInformation.OSDescription}, {DateTime.Now.ToString("s", CultureInfo.InvariantCulture)}");
    }

    public void Write(string text)
    {
        var line = new StringBuilder(text);
        foreach (string secret in _secrets)
        {
            line.Replace(secret, "<licence>");
        }

        string written = WithoutUser(line.ToString());
        lock (_lock)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(File)!);
            System.IO.File.AppendAllText(File, written + Environment.NewLine);
        }
    }

    /// <summary>A text with the user's name taken out of its paths.</summary>
    public static string WithoutUser(string text)
    {
        foreach (char separator in "/\\")
        {
            text = text.Replace($"{separator}{Environment.UserName}{separator}", $"{separator}<user>{separator}", StringComparison.Ordinal);
        }

        return text;
    }
}
