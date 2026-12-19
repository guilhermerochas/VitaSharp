using VitaSharp.Core.Gxm.Shader;
using VitaSharp.Core.Package;
using VitaSharp.Renderer.Vulkan;

namespace VitaSharp.Desktop;

/// <summary>Finds every GXP program inside a title's files and checks it translates to valid SPIR-V.</summary>
static class ShaderTest
{
    /// <summary>One program: its shader, the module that would draw with it and what is wrong with it.</summary>
    /// <param name="Module">the translator's own module, else the one the GLSL compiler made; null when it made none</param>
    /// <param name="Error">the compiler's or the validator's error; null: none</param>
    internal sealed record Outcome(ToolShader Shader, byte[]? Module, string? Error);

    /// <summary>Translates a program with neutral hints and this process's options, its module written by the translator.</summary>
    internal static GeneratedShader Translate(GxpProgram program) =>
        ShaderGenerator.Generate(program, new ShaderHints(Enumerable.Repeat(0x0C000000u, 16).ToArray(), [], 0), ShaderGenerator.CaptureDeviceOptions(), spirvDirect: true);

    /// <summary>The module of a translated program, checked with <paramref name="validate"/> (null: not checked). Only a
    /// program the translator wrote no module for goes to <paramref name="compiler"/>.</summary>
    internal static Outcome Check(GeneratedShader generated, ShaderCompiler compiler, Func<byte[], string?>? validate)
    {
        var shader = ToolShader.Of(generated);
        string? error = null;
        byte[]? module = shader.Spirv ?? compiler.Compile(shader.Glsl, shader.IsVertex, out error);
        return new Outcome(shader, module, module == null ? error ?? "no SPIR-V" : validate?.Invoke(module));
    }

    /// <summary>"modules: 17 by the translator, 3 by the GLSL compiler (a reason 2, another 1)".</summary>
    internal static string ModulesLine(int translated, IReadOnlyDictionary<string, int> compiled)
    {
        string reasons = string.Join(", ", compiled.OrderByDescending(r => r.Value).ThenBy(r => r.Key, StringComparer.Ordinal).Select(r => $"{r.Key} {r.Value}"));
        return $"modules: {translated} by the translator, {compiled.Values.Sum()} by the GLSL compiler" + (reasons.Length > 0 ? $" ({reasons})" : "");
    }

    public static int Run(string appDir, string[] args)
    {
        string outDir = Path.Combine(Program.DataRoot, "shadertest");
        Directory.CreateDirectory(outDir);
        bool dumpAll = args.Contains("--dump");
        bool perShader = args.Contains("--warnings"); // each program's warnings by name (which shaders read an unsupported bank, ...)
        // --lower-dynamic-indexing: translate as for Qualcomm's proprietary driver (GpuQuirk.DynamicIndexLowering)
        ShaderGenerator.LowerDynamicIndexing = args.Contains("--lower-dynamic-indexing");
        // --far-plane=discard|hardware: translate as for a device without shaderClipDistance (Mali, GpuQuirk.FarPlaneDiscard)
        ShaderGenerator.FarPlane = args.FirstOrDefault(a => a.StartsWith("--far-plane="))?["--far-plane=".Length..] switch
        {
            "discard" => ShaderGenerator.FarPlaneClip.Discard,
            "hardware" => ShaderGenerator.FarPlaneClip.Hardware,
            _ => ShaderGenerator.FarPlaneClip.ClipDistance,
        };
        byte[]? klic = null;
        var work = Path.Combine(appDir, "sce_sys", "package", "work.bin");
        if (File.Exists(work))
        {
            klic = PkgInstaller.ReadKlicensee(work);
        }

        using var compiler = new ShaderCompiler(null);
        Func<byte[], string?>? validate = SpirvValidator.Check();
        int ok = 0, fail = 0, total = 0, pointSize = 0, translated = 0;
        var compiled = new Dictionary<string, int>(); // the programs given to the GLSL compiler, by reason
        var warnings = new Dictionary<string, int>();
        List<GxpProgram> programs = GxpScanner.ScanDirectory(appDir, klic, out GxpScanner.Stats scan,
            onInvalid: (file, offset, bad) => Console.WriteLine($"{Path.GetFileName(file)} +0x{offset:X}: not a valid GXP program, skipped: {bad}"));
        int invalid = scan.Invalid;
        foreach (GxpProgram prog in programs)
        {
            total++;
            if (prog.WritesPointSize)
            {
                pointSize++; // point sprites (their size follows the internal resolution)
            }

            string name = $"{prog.Hash:x16}.{(prog.IsVertex ? "vert" : "frag")}";
            GeneratedShader gen;
            try
            {
                gen = Translate(prog);
            }
            catch (Exception ex)
            {
                fail++;
                Console.WriteLine($"{name}: translate exception {ex.GetType().Name}: {ex.Message}");
                File.WriteAllBytes(Path.Combine(outDir, name + ".gxp"), prog.Data);
                continue;
            }
            foreach (var w in gen.Warnings)
            {
                warnings[w] = warnings.GetValueOrDefault(w) + 1;
            }

            if (perShader)
            {
                foreach (var w in gen.Warnings.Distinct())
                {
                    Console.WriteLine($"{name}: warning: {w}");
                }
            }

            (ToolShader shader, byte[]? spv, string? err) = Check(gen, compiler, validate);
            if (shader.Spirv != null)
            {
                translated++;
            }
            else
            {
                string reason = shader.GlslReason ?? "no reason given";
                compiled[reason] = compiled.GetValueOrDefault(reason) + 1;
                Console.WriteLine($"{name}: module by the GLSL compiler: {reason}");
            }

            if (spv != null && (dumpAll || err != null))
            {
                File.WriteAllBytes(Path.Combine(outDir, name + ".spv"), spv);
            }

            if (err != null)
            {
                fail++;
                Console.WriteLine($"{name}: {err.Split('\n').FirstOrDefault()}");
                File.WriteAllText(Path.Combine(outDir, name), gen.Glsl + "\n/*\n" + err + "\n*/\n");
                File.WriteAllBytes(Path.Combine(outDir, name + ".gxp"), prog.Data);
            }
            else
            {
                ok++;
                if (dumpAll)
                {
                    File.WriteAllText(Path.Combine(outDir, name), gen.Glsl);
                }
            }
        }
        Console.WriteLine($"GXP programs: {total}, compiled {ok}, failed {fail}" + (invalid > 0 ? $", {invalid} invalid GXP blocks skipped" : "") + $"; {pointSize} vertex programs write the point size");
        Console.WriteLine(ModulesLine(translated, compiled));
        Console.WriteLine(SpirvValidator.Describe(validate != null));
        foreach (var (w, n) in warnings.OrderByDescending(kv => kv.Value).Take(25))
        {
            Console.WriteLine($"  {n,5}x {w}");
        }

        return fail == 0 ? 0 : 2;
    }
}
