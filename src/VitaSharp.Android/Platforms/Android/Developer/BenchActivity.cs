#if VITASHARP_DEVELOPER
using Android.App;
using Android.Content;
using Android.OS;
using VitaSharp.Android.Services;
using VitaSharp.Core.Util;
using VitaSharp.Mobile.Core.Developer;
using VitaSharp.Mobile.Core.Settings;
using VitaSharp.Mobile.Core.Storage;
using VitaSharp.Renderer.Vulkan.Developer;

namespace VitaSharp.Android.Developer;

/// <summary>
/// Developer APK only: one GPU bench run (<see cref="GpuBench"/>) in a process of its own (the renderer's environment
/// switches are read once per process), then the process ends. Started by build/android-bench.* or the
/// "Opcoes de desenvolvedor" screen:
/// <c>adb shell am start -n io.github.vitasharp/io.github.vitasharp.BenchActivity --es bench "fixture=uc_title;variant=v1;reps=3;run=R"</c>.
/// Fixtures, variants and results are in files/bench (docs/notes/developer-tools.md); the BENCH lines also go to logcat.
/// <para>With <c>--es matrix NAME</c> instead it runs the bench matrix <c>bench/matrix/NAME.txt</c> (<see cref="BenchMatrix"/>,
/// docs/android/README.md "Modo bancada"): every boot a cold start of the game process with the variant's env.txt, its
/// row written by the game (<see cref="BenchRunProbe"/>), the table in <c>bench/matrix/results/</c>.</para>
/// </summary>
[Activity(Name = "io.github.vitasharp.BenchActivity", Label = "VitaSharp Bench", Process = ":bench", Exported = true,
    Theme = "@android:style/Theme.Black.NoTitleBar", LaunchMode = global::Android.Content.PM.LaunchMode.SingleTask)]
public sealed class BenchActivity : Activity
{
    public const string ExtraBench = "bench";
    public const string ExtraMatrix = "matrix";

    public static string Root => Path.Combine(AppServices.Data.Root, "bench");

    public static void Launch(Context context, string spec, string extra = ExtraBench)
    {
        var intent = new Intent(context, typeof(BenchActivity));
        intent.PutExtra(extra, spec);
        intent.AddFlags(ActivityFlags.NewTask);
        context.StartActivity(intent);
    }

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        AppServices.Initialize(this, gameProcess: true);
        Window?.AddFlags(global::Android.Views.WindowManagerFlags.KeepScreenOn);
        if (Intent?.GetStringExtra(ExtraMatrix) is { Length: > 0 } matrix)
        {
            StartMatrix(matrix);
            return;
        }

        string text = Intent?.GetStringExtra(ExtraBench) ?? "";
        // the replay is headless: say what the black screen is (it closes itself when the run ends)
        SetContentView(new global::Android.Widget.TextView(this) { Text = VitaSharp.Core.Localization.Loc.Get("MDevBenchRunning") + "\n\n" + text.Replace(";", "\n"), TextSize = 16 });

