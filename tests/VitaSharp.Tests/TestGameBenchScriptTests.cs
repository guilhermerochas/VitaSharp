using System.Diagnostics;

namespace VitaSharp.Tests;

/// <summary>
/// build/testgame-bench.sh and build/testgame-bench.ps1 (the PC bench of a drawing thread, the test game's "bench" area)
/// with a fake dotnet first on the PATH that "runs" the test game: it writes a results.txt and a log with the lines the
/// emulator writes at the end of a run (the bench's config and measured lines, the guest thread's time-split,
/// PERF phases, the HLE call counts, PERF uniforms, PERF gc window). The script must write bench.txt with the frames
/// asked, run only the bench area, read the log and print the drawing thread's frame per drawn frame (pacing taken out
/// of the code time, uniforms and GC per drawn frame when only one in N is presented), the A/B difference when side B
/// gets another environment (--env-b), and the ratio phone / PC from a phone log's 10 s reports (medians).
/// </summary>
public abstract class TestGameBenchScriptTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "vitasharp-testgame-bench-" + Guid.NewGuid().ToString("N"));

    protected TestGameBenchScriptTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    /// <summary>The fake dotnet: the end-of-run lines of a bench run of 100 drawn frames, one in 4 presented (25).
    /// FAKE_CODE_MS (side B's environment) changes the guest thread's code time.</summary>
    private const string FakeDotnet = """
        #!/usr/bin/env bash
        # fake dotnet of TestGameBenchScriptTests: writes the bench's results.txt and an end-of-run log
        data=""
        log=""
        for arg in "$@"; do
          case "${arg}" in
            --data=*) data="${arg#--data=}" ;;
            --log=*) log="${arg#--log=}" ;;
          esac
        done
        vstest="${data}/fs/ux0/data/VSTEST"
        areas="$(cat "${vstest}/only_areas")"
        config="$(cat "${vstest}/bench.txt")"
        mkdir -p "${vstest}"
        {
          printf '# VitaSharp test game results: area\tcheck\tOK|FAIL|SKIP\tvalue\n'
          printf 'bench\tbench_setup\tOK\tprograms and resources made\n'
          printf 'bench\tbench_draws\tOK\t100 frames, 0 GXM errors\n'
          printf '# done ok=2 fail=0 skip=0\n'
        } >"${vstest}/results.txt"
        code="${FAKE_CODE_MS:-1200,0}"
        {
          echo "[22:28:02.546] [Info ] [2] areas ${areas} profile ${VITASHARP_PHONE_AFFINITY} mark ${VITASHARP_WORKER_PROF_FROM}"
          echo "[22:28:13.934] [Info ] [Guest:main] [guest] VSTEST bench config (ux0:data/VSTEST/bench.txt): ${config}"
          echo "[22:28:19.718] [Info ] [Guest:main] [guest] VSTEST bench measured 100 frames in 1600000 us"
          echo "[22:28:19.790] [Info ] [2]      28700 x sceGxmDrawPrecomputed"
          echo "[22:28:19.790] [Info ] [2]      27300 x sceGxmDraw"
          echo "[22:28:19.790] [Info ] [2]        100 x sceGxmBeginScene"
          echo "[22:28:19.793] [Info ] [2]   thread 'main' uid=0x40010009 prio=160 Dormant time-split=[code 590741 ${code}/1384,4/148,4, calls 590721 500,0/4467,0/142,1, waits 20 30,0/16,8/6,3 (n host/guest/lag ms; service calls 0), core releases 694]"
          echo "[22:28:19.805] [Info ] [2] PERF phases main: 400.00 M guest cycles in 330.6 ms of host time (0.8 ns/cycle); dispatch 0.00 M cycles 11% no cycles (longest 0.00 ms); hle 4650.7 ms, pacing sleeps 200.0 ms; blocks decoded on the thread 22 (0.1 ms)"
          echo "[22:28:19.865] [Info ] [2] PERF uniforms: recycled chunks zeroed 0 KB/frame in 0,000 ms/frame; copied by the guest 22400 KB/frame; slot tails zeroed 0 KB/frame"
          echo "[22:28:19.869] [Info ] [2] PERF gc window (frames 10-25, 1.7 s): 400.0 KB/frame, GC gen0 +3 gen1 +0 gen2 +0, pause 6 ms (0.4% of the time, 2.0 ms per GC), longest pause in one frame 2.5 ms"
          echo "[22:28:20.238] [Info ] [1] Process exit at guest frame 25"
        } >"${log}"
        exit 0
        """;

    /// <summary>Two 10 s reports of a phone's drawing thread (the medians are their averages).</summary>
    private const string PhoneLog = """
        [20:34:00.379] [Info ] [.NET TP Worker] PERF cycles RenderThread 0x40010757 prio 94 affinity 0x10000: since the last report (331 frames), guest code 2,41 M/frame (0 K blocks), charged HLE 0,35 M/frame; host time in native code 28,39 ms/frame (generated code 13,40, HLE calls from it 14,99, waits included), 6 returns/frame
        [20:34:00.379] [Info ] [.NET TP Worker] PERF hle calls: sceGxmDrawPrecomputed 1718321 (287/frame), sceGxmDraw 1634620 (273/frame); GXM uniforms copied 5622 KB/frame
        [20:34:00.379] [Info ] [.NET TP Worker] PERF thread window (last 10.0 s, 331 frames; ms of CPU, % of one core): RenderThread 8820 (88%); main 7600 (76%)
        [20:34:10.385] [Info ] [.NET TP Worker] PERF cycles RenderThread 0x40010757 prio 94 affinity 0x10000: since the last report (322 frames), guest code 2,21 M/frame (0 K blocks), charged HLE 0,35 M/frame; host time in native code 30,39 ms/frame (generated code 15,40, HLE calls from it 14,99, waits included), 6 returns/frame
        [20:34:10.385] [Info ] [.NET TP Worker] PERF hle calls: sceGxmDrawPrecomputed 1718321 (287/frame), sceGxmDraw 1634620 (273/frame); GXM uniforms copied 5622 KB/frame
        [20:34:10.385] [Info ] [.NET TP Worker] PERF thread window (last 10.0 s, 331 frames; ms of CPU, % of one core): RenderThread 8820 (88%); main 7600 (76%)
        """;

    protected void Check(string script)
    {
        Result result = Run(script);
        Assert.True(result.ExitCode == 0, result.Output);
        string table = File.ReadAllText(Path.Combine(_root, "out", "table.tsv")).ReplaceLineEndings("\n");
        Assert.Contains("1 in 4 presented", table);

        // the drawn frames: 100 (warmup 0); pacing (2 ms/frame) out of the code time; side B's code 1700 ms
        Assert.Contains("wall ms/frame (measured frames, guest clock)\t16.00\t16.00\t+0.0\t30.21\t1.89\n", table);
        Assert.Contains("thread ms/frame: code+HLE+waits\t15.30\t20.30\t+32.7\t29.39\t1.92\n", table);
        Assert.Contains("thread ms/frame: generated code (and dispatch)\t10.00\t15.00\t+50.0\t14.40\t1.44\n", table);
        Assert.Contains("thread ms/frame: HLE calls (CPU and blocking)\t5.00\t5.00\t+0.0\t14.99\t3.00\n", table);
        Assert.Contains("thread ms/frame: waits\t0.30\t0.30\t+0.0\t-\t-\n", table);
        Assert.Contains("guest M cycles/frame\t4.00\t4.00\t+0.0\t2.31\t0.58\n", table);
        Assert.Contains("ns per guest cycle (generated code)\t2.50\t3.75\t+50.0\t", table);
        Assert.Contains("pacing sleeps ms/frame\t2.00\t2.00\t+0.0\t-\t-\n", table);
        Assert.Contains("HLE calls/frame (all)\t561.00\t561.00\t+0.0\t-\t-\n", table);
        Assert.Contains("calls/frame sceGxmDrawPrecomputed\t287.00\t287.00\t+0.0\t287.00\t1.00\n", table);
        Assert.Contains("calls/frame sceGxmDraw\t273.00\t273.00\t+0.0\t273.00\t1.00\n", table);

        // per drawn frame: 22400 KB per presented frame x 25 presented / 100 drawn; the GC window's frames 10-25 are
        // 60 drawn frames
        Assert.Contains("uniform KB/frame copied\t5600.00\t5600.00\t+0.0\t5622.00\t1.00\n", table);
        Assert.Contains("GC: KB allocated/frame\t100.00\t100.00\t+0.0\t", table);
        Assert.Contains("GC: collections per 1000 frames\t50.00\t50.00\t+0.0\t", table);
        Assert.Contains("GC: pause % of the time\t0.40\t0.40\t+0.0\t", table);
        Assert.Contains("GC: longest pause in one frame ms\t2.50\t2.50\t+0.0\t", table);

        // what the script asked of the run: only the bench area, the frames, the phone profile's cores, the PERF mark
        // at the first presented frame after the warm-up
        string log = File.ReadAllText(Path.Combine(_root, "out", "A1", "log.txt"));
        Assert.Contains("areas bench profile 0x50 mark 1", log);
        Assert.Contains("frames=100 warmup=0 present=4", log);
        Assert.True(File.Exists(Path.Combine(_root, "out", "B2", "results.txt")), result.Output);
        Assert.False(Directory.Exists(Path.Combine(_root, "out", "A1", "data")), "the run's data folder is removed");
    }

    protected void CheckHelpAndErrors(string script)
    {
        Result help = Run(script, "--help");
        Assert.True(help.ExitCode == 0, help.Output);
        Assert.Contains("Usage: build/testgame-bench", help.Output);
        Result missing = Run(script, "--runs=1");
        Assert.True(missing.ExitCode != 0, missing.Output);
        Assert.Contains("--a and --vpk are required", missing.Output);
    }

    protected sealed record Result(int ExitCode, string Output);

    private static void WriteScript(string path, string text)
    {
        File.WriteAllText(path, text.ReplaceLineEndings("\n"));
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, File.GetUnixFileMode(path) | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
        }
    }

    /// <summary>Runs the script; without <paramref name="only"/>, a 2-run A/B of 100 frames (B: FAKE_CODE_MS=1700) with
    /// the phone log.</summary>
    private Result Run(string script, string? only = null)
    {
        string bash = PrepushCheckTests.Bash() ?? throw new InvalidOperationException("no bash");
        string shell = script == "sh" ? bash : PrepushCheckTests.PowerShell() ?? throw new InvalidOperationException("no PowerShell");
        string scriptPath = Path.Combine(TestRepoRoot.Get(), "build", "testgame-bench." + script);
        string desktop = Path.Combine(_root, "VitaSharp.Desktop.dll");
        string vpk = Path.Combine(_root, "VitaSharpTest.vpk");
        string phone = Path.Combine(_root, "phone.log");
        File.WriteAllText(desktop, "");
        File.WriteAllText(vpk, "");
        File.WriteAllText(phone, PhoneLog.ReplaceLineEndings("\n") + "\n");
        string lib = Path.Combine(_root, "fakelib");
        Directory.CreateDirectory(lib);
        WriteScript(Path.Combine(lib, "dotnet"), FakeDotnet);

        List<string> options = only != null
            ? [only]
            :
            [
                "--a=" + desktop, "--vpk=" + vpk, "--runs=2", "--frames=100", "--warmup=0", "--present=4",
                "--env-b=FAKE_CODE_MS=1700,0", "--phone-log=" + phone, "--out=" + Path.Combine(_root, "out"),
            ];
        var psi = new ProcessStartInfo(shell)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = _root,
        };
        if (script == "sh")
        {
            psi.ArgumentList.Add(scriptPath);
        }
        else
        {
            foreach (string argument in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", scriptPath })
            {
                psi.ArgumentList.Add(argument);
            }
        }

        foreach (string option in options)
        {
            psi.ArgumentList.Add(option);
        }

        // the script runs dotnet from bash (the .ps1 runs the .sh through bash), so one fake serves both
        psi.Environment["PATH"] = lib + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");
        using Process process = Process.Start(psi)!;
        Task<string> error = process.StandardError.ReadToEndAsync();
        string text = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return new Result(process.ExitCode, (text + error.Result).ReplaceLineEndings("\n"));
    }
}

/// <summary>build/testgame-bench.sh (Git Bash on Windows).</summary>
public sealed class TestGameBenchShTests : TestGameBenchScriptTests
{
    [PrepushTheory("sh")]
    [InlineData("table")]
    [InlineData("help")]
    public void Sh(string testCase)
    {
        if (testCase == "help")
        {
            CheckHelpAndErrors("sh");
        }
        else
        {
            Check("sh");
        }
    }
}

/// <summary>build/testgame-bench.ps1 (Windows PowerShell on Windows, pwsh on Linux and macOS; it runs the .sh through
/// bash).</summary>
public sealed class TestGameBenchPs1Tests : TestGameBenchScriptTests
{
    [PrepushTheory("ps1")]
    [InlineData("table")]
    [InlineData("help")]
    public void Ps1(string testCase)
    {
        if (testCase == "help")
        {
            CheckHelpAndErrors("ps1");
        }
        else
        {
            Check("ps1");
        }
    }
}
