using Silk.NET.Shaderc;
using System.Globalization;
using System.IO.Hashing;
using System.Reflection;
using System.Text;
using VitaSharp.Core.Util;

namespace VitaSharp.Renderer.Vulkan;

/// <summary>One of the renderer's own shaders (not translated from a game's program).</summary>
public sealed record BuiltinShader(string Name, ShaderKind Kind, string Glsl);

/// <summary>
/// The renderer's own shaders as SPIR-V made ahead of time (Shaders/*.spv, embedded in this assembly), so using them
/// needs no shaderc. <c>VitaSharp.Desktop builtin-shaders src/VitaSharp.Renderer.Vulkan/Shaders</c> writes the files. A
/// file's name ends with the hash of its GLSL: a shader whose GLSL changed is not found and goes through shaderc until the
/// files are written again (BuiltinShadersTests fails meanwhile).
/// </summary>
public static class BuiltinShaders
{
    private const string ResourcePrefix = "builtin-shaders/";

    /// <summary>The GPU bench's fragment shader that draws nothing (here because a normal build has no bench).</summary>
    internal const string DiscardFs = "#version 450\nvoid main() { discard; }\n";

    private static readonly Assembly s_assembly = typeof(BuiltinShaders).Assembly;
    private static readonly string[] s_resources =
        [.. s_assembly.GetManifestResourceNames().Where(name => name.StartsWith(ResourcePrefix, StringComparison.Ordinal))];

    private static long s_embedded;
    private static long s_compiled;

    /// <summary>The optimisation levels the files are made for: every one a setting can ask for.</summary>
    public static IReadOnlyList<OptimizationLevel> Levels { get; } = [OptimizationLevel.Zero, OptimizationLevel.Size, OptimizationLevel.Performance];

    /// <summary>Built-in shaders this process took from the embedded SPIR-V.</summary>
    public static long Embedded => Interlocked.Read(ref s_embedded);

    /// <summary>Built-in shaders this process had no embedded SPIR-V for (<see cref="ShaderCompiler.Compile(string, ShaderKind, out string?)"/>).</summary>
    public static long Compiled => Interlocked.Read(ref s_compiled);

    /// <summary>Every built-in shader, with every variant of the ones assembled from parameters.</summary>
    public static IReadOnlyList<BuiltinShader> All()
    {
        List<BuiltinShader> shaders =
        [
            new("msaa-load", ShaderKind.VertexShader, VulkanRenderer.LoadVs),
            new("msaa-load-float", ShaderKind.FragmentShader, VulkanRenderer.LoadFsFloat),
            new("msaa-load-uint", ShaderKind.FragmentShader, VulkanRenderer.LoadFsUint),
            new("present-rotated", ShaderKind.FragmentShader, VulkanRenderer.RotatedPresentFs),
            new("nan-scan", ShaderKind.ComputeShader, VulkanRenderer.NanScanGlsl),
            new("stencil-scale", ShaderKind.ComputeShader, VulkanRenderer.StencilScaleGlsl),
            new("ge-draw", ShaderKind.VertexShader, GeVulkanRasterizer.VertexShader),
            new("ge-draw", ShaderKind.FragmentShader, GeVulkanRasterizer.FragmentShader),
            new("ge-merge", ShaderKind.VertexShader, GeVulkanRasterizer.MergeVertexShader),
            new("ge-merge", ShaderKind.FragmentShader, GeVulkanRasterizer.MergeFragmentShader),
            new("bench-discard", ShaderKind.FragmentShader, DiscardFs),
        ];

        // the sample layouts of VulkanRenderer.UnpackLayout: 4X, 2X, and 2X in a 4-sample image
        int[] layoutSamples = [4, 2, 4];
        for (int layout = 0; layout < layoutSamples.Length; layout++)
        {
            shaders.Add(new($"depth-unpack-{layout}", ShaderKind.FragmentShader, VulkanRenderer.DepthUnpackFs(layout)));
            for (int sample = 0; sample < layoutSamples[layout]; sample++)
            {
                shaders.Add(new($"depth-pack-{layout}-{sample}", ShaderKind.FragmentShader, VulkanRenderer.DepthPackFs(layout, sample)));
            }
        }

        foreach ((float x, float y) in DepthResampleRatios())
        {
            shaders.Add(new(string.Create(CultureInfo.InvariantCulture, $"depth-resample-{x}x{y}"), ShaderKind.FragmentShader, VulkanRenderer.DepthResampleFs(x, y)));
        }

        return [.. shaders.DistinctBy(shader => (shader.Kind, shader.Glsl))];
    }

    /// <summary>The embedded SPIR-V of a built-in shader at <paramref name="level"/>, or null when there is none.</summary>
    public static byte[]? Find(string glsl, ShaderKind kind, OptimizationLevel level)
    {
        string suffix = "." + FileSuffix(glsl, kind, level);
        string? resource = Array.Find(s_resources, name => name.EndsWith(suffix, StringComparison.Ordinal));
        if (resource == null)
        {
            return null;
        }

        using Stream stream = s_assembly.GetManifestResourceStream(resource)!;
        byte[] spirv = new byte[stream.Length];
        stream.ReadExactly(spirv);
        return spirv;
    }

    /// <summary>The name of a shader's file.</summary>
    public static string FileName(BuiltinShader shader, OptimizationLevel level) => $"{shader.Name}.{FileSuffix(shader.Glsl, shader.Kind, level)}";

    /// <summary>Compiles every built-in shader into <paramref name="folder"/>, in place of the .spv files there; returns how
    /// many files it wrote.</summary>
    public static int Write(string folder)
    {
        Directory.CreateDirectory(folder);
        foreach (string old in Directory.GetFiles(folder, "*.spv"))
        {
            File.Delete(old);
        }

        int written = 0;
        foreach (OptimizationLevel level in Levels)
        {
            using ShaderCompiler compiler = new(null, level);
            foreach (BuiltinShader shader in All())
            {
                byte[] spirv = compiler.Compile(shader.Glsl, shader.Kind, out string? error) ?? throw new InvalidOperationException($"{shader.Name}: {error}");
                File.WriteAllBytes(Path.Combine(folder, FileName(shader, level)), spirv);
                written++;
            }
        }

        return written;
    }

    /// <summary>The session line's and the F8 renderer description's text.</summary>
    public static string Describe() => $"built-in shaders: {Embedded} from the embedded SPIR-V, {Compiled} without it (shaderc)";

    internal static void CountEmbedded() => Interlocked.Increment(ref s_embedded);

    internal static void CountCompiled(string glsl, ShaderKind kind, OptimizationLevel level)
    {
        Interlocked.Increment(ref s_compiled);
        string suffix = FileSuffix(glsl, kind, level);
        Log.WarnOnce("builtin-shader-" + suffix, $"[gpu] built-in shader {suffix} has no embedded SPIR-V: compiled by shaderc");
    }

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

    private static string FileSuffix(string glsl, ShaderKind kind, OptimizationLevel level)
    {
        // a checkout with CRLF line ends has them inside the raw strings too; the SPIR-V is the same
        ulong hash = XxHash64.HashToUInt64(Encoding.UTF8.GetBytes(glsl.ReplaceLineEndings("\n")));
        string stage = kind switch
        {
            ShaderKind.VertexShader => "vert",
            ShaderKind.ComputeShader => "comp",
            _ => "frag",
        };
        string optimization = level switch
        {
            OptimizationLevel.Zero => "o0",
            OptimizationLevel.Size => "os",
            _ => "o3",
        };
        return $"{hash:x16}.{stage}.{optimization}.spv";
    }
}
