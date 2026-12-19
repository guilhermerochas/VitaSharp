using VitaSharp.Core.Hle;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Memory;
using VitaSharp.Core.SaveState;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// The picture callback of the H.264 decoder and the units given as NAL units, as the Videos application uses them, against
/// SceAvcodec and SceCodecEngineWrapper 3.74: a kernel callback of the picture thread is registered with the events 0x3B02,
/// and each finished picture notifies it with 2. The callbacks are host stubs run on their owner's thread; every step is
/// ordered by the test, never by the host's timing.
/// </summary>
[Collection("guest")]
public sealed class VideodecCallbackTests(GuestMemoryFixture fixture) : IDisposable
{
    private const uint Avc = 0x1001, Mpeg4 = 0x1002, PlayerEvents = 0x3B02, PictureEvent = 2;
    private const int InvalidParam = unchecked((int)0x80620002), PlacesTaken = unchecked((int)0x80620008);
    private const int Width = VideoDecoderTests.W, Height = VideoDecoderTests.H;
    private const uint PackedYuv = 0x20, PictureBytes = 0x64, Common = 0xC0;

    private readonly HleHarness _harness = new(fixture, "videodeccb");

    private Videodec Module => _harness.Module<Videodec>();

    private ThreadMgr Threads => _harness.Module<ThreadMgr>();

    public void Dispose() => _harness.Dispose();

    /// <summary>Feeds the stream and ends it as the player does (an empty array): one notification per picture, with the
    /// firmware's arguments, and the pictures wait for the get calls. Unregistered, nothing is notified any more.</summary>
    [FFmpegFact]
    public void EachPictureNotifiesTheCallbackUntilItIsUnregistered()
    {
        var runs = new List<(uint Notifier, uint Count, uint Argument, uint Common)>();
        uint stub = Stub("videodeccb:picture", context =>
        {
            runs.Add((context.Gpr(0), context.Gpr(1), context.Gpr(2), context.Gpr(3)));
            return 0;
        });
        _harness.OnGuest(_ =>
        {
            uint control = CreateDecoder();
            int callback = Call(Threads, "sceKernelCreateCallback", "pictures", 0u, stub, Common);
            Assert.Equal(0, Call(Module, "sceAvcdecRegisterCallbackInternal", control, (uint)callback, PlayerEvents));
            FeedAndStop(control, pictures: 3);
            Assert.Equal(1, Call(Threads, "sceKernelCheckCallback"));
            Assert.Equal([(0xFFFFFFFFu, 3u, PictureEvent, Common)], runs);
            Assert.Equal([0u, 3000u, 6000u], TakePictures(control));

            Assert.Equal(0, Call(Module, "sceAvcdecUnregisterCallbackInternal", control));
            FeedAndStop(control, pictures: 3);
            Assert.Equal(0, Call(Threads, "sceKernelCheckCallback"));
            Assert.Single(runs);
            Assert.Equal([0u, 3000u, 6000u], TakePictures(control));
        });
    }

    /// <summary>The picture thread asleep in a CB wait: a unit fed by another thread wakes it, and the callback runs on
    /// it.</summary>
    [FFmpegFact]
    public void ThePictureThreadWakesInItsCallbackWait()
    {
        int runs = 0, callbackThread = 0, flag = 0, callback = 0;
        uint stub = Stub("videodeccb:wake", _ =>
        {
            callbackThread = GuestThread.Current!.Uid;
            Volatile.Write(ref runs, runs + 1);
            return 0;
        });
        uint control = CreateDecoder();
        _harness.OnGuest(_ => flag = Call(Threads, "sceKernelCreateEventFlag", "picture-thread", 0u, 0u, 0u));
        GuestRun pictureThread = _harness.Start(self =>
        {
            callback = Call(Threads, "sceKernelCreateCallback", "pictures", 0u, stub, Common);
            Assert.Equal(0, Call(Module, "sceAvcdecRegisterCallbackInternal", control, (uint)callback, PlayerEvents));
            uint options = _harness.Alloc(8);
            Assert.Equal(0, (int)self.DispatchForTest("_sceKernelWaitEventFlagCB", (uint)flag, 1u, 1u, options));
        }, "picture-thread");
        Until(() => pictureThread.Failure != null || _harness.Emu.Kernel.Objects.Get<EventFlag>(flag)!.Waiters == 1, "the picture thread's wait");
        Assert.Null(pictureThread.Failure);
        _harness.OnGuest(_ => FeedAndStop(control, pictures: 1), "feeder");
        Until(() => Volatile.Read(ref runs) > 0, "the callback");
        Assert.Equal(pictureThread.Thread.Uid, callbackThread);
        _harness.OnGuest(_ => Assert.Equal(0, Call(Threads, "sceKernelSetEventFlag", flag, 1u)));
        _harness.Join(pictureThread);
    }

