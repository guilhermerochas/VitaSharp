using VitaSharp.Core.Capture;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>A runtime that prints a licence dump on its stdout ("dump rif data (N bytes) start", the bytes in hex, then
/// "finished"): the log (last.log, and so the F8 capture's log.txt) gets one "[licença omitida: N bytes]" line in place
/// of the block, the capture's context.txt says "license dump redacted: N", and every other stdout line is logged as
/// before. The guest's write still returns the full size. The bytes here are synthetic.</summary>
[Collection("guest")]
public sealed class GuestOutputLicenseRedactionTests(GuestMemoryFixture fixture)
{
    private const string FakeHex1 = "F00DF00D 00112233 44556677 8899AABB CCDDEEFF";
    private const string FakeHex2 = "F00DF00D 0F1E2D3C 4B5A6978 8796A5B4 C3D2E1F0";

    private static int Write(HleHarness harness, IoFileMgr io, int fd, string text)
    {
        return io.sceIoWrite(fd, harness.Str(text), (uint)System.Text.Encoding.UTF8.GetByteCount(text));
    }

    [Fact]
    public void TheLicenceDumpBlockBecomesOneOmittedLine()
    {
        using var harness = new HleHarness(fixture, "rifredact");
        IoFileMgr io = harness.Module<IoFileMgr>();
        List<string> lines = LogCapture.Lines(LogLevel.Info, () =>
        {
            Assert.Equal(33, Write(harness, io, 0x11, "dump rif data (1024 bytes) start\n"));
            Write(harness, io, 0x11, FakeHex1 + "\n");
            Write(harness, io, 0x11, FakeHex2 + "\n" + FakeHex1 + "\n");
            Write(harness, io, 0x11, "finished\n");
            Write(harness, io, 0x11, "after the dump\n");
        });
        Assert.DoesNotContain(lines, l => l.Contains("F00DF00D", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, l => l.Contains("dump rif data", StringComparison.Ordinal));
        Assert.Single(lines, l => l.Contains("[licença omitida: 1024 bytes]", StringComparison.Ordinal));
        Assert.Contains("[guest stdout] after the dump", lines);
        Assert.Contains("license dump redacted: 1", CaptureContext.Describe(harness.Emu, "stop"));
    }

    [Fact]
    public void ABlockWithoutItsEndIsRedactedToTheEnd()
    {
        using var harness = new HleHarness(fixture, "rifcut");
        IoFileMgr io = harness.Module<IoFileMgr>();
        List<string> lines = LogCapture.Lines(LogLevel.Info, () =>
        {
            Write(harness, io, 0x11, "dump rif data (512 bytes) start\n" + FakeHex1 + "\n");
            Write(harness, io, 0x11, FakeHex2);
            Write(harness, io, 0x11, "a later line of the cut block\n");
        });
        Assert.DoesNotContain(lines, l => l.Contains("F00DF00D", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, l => l.Contains("later line", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.Contains("[licença omitida: 512 bytes]", StringComparison.Ordinal));
    }

    [Fact]
    public void OrdinaryStdoutAndStderrLinesAreLoggedAsBefore()
    {
        using var harness = new HleHarness(fixture, "rifplain");
        IoFileMgr io = harness.Module<IoFileMgr>();
        List<string> lines = LogCapture.Lines(LogLevel.Info, () =>
        {
            Assert.Equal(12, Write(harness, io, 0x11, "hello world\n"));
            Write(harness, io, 0x12, "an error 0x80010002\n");
            Write(harness, io, 0x11, "the task finished\n");
        });
        Assert.Contains("[guest stdout] hello world", lines);
        Assert.Contains("[guest stdout] an error 0x80010002", lines);
        Assert.Contains("[guest stdout] the task finished", lines);
        Assert.DoesNotContain(lines, l => l.Contains("licença omitida", StringComparison.Ordinal));
        Assert.DoesNotContain("license dump redacted", CaptureContext.Describe(harness.Emu, "stop"));
    }
}
