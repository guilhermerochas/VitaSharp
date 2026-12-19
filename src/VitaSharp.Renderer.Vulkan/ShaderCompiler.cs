using Silk.NET.Shaderc;
using System.Runtime.InteropServices;
using System.Text;
using VitaSharp.Core.Util;

namespace VitaSharp.Renderer.Vulkan;

/// <summary>GLSL → SPIR-V through shaderc, with an on-disk cache keyed by the source hash.</summary>
public sealed unsafe class ShaderCompiler : IDisposable
{
    // loaded by the first shader that really is compiled: a cache, the embedded SPIR-V and the translator's own need none.
    // One load for all threads; a failed one gives the same error to every shader that needs it
    private readonly Lazy<Shaderc> _shaderc;
    private string? _loadedFor;
    // one shaderc compiler per thread: the GPU thread and the shader workers compile concurrently
    private readonly ThreadLocal<nint> _compilers;
    private readonly string? _cacheDir;
    // false: a check off the game's path (the F8 capture's shaders.tsv): left out of the process counters, which the
    // input-wait monitor reads as "the game is loading shaders"
    private readonly bool _counted = true;

    /// <summary>shaderc optimisation level (default Zero = the launcher's "Compilação rápida de shaders"; --shaderc-opt=,
    /// and VITASHARP_SHADERC_OPT overrides both). spirv-opt was ~85% of the GLSL to SPIR-V time (Killzone: 44 ms -> 7 ms
    /// per shader) and the driver optimises the SPIR-V again when it builds the pipeline (no measurable GPU time
    /// difference on NVIDIA).</summary>
    public OptimizationLevel OptLevel { get; }

    /// <summary>Parses zero|size|perf (also performance, o0, os, o3); null for anything else.</summary>
    public static OptimizationLevel? ParseOptLevel(string? s) => s?.Trim().ToLowerInvariant() switch
    {
        "perf" or "performance" or "o3" => OptimizationLevel.Performance,
        "size" or "os" => OptimizationLevel.Size,
        "zero" or "o0" or "none" => OptimizationLevel.Zero,
        _ => null,
    };

    /// <summary>The level to use: VITASHARP_SHADERC_OPT, else <paramref name="configured"/>, else Zero.</summary>
    public static OptimizationLevel ResolveOptLevel(string? configured) =>
        ParseOptLevel(Environment.GetEnvironmentVariable(EnvVars.ShadercOpt)) ?? ParseOptLevel(configured) ?? OptimizationLevel.Zero;

    /// <summary>Shaders really compiled by shaderc, their total time (stopwatch ticks), and disk cache hits.</summary>
    public static long Compiled, CompileTicks, DiskHits;

    /// <summary>Shaders the game had to wait for in this process: compiled by shaderc or written as SPIR-V by the translator.</summary>
    public static long Built => Interlocked.Read(ref Compiled) + Interlocked.Read(ref s_written);

    private static long s_written;

    /// <summary>The translator wrote a shader of the game as SPIR-V (<see cref="Built"/>).</summary>
    internal static void CountWritten() => Interlocked.Increment(ref s_written);

    public ShaderCompiler(string? cacheDir, OptimizationLevel optLevel = OptimizationLevel.Zero)
    {
        OptLevel = optLevel;
        _shaderc = new(() => ShadercUse.Current.Load(_loadedFor ?? "a shader", ShadercLoader.Load));
        _compilers = new(() => (nint)_shaderc.Value.CompilerInitialize(), trackAllValues: true);
        _cacheDir = cacheDir;
        if (cacheDir != null)
        {
            Directory.CreateDirectory(cacheDir);
        }
    }

    /// <summary>
    /// Pays glslang's one-time process initialisation (its built-in symbol tables: ~100 ms on a desktop CPU, measured
    /// 97-107 ms for the first shader of a process against 1-5 ms for the next ones) on a background thread at
    /// renderer start, so the first shader the game needs does not. Without it the first new shader of every session,
    /// even one with warm caches, stalled the frame that drew it by that much (FIFA 13: 2 new shaders, 211 ms).
    /// Uses a compiler of its own (the initialisation is process-wide; glslang guards it). Once per process.
    /// With <paramref name="spirvDirect"/> most shaders need no shaderc, so nothing is loaded here: the first shader that
    /// falls back to GLSL pays the initialisation in its own compile, normally on a shader worker. A separate thread
    /// started at that moment could only wait for the same glslang lock.
    /// </summary>
    public static void WarmProcessInBackground(bool spirvDirect)
    {
        if (!WarmsAtStart(spirvDirect))
        {
            return;
        }

        if (Interlocked.Exchange(ref s_warmStarted, 1) != 0)
        {
            return;
        }

        new Thread(() =>
        {
            try
            {
                Shaderc sc = ShadercUse.Current.Load("the warm-up at renderer start", ShadercLoader.Load);
                long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                // never released: glslang counts its users and frees the tables when the last compiler goes away (a
                // released warm-up compiler made the next shader pay the whole initialisation again)
                Compiler* compiler = sc.CompilerInitialize();
                WarmCompiler = (nint)compiler;
                WarmCompile(sc, compiler, "#version 450\nvoid main() { gl_Position = vec4(0.0); }\n", ShaderKind.VertexShader);
                WarmCompile(sc, compiler, "#version 450\nlayout(location = 0) out vec4 c;\nvoid main() { c = vec4(0.0); }\n", ShaderKind.FragmentShader);
                Log.Info($"[gpu] shaderc warmed up in {System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds:F0} ms (background)");
            }
            catch (Exception e)
            {
                Log.WarnOnce("shaderc-warm", $"[gpu] shaderc warm-up failed: {e.Message}");
            }
        })
        {
            IsBackground = true,
            Name = "shaderc warm-up",
            Priority = ThreadPriority.BelowNormal
        }.Start();
    }

