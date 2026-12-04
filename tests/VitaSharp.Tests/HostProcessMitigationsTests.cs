using System.Reflection.PortableExecutable;
using VitaSharp.Core.Capture;
using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>
/// The desktop executable runs without Intel CET: with it, Windows ended a game session with 0xC0000409
/// (FAST_FAIL_SET_CONTEXT_DENIED), with nothing in the log (03/12/2026). The log and the F8 capture say what applies.
/// </summary>
[Collection("guest")]
public sealed class HostProcessMitigationsTests(GuestMemoryFixture fixture)
{
    /// <summary>IMAGE_DEBUG_TYPE_EX_DLLCHARACTERISTICS, whose data is a DWORD of IMAGE_DLLCHARACTERISTICS_EX_* flags.</summary>
    private const int ExDllCharacteristics = 20;
    private const int CetCompat = 1;

    /// <summary>The executable the build makes does not ask Windows for CET.</summary>
    [WindowsX64Fact]
    public void TheDesktopExecutableIsNotMarkedCetCompatible()
    {
        string executable = Path.Combine(AppContext.BaseDirectory, "VitaSharp.Desktop.exe");
        Assert.True(File.Exists(executable), $"{executable} was not built");
        Assert.Equal(0, ExtendedCharacteristics(executable) & CetCompat);
    }

    /// <summary>The reader finds the bit where it is set: ntdll.dll of a Windows with CET is marked compatible.</summary>
    [WindowsX64Fact]
    public void TheReaderSeesACetCompatibleImage()
    {
        string ntdll = Path.Combine(Environment.SystemDirectory, "ntdll.dll");
        Assert.Equal(CetCompat, ExtendedCharacteristics(ntdll) & CetCompat);
    }

    [Theory]
    [InlineData(0u, "shadow stack off, SetContextIpValidation off")]
    [InlineData(1u, "shadow stack on, SetContextIpValidation off")]
    [InlineData(4u, "shadow stack off, SetContextIpValidation on")]
    [InlineData(5u, "shadow stack on, SetContextIpValidation on")]
    // the audit flags (bits 1 and 3) only log, they end nothing
    [InlineData(10u, "shadow stack off, SetContextIpValidation off")]
    public void TheLineNamesTheTwoMitigations(uint flags, string expected)
    {
        Assert.Equal("Host process CET: " + expected, HostProcessMitigations.Format(flags));
    }

    [Fact]
    public void TheLineExistsOnWindowsOnly()
    {
        Assert.Equal(OperatingSystem.IsWindows(), HostProcessMitigations.Line() != null);
    }

    /// <summary>The F8 capture's context.txt has the line.</summary>
    [Fact]
    public void TheCaptureContextHasTheLine()
    {
        using var harness = new HleHarness(fixture, "mitigations");
        string context = CaptureContext.Describe(harness.Emu, "start");
        Assert.Equal(OperatingSystem.IsWindows(), context.Contains("Host process CET: ", StringComparison.Ordinal));
    }

    private static int ExtendedCharacteristics(string path)
    {
        using FileStream stream = File.OpenRead(path);
        using var image = new PEReader(stream);
        foreach (DebugDirectoryEntry entry in image.ReadDebugDirectory())
        {
            if ((int)entry.Type == ExDllCharacteristics)
            {
                stream.Position = entry.DataPointer;
                using var reader = new BinaryReader(stream);
                return reader.ReadInt32();
            }
        }

        return 0;
    }
}
