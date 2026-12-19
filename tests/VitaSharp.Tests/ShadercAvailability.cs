using Silk.NET.Shaderc;
using System.Runtime.InteropServices;
using VitaSharp.Core.Util;
using VitaSharp.Renderer.Vulkan;

namespace VitaSharp.Tests;

/// <summary>
/// shaderc (the GLSL to SPIR-V compiler the renderer feeds every translated shader to): Silk.NET.Shaderc.Native ships
/// it for Windows, Linux and macOS, and on Linux the distribution's package is the fallback (Debian/Ubuntu:
/// libshaderc-dev). The probe loads it as the renderer does (<see cref="ShadercLoader"/>). Tests that compile shaders
/// are skipped with the reason when the library cannot be loaded.
/// </summary>
/// <remarks>
/// The probe never unloads the library (no Dispose, no NativeLibrary.Free), as the renderer does not
/// (<c>ShaderCompiler.Dispose</c>): shaderc registers a process-exit handler that stays behind after dlclose, so on
/// Linux every test host that ran the probe jumped into the unmapped library at exit (SIGSEGV after a passing run,
/// and a crash dump each time under WSL's crash collector).
/// </remarks>
public static class ShadercAvailability
{
    /// <summary>The API the probe loaded, never disposed: disposing a Silk.NET API unloads its library (dlclose), and
    /// shaderc registers a process-exit handler, so the test host's exit() jumped into whatever was mapped at the old
    /// address later (the SIGSEGV at the end of every Linux test run; the renderer keeps its own copy loaded too,
    /// a9b03f1b).</summary>
    private static Shaderc? s_probe;

    private static readonly Lazy<string?> s_reason = new(Probe);

    /// <summary>The reason of <see cref="Without"/> on the thread that called it.</summary>
    [ThreadStatic]
    private static string? s_without;

    public static string? SkipReason => s_without ?? s_reason.Value;

    /// <summary>Until it is disposed this thread sees a computer without shaderc: <see cref="SkipReason"/> is
    /// <paramref name="reason"/>. Only for what asks this class (the attributes); the loader is not changed.</summary>
    internal static IDisposable Without(string reason)
    {
        var restore = new Restore(s_without);
        s_without = reason;
        return restore;
    }

    private sealed class Restore(string? before) : IDisposable
    {
        public void Dispose()
        {
            s_without = before;
        }
    }

    /// <summary>Loads shaderc as the renderer does (once per process: the library stays loaded) and returns null, or why
    /// it cannot be loaded.</summary>
    internal static string? Probe()
    {
        try
        {
            s_probe ??= ShadercLoader.Load();
            return null;
        }
        catch (Exception e) when (e is FileNotFoundException or DllNotFoundException or BadImageFormatException)
        {
            return $"shaderc not available ({e.Message.TrimEnd('.', '!')}; bundled copy: {BundledLoadError()}): " + InstallHint();
        }
    }

    /// <summary>Whether the probe's shaderc API is still held (it is kept for the whole process).</summary>
    internal static bool ProbeKeptLoaded => s_probe != null;

    /// <summary>Why the copy from Silk.NET.Shaderc.Native did not load (the loader's own message, e.g. dlerror's).</summary>
    private static string BundledLoadError()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "runtimes", RuntimeInformation.RuntimeIdentifier, "native", ShadercLoader.BundledFileName);
        if (!File.Exists(path))
        {
            return $"{path} is missing";
        }

        try
        {
            NativeProbe.Load(path); // kept loaded: shaderc registers an exit handler (NativeProbe)
            return "loads";
        }
        catch (Exception e) when (e is DllNotFoundException or BadImageFormatException)
        {
            return e.Message;
        }
    }

    private static string InstallHint()
    {
        if (OperatingSystem.IsLinux())
        {
            return "install shaderc (Debian/Ubuntu: sudo apt install libshaderc-dev; Fedora: shaderc; Arch: shaderc)";
        }

        if (OperatingSystem.IsMacOS())
        {
            return "install shaderc (brew install shaderc) or restore the Silk.NET.Shaderc.Native package";
        }

        return "restore the Silk.NET.Shaderc.Native package (shaderc_shared.dll next to the tests)";
    }
}

/// <summary>[Fact] that is skipped when shaderc cannot be loaded.</summary>
public sealed class ShadercFactAttribute : FactAttribute
{
    public ShadercFactAttribute()
    {
        if (ShadercAvailability.SkipReason is { } r)
        {
            Skip = r;
        }
    }
}

/// <summary>[Theory] that is skipped when shaderc cannot be loaded.</summary>
public sealed class ShadercTheoryAttribute : TheoryAttribute
{
    public ShadercTheoryAttribute()
    {
        if (ShadercAvailability.SkipReason is { } r)
        {
            Skip = r;
        }
    }
}
