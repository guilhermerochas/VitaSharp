using VitaSharp.Core.Capture;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Memory;
using Xunit;

namespace VitaSharp.Tests;

/// <summary>SceNearUtil and SceNearDialogUtil on a console without a Near server (FW 3.74's results).</summary>
[Collection("guest")]
public sealed class NearHleTests : IDisposable
{
    private const string CommId = "NPWR01234_00";
    private readonly HleHarness _harness;
    private readonly NearUtil _near;
    private readonly uint _commId, _memory;

    public NearHleTests(GuestMemoryFixture fixture)
    {
        _harness = new HleHarness(fixture, "near");
        _near = _harness.Module<NearUtil>();
        _commId = _harness.Str(CommId);
        _memory = _harness.Alloc(8);
        GuestMemory.W32(_memory, 0x81000000);
        GuestMemory.W32(_memory + 4, 0x40000);
    }

    public void Dispose() => _harness.Dispose();

    private int Call(string name, params object?[] args) => HleHarness.Call(_near, name, args);

    private int Initialize(string prefix = "sceNear", uint version = 1) => Call(prefix + "Initialize", _commId, _memory, version);

    [Theory]
    [InlineData("sceNear")]
    [InlineData("sceNearUtility")]
    public void ATitleInitializesWithoutAShellAndFindsNobody(string prefix)
    {
        Assert.Equal(0, Initialize(prefix));
        uint count = _harness.Word(0), list = _harness.Word(_harness.Alloc(0x100));
        Assert.Equal(0, Call(prefix + "GetNeighbors", count, 0u));
        GuestMemory.W32(count, 5);
        Assert.Equal(0, Call(prefix + "GetNeighbors", count, list));
        Assert.Equal(0u, GuestMemory.R32(count));
        Assert.Equal(0, Call(prefix + "GetDiscoveredGifts", count, 0u));
        Assert.Equal(NearUtil.ERR_NO_NEIGHBOR, Call(prefix + "GetLastNeighborFoundDateTime", count));
        Assert.Equal(NearUtil.ERR_NO_DISCOVERED_GIFT, Call(prefix + "OpenReceivedGiftData", 1u));
        uint status = _harness.Alloc(0x24);
        GuestMemory.Fill(status, 0xFF, 0x24);
        Assert.Equal(0, Call(prefix + "GetMyStatus", status));
        Assert.Equal(0u, GuestMemory.R32(status + 0x1C));
        Assert.Equal(0xFFFFFFFF, GuestMemory.R32(status + 0x20));
        Assert.Equal(0, Call(prefix + "Finalize", _commId));
    }

    [Fact]
    public void InitializeTwiceIsRefusedAndTheFirstOneStays()
    {
        Assert.Equal(0, Initialize());
        Assert.Equal(NearUtil.ERR_ALREADY_INITIALIZED, Initialize());
        Assert.Equal(0, Call("sceNearRefresh", _commId));
        Assert.Equal(0, Call("sceNearFinalize", _commId));
        Assert.Equal(0, Initialize());
    }

    [Fact]
    public void CallsWithoutInitializeAndWithAnotherIdAreRefused()
    {
        uint word = _harness.Word(0);
        Assert.Equal(NearUtil.ERR_NOT_INITIALIZED, Call("sceNearFinalize", _commId));
        Assert.Equal(NearUtil.ERR_NOT_INITIALIZED, Call("sceNearGetNeighbors", word, 0u));
        Assert.Equal(NearUtil.ERR_NOT_INITIALIZED, Call("sceNearGetNewNeighbors", 0u, 0u, 0u));
        Assert.Equal(NearUtil.ERR_NOT_INITIALIZED, Call("sceNearDeleteGift", 1u));
        Assert.Equal(0, Call("sceNearLaunchNearAppForUpdate"));
        Assert.Equal(0, Initialize());
        Assert.Equal(NearUtil.ERR_INVALID_COMM_ID, Call("sceNearFinalize", _harness.Str("NPWR01234_01")));
        Assert.Equal(NearUtil.ERR_INVALID_ARG, Call("sceNearFinalize", 0u));
        Assert.Equal(0, Call("sceNearFinalize", _commId));
        Assert.Equal(NearUtil.ERR_NOT_INITIALIZED, Call("sceNearFinalize", _commId));
    }

    /// <summary>SceNpCommunicationId is nine characters, a terminator, the number and a spare byte; the text form goes
    /// through the same conversion.</summary>
    [Theory]
    [InlineData("4E505752303132333400000000000000", 0)] // NPWR01234, number 0
    [InlineData("4E505752303132333400630000000000", 0)] // number 99
    [InlineData("4E5057523031323334FF01FF00000000", 0)] // the terminator and the spare byte are not looked at
    [InlineData("4E50575230313233345F303000000000", 0)] // the text NPWR01234_00
    [InlineData("4E505752303132333400640000000000", NearUtil.ERR_INVALID_COMM_ID)] // number 100
    [InlineData("6E505752303132333400000000000000", NearUtil.ERR_INVALID_COMM_ID)] // a lower case letter
    [InlineData("4E505752303132330000000000000000", NearUtil.ERR_INVALID_COMM_ID)] // a digit short
    [InlineData("4E505752303132334100000000000000", NearUtil.ERR_INVALID_COMM_ID)] // a letter among the digits
    [InlineData("00000000000000000000000000000000", NearUtil.ERR_INVALID_COMM_ID)]
    public void TheCommunicationIdIsTheNpStructure(string bytes, int expected)
    {
        uint id = _harness.Alloc(16);
        Convert.FromHexString(bytes).CopyTo(GuestMemory.Span(id, 16));
        Assert.Equal(expected, Call("sceNearInitialize", id, _memory, 0u));
        Assert.Equal(expected == 0 ? 0 : NearUtil.ERR_NOT_INITIALIZED, Call("sceNearFinalize", id));
    }

