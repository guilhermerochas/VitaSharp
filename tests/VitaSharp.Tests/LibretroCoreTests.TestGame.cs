using System.Diagnostics;
using System.Runtime.InteropServices;
using VitaSharp.Core.Capture;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Util;
using VitaSharp.Libretro;

namespace VitaSharp.Tests;

/// <summary>
/// The test game (tests/VitaSharp.TestGame) through the libretro core, twice: with "Gravar tudo" off and with it on from
/// the start of the run to its end. The capture only watches: the console's results (results.txt) are the same, compared
/// by build/testgame-compare.sh as a run is compared with a real console's (the values that depend on the moment and the
/// host, expected/volatile.txt, are not compared). Needs the test game's package (VITASHARP_TESTGAME_VPK,
/// build/testgame-core-capture.sh) and a Vulkan driver (a software one is enough).
/// </summary>
public sealed unsafe partial class LibretroCoreTests
{
    /// <summary>The longest a run of the test game may take before the test says where it stopped.</summary>
    private static readonly TimeSpan s_testGameLimit = TimeSpan.FromMinutes(20);

    [TestGameFact]
    [Trait("Category", "Slow")]
    public void TheTestGameHasTheSameResultsWithTheCaptureOnAndOff()
    {
        string package = Path.GetFullPath(System.Environment.GetEnvironmentVariable(EnvVars.TestGameVpk)!);
        _noVulkan.Dispose();
        using IDisposable driver = SoftwareVulkan.Use();
        string withoutCapture = RunTestGame(package, "capture-off", false);
        string withCapture = RunTestGame(package, "capture-on", true);

        // the checks that measure the host's timing (expected/volatile.txt "measured time": how late a delay or a wake-up
        // ends on this machine) pass or fail with the host's load, in any two runs; the capture is host load too
        withoutCapture = WithoutHostTimings(withoutCapture);
        withCapture = WithoutHostTimings(withCapture);
        string recording = Path.Combine(_root, "capture-off.txt");
        (int recorded, string recordOutput) = CompareTestGame("--record", withoutCapture, recording);
        Assert.True(recorded == 0, recordOutput);
        (int compared, string compareOutput) = CompareTestGame(null, withCapture, recording);
        Assert.True(compared == 0, $"the results with the capture on differ from the run without it:\n{compareOutput}");
    }

    /// <summary>
    /// The F8 capture of the test game's files area (tests/VitaSharp.TestGame, check_partial_read): io_failures.txt lists
    /// every file the game opened with how far it was read. The file the game read only 4 KB of is "opened 2, read 4096
    /// of 65536, not read to the end" (opened to write it, then to read it); the file it read to the end, next to it,
    /// is "read 65536 of 65536" without that remark. The core shows no boot picture and the game presents its own
    /// frames from the start, so context.txt has no "window: boot picture" line and the report no boot-picture finding.
    /// </summary>
    [TestGameFact]
    [Trait("Category", "Slow")]
    public void TheTestGameCaptureSaysHowFarEachFileWasRead()
    {
        string package = Path.GetFullPath(System.Environment.GetEnvironmentVariable(EnvVars.TestGameVpk)!);
        _noVulkan.Dispose();
        using IDisposable driver = SoftwareVulkan.Use();
        string results = RunTestGame(package, "capture-files", true, "files");
        string run = File.ReadAllText(results);
        Assert.Contains("files\tread_part_4k_of_64k\tOK", run, StringComparison.Ordinal);
        Assert.Contains("files\tread_whole_64k\tOK", run, StringComparison.Ordinal);

        Assert.NotNull(_lastCapture);
        string ioFailures = CaptureEntryText(_lastCapture, "io_failures.txt");
        string part = Assert.Single(ioFailures.Split('\n'), line => line.Contains("VSTEST/reads_part.bin:", StringComparison.OrdinalIgnoreCase)).TrimEnd('\r');
        Assert.Contains(": opened 2, read 4096 of 65536 (", part, StringComparison.Ordinal);
        Assert.EndsWith(", not read to the end)", part, StringComparison.Ordinal);
        string whole = Assert.Single(ioFailures.Split('\n'), line => line.Contains("VSTEST/reads_whole.bin:", StringComparison.OrdinalIgnoreCase)).TrimEnd('\r');
        Assert.Contains(": opened 2, read 65536 of 65536 (", whole, StringComparison.Ordinal);
        Assert.DoesNotContain("not read to the end", whole, StringComparison.Ordinal);

        string context = CaptureEntryText(_lastCapture, "context.txt");
        Assert.DoesNotContain("window: boot picture of ", context, StringComparison.Ordinal);
        string report = CaptureEntryText(_lastCapture, "report.txt");
        Assert.DoesNotContain("boot-picture", report, StringComparison.Ordinal);
    }