    /// <summary>A renderer start warms shaderc up.</summary>
    internal static bool WarmsAtStart(bool spirvDirect) =>
        !spirvDirect && Environment.GetEnvironmentVariable(EnvVars.ShadercWarm) is not ("0" or "off");

    private static int s_warmStarted;
    /// <summary>The warm-up's compiler (without a warm-up: one made with the first shader), kept for the process so
    /// glslang stays initialised.</summary>
    internal static nint WarmCompiler { get; private set; }

    private static void WarmCompile(Shaderc sc, Compiler* compiler, string glsl, ShaderKind kind)
    {
        byte[] src = Encoding.UTF8.GetBytes(glsl);
        byte[] name = Encoding.ASCII.GetBytes((kind == ShaderKind.VertexShader ? "warm.vert" : "warm.frag") + "\0");
        byte[] entry = "main\0"u8.ToArray();
        CompileOptions* opts = sc.CompileOptionsInitialize();
        sc.CompileOptionsSetTargetEnv(opts, TargetEnv.Vulkan, (uint)EnvVersion.Vulkan10);
        CompilationResult* res;
        fixed (byte* s = src)
        fixed (byte* n = name)
        fixed (byte* e = entry)
        {
            res = sc.CompileIntoSpv(compiler, s, (nuint)src.Length, kind, n, e, opts);
        }

        sc.CompileOptionsRelease(opts);
        sc.ResultRelease(res);
    }

    /// <summary>
    /// A compiler for checks off the game's path (the F8 capture's shaders.tsv, the shadercorpus command): no disk
    /// cache, and its compilations stay out of <see cref="Compiled"/>/<see cref="CompileTicks"/> (the PERF line and the
    /// input-wait monitor count the game's shaders only).
    /// </summary>
    public static ShaderCompiler ForChecks() => new(null, counted: false);

    /// <summary>Its compilations count in <see cref="Compiled"/>/<see cref="CompileTicks"/> (false for
    /// <see cref="ForChecks"/>).</summary>
    public bool CountsCompilations => _counted;

    private ShaderCompiler(string? cacheDir, bool counted)
        : this(cacheDir)
    {
        _counted = counted;
    }

    /// <summary>The GLSL to SPIR-V check of the shader corpus table: null when it compiled, else the compiler's error.</summary>
    public string? CompileError(string glsl, bool vertex) =>
        Compile(glsl, vertex, out string? error, new ShadercNeed(0, "check of the GLSL")) == null ? error ?? "no SPIR-V" : null;

    /// <param name="need">the program and why it needs shaderc, for the log and the F8 report</param>
    public byte[]? Compile(string glsl, bool vertex, out string? error, ShadercNeed need = default) =>
        Compile(glsl, vertex ? ShaderKind.VertexShader : ShaderKind.FragmentShader, out error, need);

    /// <summary><see cref="CompileBuiltin(string, ShaderKind, out string?)"/> of a vertex or fragment shader.</summary>
    public byte[]? CompileBuiltin(string glsl, bool vertex, out string? error) =>
        CompileBuiltin(glsl, vertex ? ShaderKind.VertexShader : ShaderKind.FragmentShader, out error);

    /// <summary>One of the renderer's own shaders: the SPIR-V embedded for it (<see cref="BuiltinShaders"/>), else compiled
    /// here.</summary>
    public byte[]? CompileBuiltin(string glsl, ShaderKind kind, out string? error)
    {
        if (BuiltinShaders.Find(glsl, kind, OptLevel) is { } embedded)
        {
            BuiltinShaders.CountEmbedded();
            error = null;
            return embedded;
        }

        BuiltinShaders.CountCompiled(glsl, kind, OptLevel);
        return Compile(glsl, kind, out error, new ShadercNeed(0, "built-in shader"));
    }

    /// <summary>This compiler compiled something (false: every request was answered by a cache or the embedded SPIR-V).</summary>
    internal bool UsedShaderc => _compilers.Values.Count > 0;

