namespace VitaSharp.Core.Util;

/// <summary>
/// Which .NET runtime runs the emulator, asked once per process. Mono (the .NET for Android runtime) is recognised by its
/// <c>Mono.RuntimeStructs</c> type in the core library, the test dotnet/runtime itself uses
/// (<c>PlatformDetection.IsMonoRuntime</c>): <c>RuntimeInformation.FrameworkDescription</c> says ".NET" on every
/// runtime. The lookup is by a constant name, which the trimmer and the NativeAOT compiler analyse (no warning, nothing
/// kept alive), and it runs once here instead of in every class that needs the answer.
/// </summary>
public static class HostRuntime
{
    /// <summary>True on Mono, false on CoreCLR and NativeAOT.</summary>
    public static readonly bool IsMono = Type.GetType("Mono.RuntimeStructs") != null;
}
