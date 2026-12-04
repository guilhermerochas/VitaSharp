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

        string user = Environment.UserName;
        foreach (char separator in "/\\")
        {
            line.Replace($"{separator}{user}{separator}", $"{separator}<user>{separator}");
        }

        lock (_lock)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(File)!);
            System.IO.File.AppendAllText(File, line.AppendLine().ToString());
        }
    }
}
