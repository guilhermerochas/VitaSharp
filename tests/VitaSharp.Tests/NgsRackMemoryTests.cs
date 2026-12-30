using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// The rack memory contract of SceNgs 3.74: sceNgsRackGetRequiredMemorySize reports only the firmware's area in the
/// game's buffer (0x360 + 4 + per voice bookkeeping, parameter blocks, module work buffers, source records and output
/// patches, + 0x1C, rounded up to 256) and sceNgsRackInit stays inside it. Games size fixed pools with it: Geten no Hana
/// (KTGL) keeps its rack pool inside its sound manager object (manager+0x10 .. +0xD400, the NGS system right after) and
/// budgets it as 0x2040 + the sum of the required sizes of five racks; the HLE's own larger answer ran the racks over
/// the objects that follow and the game jumped to a zeroed vtable.
/// </summary>
[Collection("guest")]
public sealed class NgsRackMemoryTests(GuestMemoryFixture fx) : IDisposable
{
    private const int OK = 0;
    private const int INVALID_ARG = unchecked((int)0x804A0002);
    private const int OUT_OF_VOICES = unchecked((int)0x804A0006);
    private const int MEMORY_TOO_SMALL = unchecked((int)0x804A000D);
    private const uint GamePoolCapacity = 0xD400 - 0x10;
    private const uint GamePoolHeader = 0x2040;
    private const uint Canary = 0xA5A5A5A5;

    private readonly HleHarness _h = new(fx, "ngs");
    private Ngs N => _h.Module<Ngs>();

    public void Dispose() => _h.Dispose();

    /// <summary>SceNgsSystemInitParams {maxRacks, maxVoices, granularity, sampleRate, maxModules}.</summary>
    private uint System(uint granularity = 512, uint maxVoices = 69)
    {
        uint parameters = _h.Alloc(32);
        GuestMemory.W32(parameters, 12);
        GuestMemory.W32(parameters + 4, maxVoices);
        GuestMemory.W32(parameters + 8, granularity);
        GuestMemory.W32(parameters + 12, 48000);
        uint memory = _h.Alloc(256);
        uint output = _h.Word(0);
        Assert.Equal(OK, Call(N, "sceNgsSystemInit", memory, 256u, parameters, new Ptr<uint>(output)));
        return GuestMemory.R32(output);
    }

    private uint Description(string definition, int voices, int channels, int maxPatchesPerInput, int patchesPerOutput)
    {
        uint description = _h.Alloc(24);
        GuestMemory.W32(description, (uint)Invoke(N, definition)!);
        GuestMemory.W32(description + 4, (uint)voices);
        GuestMemory.W32(description + 8, (uint)channels);
        GuestMemory.W32(description + 12, (uint)maxPatchesPerInput);
        GuestMemory.W32(description + 16, (uint)patchesPerOutput);
        GuestMemory.W32(description + 20, 0);
        return description;
    }

    private uint RequiredSize(uint system, uint description)
    {
        uint size = _h.Word(0);
        Assert.Equal(OK, Call(N, "sceNgsRackGetRequiredMemorySize", system, description, new Ptr<uint>(size)));
        return GuestMemory.R32(size);
    }

    private int Init(uint system, uint description, uint memory, uint size, out uint rack)
    {
        uint info = _h.Alloc(8);
        GuestMemory.W32(info, memory);
        GuestMemory.W32(info + 4, size);
        uint output = _h.Word(0);
        int result = (int)Call(N, "sceNgsRackInit", system, info, description, new Ptr<uint>(output));
        rack = GuestMemory.R32(output);
        return result;
    }

    /// <summary>The five racks the game budgets (read from its budget code): master buss, reverb buss, 32 simple
    /// voices, 32 simple ATRAC9 voices and 2 stereo simple voices.</summary>
    private uint[] GameRacks()
    {
        return
        [
            Description("sceNgsVoiceDefGetMasterBuss", 1, 2, 0x43, 0),
            Description("sceNgsVoiceDefGetReverbBuss", 1, 2, 0x42, 1),
            Description("sceNgsVoiceDefGetSimpleVoice", 32, 1, 0, 2),
            Description("sceNgsVoiceDefGetSimpleAtrac9Voice", 32, 1, 0, 2),
            Description("sceNgsVoiceDefGetSimpleVoice", 2, 2, 0, 2),
        ];
    }

