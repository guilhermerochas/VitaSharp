using System.Reflection;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Host;
using VitaSharp.Core.Memory;

namespace VitaSharp.Tests;

/// <summary>SceCamera HLE calls against guest memory with a fake host camera (struct layouts, state machine, Read).</summary>
[Collection("guest")]
public sealed class CameraHleTests(GuestMemoryFixture fixture)
{
    private sealed class FakeSource : ICameraSource
    {
        public readonly List<(CameraFacing, int, int, int)> Opens = new();
        public FakeStream? Last;
        public IReadOnlyList<string> DeviceNames => ["fake"];
        public ICameraStream? Open(CameraFacing facing, int width, int height, int fps)
        {
            Opens.Add((facing, width, height, fps));
            Last = new FakeStream();
            byte[] img = new byte[64 * 48 * 4];
            for (int i = 0; i < img.Length; i += 4)
            {
                img[i] = 200;
                img[i + 1] = 100;
                img[i + 2] = 50;
                img[i + 3] = 255;
            }
            Last.Frames.Publish(img, 64, 48);
            return Last;
        }
        public void Dispose()
        {
        }
    }

    private sealed class FakeStream : ICameraStream
    {
        public CameraFrameBuffer Frames { get; } = new();
        public bool Disposed;
        public void Dispose() => Disposed = true;
    }

    private const int PARAM = unchecked((int)0x802E0000), NOT_OPEN = unchecked((int)0x802E0004), NOT_START = unchecked((int)0x802E0006),
        ALREADY_OPEN = unchecked((int)0x802E0003), FORMAT_UNKNOWN = unchecked((int)0x802E0007), RES_UNKNOWN = unchecked((int)0x802E0008),
        BAD_FPS = unchecked((int)0x802E0009), ATTR_UNKNOWN = unchecked((int)0x802E000C), OTHER_STARTED = unchecked((int)0x802E0012);

    private static int Call(Camera cam, string name, params object[] args) =>
        (int)typeof(Camera).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(cam, args)!;

    private void WriteInfo(uint info, ushort format, ushort res, ushort fps, uint buf, uint bufSize)
    {
        GuestMemory.Fill(info, 0, 0x30);
        GuestMemory.W32(info + 0x00, 0x30);
        GuestMemory.Write<ushort>(info + 0x06, format);
        GuestMemory.Write<ushort>(info + 0x08, res);
        GuestMemory.Write<ushort>(info + 0x0A, fps);
        GuestMemory.W32(info + 0x14, bufSize);
        GuestMemory.W32(info + 0x20, buf);
    }

    /// <summary>The camera's frames follow the guest clock, so a host that stops running the test thread between two
    /// reads (a loaded machine, a long collection) must not bring a frame the test did not ask for.</summary>
    [Fact]
    public void OpenStartReadStopClose()
    {
        OpenStartReadStopCloseCore(() => { });
    }

    /// <summary>The same walk with the host stopped for longer than a frame period (3.75 fps: 266 ms) between the
    /// waiting read and the no-wait one: the no-wait read still finds the same frame (ALREADY_READ).</summary>
    [Fact]
    public void OpenStartReadStopCloseAfterAHostStall()
    {
        OpenStartReadStopCloseCore(() => Thread.Sleep(HostStallMs));
    }

    /// <summary>Longer than one frame period at 3.75 fps (266.7 ms).</summary>
    private const int HostStallMs = 320;

