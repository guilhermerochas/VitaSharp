using Silk.NET.Shaderc;
using System.Globalization;
using System.IO.Hashing;
using System.Reflection;
using System.Text;

namespace VitaSharp.Renderer.Vulkan;

/// <summary>The stage of one of the renderer's own shaders.</summary>
public enum BuiltinShaderStage
{
    Vertex,
    Fragment,
    Compute,
}

/// <summary>One of the renderer's own shaders (not translated from a game's program): its name and stage find its module.
/// <paramref name="Glsl"/> is the source the module was made from, read only when the modules are written again.</summary>
public sealed record BuiltinShader(string Name, BuiltinShaderStage Stage, string Glsl);

/// <summary>
/// The renderer's own shaders as SPIR-V made ahead of time (Shaders/*.spv, embedded in this assembly) and found by name:
/// using them never needs a compiler, and a name without a module is an error. After a change to a shader's GLSL
/// <c>build/builtin-shaders</c> (.ps1, .sh) writes the modules again, with the hash of each source next to them
/// (Shaders/sources.tsv); BuiltinShadersTests fails while a source is not the one its module was made from
/// (docs/notes/builtin-shaders.md).
/// </summary>
public static class BuiltinShaders
{
    /// <summary>The file with the hash of each shader's GLSL, next to the modules (not embedded).</summary>
    internal const string SourcesFile = "sources.tsv";

    private const string ResourcePrefix = "builtin-shaders/";

    /// <summary>The GPU bench's fragment shader that draws nothing (here because a normal build has no bench).</summary>
    private const string DiscardFs = "#version 450\nvoid main() { discard; }\n";

    // the sample layouts of VulkanRenderer.UnpackLayout: 4X, 2X, and 2X in a 4-sample image
    private static readonly int[] s_layoutSamples = [4, 2, 4];

    private static readonly Assembly s_assembly = typeof(BuiltinShaders).Assembly;

    private static long s_embedded;
    private static long s_missing;

    internal static BuiltinShader MsaaLoadVertex { get; } = new("msaa-load", BuiltinShaderStage.Vertex, VulkanRenderer.LoadVs);

    internal static BuiltinShader MsaaLoadFloat { get; } = new("msaa-load-float", BuiltinShaderStage.Fragment, VulkanRenderer.LoadFsFloat);

    internal static BuiltinShader MsaaLoadUint { get; } = new("msaa-load-uint", BuiltinShaderStage.Fragment, VulkanRenderer.LoadFsUint);

    internal static BuiltinShader PresentRotated { get; } = new("present-rotated", BuiltinShaderStage.Fragment, VulkanRenderer.RotatedPresentFs);

    internal static BuiltinShader NanScan { get; } = new("nan-scan", BuiltinShaderStage.Compute, VulkanRenderer.NanScanGlsl);

    internal static BuiltinShader StencilScale { get; } = new("stencil-scale", BuiltinShaderStage.Compute, VulkanRenderer.StencilScaleGlsl);

    internal static BuiltinShader GeDrawVertex { get; } = new("ge-draw", BuiltinShaderStage.Vertex, GeVulkanRasterizer.VertexShader);

    internal static BuiltinShader GeDrawFragment { get; } = new("ge-draw", BuiltinShaderStage.Fragment, GeVulkanRasterizer.FragmentShader);

    internal static BuiltinShader GeMergeVertex { get; } = new("ge-merge", BuiltinShaderStage.Vertex, GeVulkanRasterizer.MergeVertexShader);

    internal static BuiltinShader GeMergeFragment { get; } = new("ge-merge", BuiltinShaderStage.Fragment, GeVulkanRasterizer.MergeFragmentShader);

    internal static BuiltinShader BenchDiscard { get; } = new("bench-discard", BuiltinShaderStage.Fragment, DiscardFs);

    /// <summary>The optimisation levels the files are made for: every one a setting can ask for.</summary>
    public static IReadOnlyList<OptimizationLevel> Levels { get; } = [OptimizationLevel.Zero, OptimizationLevel.Size, OptimizationLevel.Performance];

