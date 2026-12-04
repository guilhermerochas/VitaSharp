using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SkiaSharp;
using VitaSharp.Core.Util;
using VitaSharp.Desktop.Launcher;
using VitaSharp.Desktop.Launcher.Ui;

namespace VitaSharp.Tests;

/// <summary>
/// Games whose pictures cannot be decoded (a copy that stopped half way, an empty file, another kind of file): the
/// launcher opens, shows them as games without a picture next to the others, and says so once per file in the log,
/// with the title ID and without the person's own folders.
/// </summary>
[Collection(LauncherCollection.Name)]
public sealed class UnreadableImageTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("vitasharp-badimage-").FullName;
    private readonly string? _savedData = Environment.GetEnvironmentVariable(EnvVars.Data);
    private readonly ILogSink? _savedSink = Log.Sink;
    private readonly LanguageScope _language = new();
    private readonly CollectingSink _log = new();

    public UnreadableImageTests()
    {
        File.WriteAllText(Path.Combine(_root, "launcher.json"), "{ \"CheckUpdates\": false, \"Language\": \"en\" }");
        Environment.SetEnvironmentVariable(EnvVars.Data, _root);
        Log.Sink = _log;
        LauncherApp.SetupHeadless();
    }

    public void Dispose()
    {
        Log.Sink = _savedSink;
        Environment.SetEnvironmentVariable(EnvVars.Data, _savedData);
        _language.Dispose();
        Directory.Delete(_root, true);
    }

    /// <summary>A PNG cut inside its signature, after it, inside its header chunk and after it.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    [InlineData(8)]
    [InlineData(20)]
    [InlineData(33)]
    public void APngWithoutItsPictureIsNoImage(int length)
    {
        AssertNoImage(Encoded(SKEncodedImageFormat.Png)[..length]);
    }

    [Fact]
    public void ATextFileIsNoImage()
    {
        AssertNoImage("this is not a picture"u8.ToArray());
    }

    [Fact]
    public void AJpegCutInItsHeadersIsNoImage()
    {
        AssertNoImage(Encoded(SKEncodedImageFormat.Jpeg)[..30]);
    }

    /// <summary>A file cut inside its picture may still show its first rows; it never throws.</summary>
    [Theory]
    [InlineData(SKEncodedImageFormat.Png)]
    [InlineData(SKEncodedImageFormat.Jpeg)]
    public void AFileCutAnywhereNeverThrows(SKEncodedImageFormat format)
    {
        byte[] whole = Encoded(format);
        for (int part = 1; part < 16; part++)
        {
            string path = InstallGame($"PCSB1{part:D4}", "Cut", whole[..(whole.Length * part / 16)]);
            Kit.LoadImage(path, 128);
            Kit.LoadImage(path);
        }

        Assert.NotNull(Kit.LoadImage(InstallGame("PCSB19999", "Whole", whole), 128));
    }

    [Fact]
    public void TheLauncherOpensAndShowsEveryGame()
    {
        byte[] png = Encoded(SKEncodedImageFormat.Png);
        InstallGame("PCSB20001", "Good Game", png);
        InstallGame("PCSB20002", "Cut Header", png[..33], png[..20]);
        InstallGame("PCSB20003", "Empty File", []);
        InstallGame("PCSB20004", "Text Inside", "text"u8.ToArray());
        LauncherSettings settings = LauncherSettings.Load();
        var main = new MainWindow(settings) { Width = 1440, Height = 900 };
        try
        {
            main.Show();
            foreach (string view in new[] { LauncherSettings.ViewGrid, LauncherSettings.ViewList })
            {
                settings.View = view;
                main.Navigate(MainWindow.PageLibrary);
                Pump();
                List<string> texts = main.GetVisualDescendants().OfType<TextBlock>().Select(static text => text.Text ?? "").ToList();
                // the titles, and the initials drawn in place of the pictures
                foreach (string shown in new[] { "Good Game", "Cut Header", "Empty File", "Text Inside", "CH", "EF", "TI" })
                {
                    Assert.Contains(shown, texts);
                }
            }

            foreach (GameEntry game in main.Games.ToList())
            {
                main.Navigate(MainWindow.PageGame, game);
                Pump();
            }
        }
        finally
        {
            main.Close();
        }

        foreach (string file in new[] { "PCSB20002/sce_sys/icon0.png", "PCSB20002/sce_sys/pic0.png", "PCSB20003/sce_sys/icon0.png", "PCSB20004/sce_sys/icon0.png" })
        {
            Assert.Single(_log.Lines, line => line.Contains(file, StringComparison.Ordinal));
        }

        Assert.DoesNotContain(_log.Lines, static line => line.Contains("PCSB20001/sce_sys", StringComparison.Ordinal));
    }

    private static void Pump()
    {
        for (int i = 0; i < 4; i++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
    }

    /// <summary>No image in either way the launcher decodes (scaled down, whole), and one line in the log for both.</summary>
    private void AssertNoImage(byte[] contents)
    {
        string path = InstallGame("PCSB30001", "Broken", contents);
        Assert.Null(Kit.LoadImage(path, 128));
        Assert.Null(Kit.LoadImage(path));
        string line = Assert.Single(_log.Lines, static line => line.Contains("PCSB30001", StringComparison.Ordinal));
        Assert.DoesNotContain(Path.GetFileName(_root), line, StringComparison.Ordinal);
    }

    private string InstallGame(string titleId, string title, byte[] icon, byte[]? background = null)
    {
        string folder = Path.Combine(_root, "fs", "ux0", "app", titleId);
        string system = Path.Combine(folder, "sce_sys");
        Directory.CreateDirectory(system);
        File.WriteAllBytes(Path.Combine(folder, "eboot.bin"), new byte[64]);
        DesktopLogicTests.WriteSfo(Path.Combine(system, "param.sfo"), ("APP_VER", "01.00"), ("CATEGORY", "gd"), ("TITLE", title), ("TITLE_ID", titleId));
        if (background != null)
        {
            File.WriteAllBytes(Path.Combine(system, "pic0.png"), background);
        }

        string path = Path.Combine(system, "icon0.png");
        File.WriteAllBytes(path, icon);
        return path;
    }

    /// <summary>A picture with detail in every row, so that its data is most of the file.</summary>
    private static byte[] Encoded(SKEncodedImageFormat format)
    {
        using var bitmap = new SKBitmap(128, 128);
        for (int y = 0; y < 128; y++)
        {
            for (int x = 0; x < 128; x++)
            {
                bitmap.SetPixel(x, y, new SKColor((byte)(x * y), (byte)((x * 7) ^ y), (byte)(x + (y * 5))));
            }
        }

        return bitmap.Encode(format, 90).ToArray();
    }

    private sealed class CollectingSink : ILogSink
    {
        private readonly List<string> _lines = [];

        public List<string> Lines
        {
            get
            {
                lock (_lines)
                {
                    return [.. _lines];
                }
            }
        }

        public void Write(LogLevel level, string thread, string message)
        {
            lock (_lines)
            {
                _lines.Add(message);
            }
        }
    }
}