    private void OpenStartReadStopCloseCore(Action hostStall)
    {
        GuestMemory mem = fixture.Memory;
        uint info = mem.Alloc(0x1000, "caminfo");
        uint read = mem.Alloc(0x1000, "camread");
        const int Width = 320, Height = 240, Size = Width * Height * 4;
        uint buf = mem.Alloc(Size + 0x1000, "cambuf");
        var src = new FakeSource();
        var cam = new Camera { HostOverride = new HostServices { Camera = src } };
        // the camera's frames follow the guest clock; the test moves it, so no host delay between two reads (a loaded
        // CI host, a collection) brings a new frame the test did not ask for (1 in 50 under load: the no-wait read
        // right after the waiting one got frame 2, ACTIVE)
        using var clock = ControlledGuestClock.Stop();
        const long FramePeriodUs = 266_667; // 3.75 fps, rounded up: one whole frame period and less than two
        try
        {
            GuestMemory.Fill(info, 0xEE, 0x40);
            WriteInfo(info, 5 /* ABGR */, 2 /* 320x240 */, 3 /* 3.75 fps */, buf, Size);
            Assert.Equal(PARAM, Call(cam, "sceCameraOpen", 2, info));
            Assert.Equal(PARAM, Call(cam, "sceCameraOpen", 0, 0u));
            GuestMemory.Write<ushort>(info + 6, 7);
            Assert.Equal(FORMAT_UNKNOWN, Call(cam, "sceCameraOpen", 0, info));
            GuestMemory.Write<ushort>(info + 6, 5);
            GuestMemory.Write<ushort>(info + 8, 7);
            Assert.Equal(RES_UNKNOWN, Call(cam, "sceCameraOpen", 0, info));
            GuestMemory.Write<ushort>(info + 8, 2);
            GuestMemory.Write<ushort>(info + 0xA, 25);
            Assert.Equal(BAD_FPS, Call(cam, "sceCameraOpen", 0, info));
            GuestMemory.Write<ushort>(info + 0xA, 3);

            Assert.Equal(0, Call(cam, "sceCameraOpen", 0, info));
            Assert.Equal((ushort)Width, GuestMemory.Read<ushort>(info + 0x0C));
            Assert.Equal((ushort)Height, GuestMemory.Read<ushort>(info + 0x0E));
            Assert.Equal(0xEEu, (uint)GuestMemory.Read<byte>(info + 0x30)); // nothing written past SceCameraInfo
            Assert.Equal(ALREADY_OPEN, Call(cam, "sceCameraOpen", 0, info));

            Assert.Equal(NOT_START, Call(cam, "sceCameraSetBrightness", 0, 200));
            Assert.Equal(NOT_START, Call(cam, "sceCameraIsActive", 0));
            Assert.Equal(0, Call(cam, "sceCameraStart", 0));
            Assert.Equal((CameraFacing.Front, Width, Height, 4), Assert.Single(src.Opens));
            Assert.Equal(1, Call(cam, "sceCameraIsActive", 0));
            Assert.Equal(NOT_OPEN, Call(cam, "sceCameraIsActive", 1));

            uint val = read + 0x100;
            Assert.Equal(0, Call(cam, "sceCameraGetBrightness", 0, val));
            Assert.Equal(128u, GuestMemory.R32(val));
            Assert.Equal(0, Call(cam, "sceCameraSetBrightness", 0, 200));
            Assert.Equal(0, Call(cam, "sceCameraGetBrightness", 0, val));
            Assert.Equal(200u, GuestMemory.R32(val));
            Assert.Equal(ATTR_UNKNOWN, Call(cam, "sceCameraGetGain", 0, val));

            // the other sensor cannot start while this one runs
            Assert.Equal(0, Call(cam, "sceCameraOpen", 1, info));
            Assert.Equal(OTHER_STARTED, Call(cam, "sceCameraStart", 1));
            Assert.Equal(0, Call(cam, "sceCameraClose", 1));

            // Read, waiting for the next frame
            GuestMemory.Fill(read, 0xEE, 0x50);
            GuestMemory.Fill(buf, 0, (uint)Size + 16);
            GuestMemory.Fill(buf + Size, 0xCC, 16);
            GuestMemory.W32(read + 0x00, 0x48);
            GuestMemory.W32(read + 0x04, 0); // WAIT_NEXTFRAME_ON
            clock.Advance(FramePeriodUs); // the first frame since the start is there
            Assert.Equal(0, Call(cam, "sceCameraRead", 0, read));
            uint status = GuestMemory.R32(read + 0x0C);
            ulong frame = GuestMemory.Read<ulong>(read + 0x10);
            ulong timestamp = GuestMemory.Read<ulong>(read + 0x18);
            byte pastStruct = GuestMemory.Read<byte>(read + 0x48);
            byte[] px = GuestMemory.ReadSpan(buf, Size).ToArray();
            byte pastBuffer = GuestMemory.Read<byte>(buf + Size);

            // no-wait read with the guest clock where it was: same frame, ALREADY_READ
            hostStall();
            GuestMemory.W32(read + 0x04, 1);
            Assert.Equal(0, Call(cam, "sceCameraRead", 0, read));
            uint noWaitStatus = GuestMemory.R32(read + 0x0C);
            ulong noWaitFrame = GuestMemory.Read<ulong>(read + 0x10);

            Assert.Equal(0u, status); // status ACTIVE
            Assert.True(frame >= 1);
            Assert.True(timestamp > 0);
            Assert.Equal(0xEE, pastStruct); // nothing written past SceCameraRead
            for (int i = 0; i < Size; i += 4)
            {
                Assert.Equal(200, px[i]);
                Assert.Equal(100, px[i + 1]);
                Assert.Equal(50, px[i + 2]);
                Assert.Equal(255, px[i + 3]);
            }
            Assert.Equal(0xCC, pastBuffer); // buffer end respected
            Assert.Equal(1u, noWaitStatus);
            Assert.Equal(frame, noWaitFrame);

            // no-wait read once the guest clock moved a frame period: the next frame, ACTIVE, with its pixels
            clock.Advance(FramePeriodUs);
            GuestMemory.Fill(buf, 0, (uint)Size);
            Assert.Equal(0, Call(cam, "sceCameraRead", 0, read));
            Assert.Equal(0u, GuestMemory.R32(read + 0x0C));
            Assert.Equal(frame + 1, GuestMemory.Read<ulong>(read + 0x10));
            Assert.True(GuestMemory.Read<ulong>(read + 0x18) > timestamp);
            Assert.Equal(200, GuestMemory.Read<byte>(buf));

            // waiting read delivers a newer frame
            clock.Advance(FramePeriodUs);
            GuestMemory.W32(read + 0x04, 0);
            Assert.Equal(0, Call(cam, "sceCameraRead", 0, read));
            Assert.True(GuestMemory.Read<ulong>(read + 0x10) > frame + 1);

            Assert.Equal(0, Call(cam, "sceCameraStop", 0));
            Assert.True(src.Last!.Disposed);
            Assert.Equal(NOT_START, Call(cam, "sceCameraRead", 0, read));
            Assert.Equal(0, Call(cam, "sceCameraClose", 0));
            Assert.Equal(NOT_OPEN, Call(cam, "sceCameraClose", 0));
            Assert.Equal(0, Call(cam, "sceCameraOpen", 0, info)); // reopen after close
            Assert.Equal(0, Call(cam, "sceCameraClose", 0));
        }
        finally
        {
            mem.Free(info);
            mem.Free(read);
            mem.Free(buf);
        }
    }