    /// <summary>A failed check must not leave the library initialized.</summary>
    [Fact]
    public void InitializeChecksItsArguments()
    {
        Assert.Equal(NearUtil.ERR_INVALID_ARG, Call("sceNearInitialize", 0u, _memory, 0u));
        GuestMemory.W32(_memory + 4, 0x3FFFF);
        Assert.Equal(NearUtil.ERR_NO_MEMORY, Initialize());
        GuestMemory.W32(_memory + 4, 0x40000);
        Assert.Equal(NearUtil.ERR_INVALID_COMM_ID, Call("sceNearInitialize", _harness.Str("npwr01234_00"), _memory, 0u));
        Assert.Equal(0, Initialize());
    }

    [Fact]
    public void TheGiftATitleLeavesIsKeptUntilItDeletesIt()
    {
        uint text = _harness.Alloc(0x1A0), image = _harness.Alloc(4), data = _harness.Alloc(3), condition = _harness.Alloc(0x2C);
        GuestMemory.W32(text, 5);
        GuestMemory.WriteCString(text + 4, "name");
        GuestMemory.W32(text + 0x8C, 5);
        GuestMemory.WriteCString(text + 0x90, "what");
        GuestMemory.W32(image, 0x04030201);
        GuestMemory.Write<byte>(data + 2, 9);
        GuestMemory.Write<byte>(condition + 0x28, 100);
        Assert.Equal(0, Initialize(version: 2));
        uint id = _harness.Word(7);
        Assert.Equal(0, Call("sceNearGetGift", id, 0u, 0u, 0u, 0u, 0u, 0u, 0u));
        Assert.Equal(NearUtil.ERR_INVALID_DURATION, Call("sceNearSetGift", 7u, text, 4u, image, 3u, data, 0x80000000u, condition));
        Assert.Equal(NearUtil.ERR_IMAGE_TOO_LARGE, Call("sceNearSetGift", 7u, text, 0x2001u, image, 3u, data, 60u, condition));
        GuestMemory.W32(condition + 0x14, 0x000D07DC); // the end time: year 2012, month 13
        Assert.Equal(NearUtil.ERR_INVALID_CONDITION, Call("sceNearSetGift", 7u, text, 4u, image, 3u, data, 60u, condition));
        GuestMemory.W32(condition + 0x14, 0x000C07DC);
        GuestMemory.W32(condition + 0x18, 1);
        Assert.Equal(0, Call("sceNearSetGift", 7u, text, 4u, image, 3u, data, 60u, condition));
        Assert.Equal(0, Call("sceNearFinalize", _commId));

        // an older version of the title does not see it; the one that left it does
        Assert.Equal(0, Initialize(version: 1));
        Assert.Equal(0, Call("sceNearGetGift", id, 0u, 0u, 0u, 0u, 0u, 0u, 0u));
        Assert.Equal(0, Call("sceNearFinalize", _commId));
        Assert.Equal(0, Initialize(version: 2));
        uint imageSize = _harness.Word(0), dataSize = _harness.Word(2), readText = _harness.Alloc(0x1A0);
        uint readImage = _harness.Alloc(4), readData = _harness.Alloc(4), duration = _harness.Word(0);
        Assert.Equal(1, Call("sceNearGetGift", id, 0u, imageSize, 0u, 0u, 0u, 0u, 0u));
        Assert.Equal(4u, GuestMemory.R32(imageSize));
        Assert.Equal(NearUtil.ERR_DATA_BUFFER_SMALL, Call("sceNearGetGift", id, 0u, 0u, 0u, dataSize, readData, 0u, 0u));
        GuestMemory.W32(dataSize, 4);
        Assert.Equal(1, Call("sceNearGetGift", id, readText, imageSize, readImage, dataSize, readData, duration, condition));
        Assert.Equal((7u, 0x04030201u, 3u, 60u), (GuestMemory.R32(id), GuestMemory.R32(readImage), GuestMemory.R32(dataSize), GuestMemory.R32(duration)));
        Assert.Equal((byte)9, GuestMemory.Read<byte>(readData + 2));
        Assert.Equal("what", GuestMemory.ReadCString(readText + 0x90));

        Assert.Equal(NearUtil.ERR_NO_SUCH_GIFT, Call("sceNearDeleteGift", 8u));
        Assert.Equal(0, Call("sceNearDeleteGift", 7u));
        Assert.Equal(0, Call("sceNearRefresh", _commId));
        Assert.Equal(0, Call("sceNearGetGift", id, 0u, 0u, 0u, 0u, 0u, 0u, 0u));
    }

    [Fact]
    public void TheCaptureSaysWhatTheProgramAskedAndTheCodeItGot()
    {
        Assert.DoesNotContain("near: ", CaptureContext.Describe(_harness.Emu, "stop"));
        Initialize();
        Call("sceNearFinalize", 0u);
        string capture = CaptureContext.Describe(_harness.Emu, "stop");
        Assert.Contains("near: answered by the HLE", capture);
        Assert.Contains("sceNearInitialize -> 0x00000000; last call sceNearFinalize -> 0x80104901; 2 calls", capture);
    }
}