        var t = new Thread(() =>
        {
            try
            {
                Directory.CreateDirectory(Path.Combine(Root, "results"));
                Log.OpenFile(Path.Combine(AppServices.Data.Logs, "bench.log"));
                Log.Info($"VitaSharp Dev bench: {text}");
                GpuBench.Execute(GpuBenchSpec.Parse(text, Root), Log.Info);
            }
            catch (Exception e)
            {
                Log.Error($"[bench] {text}: {e}");
                try
                {
                    File.AppendAllText(Path.Combine(Root, "results", "errors.txt"), $"{DateTime.Now:s} {text}: {e.Message}\n");
                }
                catch (IOException)
                {
                }
            }
            Log.Flush();
            RunOnUiThread(() => { FinishAndRemoveTask(); global::Android.OS.Process.KillProcess(global::Android.OS.Process.MyPid()); });
        }) { Name = "GPU bench", IsBackground = true };
        t.Start();
    }

    /// <summary>The matrix runner: one thread for the whole series, then the process ends.</summary>
    void StartMatrix(string name)
    {
        var status = new global::Android.Widget.TextView(this) { Text = "bench matrix " + name, TextSize = 16 };
        SetContentView(status);
        var thread = new Thread(() =>
        {
            try
            {
                Log.OpenFile(Path.Combine(AppServices.Data.Logs, "bench.log"));
                RunMatrix(name, text => RunOnUiThread(() => status.Text = text));
            }
            catch (Exception e)
            {
                Log.Error($"[bench-matrix] {name}: {e}");
                try
                {
                    Directory.CreateDirectory(Path.Combine(Root, "matrix", "results"));
                    File.AppendAllText(Path.Combine(Root, "matrix", "results", "errors.txt"), $"{DateTime.Now:s} {name}: {e.Message}\n");
                }
                catch (IOException)
                {
                }
            }

            Log.Flush();
            RunOnUiThread(() =>
            {
                FinishAndRemoveTask();
                global::Android.OS.Process.KillProcess(global::Android.OS.Process.MyPid());
            });
        }) { Name = "bench matrix", IsBackground = true };
        thread.Start();
    }

    /// <summary>Every boot of <c>bench/matrix/NAME.txt</c> (<paramref name="name"/> = NAME or NAME:RUN, RUN naming the
    /// results; default the start time): writes env.txt (the user's own is put aside and back at the end), starts the
    /// game, waits for its row, ends the game process; then the table (<c>results/NAME_RUN.tsv</c>, <c>.txt</c>, and
    /// <c>.done</c> last). A file <c>results/NAME_RUN/STOP</c> ends the series before its next boot.</summary>
    void RunMatrix(string name, Action<string> status)
    {
        string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss", System.Globalization.CultureInfo.InvariantCulture);
        if (name.IndexOf(':') is int colon and > 0)
        {
            stamp = name[(colon + 1)..];
            name = name[..colon];
        }

        string matrixDir = Path.Combine(Root, "matrix");
        string file = Path.Combine(matrixDir, name.EndsWith(".txt", StringComparison.Ordinal) ? name : name + ".txt");
        BenchMatrix matrix = BenchMatrix.Parse(File.ReadAllText(file), Path.GetFileNameWithoutExtension(file));
        string results = Path.Combine(matrixDir, "results");
        string runDir = Path.Combine(results, $"{matrix.Name}_{stamp}");
        Directory.CreateDirectory(runDir);
        string tsv = Path.Combine(results, $"{matrix.Name}_{stamp}.tsv");
        File.WriteAllText(tsv, BenchTable.Header + "\n");
        string env = Path.Combine(AppServices.Data.Config, EnvironmentFile.FileName);
        string envAside = env + ".bench-matrix";
        if (File.Exists(env) && !File.Exists(envAside))
        {
            File.Move(env, envAside);
        }

        List<BenchMatrixRun> runs = matrix.Runs();
        Log.Info($"[bench-matrix] {matrix.Name}: {runs.Count} boots ({matrix.Games.Count} games x {matrix.Variants.Count} variants x {matrix.Boots}), up to {matrix.BootTimeoutSeconds:0} s each, into {runDir}");
        try
        {
            foreach (BenchMatrixRun run in runs)
            {
                if (File.Exists(Path.Combine(runDir, "STOP")))
                {
                    Log.Info("[bench-matrix] STOP: the series ends here");
                    break;
                }

                status($"bench matrix {matrix.Name}: boot {run.Index}/{runs.Count}\n{run.Game.TitleId} {run.Variant.Name} #{run.Boot}");
                string line = Boot(matrix, run, runDir, env);
                File.AppendAllText(tsv, line + "\n");
                Log.Info($"[bench-matrix] {line.Replace('\t', ' ')}");
            }
        }
        finally
        {
            EndGame();
            File.Delete(env);
            if (File.Exists(envAside))
            {
                File.Move(envAside, env);
            }
        }

        string summary = BenchTable.Summary(matrix.Name, File.ReadAllLines(tsv));
        File.WriteAllText(Path.Combine(results, $"{matrix.Name}_{stamp}.txt"), summary);
        foreach (string text in summary.Split('\n'))
        {
            Log.Info("[bench-matrix] " + text);
        }

        File.WriteAllText(Path.Combine(results, $"{matrix.Name}_{stamp}.done"), "");
        status(summary);
    }

    /// <summary>One cold boot: the game process ended first, env.txt for the variant, the game started (in its
    /// save state), the UI script handed to the game screen, the row awaited (at most the boot timeout), the game
    /// process ended. The TSV line.</summary>
    string Boot(BenchMatrix matrix, BenchMatrixRun run, string runDir, string env)
    {
        EndGame();
        string row = Path.Combine(runDir, run.Index.ToString("000", System.Globalization.CultureInfo.InvariantCulture) + ".row");
        string spec = matrix.ProbeSpec(run);
        File.WriteAllText(row, spec + "\n");
        string ui = Path.Combine(runDir, "ui");
        File.WriteAllText(env, matrix.EnvText(run, row, ui));
        RunOnUiThread(() => global::VitaSharp.Android.Game.GameActivity.Launch(this, run.Game.TitleId, wakeScreen: true, loadSlot: run.Game.Slot));
        if (run.Game.Script.Count > 0)
        {
            File.WriteAllLines(ui + ".game", run.Game.Script);
        }

        DateTime deadline = DateTime.UtcNow.AddSeconds(matrix.BootTimeoutSeconds);
        string note = "";
        while (!File.ReadLines(row).Any(l => l == "done"))
        {
            if (DateTime.UtcNow > deadline)
            {
                note = $"no row after {matrix.BootTimeoutSeconds:0} s (the game process ended or hung)";
                break;
            }

            Thread.Sleep(1000);
        }

        EndGame();
        Dictionary<string, string> fields = BenchProbe.Fields(spec);
        foreach (string line in File.ReadLines(row).Skip(1))
        {
            foreach ((string key, string value) in BenchProbe.Fields(line))
            {
                fields[key] = value;
            }
        }

        if (note.Length > 0)
        {
            fields["note"] = note;
            fields.TryAdd("gameplay", "no");
        }

        return BenchTable.Line(fields);
    }

    /// <summary>Ends the running game process (same app: this process may kill it) and waits until it is gone.</summary>
    static void EndGame()
    {
        if (GameProcessMarker.Read(AppServices.Data.GameProcessFile, GameProcessMarker.IsGameProcess) is not { Leaving: false } running)
        {
            return; // none, or one that ends by itself: the next start waits for it
        }

        global::Android.OS.Process.KillProcess(running.Pid);
        for (int i = 0; i < 100 && GameProcessMarker.IsGameProcess(running.Pid); i++)
        {
            Thread.Sleep(50);
        }

        GameProcessMarker.Clear(AppServices.Data.GameProcessFile, running.Pid);
        Thread.Sleep(1000);
    }
}
#endif