    /// <summary>Any stage.</summary>
    public byte[]? Compile(string glsl, ShaderKind kind, out string? error, ShadercNeed need = default)
    {
        error = null;
        ulong hash = System.IO.Hashing.XxHash64.HashToUInt64(Encoding.UTF8.GetBytes(glsl));
        // the optimisation level is part of the key (performance keeps the historical file names)
        string suffix = OptLevel == OptimizationLevel.Performance ? "" : OptLevel == OptimizationLevel.Zero ? ".o0" : ".os";
        // simulated generator bump (test only): as if every GLSL had changed
        if (VitaSharp.Core.Gxm.Shader.ShaderGenerator.VersionSalt != 0)
        {
            suffix += $".salt{VitaSharp.Core.Gxm.Shader.ShaderGenerator.VersionSalt}";
        }

        string? cachePath = _cacheDir != null ? Path.Combine(_cacheDir, $"{hash:x16}{suffix}.spv") : null;
        if (cachePath != null && File.Exists(cachePath))
        {
            try
            {
                byte[] cached = File.ReadAllBytes(cachePath);
                Interlocked.Increment(ref DiskHits);
                return cached;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // a cached .spv that cannot be read (being replaced, no access) is compiled again; said once
                Log.WarnOnce("spv-cache-read", $"[shadercache] cached SPIR-V not readable, compiling again: {e.Message}");
            }
        }

        byte[] src = Encoding.UTF8.GetBytes(glsl);
        byte[] name = Encoding.ASCII.GetBytes(kind switch
        {
            ShaderKind.VertexShader => "shader.vert",
            ShaderKind.ComputeShader => "shader.comp",
            _ => "shader.frag"
        } + "\0");
        byte[] entry = "main\0"u8.ToArray();
        CompilationResult* res;
        string user = $"shader {(need.Hash == 0 ? hash : need.Hash):X16} ({need.Reason ?? "GLSL"})";
        Interlocked.CompareExchange(ref _loadedFor, user, null);
        Shaderc shaderc = _shaderc.Value;
        var compiler = (Compiler*)_compilers.Value;
        {
            CompileOptions* opts = shaderc.CompileOptionsInitialize();
            shaderc.CompileOptionsSetTargetEnv(opts, TargetEnv.Vulkan, (uint)EnvVersion.Vulkan10);
            shaderc.CompileOptionsSetOptimizationLevel(opts, OptLevel);
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            fixed (byte* s = src)
            fixed (byte* n = name)
            fixed (byte* e = entry)
            {
                res = shaderc.CompileIntoSpv(compiler, s, (nuint)src.Length, kind, n, e, opts);
            }

            if (_counted)
            {
                long ticks = System.Diagnostics.Stopwatch.GetTimestamp() - t0;
                Interlocked.Add(ref CompileTicks, ticks);
                Interlocked.Increment(ref Compiled);
                ShadercUse.Current.CountShader(user, ticks);
            }

            if (Interlocked.Exchange(ref s_warmStarted, 1) == 0)
            {
                // no warm-up ran: see WarmCompiler
                WarmCompiler = (nint)shaderc.CompilerInitialize();
            }

            shaderc.CompileOptionsRelease(opts);
        }
        try
        {
            if (shaderc.ResultGetCompilationStatus(res) != CompilationStatus.Success)
            {
                error = Marshal.PtrToStringAnsi((nint)shaderc.ResultGetErrorMessage(res));
                return null;
            }
            int len = (int)shaderc.ResultGetLength(res);
            byte[] bytes = new byte[len];
            new ReadOnlySpan<byte>(shaderc.ResultGetBytes(res), len).CopyTo(bytes);
            if (cachePath != null)
            {
                // several threads may compile the same GLSL at once (shader workers and the GPU thread, or two hint keys
                // that generate identical source): write a private temp file and rename it, so a reader never sees a
                // partially written .spv and concurrent writers do not fail on a sharing violation
                string tmp = $"{cachePath}.{Environment.CurrentManagedThreadId}.tmp";
                try
                {
                    File.WriteAllBytes(tmp, bytes);
                    File.Move(tmp, cachePath, true);
                }
                catch (Exception ex)
                {
                    try
                    {
                        File.Delete(tmp);
                    }
                    catch { }
                    if (!File.Exists(cachePath))
                    {
                        Log.WarnOnce("spv-cache-write", $"shader cache write failed: {ex.Message}");
                    }
                }
            }
            return bytes;
        }
        finally
        {
            shaderc.ResultRelease(res);
        }
    }

    public void Dispose()
    {
        foreach (nint c in _compilers.Values)
        {
            _shaderc.Value.CompilerRelease((Compiler*)c);
        }

        _compilers.Dispose();
        // The shaderc library is deliberately not unloaded (no _shaderc.Dispose()): it registers a process-exit handler
        // that stays behind after dlclose, so on Linux exit() jumped into the unmapped library (SIGSEGV after every
        // clean run). Keeping it mapped until the process ends costs nothing; a new renderer reuses it.
    }
}
