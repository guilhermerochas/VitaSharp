using System.Diagnostics;
using System.Globalization;
#if VITASHARP_DEVELOPER
using VitaSharp.Renderer.Vulkan.Developer;
#endif

namespace VitaSharp.PerfTools.Commands;

/// <summary><c>vitasharp-perf bench</c>: the GPU bench of the developer flavour (docs/notes/developer-tools.md). cut and table work in
/// any build; run, shaders and --child need -p:VitaSharpDeveloper=true (the renderer's bench hooks).</summary>
internal sealed class BenchCommand : IPerfCommand
{
    public string Name => "bench";
    public string Summary => "GPU bench: cut fixtures from GPU dumps, replay them with variants A/B, tabulate GPU ms";

    public void PrintUsage()
    {
        Console.WriteLine("vitasharp-perf bench cut <dump.vsgd> --frame I [--name N] [--select \"scenes=0,3;draws=A-B;vs=HEX|HEX;fs=HEX\"] --root DIR");
        Console.WriteLine("    fixture DIR/fixtures/N.vsgd = dump up to frame I (0-based), only the selected draws timed; --frame list prints the frames");

        Console.WriteLine("vitasharp-perf bench run --root DIR --fixtures a,b [--variants base,v1] [--rounds 4] [--reps 3] [--param k=v;k=v] [--run ID]");
        Console.WriteLine("    one process per (fixture, variant, round), interleaved A/B/A/B, affinity 0x0F, below normal priority; prints the table");
        Console.WriteLine("vitasharp-perf bench shaders --root DIR --fixture a [--out DIR]   writes the fixture's translated shaders to edit as a variant (HASH_HINT.vert.spv|frag.spv; GLSL without .spv under VITASHARP_SHADER_SPIRV_DIRECT=0)");
        Console.WriteLine("vitasharp-perf bench table <results.tsv>... [--base base] [--scenes N]   median, spread and delta vs the base variant");
        Console.WriteLine("vitasharp-perf bench --child \"fixture=a;variant=v;reps=3;...\" --root DIR   one run in this process (what run starts)");
        Console.WriteLine("  parameters: reps warm draw drawmode=without|only depthload=clear|dontcare depthstore=store|dontcare barrier=full");
        Console.WriteLine("              msaa=... fetchmerge=0|1 fetchsplit=0|1 msaafetch scenebreaks gpuquirks gpuprofile stamps=1 env.KEY=VALUE");
    }

    public int Run(PerfArgs perfArgs)
    {
        string sub = perfArgs.Positional.Count > 0 ? perfArgs.Positional[0] : perfArgs.Has("--child") ? "child" : throw new PerfArgsException("bench needs a subcommand");
        return sub switch
        {
            "cut" => Cut(perfArgs),
            "table" => Table(perfArgs.Positional.Skip(1).ToList(), perfArgs.Get("--base") ?? "base", (int)perfArgs.Double("--scenes", 0.0001)),
            "run" => RunRounds(perfArgs),
            "shaders" => Shaders(perfArgs),
            "child" => Child(perfArgs),
            _ => throw new PerfArgsException($"bench: unknown subcommand {sub}"),
        };
    }

    private static string Root(PerfArgs perfArgs) => Path.GetFullPath(perfArgs.Get("--root") ?? throw new PerfArgsException("--root DIR missing"));

    private static int Cut(PerfArgs perfArgs)
    {
        if (perfArgs.Positional.Count != 2)
        {
            throw new PerfArgsException("bench cut needs one dump");
        }

        string dump = Path.GetFullPath(perfArgs.Positional[1]);
        if (perfArgs.Get("--frame") is null or "list")
        {
            using var r = new Core.Gpu.GpuDumpReader(dump);
            long i = 0, draws = 0, scenes = 0;
            while (r.Next())
            {
                if (r.Kind == Core.Gpu.GpuDumpRecord.Draw)
                {
                    draws++;
                }
                else if (r.Kind == Core.Gpu.GpuDumpRecord.BeginScene)
                {
                    scenes++;
                }
                else if (r.Kind == Core.Gpu.GpuDumpRecord.Present)
                {
                    Console.WriteLine($"frame {i++}: present {r.PresentInfo.Present}, {scenes} scenes, {draws} draws, {r.CompressedBytesRead / 1024} KiB into the file");
                    draws = scenes = 0;
                }
            }
            return 0;
        }
        long frame = long.Parse(perfArgs.Get("--frame")!, CultureInfo.InvariantCulture);
        string name = perfArgs.Get("--name") ?? $"{Path.GetFileNameWithoutExtension(dump)}_f{frame}";
        string outPath = Path.Combine(Root(perfArgs), "fixtures", name + Core.Gpu.GpuDumpFormat.Extension);
#if VITASHARP_DEVELOPER
        var (frames, bytes) = GpuBench.Cut(dump, outPath, frame, name, perfArgs.Get("--select"));
        Console.WriteLine($"{outPath}: {frames} frames, {bytes / 1024} KiB (target frame {frame})");
        return 0;
#else
        throw new PerfArgsException($"bench cut {outPath}: build vitasharp-perf with -p:VitaSharpDeveloper=true");
#endif
    }

