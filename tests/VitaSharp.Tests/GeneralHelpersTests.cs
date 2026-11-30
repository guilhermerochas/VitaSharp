using System.Text;
using VitaSharp.Core.Hle;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Memory;
using Xunit;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// Small FW 3.74 user exports no installed program imports (decompiled, study only): np_common's heap create/destroy
/// and UTF-8 checks, np_matching2's signaling port, libkernel's TLS slot of the calling thread checked against a
/// thread id and its count helper. The exports are found by name so the proof without them still builds.
/// </summary>
[Collection("guest")]
public sealed class GeneralHelpersTests(GuestMemoryFixture fixture) : IDisposable
{
    private const int CommonNull = unchecked((int)0x80550601);
    private const int CommonInvalidText = unchecked((int)0x80550608);

    private readonly HleHarness _harness = new(fixture, "genhelp");

    public void Dispose() => _harness.Dispose();

    private HleModule ModuleNamed(string name) => _harness.Emu.Hle.Modules.Single(module => module.GetType().Name == name);

    private uint Utf8(string text)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text + "\0");
        uint address = _harness.Alloc((uint)bytes.Length + 4);
        bytes.CopyTo(GuestMemory.Span(address, bytes.Length));
        return address;
    }

    private uint Bytes(params byte[] bytes)
    {
        uint address = _harness.Alloc((uint)bytes.Length + 4);
        bytes.CopyTo(GuestMemory.Span(address, bytes.Length));
        return address;
    }

    [Fact]
    public void TheCommonHeapIsMadeOnTheGivenMemoryAndDestroyed()
    {
        HleModule np = ModuleNamed("NpManager");
        uint memory = _harness.Alloc(0x10000);
        Assert.Equal(0, Call(np, "NID_619FB198", 0x10000u, memory));
        uint block = Convert.ToUInt32(Invoke(np, "sceNpCommonMallocNpServerName", 0x40u));
        Assert.InRange(block, memory, memory + 0x10000 - 0x40);
        Invoke(np, "sceNpCommonFreeNpServerName", block);
        Invoke(np, "NID_622F004B");
        Assert.Equal(0u, Convert.ToUInt32(Invoke(np, "sceNpCommonMallocNpServerName", 0x40u)));
    }

    [Theory]
    [InlineData("", 0)]
    [InlineData("abc", 3)]
    [InlineData("a\tb\r\nc", 6)]
    [InlineData("\u00E7\u00E3\u20AC\U0001F600", 4)]
    public void TheCharacterCountCountsUtf8Characters(string text, int expected)
    {
        Assert.Equal(expected, Call(ModuleNamed("NpManager"), "NID_73BDFF32", Utf8(text)));
    }

    [Fact]
    public void ControlCharactersAndBrokenSequencesAreRefused()
    {
        HleModule np = ModuleNamed("NpManager");
        Assert.Equal(CommonNull, Call(np, "NID_73BDFF32", 0u));
        Assert.Equal(CommonInvalidText, Call(np, "NID_73BDFF32", Bytes((byte)'a', 0x01, 0)));
        Assert.Equal(CommonInvalidText, Call(np, "NID_73BDFF32", Bytes(0x0B, 0)));
        Assert.Equal(CommonInvalidText, Call(np, "NID_73BDFF32", Bytes(0x7F, 0)));
        Assert.Equal(CommonInvalidText, Call(np, "NID_73BDFF32", Bytes(0xC1, 0x81, 0))); // overlong lead
        Assert.Equal(CommonInvalidText, Call(np, "NID_73BDFF32", Bytes(0xE3, 0x81, 0x41, 0))); // missing continuation
        Assert.Equal(CommonInvalidText, Call(np, "NID_73BDFF32", Bytes(0xF8, 0x80, 0x80, 0x80, 0x80, 0)));
        Assert.Equal(CommonInvalidText, Call(np, "NID_73BDFF32", Bytes(0x80, 0)));
    }

    [Fact]
    public void TheCharacterStepStopsAfterTheCountOrAtTheEnd()
    {
        HleModule np = ModuleNamed("NpManager");
        uint text = Utf8("a\u00E7\u20AC\U0001F600b");
        uint end = _harness.Word(0);
        Assert.Equal(0, Call(np, "NID_A04C77A1", 3u, text, end));
        Assert.Equal(text + 1 + 2 + 3, GuestMemory.R32(end));
        Assert.Equal(0, Call(np, "NID_A04C77A1", 0u, text, end));
        Assert.Equal(text, GuestMemory.R32(end));
        Assert.Equal(0, Call(np, "NID_A04C77A1", 99u, text, end));
        Assert.Equal(text + 1 + 2 + 3 + 4 + 1, GuestMemory.R32(end));
        Assert.Equal(CommonNull, Call(np, "NID_A04C77A1", 1u, 0u, end));
        uint broken = Bytes((byte)'a', 0x1F, 0);
        GuestMemory.W32(end, 0x1234);
        Assert.Equal(CommonInvalidText, Call(np, "NID_A04C77A1", 2u, broken, end));
        Assert.Equal(0x1234u, GuestMemory.R32(end)); // not written on an error
        Assert.Equal(0, Call(np, "NID_A04C77A1", 1u, broken, end)); // the bad byte is past the count
    }

    [Fact]
    public void TheSignalingPortIs9305UntilSetAndAgainAfterTerm()
    {
        HleModule matching = ModuleNamed("NpMatching2");
        uint port = _harness.Word(0);
        Assert.Equal(unchecked((int)0x80550E15), Call(matching, "NID_40585786", new Ptr<ushort>(0)));
        Assert.Equal(0, Call(matching, "NID_40585786", new Ptr<ushort>(port)));
        Assert.Equal(9305, GuestMemory.Read<ushort>(port));
        Assert.Equal(0, Call(matching, "NID_B096B7A9", 0x12756u));
        Assert.Equal(0, Call(matching, "NID_40585786", new Ptr<ushort>(port)));
        Assert.Equal(0x2756, GuestMemory.Read<ushort>(port));

        Assert.Equal(unchecked((int)0x80550C03), Call(matching, "sceNpMatching2Term")); // not initialised: the port stays
        Assert.Equal(0, Call(matching, "NID_40585786", new Ptr<ushort>(port)));
        Assert.Equal(0x2756, GuestMemory.Read<ushort>(port));
        Assert.Equal(0, Call(matching, "sceNpMatching2Init", 0x10000u, 0, 0, 0u));
        Assert.Equal(0, Call(matching, "sceNpMatching2Term"));
        Assert.Equal(0, Call(matching, "NID_40585786", new Ptr<ushort>(port)));
        Assert.Equal(9305, GuestMemory.Read<ushort>(port));
    }

    /// <summary>np_matching2.suprx 3.74: sceNpMatching2Init moves signaling to port 9307 when the option word of
    /// NID_28CF3F83 has bit 0; a word without it, or no word, keeps the port; Term puts 9305 back.</summary>
    [Theory]
    [InlineData(null, 9305)]
    [InlineData(0x4u, 9305)]
    [InlineData(0x1u, 9307)]
    [InlineData(0x5u, 9307)]
    public void TheOptionWordsBit0MovesSignalingToItsOwnPortAtInit(uint? option, int expected)
    {
        HleModule matching = ModuleNamed("NpMatching2");
        uint port = _harness.Word(0);
        if (option is { } word)
        {
            Assert.Equal(0, Call(matching, "NID_28CF3F83", _harness.Word(word)));
        }

        Assert.Equal(0, Call(matching, "NID_40585786", new Ptr<ushort>(port)));
        Assert.Equal(9305, GuestMemory.Read<ushort>(port)); // only Init applies the option
        Assert.Equal(0, Call(matching, "sceNpMatching2Init", 0x10000u, 0, 0, 0u));
        Assert.Equal(0, Call(matching, "NID_40585786", new Ptr<ushort>(port)));
        Assert.Equal(expected, GuestMemory.Read<ushort>(port));
        Assert.Equal(0, Call(matching, "sceNpMatching2Term"));
        Assert.Equal(0, Call(matching, "NID_40585786", new Ptr<ushort>(port)));
        Assert.Equal(9305, GuestMemory.Read<ushort>(port));
    }

    /// <summary>A synthetic vs0:sys/external/np_matching2.suprx exporting SceNpMatching2 with the title literals laid
    /// out as the 3.74 module has them (9 characters, NUL, padding to 12 bytes), plus strings that are not title IDs.</summary>
    private void InstallMatchingModule(params string[] titles)
    {
        var data = new List<byte>(Encoding.ASCII.GetBytes("\0PCSX0004\0NOTATITLE\0PCSB000450\0\0\0"));
        foreach (string title in titles)
        {
            byte[] literal = new byte[12];
            Encoding.ASCII.GetBytes(title).CopyTo(literal, 0);
            data.AddRange(literal);
        }

        var builder = new SceModuleBuilder("SceNpMatching2");
        int function = builder.ReturnConstant(0);
        builder.Start(0);
        builder.Export("SceNpMatching2", 0x7106F303, 0x0001, (0xB096B7A9, function));
        builder.Payload(0x1000, [.. data]);
        string file = Path.Combine(_harness.Root, "vs0", "sys", "external", "np_matching2.suprx");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllBytes(file, builder.Build());
    }

    /// <summary>np_matching2.suprx 3.74: starting signaling, sceNpMatching2Init compares the process's title ID with
    /// the title literals of the module and sets port 10070 (0x2756) for a listed one, over the 9307 of the option
    /// word; other titles keep 9305 (or 9307), and so does every title without the firmware module; Term puts 9305
    /// back. The list is read from the installed module, never kept by the HLE.</summary>
    [Theory]
    [InlineData(true, "TEST00002", null, 10070)]
    [InlineData(true, "TEST00001", null, 10070)]
    [InlineData(true, "TEST00002", 0x1u, 10070)]
    [InlineData(true, "TEST00003", 0x1u, 9307)]
    [InlineData(true, "TEST00003", null, 9305)]
    [InlineData(true, "PCSB00045", null, 9305)]
    [InlineData(true, "PCSX0004", null, 9305)]
    [InlineData(false, "TEST00002", null, 9305)]
    public void TitlesTheFirmwareModuleListsGetTheirOwnSignalingPortAtInit(bool installed, string title, uint? option, int expected)
    {
        if (installed)
        {
            InstallMatchingModule("TEST00001", "TEST00002");
        }

        _harness.Emu.TitleId = title;
        HleModule matching = ModuleNamed("NpMatching2");
        uint port = _harness.Word(0);
        if (option is { } word)
        {
            Assert.Equal(0, Call(matching, "NID_28CF3F83", _harness.Word(word)));
        }

        Assert.Equal(0, Call(matching, "sceNpMatching2Init", 0x10000u, 0, 0, 0u));
        Assert.Equal(0, Call(matching, "NID_40585786", new Ptr<ushort>(port)));
        Assert.Equal(expected, GuestMemory.Read<ushort>(port));
        Assert.Equal(0, Call(matching, "sceNpMatching2Term"));
        Assert.Equal(0, Call(matching, "NID_40585786", new Ptr<ushort>(port)));
        Assert.Equal(9305, GuestMemory.Read<ushort>(port));
    }

    /// <summary>The scan finds only NUL-terminated title IDs that start a string, in order.</summary>
    [Fact]
    public void OnlyWholeTitleIdStringsAreReadFromAModule()
    {
        byte[] image = Encoding.ASCII.GetBytes("ABCD12345\0xABCD12345\0ABCD123456\0ABC012345\0\0\0WXYZ00001\0\0\0ABCD1234\0EFGH67890");
        Assert.Equal(["ABCD12345", "WXYZ00001"], VitaSharp.Core.Firmware.FirmwareModuleData.ScanTitleIds(image));
    }

    [Fact]
    public void TheThreadCheckedTlsSlotIsOnlyTheCallingThreads()
    {
        HleModule threads = ModuleNamed("ThreadMgr");
        _harness.OnGuest(self =>
        {
            Assert.Equal(self.TlsBase + 0x40, Convert.ToUInt32(Invoke(threads, "NID_35D20E49", 0, 0x10u)));
            Assert.Equal(self.TlsBase + 0x40, Convert.ToUInt32(Invoke(threads, "NID_35D20E49", self.Uid, 0x10u)));
            Assert.Equal(0xFFFFFFFFu, Convert.ToUInt32(Invoke(threads, "NID_35D20E49", self.Uid + 2, 0x10u)));
            Assert.Equal(0u, Convert.ToUInt32(Invoke(threads, "NID_35D20E49", 0, 0x100u)));
            Assert.Equal(self.TlsBase + 0x3FC, Convert.ToUInt32(Invoke(threads, "NID_35D20E49", 0, 0xFFu)));
        });
    }
}
