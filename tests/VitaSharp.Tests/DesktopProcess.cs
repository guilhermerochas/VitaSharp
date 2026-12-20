using SkiaSharp;
using System.Diagnostics;

namespace VitaSharp.Tests;

/// <summary>
/// The front-end (VitaSharp.Desktop) as a child process, from the test's own output folder: what needs a guest memory
/// of its own (one per process) runs there, a game run above all. The child loads the same assemblies as the tests, so
/// the coverage collector counts what it executes too. Always with <c>--data=</c> a test folder (never the user's)
/// and, for the renderer, the software Vulkan driver (<see cref="SoftwareVulkan"/>).
/// </summary>
public static class DesktopProcess
{
    public sealed record Result(int ExitCode, string Output);

    private static string Exe => Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "VitaSharp.Desktop.exe" : "VitaSharp.Desktop");

    /// <summary>Runs the front-end with <paramref name="args"/> and <c>--data=<paramref name="data"/></c>; the output
    /// is stdout and stderr together (stdout only when <paramref name="withStandardError"/> is false). Fails the test
    /// when it does not end in <paramref name="timeoutMs"/>.</summary>
    /// <param name="systemLoader">Windows: the software driver through the system Vulkan loader (its ICD manifest) instead of
    /// loaded directly; a window surface needs it (GLFW creates the surface through the loader).</param>
    public static Result Run(string data, IEnumerable<string> args, int timeoutMs = 120_000, IDictionary<string, string>? env = null, bool softwareVulkan = true, bool systemLoader = false,
        bool withStandardError = true)
    {
        ProcessStartInfo psi = StartInfo(data, args);
        if (softwareVulkan)
        {
            foreach ((string? name, string? value) in SoftwareVulkan.ChildEnvironment(systemLoader))
            {
                psi.Environment[name] = value;
            }
        }

        if (env != null)
        {
            foreach ((string? k, string? v) in env)
            {
                psi.Environment[k] = v;
            }
        }

        using Process p = Process.Start(psi)!;
        return Collect(p, "VitaSharp.Desktop " + string.Join(' ', args), timeoutMs, withStandardError, s_outputDrainLimit);
    }

    /// <summary>How the front-end starts in every test: no window, on <paramref name="data"/>, with its output read.</summary>
    internal static ProcessStartInfo StartInfo(string data, IEnumerable<string> args)
    {
        var psi = new ProcessStartInfo(Exe)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = data,
        };
        psi.ArgumentList.Add("--data=" + data);
        foreach (string a in args)
        {
            psi.ArgumentList.Add(a);
        }
        // no window on screen, no audio device, no network, nothing from the user's own configuration
        psi.Environment[VitaSharp.Core.Util.EnvVars.HiddenWindow] = "1";
        psi.Environment.Remove(VitaSharp.Core.Util.EnvVars.Data);
        psi.Environment[VitaSharp.Core.Util.EnvVars.RetroArch] = "none";
        // `dotnet test --blame-crash` asks for a dump with COMPlus_DbgEnableMiniDump, which every process started from
        // the test host inherits. On the macOS runners the createdump of a crashed child never ended: it kept the output
        // pipes open and the crash showed as a hang. The DOTNET_ name wins over COMPlus_, here and in the processes the
        // child starts, so a crash ends the child at once with its signal's exit code
        psi.Environment["DOTNET_DbgEnableMiniDump"] = "0";
        return psi;
    }

    /// <summary>The longest the output of a process that ended (or was killed) is still waited for. A process it started
    /// that outlives it keeps the pipes open: an unbounded wait for their end hung the whole test run (macOS CI, the
    /// blame collector's 20 min inactivity abort) instead of failing the one test with the output it had. The wait is for
    /// the end of the output itself (its pipes closed); the limit only guards against that hang, far above the time a
    /// loaded machine takes to report the end of an output that did close (30 s was not enough under load).</summary>
    internal static readonly TimeSpan s_outputDrainLimit = TimeSpan.FromMinutes(5);

    /// <summary>Reads the output of the started <paramref name="process"/> (redirected stdout and stderr) until it ends
    /// and its output reached its end. Fails the test, with the end of the output, when the process does not end in
    /// <paramref name="timeoutMs"/> (it is killed with its children) or when its output stays open
    /// <paramref name="drainLimit"/> after it ended: every wait here is bounded.</summary>
    internal static Result Collect(Process process, string what, int timeoutMs, bool withStandardError, TimeSpan drainLimit)
    {
        var output = new System.Text.StringBuilder();
        using var outputEnded = new ManualResetEventSlim();
        using var errorEnded = new ManualResetEventSlim();
        // each stream is read on a thread of its own, not by the thread pool's callbacks (BeginOutputReadLine): with the
        // pool busy with the tests running beside (a full run under load), the callback that reports the end of the
        // output can come late, and a process that had ended and closed its output failed its test
        StartReader(process.StandardOutput, output, keep: true, outputEnded);
        StartReader(process.StandardError, output, withStandardError, errorEnded);
        // a finite WaitForExit does not wait for the redirected streams; the waits for their end below are bounded too
        if (!process.WaitForExit(timeoutMs))
        {
            try
            {
                process.Kill(true);
            }
            catch (InvalidOperationException)
            {
            }

            bool killed = process.WaitForExit((int)drainLimit.TotalMilliseconds);
            Assert.Fail($"{what} did not end in {timeoutMs / 1000} s{(killed ? "" : " (and did not end after it was killed)")}:\n{Tail(output)}");
        }

        if (!outputEnded.Wait(drainLimit) || !errorEnded.Wait(drainLimit))
        {
            Assert.Fail($"{what} ended with code {process.ExitCode}, but its output was still open {drainLimit.TotalSeconds:0} s later " +
                        $"(a process it started still holds it):\n{Tail(output)}");
        }

        lock (output)
        {
            return new Result(process.ExitCode, output.ToString());
        }
    }

    /// <summary>Reads <paramref name="reader"/> to its end on a thread of its own, appending its lines to
    /// <paramref name="output"/> when <paramref name="keep"/>, and sets <paramref name="ended"/> once the stream
    /// closed (or the process object was disposed under it).</summary>
    private static void StartReader(StreamReader reader, System.Text.StringBuilder output, bool keep, ManualResetEventSlim ended)
    {
        var thread = new Thread(() =>
        {
            try
            {
                string? line;
                while ((line = reader.ReadLine()) != null)
                {
                    if (keep)
                    {
                        lock (output)
                        {
                            output.AppendLine(line);
                        }
                    }
                }
            }
            catch (IOException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
            finally
            {
                try
                {
                    ended.Set();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        })
        {
            IsBackground = true,
            Name = "DesktopProcess output",
        };
        thread.Start();
    }

    private static string Tail(System.Text.StringBuilder sb)
    {
        lock (sb)
        {
            string s = sb.ToString();
            return s.Length > 6000 ? s[^6000..] : s;
        }
    }

    /// <summary>The pixel at the centre of a PNG as R, G, B, and its size.</summary>
    public static ((byte R, byte G, byte B) Center, int Width, int Height) Probe(string png)
    {
        using SKBitmap bmp = SKBitmap.Decode(png) ?? throw new InvalidDataException(png);
        SKColor c = bmp.GetPixel(bmp.Width / 2, bmp.Height / 2);
        return ((c.Red, c.Green, c.Blue), bmp.Width, bmp.Height);
    }
}