    /// <summary>Units fed on one thread while another takes the pictures: none lost, none twice, in order.</summary>
    [FFmpegFact]
    public void OneThreadFeedsWhileAnotherTakes()
    {
        const int Pictures = 40;
        uint stub = Stub("videodeccb:pair", static _ => 0);
        uint control = CreateDecoder();
        bool fed = false;
        GuestRun feeder = _harness.Start(_ =>
        {
            int callback = Call(Threads, "sceKernelCreateCallback", "pictures", 0u, stub, Common);
            Assert.Equal(0, Call(Module, "sceAvcdecRegisterCallbackInternal", control, (uint)callback, PlayerEvents));
            FeedAndStop(control, Pictures);
            Volatile.Write(ref fed, true);
        }, "feeder");
        var stamps = new List<uint>();
        GuestRun taker = _harness.Start(_ =>
        {
            bool last;
            do
            {
                last = Volatile.Read(ref fed) || feeder.Failure != null;
                stamps.AddRange(TakePictures(control));
            }
            while (!last);
        }, "taker");
        _harness.Join(feeder);
        _harness.Join(taker);
        Assert.Equal(Enumerable.Range(0, Pictures).Select(static index => (uint)index * 3000), stamps);
    }

    [Fact]
    public void RegisteringFollowsTheModulesChecks()
    {
        uint stub = Stub("videodeccb:checks", static _ => 0);
        _harness.OnGuest(_ =>
        {
            uint control = CreateDecoder();
            uint callback = (uint)Call(Threads, "sceKernelCreateCallback", "one", 0u, stub, 0u);
            uint other = (uint)Call(Threads, "sceKernelCreateCallback", "two", 0u, stub, 0u);
            uint flag = (uint)Call(Threads, "sceKernelCreateEventFlag", "not-a-callback", 0u, 0u, 0u);
            Assert.Equal(InvalidParam, Call(Module, "sceAvcdecRegisterCallbackInternal", control, callback, 0x3B07u));
            Assert.Equal(InvalidParam, Call(Module, "sceAvcdecRegisterCallbackInternal", control, callback, 0x400u));
            Assert.Equal(InvalidParam, Call(Module, "sceAvcdecRegisterCallbackInternal", control, flag, PlayerEvents));
            Assert.Equal(SceError.INVALID_UID, Call(Module, "sceAvcdecRegisterCallbackInternal", control, 0x7FFFFFF1u, PlayerEvents));

            // six places, then none; the one named is taken out alone, and none found is no error
            for (int place = 0; place < 6; place++)
            {
                Assert.Equal(0, Call(Module, "sceAvcdecRegisterCallbackInternal", control, place == 2 ? other : callback, 0x3B06u));
            }

            Assert.Equal(PlacesTaken, Call(Module, "sceAvcdecRegisterCallbackInternal", control, callback, PlayerEvents));
            Assert.Equal(0, Call(Module, "sceAvcdecUnregisterCallbackWithCbidInternal", control, other));
            Assert.Equal(0, Call(Module, "sceAvcdecUnregisterCallbackWithCbidInternal", control, other));
            Assert.Equal(0, Call(Module, "sceAvcdecRegisterCallbackInternal", control, callback, PlayerEvents));
            Assert.Equal(PlacesTaken, Call(Module, "sceAvcdecRegisterCallbackInternal", control, callback, PlayerEvents));
            Assert.Equal(InvalidParam, Call(Module, "sceAvcdecUnregisterCallbackWithCbidInternal", control, flag));
            Assert.Equal(0, Call(Module, "sceAvcdecUnregisterCallbackInternal", control));
            Assert.Equal(0, Call(Module, "sceAvcdecUnregisterCallbackInternal", control));
            Assert.Contains(Lines(), line => line.Contains("no callback registered", StringComparison.Ordinal));
        });
    }

    /// <summary>The callbacks belong to H.264 decoders: an MPEG-4 one is refused.</summary>
    [Fact]
    public void AnMpeg4DecoderTakesNoCallback()
    {
        uint stub = Stub("videodeccb:mpeg4", static _ => 0);
        _harness.OnGuest(_ =>
        {
            uint control = _harness.Alloc(12);
            Assert.Equal(0, Call(Module, "sceM4vdecCreateDecoderInternal", Mpeg4, control, Query(0x38000)));
            uint callback = (uint)Call(Threads, "sceKernelCreateCallback", "one", 0u, stub, 0u);
            Assert.Equal(InvalidParam, Call(Module, "sceAvcdecRegisterCallbackInternal", control, callback, PlayerEvents));
        });
    }

