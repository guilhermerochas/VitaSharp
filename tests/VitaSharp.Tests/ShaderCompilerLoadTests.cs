using Silk.NET.Shaderc;
using VitaSharp.Renderer.Vulkan;

namespace VitaSharp.Tests;

/// <summary>
/// shaderc is loaded by the first shader that has to be compiled, not by making a compiler: a process whose shaders all
/// come from a cache, the embedded SPIR-V or the translator's own SPIR-V never loads it. The loads are counted through
/// <see cref="ShadercLoader.Inside"/>, which every load asks first.
/// </summary>
[Collection("shaderc loader")]
public sealed class ShaderCompilerLoadTests : IDisposable
{
    private const string MissingMessage = "no shaderc in this test";
    private int _loads;

    public ShaderCompilerLoadTests()
    {
        ShadercLoader.LibraryFolder = null;
        ShadercLoader.Inside = name =>
        {
            if (name == "shaderc_compiler_initialize")
            {
                Interlocked.Increment(ref _loads);
            }

            return 0;
        };
    }

    public void Dispose()
    {
        ShadercLoader.Inside = null;
    }

    [ShadercFact]
    public void CachedAndBuiltinShadersLoadNothing()
    {
        string cache = Path.Combine(Path.GetTempPath(), "vitasharp-shaderload-" + Guid.NewGuid().ToString("N"));
        string glsl = Glsl(0);
        try
        {
            byte[]? compiled;
            using (var first = new ShaderCompiler(cache))
            {
                compiled = first.Compile(glsl, vertex: true, out _);
            }

            Assert.NotNull(compiled);
            _loads = 0;
            using var compiler = new ShaderCompiler(cache, OptimizationLevel.Zero);
            Assert.Equal(compiled, compiler.Compile(glsl, vertex: true, out _));
            foreach (BuiltinShader shader in BuiltinShaders.All())
            {
                Assert.NotNull(compiler.CompileBuiltin(shader.Glsl, shader.Kind, out _));
            }

            Assert.Equal(OptimizationLevel.Zero, compiler.OptLevel);
            Assert.Equal(0, _loads);
        }
        finally
        {
            TempFolder.DeleteQuietly(cache);
        }
    }

    /// <summary>Threads that need the library at the same moment share one load, and each gets its SPIR-V.</summary>
    [ShadercFact]
    public void TheFirstCompileLoadsOnceForAllThreads()
    {
        const int ThreadCount = 8;
        using var compiler = new ShaderCompiler(null);
        Assert.Equal(0, _loads);
        byte[]?[] compiled = new byte[]?[ThreadCount];
        using var start = new Barrier(ThreadCount);
        Thread[] threads = [.. Enumerable.Range(0, ThreadCount).Select(index => new Thread(() =>
        {
            start.SignalAndWait();
            compiled[index] = compiler.Compile(Glsl(index), vertex: true, out _);
        }))];
        foreach (Thread thread in threads)
        {
            thread.Start();
        }

        foreach (Thread thread in threads)
        {
            thread.Join();
        }

        Assert.All(compiled, Assert.NotNull);
        Assert.Equal(1, _loads);
        Assert.NotNull(compiler.Compile(Glsl(ThreadCount), vertex: true, out _));
        Assert.Equal(1, _loads);
    }

    /// <summary>Without the library only the shaders that need it fail, each with the loader's own error.</summary>
    [Fact]
    public void AMissingLibraryIsTheCompilesError()
    {
        ShadercLoader.Inside = _ => throw new FileNotFoundException(MissingMessage);
        using var compiler = new ShaderCompiler(null);
        BuiltinShader builtin = BuiltinShaders.All()[0];
        Assert.NotNull(compiler.CompileBuiltin(builtin.Glsl, builtin.Kind, out _));
        for (int attempt = 0; attempt < 2; attempt++)
        {
            Assert.Equal(MissingMessage, Assert.Throws<FileNotFoundException>(() => compiler.Compile(Glsl(0), vertex: true, out _)).Message);
        }

        Assert.False(compiler.UsedShaderc);
    }

    /// <summary>The renderer that writes its shaders as SPIR-V, and the GE's rasterizer, start without the library; the
    /// capture's description says whether this process has it.</summary>
    [SoftwareVulkanFact]
    public void TheRenderersStartWithoutIt()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        using (var renderer = new VulkanRenderer(new VulkanRendererOptions { VSync = false, SpirvDirect = true }))
        {
            Assert.Equal(0, _loads);
            Assert.Contains("; shaderc library: ", renderer.DescribeForDiagnostics(), StringComparison.Ordinal);
        }

        var core = new VkCore(null, false, null, null);
        using GeVulkanRasterizerDevice? rasterizer = GeVulkanRasterizerDevice.CreateOn(core, core.Queue, new object(), shared: false);
        Assert.NotNull(rasterizer);
        Assert.Equal(0, _loads);
    }

    private static string Glsl(int value) => $"#version 450\nvoid main() {{ gl_Position = vec4({value}.0, 0.0, 0.0, 1.0); }}\n";
}