    /// <summary>Built-in shaders this process took from the embedded SPIR-V.</summary>
    public static long Embedded => Interlocked.Read(ref s_embedded);

    /// <summary>Built-in shaders this process asked for that have no embedded SPIR-V (each one was an error).</summary>
    public static long Missing => Interlocked.Read(ref s_missing);

    /// <summary>The depth unpack pass of a VulkanRenderer.UnpackLayout layout.</summary>
    internal static BuiltinShader DepthUnpack(int layout) =>
        new($"depth-unpack-{layout}", BuiltinShaderStage.Fragment, VulkanRenderer.DepthUnpackFs(layout));

    /// <summary>The depth pack pass for one sample of a VulkanRenderer.UnpackLayout layout.</summary>
    internal static BuiltinShader DepthPack(int layout, int sample)
    {
        // 2X in a 4-sample image reads the texels of a 2-sample image: samples 0 and 1 the upper one (its sample 1),
        // 2 and 3 the lower one (its sample 0)
        (int namedLayout, int namedSample) = layout == 2 ? (1, sample < 2 ? 1 : 0) : (layout, sample);
        return new($"depth-pack-{namedLayout}-{namedSample}", BuiltinShaderStage.Fragment, VulkanRenderer.DepthPackFs(layout, sample));
    }

    /// <summary>The depth resample pass for a number of source texels per destination texel.</summary>
    internal static BuiltinShader DepthResample(float ratioX, float ratioY) =>
        new(string.Create(CultureInfo.InvariantCulture, $"depth-resample-{ratioX}x{ratioY}"), BuiltinShaderStage.Fragment, VulkanRenderer.DepthResampleFs(ratioX, ratioY));

    /// <summary>Every built-in shader, with every variant of the ones assembled from parameters, each module once.</summary>
    public static IReadOnlyList<BuiltinShader> All() => [.. Variants().DistinctBy(FileStem)];

    /// <summary>Every shader the renderer can ask for; two parameter sets may share a module.</summary>
    internal static IEnumerable<BuiltinShader> Variants()
    {
        List<BuiltinShader> shaders =
        [
            MsaaLoadVertex,
            MsaaLoadFloat,
            MsaaLoadUint,
            PresentRotated,
            NanScan,
            StencilScale,
            GeDrawVertex,
            GeDrawFragment,
            GeMergeVertex,
            GeMergeFragment,
            BenchDiscard,
        ];

        for (int layout = 0; layout < s_layoutSamples.Length; layout++)
        {
            shaders.Add(DepthUnpack(layout));
            for (int sample = 0; sample < s_layoutSamples[layout]; sample++)
            {
                shaders.Add(DepthPack(layout, sample));
            }
        }

        foreach ((float x, float y) in DepthResampleRatios())
        {
            shaders.Add(DepthResample(x, y));
        }

        return shaders;
    }

    /// <summary>The embedded SPIR-V of a built-in shader at <paramref name="level"/>, found by its name and stage.</summary>
    /// <exception cref="InvalidOperationException">No module has that name.</exception>
    public static byte[] Load(BuiltinShader shader, OptimizationLevel level)
    {
        string file = FileName(shader, level);
        using Stream? stream = s_assembly.GetManifestResourceStream(ResourcePrefix + file);
        if (stream == null)
        {
            Interlocked.Increment(ref s_missing);
            throw new InvalidOperationException($"built-in shader {file} is not in this build: write the modules again with build/builtin-shaders");
        }

        byte[] spirv = new byte[stream.Length];
        stream.ReadExactly(spirv);
        Interlocked.Increment(ref s_embedded);
        return spirv;
    }

    /// <summary>The name of a shader's file.</summary>
    public static string FileName(BuiltinShader shader, OptimizationLevel level)
    {
        string optimization = level switch
        {
            OptimizationLevel.Zero => "o0",
            OptimizationLevel.Size => "os",
            _ => "o3",
        };
        return $"{FileStem(shader)}.{optimization}.spv";
    }