    /// <summary>A save state keeps the registration, and the F8 capture shows it; deleting the decoder drops it.</summary>
    [FFmpegFact]
    public void TheRegistrationSurvivesASaveStateAndShowsInTheCapture()
    {
        int runs = 0;
        uint stub = Stub("videodeccb:state", _ =>
        {
            runs++;
            return 0;
        });
        _harness.OnGuest(_ =>
        {
            uint control = CreateDecoder();
            uint callback = (uint)Call(Threads, "sceKernelCreateCallback", "pictures", 0u, stub, 0u);
            Assert.Contains(Lines(), line => line.Contains("H.264", StringComparison.Ordinal) && line.Contains("no callback registered", StringComparison.Ordinal));
            Assert.Equal(0, Call(Module, "sceAvcdecRegisterCallbackInternal", control, callback, PlayerEvents));
            var writer = new SnapshotWriter();
            ((ISnapshotState)Module).SaveState(writer);
            Assert.Equal(0, Call(Module, "sceAvcdecUnregisterCallbackInternal", control));
            ((ISnapshotState)Module).LoadState(new SnapshotReader(writer.Data.ToArray()));
            Assert.Contains(Lines(), line => line.Contains("callback registered (events 0x3B02)", StringComparison.Ordinal));
            FeedAndStop(control, pictures: 2);
            Assert.Equal(1, Call(Threads, "sceKernelCheckCallback"));
            Assert.Equal(1, runs);

            Assert.Equal(0, Call(Module, "sceAvcdecDeleteDecoder", control));
            CreateDecoder();
            Assert.Contains(Lines(), line => line.Contains(" open", StringComparison.Ordinal) && line.Contains("no callback registered", StringComparison.Ordinal));
        });
    }

    /// <summary>SceAvcdecNalAu as the player fills it: the parameter sets apart, the unit's NAL units behind lengths of the
    /// movie file's size.</summary>
    [FFmpegTheory]
    [InlineData(2)]
    [InlineData(4)]
    public void NalUnitsComeWithTheParameterSetsApart(int lengthBytes)
    {
        uint control = CreateDecoder();
        List<(byte[] Au, byte[] Y, byte[] U, byte[] V)> stream = VideoDecoderTests.Stream(3);
        byte[][] first = NalUnits(stream[0].Au);
        byte[] sequence = first.Single(static nal => (nal[0] & 0x1F) == 7), picture = first.Single(static nal => (nal[0] & 0x1F) == 8);
        for (int index = 0; index < stream.Count; index++)
        {
            byte[][] slices = NalUnits(stream[index].Au).Where(static nal => (nal[0] & 0x1F) is not (7 or 8)).ToArray();
            uint unit = NalUnit(index, sequence, picture, WithLengths(slices, lengthBytes), (uint)lengthBytes);
            Assert.Equal(0, Call(Module, "sceAvcdecDecodeAuNalAuInternal", control, unit, _harness.Word(4000)));
        }

        Assert.Equal(0, Call(Module, "sceAvcdecDecodeStopWithWorkPicture", control, EmptyArray(), 0u));
        Assert.Equal([0u, 3000u, 6000u], TakePictures(control, stream.Select(static unit => unit.Y).ToArray()));
        Assert.Equal(InvalidParam, Call(Module, "sceAvcdecDecodeAuNalAuInternal", control, NalUnit(3, sequence, picture, [0, 0, 0], 3), _harness.Word(4000)));
    }

    private string[] Lines() => Videodec.CaptureLines(_harness.Emu.Vita).ToArray();

    private uint Stub(string name, Func<HleContext, uint> body)
    {
        uint stub = _harness.Alloc(16);
        VitaSharp.Core.Loader.Linker.WriteHleStub(stub, _harness.Emu.Hle.RegisterHostFunction(name, context => context.Return(body(context))), 0);
        _harness.Emu.Code.Invalidate(stub, 16);
        return stub;
    }

    private uint Query(uint third)
    {
        uint query = _harness.Alloc(12);
        GuestMemory.W32(query, Width);
        GuestMemory.W32(query + 4, Height);
        GuestMemory.W32(query + 8, third);
        return query;
    }

    private uint CreateDecoder()
    {
        uint control = _harness.Alloc(12);
        Assert.Equal(0, Call(Module, "sceAvcdecCreateDecoder", Avc, control, Query(4)));
        return control;
    }