    private static int Child(PerfArgs perfArgs)
    {
#if VITASHARP_DEVELOPER
        var spec = GpuBenchSpec.Parse(perfArgs.Get("--child") ?? throw new PerfArgsException("--child SPEC"), Root(perfArgs));
        GpuBench.Execute(spec, Console.WriteLine);
        Core.Util.Log.Flush();
        return 0;
#else
        throw new PerfArgsException("bench --child: build vitasharp-perf with -p:VitaSharpDeveloper=true");
#endif
    }

    private static int Shaders(PerfArgs perfArgs)
    {
#if VITASHARP_DEVELOPER
        string root = Root(perfArgs);
        string fixture = perfArgs.Get("--fixture") ?? throw new PerfArgsException("--fixture NAME missing");
        string outDir = Path.GetFullPath(perfArgs.Get("--out") ?? Path.Combine(root, "variants", "_translated", fixture));
        // perfArgs fresh shader cache: every shader is translated, so its module is known
        string tmp = Path.Combine(Path.GetTempPath(), "vitasharp-bench-" + Environment.ProcessId);
        var spec = GpuBenchSpec.Parse($"fixture={fixture};reps=0;warm=1;run=shaders", root);
        spec.Root = tmp;
        Directory.CreateDirectory(Path.Combine(tmp, "fixtures"));
        File.Copy(GpuBenchSpec.Parse($"fixture={fixture}", root).FixturePath, spec.FixturePath, true);
        int n = 0;
        GpuBench.Run(spec, Console.WriteLine, r => n = r.DevDumpShaders(outDir));
        Directory.Delete(tmp, true);
        Console.WriteLine($"{n} shaders in {outDir}: copy the ones to change into {Path.Combine(root, "variants", "NAME")}");
        return 0;
#else
        throw new PerfArgsException("bench shaders: build vitasharp-perf with -p:VitaSharpDeveloper=true");
#endif
    }

    /// <summary>Rounds of one child process per (fixture, variant), variants interleaved, then the table.</summary>
    private static int RunRounds(PerfArgs perfArgs)
    {
        string root = Root(perfArgs);
        string[] fixtures = (perfArgs.Get("--fixtures") ?? throw new PerfArgsException("--fixtures a,b missing")).Split(',', StringSplitOptions.RemoveEmptyEntries);
        string[] variants = (perfArgs.Get("--variants") ?? "base").Split(',', StringSplitOptions.RemoveEmptyEntries);
        int rounds = (int)perfArgs.Double("--rounds", 4), reps = (int)perfArgs.Double("--reps", 3);
        string run = perfArgs.Get("--run") ?? DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
        string extra = perfArgs.Get("--param") ?? "";
        string self = Environment.ProcessPath!;
        string prefix = Path.GetFileNameWithoutExtension(self).Equals("dotnet", StringComparison.OrdinalIgnoreCase) ? $"\"{Environment.GetCommandLineArgs()[0]}\" " : "";
        var wall = Stopwatch.StartNew();
        for (int round = 0; round < rounds; round++)
        {
            foreach (string f in fixtures)
            {
                foreach (string? v in round % 2 == 0 ? variants : variants.Reverse())
                {
                    string spec = $"fixture={f};variant={v};reps={reps};run={run};{extra}";
                    var psi = new ProcessStartInfo(self, $"{prefix}bench --child \"{spec}\" --root \"{root}\"") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
                    using Process p = Process.Start(psi)!;
                    try
                    {
                        if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux())
                        {
                            p.ProcessorAffinity = Math.Min(0x0F, (1 << Environment.ProcessorCount) - 1);
                        }

                        p.PriorityClass = ProcessPriorityClass.BelowNormal;
                    }
                    catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                    Task<string> err = p.StandardError.ReadToEndAsync();
                    string? line;
                    while ((line = p.StandardOutput.ReadLine()) != null)
                    {
                        if (line.StartsWith("BENCH ") || line.Contains("[Error"))
                        {
                            Console.WriteLine($"  r{round} {line}");
                        }
                    }

                    p.WaitForExit();
                    if (p.ExitCode != 0)
                    {
                        Console.Error.WriteLine($"{spec}: exit {p.ExitCode}\n{err.Result}");
                        return 1;
                    }
                }
            }
        }

        Console.WriteLine($"{rounds} rounds in {wall.Elapsed.TotalSeconds:F0} s");
        return Table([Path.Combine(root, "results", run + ".tsv")], variants[0], (int)perfArgs.Double("--scenes", 0.0001));
    }

    private static int Table(List<string> files, string baseVariant, int scenes)
    {
#if VITASHARP_DEVELOPER
        var text = GpuBenchTable.Format(files.SelectMany(File.ReadAllLines), baseVariant, scenes);
        Console.Write(text);
        return text.Length > 0 ? 0 : 1;
#else
        throw new PerfArgsException("bench table: build vitasharp-perf with -p:VitaSharpDeveloper=true");
#endif
    }
}