    /// <summary>Compiles every built-in shader into <paramref name="folder"/>, in place of the .spv files there, and writes
    /// the hashes of their sources; returns how many modules it wrote. A shader that does not compile leaves the folder as
    /// it was.</summary>
    public static int Write(string folder)
    {
        IReadOnlyList<BuiltinShader> shaders = All();
        Dictionary<string, byte[]> modules = [];
        foreach (OptimizationLevel level in Levels)
        {
            using ShaderCompiler compiler = new(null, level);
            foreach (BuiltinShader shader in shaders)
            {
                modules[FileName(shader, level)] = Compile(compiler, shader);
            }
        }

        Directory.CreateDirectory(folder);
        foreach (string old in Directory.GetFiles(folder, "*.spv"))
        {
            File.Delete(old);
        }

        foreach ((string file, byte[] spirv) in modules)
        {
            File.WriteAllBytes(Path.Combine(folder, file), spirv);
        }

        File.WriteAllText(Path.Combine(folder, SourcesFile), DescribeSources(shaders));
        return modules.Count;
    }

    /// <summary>The module a compiler makes of a built-in shader's GLSL (development only: <see cref="Write"/> and its test).</summary>
    internal static byte[] Compile(ShaderCompiler compiler, BuiltinShader shader)
    {
        ShaderKind kind = shader.Stage switch
        {
            BuiltinShaderStage.Vertex => ShaderKind.VertexShader,
            BuiltinShaderStage.Compute => ShaderKind.ComputeShader,
            _ => ShaderKind.FragmentShader,
        };
        return compiler.Compile(shader.Glsl, kind, out string? error) ?? throw new InvalidOperationException($"{shader.Name}: {error}");
    }

    /// <summary>The text of <see cref="SourcesFile"/>: a line per shader, its file name without the level and its GLSL's hash.</summary>
    internal static string DescribeSources(IEnumerable<BuiltinShader> shaders) =>
        string.Concat(shaders.Select(shader => $"{FileStem(shader)}\t{SourceHash(shader)}\n").Order(StringComparer.Ordinal));

    /// <summary>The shaders whose GLSL is not the one <paramref name="recorded"/> (the text of <see cref="SourcesFile"/>) was
    /// written from, the ones it does not have, and the ones it has and no longer exist.</summary>
    internal static IReadOnlyList<string> StaleSources(string recorded, IEnumerable<BuiltinShader> shaders)
    {
        HashSet<string> lines = [.. recorded.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries)];
        lines.SymmetricExceptWith(DescribeSources(shaders).Split('\n', StringSplitOptions.RemoveEmptyEntries));
        return [.. lines.Select(line => line.Split('\t')[0]).Distinct().Order(StringComparer.Ordinal)];
    }

    /// <summary>The session line's and the F8 renderer description's text.</summary>
    public static string Describe() => $"built-in shaders: {Embedded} from the embedded SPIR-V, {Missing} missing";

    /// <summary>The source texels per destination texel that a depth resample can have: the quotients of any two
    /// <see cref="VulkanRenderer.DepthTexelsPerSample"/>.</summary>
    private static IEnumerable<(float X, float Y)> DepthResampleRatios()
    {
        bool[] flags = [false, true];
        (float X, float Y)[] mappings =
        [
            .. from multisample in new uint[] { 0, 1, 2 }
               from multisampled in flags
               from supersampled in flags
               from noDownscale in flags
               select VulkanRenderer.DepthTexelsPerSample(multisample, multisampled, supersampled, noDownscale),
        ];
        return (from source in mappings from target in mappings select (source.X / target.X, source.Y / target.Y)).Distinct();
    }

    private static string FileStem(BuiltinShader shader)
    {
        string stage = shader.Stage switch
        {
            BuiltinShaderStage.Vertex => "vert",
            BuiltinShaderStage.Compute => "comp",
            _ => "frag",
        };
        return $"{shader.Name}.{stage}";
    }

    private static string SourceHash(BuiltinShader shader)
    {
        // a checkout with CRLF line ends has them inside the raw strings too; the SPIR-V is the same
        ulong hash = XxHash64.HashToUInt64(Encoding.UTF8.GetBytes(shader.Glsl.ReplaceLineEndings("\n")));
        return hash.ToString("x16", CultureInfo.InvariantCulture);
    }
}