    /// <summary>The zip of the last capture <see cref="RunTestGame"/> recorded (null without one).</summary>
    private string? _lastCapture;

    /// <summary>The text of the capture's file <paramref name="name"/> (at any folder of the zip).</summary>
    private static string CaptureEntryText(string zip, string name)
    {
        using System.IO.Compression.ZipArchive archive = System.IO.Compression.ZipFile.OpenRead(zip);
        System.IO.Compression.ZipArchiveEntry? entry = archive.Entries.FirstOrDefault(e => e.Name == name);
        Assert.True(entry != null, $"no {name} in the capture: {string.Join(", ", archive.Entries.Select(e => e.FullName))}");
        using var reader = new StreamReader(entry.Open());
        return reader.ReadToEnd();
    }

    /// <summary>Installs and runs the test game in a data folder of its own until its automatic run is done, as a player
    /// would leave it (no input: the input checks are SKIP; the dialogs are answered at once). With
    /// <paramref name="capture"/>, the option "Gravar tudo" is turned on as the game starts and off once it is done.
    /// With <paramref name="areas"/>, the automatic run runs only those areas (ux0:data/VSTEST/only_areas).</summary>
    /// <returns>The results.txt of the run.</returns>
    private string RunTestGame(string package, string name, bool capture, string? areas = null)
    {
        string system = Path.Combine(_root, name);
        Directory.CreateDirectory(system);
        if (areas != null)
        {
            string vstest = Directory.CreateDirectory(Path.Combine(system, "VitaSharp", "fs", "ux0", "data", "VSTEST")).FullName;
            File.WriteAllText(Path.Combine(vstest, "only_areas"), areas);
        }

        nint systemText = Marshal.StringToCoTaskMemUTF8(system);
        s_systemDirectory = systemText;
        nint on = Marshal.StringToCoTaskMemUTF8("on"), off = Marshal.StringToCoTaskMemUTF8("off");
        // the whole run: no length limit
        CoreCapture.ConfigureOptions = options => options.MaxSeconds = 0;
        CommonDialog.ImeDefaultText = "VitaSharp";
        try
        {
            s_variables[CoreOptions.Capture] = off;
            Install(package);
            RetroCore.Services!.MessageDialog = null; // answered at once, as --dialogs=auto
            SessionCapture recorder = RetroCore.Capture!.Capture;
            if (capture)
            {
                s_variables[CoreOptions.Capture] = on;
                s_variablesChanged = true;
            }

            string results = Path.Combine(system, "VitaSharp", "fs", "ux0", "data", "VSTEST", "results.txt");
            var hang = Stopwatch.StartNew();
            while (!(File.Exists(results) && ReadSharedText(results).Contains("\n# done", StringComparison.Ordinal)))
            {
                Assert.True(hang.Elapsed < s_testGameLimit,
                    $"the test game did not finish:\n{(File.Exists(results) ? ReadSharedText(results) : "no results.txt")}\n{string.Join('\n', s_log.TakeLast(60))}");
                Call("retro_run");
            }

            if (capture)
            {
                Assert.True(recorder.IsRecording, "the recording stopped before the run was done");
                s_variables[CoreOptions.Capture] = off;
                s_variablesChanged = true;
                while (recorder.IsRecording || !recorder.Idle.IsSet)
                {
                    Assert.True(hang.Elapsed < s_testGameLimit, "the recording was not saved");
                    Call("retro_run");
                }

                Assert.NotNull(recorder.LastZip);
                Assert.True(File.Exists(recorder.LastZip));
                _lastCapture = recorder.LastZip;
                // the crash-safe recording of a whole run: its control file is gone once saved, and session.txt says it
                // had one and how often its files reached the disk
                Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(recorder.Dir!)!, "*" + CaptureCrashSafety.ControlSuffix));
                Assert.Contains("crash-safe: control file ", File.ReadAllText(Path.Combine(recorder.Dir!, "session.txt")));
            }
            else
            {
                Assert.False(recorder.IsRecording);
            }