    /// <summary>Firmware sizes per voice definition: 1 voice / 1 channel / 1 patch per output at granularity 512,
    /// and 4 voices / 2 channels / 2 patches per output at granularity 256.</summary>
    [Theory]
    [InlineData("sceNgsVoiceDefGetMasterBuss", 0x800u, 0x1500u)]
    [InlineData("sceNgsVoiceDefGetCompressorBuss", 0x500u, 0x700u)]
    [InlineData("sceNgsVoiceDefGetCompressorSideChainBuss", 0x500u, 0x700u)]
    [InlineData("sceNgsVoiceDefGetDelayBuss", 0x500u, 0xA00u)]
    [InlineData("sceNgsVoiceDefGetDistortionBuss", 0x400u, 0x600u)]
    [InlineData("sceNgsVoiceDefGetEnvelopeBuss", 0x500u, 0x700u)]
    [InlineData("sceNgsVoiceDefGetEqBuss", 0x500u, 0x900u)]
    [InlineData("sceNgsVoiceDefGetMixerBuss", 0x400u, 0x600u)]
    [InlineData("sceNgsVoiceDefGetPauserBuss", 0x400u, 0x600u)]
    [InlineData("sceNgsVoiceDefGetPitchShiftBuss", 0x400u, 0x600u)]
    [InlineData("sceNgsVoiceDefGetReverbBuss", 0x500u, 0x700u)]
    [InlineData("sceNgsVoiceDefGetSasEmuVoice", 0x500u, 0xB00u)]
    [InlineData("sceNgsVoiceDefGetSimpleVoice", 0x600u, 0x1000u)]
    [InlineData("sceNgsVoiceDefGetAtrac9Voice", 0x800u, 0x1D00u)]
    [InlineData("sceNgsVoiceDefGetSimpleAtrac9Voice", 0x600u, 0x1000u)]
    [InlineData("sceNgsVoiceDefGetScreamVoice", 0x600u, 0xF00u)]
    [InlineData("sceNgsVoiceDefGetScreamAtrac9Voice", 0x600u, 0xF00u)]
    [InlineData("sceNgsVoiceDefGetTemplate1", 0x800u, 0x1C00u)]
    public void RequiredSizeIsTheFirmwareMeasure(string definition, uint oneVoiceMono, uint fourVoicesStereo)
    {
        Assert.Equal(oneVoiceMono, RequiredSize(System(512), Description(definition, 1, 1, 1, 1)));
        Assert.Equal(fourVoicesStereo, RequiredSize(System(256), Description(definition, 4, 2, 1, 2)));
    }

    [Fact]
    public void TheGameRacksTakeTheFirmwareSizes()
    {
        uint system = System();
        uint[] racks = GameRacks();
        uint[] expected = [0xC00, 0x500, 0x4A00, 0x4C00, 0xA00];
        for (int i = 0; i < racks.Length; i++)
        {
            Assert.Equal(expected[i], RequiredSize(system, racks[i]));
        }
    }

    [Fact]
    public void TheGameRackBudgetFitsItsFixedPool()
    {
        uint system = System();
        uint budget = GamePoolHeader;
        foreach (uint description in GameRacks())
        {
            budget += RequiredSize(system, description);
        }
        budget = (budget + 15) & ~15u;
        Assert.True(budget <= GamePoolCapacity, $"rack budget 0x{budget:X} exceeds the pool 0x{GamePoolCapacity:X}");
    }

    [Fact]
    public void RackInitWritesOnlyInsideTheRequiredSize()
    {
        uint system = System();
        foreach (uint description in GameRacks())
        {
            uint size = RequiredSize(system, description);
            uint memory = _h.Alloc(size + 64);
            for (uint i = 0; i < size + 64; i += 4)
            {
                GuestMemory.W32(memory + i, Canary);
            }

            Assert.Equal(OK, Init(system, description, memory, size, out uint rack));
            for (uint i = size; i < size + 64; i += 4)
            {
                Assert.Equal(Canary, GuestMemory.R32(memory + i));
            }

            // the HLE's voice records live outside the game's buffer
            uint handle = _h.Word(0);
            Assert.Equal(OK, Call(N, "sceNgsRackGetVoiceHandle", rack, 0u, new Ptr<uint>(handle)));
            uint voice = GuestMemory.R32(handle);
            Assert.True(voice < memory || voice >= memory + size + 64, $"voice 0x{voice:X8} inside the game's buffer");
        }
    }

