using System.Reflection.PortableExecutable;

namespace VitaSharp.Tests;

/// <summary>
/// The desktop executable runs without Intel CET: with it, Windows ended a game session with 0xC0000409
/// (FAST_FAIL_SET_CONTEXT_DENIED), with nothing in the log (03/12/2026).
/// </summary>
public sealed class HostProcessMitigationsTests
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