    /// <summary>A host pause (a garbage collection) while a read waits for the next frame: the guest clock lives
    /// through less than the host sleep, and the read still waits until the frame is there and delivers it, never the
    /// previous frame as already read (the coverage run on CI, OpenStartReadStopClose: status 1 from a waiting read).</summary>
    [Fact]
    public void AWaitingReadDeliversTheNextFrameThroughAHostPause()
    {
        GuestMemory mem = fixture.Memory;
        uint info = mem.Alloc(0x1000, "caminfo");
        uint read = mem.Alloc(0x1000, "camread");
        const int Width = 160, Height = 120, Size = Width * Height * 4;
        uint buf = mem.Alloc(Size + 0x1000, "cambuf");
        var cam = new Camera { HostOverride = new HostServices { Camera = new FakeSource() } };
        // the guest clock stands until the second read waits: with a clock that follows the host, a host late by a
        // frame period between the two reads (a loaded CI host) had the next frame ready before the second read, which
        // then never waited and the pause was never injected (1 in 50 under load)
        using var clock = ControlledGuestClock.Stop();
        const long FramePeriodUs = 133_334; // 7.5 fps, rounded up: one whole frame period and less than two
        try
        {
            WriteInfo(info, 5 /* ABGR */, 3 /* 160x120 */, 7 /* 7.5 fps: 133 ms per frame */, buf, Size);
            Assert.Equal(0, Call(cam, "sceCameraOpen", 0, info));
            Assert.Equal(0, Call(cam, "sceCameraStart", 0));
            GuestMemory.W32(read + 0x00, 0x48);
            GuestMemory.W32(read + 0x04, 0); // WAIT_NEXTFRAME_ON
            clock.Advance(FramePeriodUs); // the first frame since the start is there
            Assert.Equal(0, Call(cam, "sceCameraRead", 0, read));
            ulong first = GuestMemory.Read<ulong>(read + 0x10);

            // a 60 ms collection 1 ms into the wait for the next frame: the clock runs again from the first frame, and the
            // host time it reads starts at the second read's check, so the read always waits a whole frame period
            var pause = HostPauseDuringTheNextWait.ArmHeld(System.Diagnostics.Stopwatch.Frequency * 60 / 1000);
            try
            {
                clock.Dispose();
                pause.Start();
                Assert.Equal(0, Call(cam, "sceCameraRead", 0, read));
            }
            finally
            {
                VitaSharp.Core.Util.GuestClock.HostTimestampForTest = null;
                VitaSharp.Core.Util.GuestClock.HostPauseForTest = null;
            }
            Assert.True(pause.Happened, "the pause was not injected");
            Assert.Equal(0u, GuestMemory.R32(read + 0x0C)); // ACTIVE: a new frame
            Assert.True(GuestMemory.Read<ulong>(read + 0x10) > first, $"frame {GuestMemory.Read<ulong>(read + 0x10)} after {first}");
            Assert.Equal(0, Call(cam, "sceCameraClose", 0));
        }
        finally
        {
            mem.Free(info);
            mem.Free(read);
            mem.Free(buf);
        }
    }