    /// <summary>F8: the rack line of the NGS graph in context.txt says where the game's rack memory is, how much of
    /// it the firmware (and so the HLE) uses, and where the HLE keeps its own records.</summary>
    [Fact]
    public void TheCaptureShowsTheRackMemorySpan()
    {
        uint system = System();
        uint description = Description("sceNgsVoiceDefGetSimpleVoice", 2, 2, 0, 2);
        uint size = RequiredSize(system, description);
        uint memory = _h.Alloc(size);
        Assert.Equal(OK, Init(system, description, memory, size, out _));
        List<string> lines = AudioDiagnostics.StreamLines();
        int at = lines.FindIndex(l => l.StartsWith($"NGS system 0x{system:X8}", StringComparison.Ordinal));
        Assert.True(at >= 0, string.Join("\n", lines));
        string rackLine = Assert.Single(lines.Skip(at + 1).TakeWhile(l => l.StartsWith(' ')), l => l.Contains("Simple: 2 voices", StringComparison.Ordinal));
        Assert.Contains($"game memory 0x{memory:X8}+0x{size:X} (firmware size, HLE writes nothing past it), HLE state 0x", rackLine);
        Assert.Equal(OK, Call(N, "sceNgsSystemRelease", system));
    }

    [Fact]
    public void RackInitRefusesLessThanTheFirmwareSize()
    {
        uint system = System();
        uint description = Description("sceNgsVoiceDefGetSimpleVoice", 2, 2, 0, 2);
        uint size = RequiredSize(system, description);
        uint memory = _h.Alloc(size);
        GuestMemory.W32(memory, Canary);
        Assert.Equal(MEMORY_TOO_SMALL, Init(system, description, memory, size - 0x100, out _));
        Assert.Equal(Canary, GuestMemory.R32(memory));
        Assert.Equal(OK, Init(system, description, memory, size, out _));
    }

    [Fact]
    public void RackDescriptionChecksMatchTheFirmware()
    {
        uint system = System(512, 8);
        uint size = _h.Word(0);
        Assert.Equal(INVALID_ARG, Call(N, "sceNgsRackGetRequiredMemorySize", system, Description("sceNgsVoiceDefGetSimpleVoice", 1, 0, 0, 1), new Ptr<uint>(size)));
        Assert.Equal(INVALID_ARG, Call(N, "sceNgsRackGetRequiredMemorySize", system, Description("sceNgsVoiceDefGetSimpleVoice", 1, 3, 0, 1), new Ptr<uint>(size)));
        Assert.Equal(INVALID_ARG, Call(N, "sceNgsRackGetRequiredMemorySize", system, Description("sceNgsVoiceDefGetSimpleVoice", 1, 1, -1, 1), new Ptr<uint>(size)));
        Assert.Equal(INVALID_ARG, Call(N, "sceNgsRackGetRequiredMemorySize", system, Description("sceNgsVoiceDefGetSimpleVoice", 1, 1, 0, 0x81), new Ptr<uint>(size)));
        Assert.Equal(OUT_OF_VOICES, Call(N, "sceNgsRackGetRequiredMemorySize", system, Description("sceNgsVoiceDefGetSimpleVoice", 9, 1, 0, 1), new Ptr<uint>(size)));

        // racks already made count against the system's voices
        uint six = Description("sceNgsVoiceDefGetSimpleVoice", 6, 1, 0, 1);
        uint bytes = RequiredSize(system, six);
        Assert.Equal(OK, Init(system, six, _h.Alloc(bytes), bytes, out _));
        Assert.Equal(OK, Call(N, "sceNgsRackGetRequiredMemorySize", system, Description("sceNgsVoiceDefGetSimpleVoice", 2, 1, 0, 1), new Ptr<uint>(size)));
        Assert.Equal(OUT_OF_VOICES, Call(N, "sceNgsRackGetRequiredMemorySize", system, Description("sceNgsVoiceDefGetSimpleVoice", 3, 1, 0, 1), new Ptr<uint>(size)));
    }
}
