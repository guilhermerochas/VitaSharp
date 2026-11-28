#if VITASHARP_DEVELOPER
using System.Globalization;
using System.Text;

namespace VitaSharp.Mobile.Core.Developer;

/// <summary>One game of a bench matrix: its title and how each boot starts.</summary>
/// <param name="TitleId">the title to boot</param>
/// <param name="Slot">the save state slot (1-6) the boot opens in; 0 = a boot from scratch</param>
/// <param name="Script">UI script lines (Developer/UiScript.cs format: "waitinput:120", "key:button_cross", "touch:x:y")
/// sent to the game screen after the start, to reach gameplay from a boot from scratch; empty when none</param>
public sealed record BenchMatrixGame(string TitleId, int Slot, IReadOnlyList<string> Script);

/// <summary>A variant: a name and the env.txt lines (VITASHARP_*) that make it.</summary>
public sealed record BenchMatrixVariant(string Name, IReadOnlyList<KeyValuePair<string, string>> Env);

/// <summary>One boot of the matrix, in the order the runner executes it.</summary>
/// <param name="Index">1-based position in the series (the row number)</param>
/// <param name="Boot">1-based boot number of this game and variant</param>
public sealed record BenchMatrixRun(int Index, BenchMatrixGame Game, BenchMatrixVariant Variant, int Boot);

/// <summary>
/// Developer builds only: the bench matrix file (<c>&lt;data&gt;/bench/matrix/NAME.txt</c>, docs/android/README.md
/// "Modo bancada") that the developer APK runs by itself: every game x variant x boot, each boot a cold start of the
/// game process with the variant's env.txt, interleaved A B / B A between boots so a drift (heat, battery) falls on
/// every variant alike. <c>key=value</c> lines, <c>#</c> comments:
/// <code>
/// game=PCSC00045 state=1            # one line per game: TITLEID, then state=SLOT (1-6) or boot
/// game=PCSE00002 boot script=waitinput:120|key:button_cross
/// boots=3                           # boots per game and variant
/// variants=base|fast=VITASHARP_X=1;VITASHARP_Y=2   # '|'-separated NAME[=KEY=VALUE;...]; "base" = nothing added
/// env=VITASHARP_PHASE_PROF=1        # env.txt lines of every variant (';'-separated)
/// wait=180                          # seconds from the start until gameplay, else the boot is "no gameplay"
/// ready=active                      # the [input-wait] state that is gameplay: active, waiting, any
/// ready-hold=5                      # seconds the state must hold
/// warmup=20                         # seconds of gameplay before the first window
/// windows=3                         # measured windows
/// window=30                         # seconds per window
/// autocapture=0                     # VITASHARP_AUTO_CAPTURE of every boot (Core/Util/Developer/AutoCapture.cs)
/// </code>
/// </summary>
public sealed class BenchMatrix
{
    public string Name = "matrix";
    public readonly List<BenchMatrixGame> Games = [];
    public readonly List<BenchMatrixVariant> Variants = [];
    public readonly List<KeyValuePair<string, string>> Env = [];
    public int Boots = 3;
    public double WaitSeconds = 180;
    public BenchReady Ready = BenchReady.Active;
    public double ReadyHoldSeconds = 5;
    public double WarmupSeconds = 20;
    public int Windows = 3;
    public double WindowSeconds = 30;
    public string AutoCapture = "0";

    /// <summary>Longest a boot may take before the runner ends it: the wait, the warm-up, the windows and a minute.</summary>
    public double BootTimeoutSeconds => WaitSeconds + WarmupSeconds + (Windows * WindowSeconds) + 60;