    [Fact]
    public void GreyFramesWithoutHostCamera()
    {
        GuestMemory mem = fixture.Memory;
        uint info = mem.Alloc(0x1000, "caminfo");
        uint read = mem.Alloc(0x1000, "camread");
        const int Width = 160, Height = 120;
        uint y = mem.Alloc(0x10000, "y"), u = mem.Alloc(0x10000, "u"), v = mem.Alloc(0x10000, "v");
        var cam = new Camera { HostOverride = new HostServices() };
        try
        {
            WriteInfo(info, 3 /* YUV420 planar */, 3 /* 160x120 */, 30, 0, 0);
            GuestMemory.W32(info + 0x10, 0); // range FULL
            GuestMemory.Write<ushort>(info + 0x2E, 1); // SETBYREAD
            Assert.Equal(0, Call(cam, "sceCameraOpen", 0, info));
            Assert.Equal(0, Call(cam, "sceCameraStart", 0));
            GuestMemory.W32(read + 0x00, 0x48);
            GuestMemory.W32(read + 0x04, 0);
            GuestMemory.W32(read + 0x3C, 0); // SETBYREAD needs buffers in the read struct
            Assert.Equal(PARAM, Call(cam, "sceCameraRead", 0, read));
            GuestMemory.W32(read + 0x30, Width * Height);
            GuestMemory.W32(read + 0x34, Width * Height / 4);
            GuestMemory.W32(read + 0x38, Width * Height / 4);
            GuestMemory.W32(read + 0x3C, y);
            GuestMemory.W32(read + 0x40, u);
            GuestMemory.W32(read + 0x44, v);
            GuestMemory.Fill(y, 0, 0x10000);
            GuestMemory.Fill(u, 0, 0x10000);
            GuestMemory.Fill(v, 0, 0x10000);
            Assert.Equal(0, Call(cam, "sceCameraRead", 0, read));
            Assert.All(GuestMemory.Span(y, Width * Height).ToArray(), b => Assert.Equal(128, b));
            Assert.All(GuestMemory.Span(u, Width * Height / 4).ToArray(), b => Assert.Equal(128, b));
            Assert.All(GuestMemory.Span(v, Width * Height / 4).ToArray(), b => Assert.Equal(128, b));
            Assert.Equal(0, GuestMemory.Read<byte>(u + Width * Height / 4)); // chroma plane size respected
            Assert.Equal(0, Call(cam, "sceCameraClose", 0)); // close while started stops first
        }
        finally
        {
            mem.Free(info);
            mem.Free(read);
            mem.Free(y);
            mem.Free(u);
            mem.Free(v);
        }
    }
}
