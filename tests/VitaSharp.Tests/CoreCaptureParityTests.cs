using System.IO.Compression;
using VitaSharp.Core.Capture;
using VitaSharp.Desktop;
using VitaSharp.Libretro;
using VitaSharp.Renderer.Vulkan;

namespace VitaSharp.Tests;

/// <summary>
/// The libretro core's "Gravar tudo" (<see cref="CoreCapture"/>) leaves the same files as the desktop's F8
/// (<see cref="SessionCaptureControl"/>): both are the same <see cref="SessionCapture"/>, and the core gives it every hook the
/// desktop gives (notes, threads, GPU dump header, log, shader check). A hook the core left out would leave a file out.
/// </summary>
[Collection("guest")]
public sealed class CoreCaptureParityTests(GuestMemoryFixture fixture) : IDisposable
{
    private readonly HleHarness _harness = new(fixture, "coreparity");

    public void Dispose() => _harness.Dispose();

    [Fact]
    public void TheCoresCaptureHasTheFilesOfTheDesktops()
    {
        string desktopRoot = Path.Combine(_harness.Root, "desktop"), coreRoot = Path.Combine(_harness.Root, "core");
        var desktopOptions = new SessionCaptureOptions { Root = desktopRoot, SetPresentTap = null!, StartState = false };
        string desktop;
        using (var control = new SessionCaptureControl(_harness.Emu, new VulkanRendererOptions(), () => null, [], null, null, desktopOptions))
        {
            desktop = Record(control.Capture, desktopOptions);
        }

        var rendererOptions = new VulkanRendererOptions();
        SessionCaptureOptions coreOptions = CoreCapture.CreateOptions(_harness.Emu, rendererOptions, coreRoot, static _ => { });
        coreOptions.StartState = false;
        var core = new SessionCapture(_harness.Emu, coreOptions);
        string coreCapture;
        try
        {
            coreCapture = Record(core, coreOptions);
            Assert.Null(rendererOptions.PresentTap); // the tap went to the renderer's options, and away after the recording
        }
        finally
        {
            core.Dispose();
        }

        Assert.Equal(Files(desktop), Files(coreCapture));
        Assert.Equal(ZipEntries(desktop), ZipEntries(coreCapture));
        Assert.Contains("platform: desktop", File.ReadAllText(Path.Combine(desktop, "session.txt")), StringComparison.Ordinal);
        Assert.Contains("platform: libretro", File.ReadAllText(Path.Combine(coreCapture, "session.txt")), StringComparison.Ordinal);
    }

    /// <summary>Five presented frames between a start and a stop, as the renderer hands them to the tap.</summary>
    private static string Record(SessionCapture capture, SessionCaptureOptions options)
    {
        IPresentTap? tap = null;
        Action<IPresentTap?> setTap = options.SetPresentTap;
        options.SetPresentTap = given =>
        {
            setTap(given);
            tap = given;
        };
        Assert.True(capture.Start("test"));
        HleHarness.Until(() => capture.IsRecording && tap != null, "the recording to start");
        const int Width = 32, Height = 16;
        byte[] pixels = new byte[Width * Height * 4];
        for (int frame = 0; frame < 5; frame++)
        {
            Array.Fill(pixels, (byte)(frame * 40));
            tap!.OnPresent(new PresentInfo { Present = frame + 1, Flip = frame, VBlank = frame * 2, PresentNs = CaptureClock.NowNs, IntervalMs = 16.7f, Hitch = "" }, pixels, Width, Height);
        }

        Assert.True(capture.Stop("test end"));
        Assert.True(capture.Idle.Wait(120_000), "the recording was not saved");
        return capture.Dir!;
    }

    private static string[] Files(string folder) =>
        [.. Directory.GetFiles(folder, "*", SearchOption.AllDirectories).Select(file => Path.GetRelativePath(folder, file).Replace('\\', '/')).Order(StringComparer.Ordinal)];

    /// <summary>The entries of the capture's zip, inside its folder (whose name carries the time of the recording).</summary>
    private static string[] ZipEntries(string folder)
    {
        string zipPath = Directory.GetFiles(Path.GetDirectoryName(folder)!, "*.zip").Single();
        string prefix = Path.GetFileName(folder) + "/";
        using ZipArchive zip = ZipFile.OpenRead(zipPath);
        string[] entries = [.. zip.Entries.Select(static entry => entry.FullName.Replace('\\', '/'))];
        Assert.All(entries, entry => Assert.StartsWith(prefix, entry, StringComparison.Ordinal));
        return [.. entries.Select(entry => entry[prefix.Length..]).Order(StringComparer.Ordinal)];
    }
}