            string copy = Path.Combine(_root, name + "-results.txt");
            File.WriteAllText(copy, ReadSharedText(results));
            Call("retro_unload_game");
            Call("retro_deinit");
            return copy;
        }
        finally
        {
            s_variables.Clear();
            s_variablesChanged = false;
            CoreCapture.ConfigureOptions = null;
            CommonDialog.ImeDefaultText = null;
            s_systemDirectory = _systemDirectory;
            Marshal.FreeCoTaskMem(systemText);
            Marshal.FreeCoTaskMem(on);
            Marshal.FreeCoTaskMem(off);
        }
    }

    /// <summary>build/testgame-compare.sh: records <paramref name="results"/> (<paramref name="mode"/> --record) or
    /// compares it with a recording.</summary>
    private (int ExitCode, string Output) CompareTestGame(string? mode, string results, string recording)
    {
        string bash = PrepushCheckTests.Bash() ?? throw new InvalidOperationException("no bash");
        var start = new ProcessStartInfo(bash)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = _root,
        };
        start.ArgumentList.Add(Path.Combine(TestRepoRoot.Get(), "build", "testgame-compare.sh"));
        if (mode != null)
        {
            start.ArgumentList.Add(mode);
        }

        start.ArgumentList.Add(results);
        start.ArgumentList.Add(recording);
        using Process process = Process.Start(start)!;
        Task<string> error = process.StandardError.ReadToEndAsync();
        string output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, output + error.Result);
    }

    /// <summary>A copy of <paramref name="results"/> where the checks of expected/volatile.txt whose value is a "measured
    /// time" are SKIP (build/testgame-compare.sh compares neither side then).</summary>
    private static string WithoutHostTimings(string results)
    {
        var timings = new List<(string Area, System.Text.RegularExpressions.Regex Check)>();
        string rules = Path.Combine(TestRepoRoot.Get(), "tests", "VitaSharp.TestGame", "expected", "volatile.txt");
        foreach (string line in File.ReadAllLines(rules))
        {
            string[] field = line.Split('\t');
            if (field.Length >= 4 && !line.StartsWith('#') && field[2] == "any" && field[3] == "measured time")
            {
                string pattern = "^" + System.Text.RegularExpressions.Regex.Escape(field[1]).Replace("\\*", ".*", StringComparison.Ordinal) + "$";
                timings.Add((field[0], new System.Text.RegularExpressions.Regex(pattern)));
            }
        }

        Assert.NotEmpty(timings);
        var output = new List<string>();
        foreach (string line in File.ReadAllLines(results))
        {
            string[] field = line.Split('\t');
            bool timing = field.Length >= 4 && timings.Any(rule => rule.Area == field[0] && rule.Check.IsMatch(field[1]));
            if (timing)
            {
                field[2] = "SKIP";
                output.Add(string.Join('\t', field));
            }
            else
            {
                output.Add(line);
            }
        }

        string copy = Path.ChangeExtension(results, ".compared.txt");
        File.WriteAllLines(copy, output);
        return copy;
    }

    private static string ReadSharedText(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(file);
        return reader.ReadToEnd();
    }
}

/// <summary>[Fact] of a test game run: skipped without the test game's package (VITASHARP_TESTGAME_VPK), a Vulkan driver,
/// shaderc or bash, each with what is missing.</summary>
public sealed class TestGameFactAttribute : FactAttribute
{
    public TestGameFactAttribute()
    {
        string? package = Environment.GetEnvironmentVariable(EnvVars.TestGameVpk);
        if (string.IsNullOrEmpty(package) || !File.Exists(package))
        {
            Skip = $"no test game package: set {EnvVars.TestGameVpk} to VitaSharpTest.vpk (tests/VitaSharp.TestGame/build.sh, or the CI artifact testgame-vpk)";
        }
        else if ((SoftwareVulkan.SkipReason ?? ShadercAvailability.SkipReason) is { } reason)
        {
            Skip = reason;
        }
        else if (PrepushCheckTests.Bash() == null)
        {
            Skip = "no bash for build/testgame-compare.sh (Windows: Git for Windows)";
        }
    }
}