    private uint EmptyArray() => _harness.Alloc(12);

    private uint Data(byte[] bytes)
    {
        uint data = _harness.Alloc((uint)bytes.Length);
        bytes.CopyTo(GuestMemory.Span(data, bytes.Length));
        return data;
    }

    private void FeedAndStop(uint control, int pictures)
    {
        List<(byte[] Au, byte[] Y, byte[] U, byte[] V)> stream = VideoDecoderTests.Stream(pictures);
        for (int index = 0; index < pictures; index++)
        {
            uint unit = _harness.Alloc(0x18);
            GuestMemory.W32(unit + 4, (uint)index * 3000);
            GuestMemory.W32(unit + 16, Data(stream[index].Au));
            GuestMemory.W32(unit + 20, (uint)stream[index].Au.Length);
            Assert.Equal(0, Call(Module, "sceAvcdecDecodeAuInternal", control, unit, _harness.Word(4000)));
        }

        Assert.Equal(0, Call(Module, "sceAvcdecDecodeStopWithWorkPicture", control, EmptyArray(), 0u));
    }

    /// <summary>Takes pictures until a call has none; their stamps.</summary>
    private List<uint> TakePictures(uint control, byte[][]? lumas = null)
    {
        uint pixels = _harness.Alloc(Width * Height * 3 / 2), picture = _harness.Alloc(PictureBytes), list = _harness.Word(picture), array = _harness.Alloc(12);
        GuestMemory.W32(picture, PictureBytes);
        GuestMemory.W32(picture + 4, PackedYuv);
        GuestMemory.W32(picture + 8, Width);
        GuestMemory.W32(picture + 12, Width);
        GuestMemory.W32(picture + 16, Height);
        GuestMemory.W32(picture + 4 + 0x38, pixels);
        GuestMemory.W32(array + 4, 1);
        GuestMemory.W32(array + 8, list);
        var stamps = new List<uint>();
        while (true)
        {
            Assert.Equal(0, Call(Module, "sceAvcdecDecodeGetPictureWithWorkPictureInternal", control, array, 0u, _harness.Word(4000)));
            if (GuestMemory.R32(array) == 0)
            {
                return stamps;
            }

            uint stamp = GuestMemory.R32(picture + 0x60);
            stamps.Add(stamp);
            if (lumas != null)
            {
                Assert.Equal(lumas[stamp / 3000], GuestMemory.ReadSpan(pixels, Width * Height).ToArray());
            }
        }
    }

    private uint NalUnit(int index, byte[] sequence, byte[] picture, byte[] unit, uint lengthBytes)
    {
        uint block = _harness.Alloc(0x30);
        GuestMemory.W32(block + 4, (uint)index * 3000);
        GuestMemory.W32(block + 0x10, Data(sequence));
        GuestMemory.W32(block + 0x14, (uint)sequence.Length);
        GuestMemory.W32(block + 0x18, Data(picture));
        GuestMemory.W32(block + 0x1C, (uint)picture.Length);
        GuestMemory.W32(block + 0x20, Data(unit));
        GuestMemory.W32(block + 0x24, (uint)unit.Length);
        GuestMemory.W32(block + 0x28, lengthBytes);
        GuestMemory.W32(block + 0x2C, 3);
        return block;
    }

    private static byte[] WithLengths(byte[][] nals, int lengthBytes)
    {
        var data = new List<byte>();
        foreach (byte[] nal in nals)
        {
            for (int index = lengthBytes - 1; index >= 0; index--)
            {
                data.Add((byte)(nal.Length >> (index * 8)));
            }

            data.AddRange(nal);
        }

        return data.ToArray();
    }

    /// <summary>The NAL units of an Annex B unit, without their start codes.</summary>
    private static byte[][] NalUnits(byte[] annexB)
    {
        var starts = new List<int>();
        for (int index = 0; index + 3 < annexB.Length; index++)
        {
            if (annexB[index] == 0 && annexB[index + 1] == 0 && annexB[index + 2] == 1)
            {
                starts.Add(index + 3);
            }
        }

        var nals = new List<byte[]>();
        for (int index = 0; index < starts.Count; index++)
        {
            int end = index + 1 < starts.Count ? starts[index + 1] - 3 : annexB.Length;
            while (index + 1 < starts.Count && annexB[end - 1] == 0)
            {
                end--; // the next start code's leading zero
            }

            nals.Add(annexB[starts[index]..end]);
        }

        return nals.ToArray();
    }
}