    /// <summary>Reads a matrix file's text; <paramref name="name"/> is the default name (the file's).</summary>
    public static BenchMatrix Parse(string text, string name)
    {
        var matrix = new BenchMatrix { Name = name };
        int lineNumber = 0;
        foreach (string raw in text.Split('\n'))
        {
            lineNumber++;
            string line = raw;
            int hash = line.IndexOf('#');
            if (hash >= 0)
            {
                line = line[..hash];
            }

            line = line.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            int eq = line.IndexOf('=');
            if (eq <= 0)
            {
                throw new FormatException($"line {lineNumber}: '{line}' is not key=value");
            }

            string key = line[..eq].Trim().ToLowerInvariant();
            string value = line[(eq + 1)..].Trim();
            switch (key)
            {
                case "name":
                    matrix.Name = value;
                    break;
                case "game":
                    matrix.Games.Add(ParseGame(value, lineNumber));
                    break;
                case "variants":
                    foreach (string variant in value.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        matrix.Variants.Add(ParseVariant(variant, lineNumber));
                    }

                    break;
                case "env":
                    matrix.Env.AddRange(ParseEnv(value, lineNumber));
                    break;
                case "boots":
                    matrix.Boots = (int)Number(value, lineNumber, 1, 100);
                    break;
                case "wait":
                    matrix.WaitSeconds = Number(value, lineNumber, 1, 3600);
                    break;
                case "ready":
                    matrix.Ready = value.ToLowerInvariant() switch
                    {
                        "active" => BenchReady.Active,
                        "waiting" => BenchReady.Waiting,
                        "any" => BenchReady.Any,
                        _ => throw new FormatException($"line {lineNumber}: ready={value} (active, waiting, any)"),
                    };
                    break;
                case "ready-hold":
                    matrix.ReadyHoldSeconds = Number(value, lineNumber, 0, 600);
                    break;
                case "warmup":
                    matrix.WarmupSeconds = Number(value, lineNumber, 0, 3600);
                    break;
                case "windows":
                    matrix.Windows = (int)Number(value, lineNumber, 1, 100);
                    break;
                case "window":
                    matrix.WindowSeconds = Number(value, lineNumber, 1, 3600);
                    break;
                case "autocapture":
                    matrix.AutoCapture = value;
                    break;
                default:
                    throw new FormatException($"line {lineNumber}: unknown key '{key}'");
            }
        }

        if (matrix.Games.Count == 0)
        {
            throw new FormatException("no game= line");
        }

        if (matrix.Variants.Count == 0)
        {
            matrix.Variants.Add(new BenchMatrixVariant("base", []));
        }

        return matrix;
    }

    /// <summary>Every boot in execution order: boot by boot, each game, the variants forward on odd boots and
    /// backward on even ones (A B, B A, A B...).</summary>
    public List<BenchMatrixRun> Runs()
    {
        var runs = new List<BenchMatrixRun>();
        for (int boot = 1; boot <= Boots; boot++)
        {
            foreach (BenchMatrixGame game in Games)
            {
                for (int i = 0; i < Variants.Count; i++)
                {
                    BenchMatrixVariant variant = Variants[boot % 2 == 1 ? i : Variants.Count - 1 - i];
                    runs.Add(new BenchMatrixRun(runs.Count + 1, game, variant, boot));
                }
            }
        }

        return runs;
    }

    /// <summary>The env.txt text of one boot: the matrix's lines, the variant's, the probe's own switches
    /// (<paramref name="rowPath"/> = where the game writes its row) and, when the game has a script,
    /// <paramref name="uiInput"/> (the UI script file the game screen polls, without its ".game" suffix).</summary>
    public string EnvText(BenchMatrixRun run, string rowPath, string uiInput)
    {
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"# bench matrix {Name}, run {run.Index}: {run.Game.TitleId} {run.Variant.Name} boot {run.Boot}\n");
        foreach (KeyValuePair<string, string> pair in Env.Concat(run.Variant.Env))
        {
            sb.Append(CultureInfo.InvariantCulture, $"{pair.Key}={pair.Value}\n");
        }

