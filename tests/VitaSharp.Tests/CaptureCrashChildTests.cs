using System.Diagnostics;
using VitaSharp.Core.Capture;

namespace VitaSharp.Tests;

/// <summary>
/// A process that dies while it records a "Gravar tudo" capture, for real: a child test host records frames and input,
/// waits until they reached the disk, and is killed (no stop, no handler of its own runs, like a native crash or the
/// player ending it). The parent then closes the capture as the next start does (Runner.CollectDeadCaptures and
/// FinishDeadCaptures): the folder gets log.txt, crash.txt, session.txt, report.txt with the frames recorded and the
/// zip. Killed and not crashed so no system crash dialog can open; the exit code then says how it ended.
/// </summary>
[Collection("guest")]
public sealed class CaptureCrashChildTests(GuestMemoryFixture fixture) : IDisposable
{
    /// <summary>Where the child records (its captures root); set only for the child.</summary>
    private const string ChildRootVariable = "VitaSharpTests_CaptureCrashChildRoot";
    private const int Frames = 5;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "vitasharp-capturechild-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, true);
        }
        catch (IOException)
        {
        }
    }

    /// <summary>
    /// The child's side: records <see cref="Frames"/> frames and an input event, waits until they are on disk, writes
    /// "ready" with its process id next to the captures and waits to be killed. Does nothing in a normal run.
    /// </summary>
    [Fact]
    public void TheChildRecordsUntilItIsKilled()
    {
        if (Environment.GetEnvironmentVariable(ChildRootVariable) is not { Length: > 0 } root)
        {
            return;
        }

        using var harness = new HleHarness(fixture, "capturechild");
        IPresentTap? tap = null;
        var cap = new SessionCapture(harness.Emu, new SessionCaptureOptions
        {
            Root = root,
            SetPresentTap = t => tap = t,
            StartState = false,
            GpuDump = false,
            Zip = false,
            Threads = () => "no threads",
            Info = () => "test info",
        });
        Assert.True(cap.Start("child"));
        HleHarness.Until(() => cap.IsRecording && tap != null, "the recording to start");
        const int Width = 16, Height = 8;
        byte[] px = new byte[Width * Height * 4];
        for (int f = 0; f < Frames; f++)
        {
            Array.Fill(px, (byte)(f * 40));
            tap!.OnPresent(new PresentInfo { Present = f + 1, Flip = f, PresentNs = CaptureClock.NowNs, Hitch = "" }, px, Width, Height);
        }

        cap.NoteKey("child-key");
        string frames = Path.Combine(cap.Dir!, "frames.vsfr");
        string input = Path.Combine(cap.Dir!, "input.tsv");
        HleHarness.Until(() =>
        {
            try
            {
                using var stream = new FileStream(input, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                string copy = Path.Combine(root, "probe.vsfr");
                File.Copy(frames, copy, overwrite: true);
                return FramesFile.ReadIndex(copy).Count == Frames && reader.ReadToEnd().Contains("child-key", StringComparison.Ordinal);
            }
            catch (Exception e) when (e is IOException or InvalidDataException)
            {
                return false;
            }
        }, "the frames and the input to reach the disk");
        // written aside and renamed: the parent polls for ready.txt and must never open it half written
        string written = Path.Combine(root, "ready.tmp");
        File.WriteAllText(written, Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        File.Move(written, Path.Combine(root, "ready.txt"));
        // killed by the parent long before this ends
        Thread.Sleep(TimeSpan.FromMinutes(3));
    }

    /// <summary>
    /// The parent: a child test host killed while it records leaves a control file and a folder with the frames and
    /// the input; the next start closes it, with the 5 frames in report.txt, crash.txt with the exit code and no
    /// control file left. Before, nothing closed it: the folder kept only the cut files.
    /// </summary>
    [Fact]
    public async Task ACaptureOfAKilledProcessIsClosedAtTheNextStart()
    {
        string root = Path.Combine(_root, "captures");
        Directory.CreateDirectory(root);
        string dotnet = Environment.ProcessPath is { } host && Path.GetFileNameWithoutExtension(host) == "dotnet"
            ? host
            : Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";
        var psi = new ProcessStartInfo(dotnet)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = _root,
        };
        psi.ArgumentList.Add("test");
        psi.ArgumentList.Add(typeof(CaptureCrashChildTests).Assembly.Location);
        psi.ArgumentList.Add("--filter");
        psi.ArgumentList.Add($"FullyQualifiedName={typeof(CaptureCrashChildTests).FullName}.{nameof(TheChildRecordsUntilItIsKilled)}");
        psi.Environment[ChildRootVariable] = root;
        psi.Environment["DOTNET_DbgEnableMiniDump"] = "0";
        using Process child = Process.Start(psi)!;
        Task<string> output = child.StandardOutput.ReadToEndAsync();
        Task<string> errors = child.StandardError.ReadToEndAsync();
        string ready = Path.Combine(root, "ready.txt");
        try
        {
            HleHarness.Until(() => File.Exists(ready) && File.ReadAllText(ready).Length > 0 || child.HasExited, "the child to record");
            if (!File.Exists(ready))
            {
                bool ended = child.WaitForExit(30_000);
                string details = ended ? await output + await errors : "";
                Assert.Fail("the child ended before it recorded:\n" + details);
            }
            int pid = int.Parse(File.ReadAllText(ready), System.Globalization.CultureInfo.InvariantCulture);
            using (var testHost = Process.GetProcessById(pid))
            {
                testHost.Kill();
                Assert.True(testHost.WaitForExit(60_000), "the killed test host did not end");
            }

            Assert.True(child.WaitForExit(120_000), "the child test run did not end");
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill(entireProcessTree: true);
            }
        }

        OpenCaptureRecord record = Assert.Single(CaptureCrashSafety.FindOrphans(root));
        Assert.Empty(Directory.GetFiles(record.Folder, "report.txt"));

        List<CaptureCrashSalvage.Claimed> collected = VitaSharp.Desktop.Runner.CollectDeadCaptures(root);
        VitaSharp.Desktop.Runner.FinishDeadCaptures(collected, new CapturePrivacy(null, null, null, null));

        CaptureCrashSalvage.Claimed claimed = Assert.Single(collected);
        Assert.Equal(record.Folder, claimed.Folder);
        string report = File.ReadAllText(Path.Combine(record.Folder, "report.txt"));
        Assert.Contains("Crash (salvaged after a crash", report);
        Assert.Contains($"frames: {Frames} presented", report);
        Assert.Contains("child-key", File.ReadAllText(Path.Combine(record.Folder, "input.tsv")));
        Assert.Contains("exit: exit code unknown", File.ReadAllText(Path.Combine(record.Folder, "crash.txt")));
        Assert.True(File.Exists(Path.Combine(record.Folder, "log.txt")), "no log.txt");
        Assert.True(File.Exists(record.Folder + ".zip"), "no zip");
        Assert.Empty(Directory.GetFiles(root, "*" + CaptureCrashSafety.ControlSuffix));
        Assert.Empty(Directory.GetFiles(root, "*" + CaptureCrashSalvage.ClaimSuffix));
    }
}
