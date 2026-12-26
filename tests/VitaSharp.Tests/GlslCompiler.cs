using Silk.NET.Core.Contexts;
using Silk.NET.Shaderc;
using System.Runtime.InteropServices;
using System.Text;
using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>
/// GLSL to SPIR-V through shaderc, for development only: the modules of the renderer's own shaders
/// (<see cref="BuiltinShaderModules"/>) and the recording of reference modules (<see cref="FrozenShaders"/>). The emulator
/// has no GLSL compiler. One compiler is used by one thread.
/// </summary>
internal sealed unsafe class GlslCompiler(OptimizationLevel level = OptimizationLevel.Zero) : IDisposable
{
    private static readonly Lazy<Shaderc> s_library = new(LoadLibrary);

    private readonly Compiler* _compiler = Library.CompilerInitialize();

    /// <summary>The library, never unloaded: it registers a process-exit handler (<see cref="NativeProbe"/>).</summary>
    public static Shaderc Library => s_library.Value;

    /// <summary>The bundled copy's file name on this system (Silk.NET.Shaderc.Native).</summary>
    public static string BundledFileName =>
        OperatingSystem.IsWindows() ? "shaderc_shared.dll" : OperatingSystem.IsMacOS() ? "libshaderc_shared.dylib" : "libshaderc_shared.so";

    /// <summary>The bundled copy first, then Silk.NET's search, then the names that search misses: it looks for the package's
    /// copy by the distribution's RID, so it does not find it on Ubuntu, and the distributions name the library
    /// libshaderc.so.1.</summary>
    private static Shaderc LoadLibrary()
    {
        string[] bundled =
        [
            Path.Combine(AppContext.BaseDirectory, "runtimes", RuntimeInformation.RuntimeIdentifier, "native", BundledFileName),
            Path.Combine(AppContext.BaseDirectory, BundledFileName),
        ];
        if (LoadFirst(bundled.Where(File.Exists)) is { } own)
        {
            return own;
        }

        try
        {
            return Shaderc.GetApi();
        }
        catch (Exception e) when (e is FileNotFoundException or DllNotFoundException or BadImageFormatException)
        {
            string[] system = ["libshaderc.so.1", "libshaderc.so", "libshaderc_shared.so.1", "/opt/homebrew/lib/libshaderc_shared.dylib", "/usr/local/lib/libshaderc_shared.dylib"];
            Shaderc? installed = LoadFirst(system);
            if (installed == null)
            {
                throw;
            }

            return installed;
        }
    }

    private static Shaderc? LoadFirst(IEnumerable<string> candidates)
    {
        foreach (string candidate in candidates)
        {
            if (NativeLibrary.TryLoad(candidate, out nint handle) && NativeLibrary.TryGetExport(handle, "shaderc_compiler_initialize", out _))
            {
                return new Shaderc(new LamdaNativeContext(name => NativeLibrary.TryGetExport(handle, name, out nint address) ? address : 0));
            }
        }

        return null;
    }

    public byte[]? Compile(string glsl, bool vertex, out string? error) => Compile(glsl, vertex ? ShaderKind.VertexShader : ShaderKind.FragmentShader, out error);

    /// <summary>Any stage; null with the compiler's <paramref name="error"/> when the GLSL does not compile.</summary>
    public byte[]? Compile(string glsl, ShaderKind kind, out string? error)
    {
        error = null;
        byte[] source = Encoding.UTF8.GetBytes(glsl);
        byte[] name = "shader\0"u8.ToArray();
        byte[] entry = "main\0"u8.ToArray();
        CompileOptions* options = Library.CompileOptionsInitialize();
        Library.CompileOptionsSetTargetEnv(options, TargetEnv.Vulkan, (uint)EnvVersion.Vulkan10);
        Library.CompileOptionsSetOptimizationLevel(options, level);
        CompilationResult* result;
        fixed (byte* text = source)
        fixed (byte* file = name)
        fixed (byte* main = entry)
        {
            result = Library.CompileIntoSpv(_compiler, text, (nuint)source.Length, kind, file, main, options);
        }

        Library.CompileOptionsRelease(options);
        try
        {
            if (Library.ResultGetCompilationStatus(result) != CompilationStatus.Success)
            {
                error = Marshal.PtrToStringAnsi((nint)Library.ResultGetErrorMessage(result));
                return null;
            }

            return new ReadOnlySpan<byte>(Library.ResultGetBytes(result), (int)Library.ResultGetLength(result)).ToArray();
        }
        finally
        {
            Library.ResultRelease(result);
        }
    }

    public void Dispose()
    {
        Library.CompilerRelease(_compiler);
    }
}