        sb.Append(CultureInfo.InvariantCulture, $"{BenchProbe.RunVariable}={rowPath}\n");
        sb.Append("VITASHARP_INPUT_WAIT=1\n");
        if (AutoCapture is { Length: > 0 } auto && auto != "0")
        {
            sb.Append(CultureInfo.InvariantCulture, $"VITASHARP_AUTO_CAPTURE={auto}\n");
        }

        if (run.Game.Script.Count > 0)
        {
            sb.Append(CultureInfo.InvariantCulture, $"VITASHARP_ANDROID_UI_INPUT={uiInput}\n");
        }

        return sb.ToString();
    }

    /// <summary>The probe's settings for one boot (the game side reads them from the row file's header).</summary>
    public string ProbeSpec(BenchMatrixRun run) => string.Create(CultureInfo.InvariantCulture,
        $"run={run.Index}\ttitle={run.Game.TitleId}\tstart={(run.Game.Slot > 0 ? $"state{run.Game.Slot}" : "boot")}\tvariant={run.Variant.Name}\tboot={run.Boot}\twait={WaitSeconds}\tready={Ready}\tready-hold={ReadyHoldSeconds}\twarmup={WarmupSeconds}\twindows={Windows}\twindow={WindowSeconds}");

    private static BenchMatrixGame ParseGame(string value, int lineNumber)
    {
        string[] parts = value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string title = parts[0].ToUpperInvariant();
        int slot = -1;
        List<string> script = [];
        foreach (string part in parts.Skip(1))
        {
            if (part.Equals("boot", StringComparison.OrdinalIgnoreCase))
            {
                slot = 0;
            }
            else if (part.StartsWith("state=", StringComparison.OrdinalIgnoreCase))
            {
                slot = (int)Number(part["state=".Length..], lineNumber, 1, 6);
            }
            else if (part.StartsWith("script=", StringComparison.OrdinalIgnoreCase))
            {
                script.AddRange(part["script=".Length..].Split('|', StringSplitOptions.RemoveEmptyEntries));
            }
            else
            {
                throw new FormatException($"line {lineNumber}: '{part}' (state=SLOT, boot or script=LINE|LINE)");
            }
        }

        if (slot < 0)
        {
            throw new FormatException($"line {lineNumber}: game {title} needs state=SLOT or boot");
        }

        return new BenchMatrixGame(title, slot, script);
    }

    private static BenchMatrixVariant ParseVariant(string value, int lineNumber)
    {
        int eq = value.IndexOf('=');
        if (eq < 0)
        {
            return new BenchMatrixVariant(value, []);
        }

        return new BenchMatrixVariant(value[..eq].Trim(), ParseEnv(value[(eq + 1)..], lineNumber));
    }

    private static List<KeyValuePair<string, string>> ParseEnv(string value, int lineNumber)
    {
        var env = new List<KeyValuePair<string, string>>();
        foreach (string pair in value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int eq = pair.IndexOf('=');
            if (eq <= 0 || !pair.StartsWith(Settings.EnvironmentFile.Prefix, StringComparison.Ordinal))
            {
                throw new FormatException($"line {lineNumber}: '{pair}' is not VITASHARP_NAME=VALUE");
            }

            env.Add(new KeyValuePair<string, string>(pair[..eq], pair[(eq + 1)..]));
        }

        return env;
    }

    private static double Number(string value, int lineNumber, double min, double max)
    {
        if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double number) || number < min || number > max)
        {
            throw new FormatException($"line {lineNumber}: '{value}' is not a number from {min} to {max}");
        }

        return number;
    }
}

/// <summary>What counts as gameplay: the input-wait detector's state (Core/Input/InputWaitMonitor.cs).</summary>
public enum BenchReady
{
    /// <summary>ACTIVE: the picture changes (gameplay, a demo, a video).</summary>
    Active,
    /// <summary>WAITING FOR INPUT: a still screen that reads the controls (a paused state, a menu).</summary>
    Waiting,
    /// <summary>Any state but LOADING once frames come (a state that loads straight into gameplay).</summary>
    Any,
}
#endif
