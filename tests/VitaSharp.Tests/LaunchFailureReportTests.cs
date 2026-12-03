using VitaSharp.Core;
using VitaSharp.Core.Capture;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Loader.Self;
using VitaSharp.Core.Localization;

namespace VitaSharp.Tests;

/// <summary>
/// A title the system could not start says why, in the log and in the F8 capture's report: which step of the launch
/// stopped it (app0's PFS mount: the image, the licence and its kind, the error), and for an executable that is no SELF
/// what the file starts with. The own runtime of a Unity PSM title (ux0:psm/&lt;id&gt;/runtime, a PFS image whose key
/// is the secure processor's) only said "Not a SELF/ELF file" (22/11/2026), and a capture taken in the shell after a
/// failed launch did not list the failure at all.
/// </summary>
public sealed class LaunchFailureReportTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "vitasharp-launchfail-" + Guid.NewGuid().ToString("N"));

    public LaunchFailureReportTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, true);

    [Fact]
    public void AFileThatIsNoSelfSaysWhatItStartsWith()
    {
        byte[] encrypted = [0x27, 0xDF, 0x71, 0xEB, 0x13, 0x2C, 0x71, 0xF8, 0x1D, 0x2F, 0x61, 0x47];

        InvalidDataException e = Assert.Throws<InvalidDataException>(() => SelfDecryptor.ToElf(encrypted, null));

        Assert.StartsWith("Not a SELF/ELF file", e.Message, StringComparison.Ordinal);
        Assert.Contains("27DF71EB132C71F8 (12 bytes)", e.Message, StringComparison.Ordinal);
        Assert.Equal(SceError.ILLEGAL_SELF_HEADER, Emulator.ModuleLoadError(e));
    }

    [Fact]
    public void AnEmptyOrShortFileIsNamedAsSuch()
    {
        Assert.Contains("the file is empty", Assert.Throws<InvalidDataException>(() => SelfDecryptor.ToElf([], null)).Message, StringComparison.Ordinal);
        Assert.Contains("0102 (2 bytes)", Assert.Throws<InvalidDataException>(() => SelfDecryptor.ToElf([1, 2], null)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TheCaptureReportListsTheLaunchFailuresOnceEach()
    {
        const string Mount = "PCSI00010: the launch stopped at app0's mount, step 3 of 4 (title key (SceNpDrm's checks and the secure processor)): app0 is a PFS image; the title key of its licence ux0:license/app/ABCD00001/6488b73b912a753a492e2714e9b38bc7.rif (flags 0x000D, free licence, without an account; its key is the secure processor's) is not available (0x80020004)";
        File.WriteAllLines(Path.Combine(_dir, "log.txt"),
        [
            "[21:48:39.058] [Info ] [2] PSM title ABCD00001: runtime (eboot.bin) with \"ux0:psm/ABCD00001\"",
            "[21:48:39.190] [Error] [2] " + Mount,
            "[21:48:39.191] [Warn ] [Guest:SceShell] sceAppMgrLaunchAppByPath4(ux0:psm/ABCD00001/runtime/eboot.bin, PCSI00010): the executable could not be loaded: 0x80020004",
            "[21:49:10.004] [Error] [3] " + Mount,
            "System.IO.InvalidDataException: Not a SELF/ELF file: its first bytes are 27DF71EB132C71F8 (1048576 bytes); a SELF starts with 53434500 (\"SCE\\0\"), an ELF with 7F454C46",
            "[21:49:11.000] [Info ] [2] Window: native window destroyed",
        ]);

        List<string> lines = CaptureAnalyzer.LaunchFailureLines(_dir);

        Assert.Equal(4, lines.Count);
        Assert.StartsWith("Launch failures (3,", lines[0], StringComparison.Ordinal);
        Assert.Contains("step 3 of 4", lines[1], StringComparison.Ordinal);
        Assert.Contains("free licence", lines[1], StringComparison.Ordinal);
        Assert.Contains("could not be loaded: 0x80020004", lines[2], StringComparison.Ordinal);
        Assert.Contains("27DF71EB132C71F8", lines[3], StringComparison.Ordinal);
        Assert.Contains("Launch failures (3,", CaptureAnalyzer.Analyze(_dir, quiet: true), StringComparison.Ordinal);
    }

    [Fact]
    public void NothingIsSaidWhenEveryLaunchWorked()
    {
        File.WriteAllLines(Path.Combine(_dir, "log.txt"), ["[21:48:39.058] [Info ] [2] PSM title ABCD00001: runtime (eboot.bin)"]);

        Assert.Empty(CaptureAnalyzer.LaunchFailureLines(_dir));
        Assert.Empty(CaptureAnalyzer.LaunchFailureLines(Path.Combine(_dir, "missing")));
    }

    /// <summary>The licence's key is the secure processor's on the console; the message says what opens the title on
    /// the emulated unit as on a Vita: a licence whose key a kernel plugin gives, with the emulator's plugin option on.</summary>
    [Fact]
    public void TheMissingKeyMessageSaysWhatOpensTheTitle()
    {
        string message = new TitleKeyException("PCSI00010", unchecked((int)0x80020004)).UserMessage;

        Assert.Contains("PCSI00010", message, StringComparison.Ordinal);
        Assert.Contains("0x80020004", message, StringComparison.Ordinal);
        Assert.Contains(Loc.Get("KernelPlugins"), message, StringComparison.Ordinal);
    }
}
