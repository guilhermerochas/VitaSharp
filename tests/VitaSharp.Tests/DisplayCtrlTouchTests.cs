using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Host;
using VitaSharp.Core.Input;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// SceDisplay (framebuffer set/get and their checks, vblank waits, the internal head/slot variants), SceCtrl (the
/// buffer API families: the standard ones report the shoulders as L/R TRIGGER, the "2" ones as L1/R1; negative logic;
/// digital mode centres the sticks) and SceTouch (panel info, sampling state, report ids per contact) on an emulator
/// with a scripted host input.
/// </summary>
[Collection("guest")]
public sealed class DisplayCtrlTouchTests(GuestMemoryFixture fixture) : IDisposable
{
    private const int DISP_INVALID_HEAD = unchecked((int)0x80290000), DISP_INVALID_VALUE = unchecked((int)0x80290001),
        DISP_INVALID_ADDR = unchecked((int)0x80290002), DISP_INVALID_TIMING = unchecked((int)0x80290006),
        CTRL_INVALID_ARG = unchecked((int)0x80340001), TOUCH_INVALID_ARG = unchecked((int)0x80350001);

    private sealed class ScriptedInput : IInputBackend
    {
        public ControllerState Pad = ControllerState.Neutral;
        public List<TouchPoint> Front = [];
        public ControllerState GetController(int port) => Pad;
        public IReadOnlyList<TouchPoint> GetTouches(bool back) => back ? [] : Front;
    }

    private readonly HleHarness _harness = new(fixture, "dispctrl");
    private readonly ScriptedInput _input = new();

    public void Dispose() => _harness.Dispose();

    private uint FrameBuf(uint size, uint baseAddr, uint pitch, uint fmt, uint w, uint h)
    {
        uint p = _harness.Alloc(0x20);
        GuestMemory.W32(p, size);
        GuestMemory.W32(p + 4, baseAddr);
        GuestMemory.W32(p + 8, pitch);
        GuestMemory.W32(p + 12, fmt);
        GuestMemory.W32(p + 16, w);
        GuestMemory.W32(p + 20, h);
        return p;
    }

    [Fact]
    public void FramebufferSetGetAndWaits()
    {
        Display d = _harness.Module<Display>();
        uint fbMem = _harness.Alloc(960 * 544 * 4);
        Assert.Equal(DISP_INVALID_VALUE, Call(d, "sceDisplaySetFrameBuf", FrameBuf(0x10, fbMem, 960, 0, 960, 544), 1u));
        Assert.Equal(0, Call(d, "sceDisplaySetFrameBuf", FrameBuf(0x18, fbMem, 1024, 0, 960, 544), 1u));
        uint get = FrameBuf(0x1C, 0, 0, 0, 0, 0);
        Assert.Equal(0, Call(d, "sceDisplayGetFrameBuf", get, 1u));
        Assert.Equal(fbMem, GuestMemory.R32(get + 4));
        Assert.Equal(1024u, GuestMemory.R32(get + 8));
        Assert.Equal(960u, GuestMemory.R32(get + 16));
        Assert.Equal(544u, GuestMemory.R32(get + 20));
        Assert.Equal(0x00100000u, GuestMemory.R32(get + 0x18)); // SceDisplayFrameBufExt flags
        Assert.Equal(DISP_INVALID_ADDR, Call(d, "sceDisplayGetFrameBuf", 0u, 1u));
        Assert.Equal(DISP_INVALID_VALUE, Call(d, "sceDisplayGetFrameBuf", FrameBuf(0x20, 0, 0, 0, 0, 0), 1u));
        Assert.Equal(unchecked((int)0x80010058), Call(d, "sceDisplaySetFrameBufForCompat", 0, 0, 960, 544, FrameBuf(0x1C, fbMem, 960, 0, 960, 544), 0u)); // system programs only (DisplayCompatPlaneTests)
        Assert.Equal(0, Call(d, "sceDisplaySetFrameBuf", 0u, 1u)); // NULL: blank

        uint rate = _harness.Alloc(4), w = _harness.Alloc(4), hgt = _harness.Alloc(4);
        Assert.Equal(0, Call(d, "sceDisplayGetRefreshRate", new Ptr<float>(rate)));
        Assert.Equal(59.94005f, GuestMemory.Read<float>(rate));
        Assert.Equal(0, Call(d, "sceDisplayGetMaximumFrameBufResolution", new Ptr<int>(w), new Ptr<int>(hgt)));
        Assert.Equal((960u, 544u), (GuestMemory.R32(w), GuestMemory.R32(hgt)));
        Assert.Equal(0, Call(d, "sceDisplayGetPrimaryHead"));

        _harness.OnGuest(_ =>
        {
            uint v0 = (uint)Invoke(d, "sceDisplayGetVcount")!;
            Assert.Equal(0, Call(d, "sceDisplayWaitVblankStart"));
            Assert.Equal(0, Call(d, "sceDisplayWaitVblankStartMulti", 2u));
            Assert.Equal(0, Call(d, "sceDisplayWaitVblankStartCB"));
            Assert.Equal(0, Call(d, "sceDisplayWaitVblankStartMultiCB", 1u));
            Assert.True((uint)Invoke(d, "sceDisplayGetVcount")! >= v0 + 4, "four vblanks waited for");
            Assert.Equal(0, Call(d, "sceDisplayWaitSetFrameBuf"));
            Assert.Equal(0, Call(d, "sceDisplayWaitSetFrameBufCB"));
            Assert.Equal(0, Call(d, "sceDisplayWaitSetFrameBufMulti", 1u));
            Assert.Equal(0, Call(d, "sceDisplayWaitSetFrameBufMultiCB", 1u));
        });

        // the internal variants: head 0 slot 0 is the game's framebuffer, head 1 (HDMI) is checked and not shown
        Assert.Equal(DISP_INVALID_HEAD, Call(d, "sceDisplayGetVcountInternal", 1));
        Assert.True(Call(d, "sceDisplayGetVcountInternal", 0) >= 0);
        Assert.Equal(0, Call(d, "sceDisplaySetFrameBufInternal", 0, 0, FrameBuf(0x18, fbMem, 960, 0, 960, 544), 1u));
        Assert.Equal(0, Call(d, "sceDisplaySetFrameBufInternal", 1, 0, FrameBuf(0x18, fbMem, 960, 0, 960, 544), 1u));
        Assert.Equal(DISP_INVALID_VALUE, Call(d, "sceDisplaySetFrameBufInternal", 1, 0, FrameBuf(0x14, fbMem, 960, 0, 960, 544), 1u));
        Assert.Equal(DISP_INVALID_HEAD, Call(d, "sceDisplaySetFrameBufInternal", 2, 0, 0u, 1u));
        Assert.Equal(DISP_INVALID_TIMING, Call(d, "sceDisplaySetFrameBufInternal", 0, 0, 0u, 2u));
        uint g2 = FrameBuf(0x18, 1, 1, 1, 1, 1);
        Assert.Equal(0, Call(d, "sceDisplayGetFrameBufInternal", 0, 0, g2, 1u));
        Assert.Equal(fbMem, GuestMemory.R32(g2 + 4));
        Assert.Equal(0, Call(d, "sceDisplayGetFrameBufInternal", 0, 1, g2, 1u)); // the LiveArea slot: empty
        Assert.Equal(0u, GuestMemory.R32(g2 + 4));
        Assert.Equal(DISP_INVALID_HEAD, Call(d, "sceDisplayGetFrameBufInternal", 1, 0, g2, 1u));
        Assert.Equal(DISP_INVALID_ADDR, Call(d, "sceDisplayGetFrameBufInternal", 0, 0, 0u, 1u));
        Assert.Equal(DISP_INVALID_TIMING, Call(d, "sceDisplayGetFrameBufInternal", 0, 0, g2, 3u));
        Assert.Equal(DISP_INVALID_VALUE, Call(d, "sceDisplayGetFrameBufInternal", 0, 1, FrameBuf(0x30, 0, 0, 0, 0, 0), 1u));
        Assert.Equal(DISP_INVALID_HEAD, Call(d, "sceDisplayGetResolutionInfoInternal", 1, _harness.Alloc(0x1C)));
        Assert.Equal(DISP_INVALID_ADDR, Call(d, "sceDisplayGetResolutionInfoInternal", 0, 0u));
    }

    [Fact]
    public void ControllerBufferFamiliesMapTheShoulders()
    {
        _harness.Emu.Host.Input = _input;
        Ctrl c = _harness.Module<Ctrl>();
        _input.Pad = new ControllerState { Buttons = VitaButtons.Cross | VitaButtons.LTrigger, Lx = 10, Ly = 20, Rx = 30, Ry = 40 };
        uint buf = _harness.Alloc(32 * 4);
        Assert.Equal(CTRL_INVALID_ARG, Call(c, "sceCtrlPeekBufferPositive", 0, 0u, 1u));
        Assert.Equal(0, Call(c, "sceCtrlPeekBufferPositive", 0, buf, 0u));
        // digital sampling (mode 0): the sticks read centred
        Assert.Equal(1, Call(c, "sceCtrlPeekBufferPositive", 0, buf, 1u));
        uint buttons = GuestMemory.R32(buf + 8);
        Assert.Equal((uint)(VitaButtons.Cross | VitaButtons.LTrigger), buttons);
        Assert.Equal((byte)128, GuestMemory.Read<byte>(buf + 12));
        // analog: the sticks; the old mode comes back
        Assert.Equal(0, Call(c, "sceCtrlSetSamplingMode", 1u));
        uint mode = _harness.Word(9);
        Assert.Equal(0, Call(c, "sceCtrlGetSamplingMode", new Ptr<uint>(mode)));
        Assert.Equal(1u, GuestMemory.R32(mode));
        Assert.Equal(3, Call(c, "sceCtrlPeekBufferPositive", 0, buf, 3u)); // every sample requested
        Assert.Equal((10, 20, 30, 40), (GuestMemory.Read<byte>(buf + 12), GuestMemory.Read<byte>(buf + 13), GuestMemory.Read<byte>(buf + 14), GuestMemory.Read<byte>(buf + 15)));
        // oldest first: SceCtrl 3.74's peek (SceCtrlForDriver 0xEA1D3A34) starts at "head - n" of the port's 64-entry
        // ring and copies forward ("iVar7 = iVar7 - param_3 ... iVar7 = iVar7 + 1", wrapping at 0x40), so buffer 0 is
        // the oldest and buffer n-1 the newest (the earlier assertion, newest first, followed Vita3K's ctrl_get)
        Assert.True(GuestMemory.Read<ulong>(buf) < GuestMemory.Read<ulong>(buf + 32));
        Assert.True(GuestMemory.Read<ulong>(buf + 32) < GuestMemory.Read<ulong>(buf + 64));
        // negative logic
        Assert.Equal(1, Call(c, "sceCtrlPeekBufferNegative", 0, buf, 1u));
        Assert.Equal(~buttons, GuestMemory.R32(buf + 8));
        // the "2" family: L TRIGGER reads as L1 (0x400)
        Assert.Equal(1, Call(c, "sceCtrlPeekBufferPositive2", 0, buf, 1u));
        Assert.Equal((uint)VitaButtons.Cross | 0x400u, GuestMemory.R32(buf + 8));
        Assert.Equal(1, Call(c, "sceCtrlPeekBufferPositiveExt2", 0, buf, 1u));
        Assert.Equal(1, Call(c, "sceCtrlPeekBufferNegative2", 0, buf, 1u));
        Assert.Equal(1, Call(c, "sceCtrlPeekBufferPositiveExt", 0, buf, 1u));
        Assert.Equal((uint)(VitaButtons.Cross | VitaButtons.LTrigger), GuestMemory.R32(buf + 8));
        Assert.Equal(1u, Ctrl.MapButtons(1, Ctrl.Api.Standard));
        Assert.Equal(0x800u, Ctrl.MapButtons((uint)VitaButtons.RTrigger, Ctrl.Api.Ext | Ctrl.Api.V2));
        // the PS button never reaches an application
        _input.Pad = new ControllerState { Buttons = VitaButtons.PsButton | VitaButtons.Circle, Lx = 128, Ly = 128, Rx = 128, Ry = 128 };
        Call(c, "sceCtrlPeekBufferPositiveExt", 0, buf, 1u);
        Assert.Equal((uint)VitaButtons.Circle, GuestMemory.R32(buf + 8));
        _harness.OnGuest(_ =>
        {
            // reads wait for the next sample: two reads are at least a vblank apart
            foreach (string? fn in new[] { "sceCtrlReadBufferPositive", "sceCtrlReadBufferNegative", "sceCtrlReadBufferPositiveExt", "sceCtrlReadBufferPositive2", "sceCtrlReadBufferPositiveExt2", "sceCtrlReadBufferNegative2" })
            {
                Assert.Equal(1, Call(c, fn, 0, buf, 1u));
            }
        });

        Assert.Equal(1, Call(c, "sceCtrlSetSamplingModeExt", 0u));
        Assert.Equal(0, Call(c, "sceCtrlGetSamplingModeExt", new Ptr<uint>(mode)));
        Assert.Equal(0u, GuestMemory.R32(mode));
        Assert.Equal(0, Call(c, "sceCtrlSetAnalogStickCheckMode", 2));
        Assert.Equal(0, Call(c, "sceCtrlGetAnalogStickCheckMode", new Ptr<int>(mode)));
        Assert.Equal(2u, GuestMemory.R32(mode));
        Assert.Equal(CTRL_INVALID_ARG, Call(c, "sceCtrlGetAnalogStickCheckMode", new Ptr<int>(0)));
        Assert.Equal(0, Call(c, "sceCtrlSetAnalogStickCheckTarget", 3));
        Assert.Equal(0, Call(c, "sceCtrlGetAnalogStickCheckTarget", new Ptr<int>(mode)));
        Assert.Equal(3u, GuestMemory.R32(mode));
        Assert.Equal(CTRL_INVALID_ARG, Call(c, "sceCtrlGetAnalogStickCheckTarget", new Ptr<int>(0)));
        Assert.Equal(0, Call(c, "sceCtrlSetButtonIntercept", 1u));
        Assert.Equal(0, Call(c, "sceCtrlGetButtonIntercept", new Ptr<uint>(mode)));
        // rapid fire rules: index 0-15, ports 0-1, a rule pointer
        Assert.Equal(CTRL_INVALID_ARG, Call(c, "sceCtrlSetRapidFire", 0, 16, _harness.Alloc(24)));
        Assert.Equal(CTRL_INVALID_ARG, Call(c, "sceCtrlSetRapidFire", 0, 0, 0u));
        Assert.Equal(CTRL_INVALID_ARG, Call(c, "sceCtrlClearRapidFire", 2, 0));
        Assert.Equal(0, Call(c, "sceCtrlClearRapidFire", 0, 0));
        // FW 3.74 SceCtrl copies the 8-byte state first: NULL is 0x80340001; on a handheld nothing vibrates
        Assert.Equal(unchecked((int)0x80340001), Call(c, "sceCtrlSetActuator", 0, 0u));
        Assert.Equal(0, Call(c, "sceCtrlSetActuator", 1, _harness.Alloc(8)));
        Assert.Equal(0, Call(c, "sceCtrlSetLightBar", 0, (byte)1, (byte)2, (byte)3));
        Assert.Equal(0, Call(c, "sceCtrlResetLightBar", 0));
        Assert.Equal(0, Call(c, "sceCtrlIsMultiControllerSupported"));
        Assert.Equal(0, Call(c, "sceCtrlSingleControllerMode", 1));
        uint level = _harness.Alloc(4);
        Assert.Equal(0, Call(c, "sceCtrlGetBatteryInfo", 0, new Ptr<byte>(level)));
        Assert.Equal((byte)5, GuestMemory.Read<byte>(level));
    }

    [Fact]
    public void TouchPanelsSamplingAndContactIds()
    {
        _harness.Emu.Host.Input = _input;
        Touch t = _harness.Module<Touch>();
        uint info = _harness.Alloc(0x30), data = _harness.Alloc(0x90 * 2);
        Assert.Equal(TOUCH_INVALID_ARG, Call(t, "sceTouchGetPanelInfo", 2, info));
        Assert.Equal(0, Call(t, "sceTouchGetPanelInfo", 0, info));
        Assert.Equal((short)1919, GuestMemory.Read<short>(info + 4));
        Assert.Equal((short)1087, GuestMemory.Read<short>(info + 6));
        Assert.Equal(0, Call(t, "sceTouchGetPanelInfo", 1, info)); // the rear panel's active area is y 108..889
        Assert.Equal((short)108, GuestMemory.Read<short>(info + 2));
        Assert.Equal((short)889, GuestMemory.Read<short>(info + 6));

        _input.Front = [new TouchPoint(1, 0.5f, 0.5f)];
        // sampling stopped: the read succeeds with no reports
        Assert.Equal(1, Call(t, "sceTouchPeek", 0, data, 1u));
        Assert.Equal(0u, GuestMemory.R32(data + 12));
        Assert.Equal(TOUCH_INVALID_ARG, Call(t, "sceTouchPeek", 0, 0u, 1u));
        Assert.Equal(TOUCH_INVALID_ARG, Call(t, "sceTouchPeek", 0, data, 65u));
        Assert.Equal(0, Call(t, "sceTouchPeek", 0, data, 0u));
        Assert.Equal(0, Call(t, "sceTouchSetSamplingState", 0, 1u));
        uint st = _harness.Word(9);
        Assert.Equal(0, Call(t, "sceTouchGetSamplingState", 0, new Ptr<uint>(st)));
        Assert.Equal(1u, GuestMemory.R32(st));
        Call(t, "sceTouchPeek", 0, data, 1u);
        Assert.Equal(1u, GuestMemory.R32(data + 12));
        byte id = GuestMemory.Read<byte>(data + 16);
        Assert.InRange(id, (byte)1, (byte)127);
        Assert.Equal((ushort)959, GuestMemory.Read<ushort>(data + 18)); // 0.5 of 0..1919
        Assert.Equal((ushort)543, GuestMemory.Read<ushort>(data + 20));
        // the same contact keeps its id; a new contact gets another one
        Call(t, "sceTouchPeek", 0, data, 1u);
        Assert.Equal(id, GuestMemory.Read<byte>(data + 16));
        _input.Front = [];
        Call(t, "sceTouchPeek", 0, data, 1u);
        Assert.Equal(0u, GuestMemory.R32(data + 12));
        _input.Front = [new TouchPoint(2, 0f, 1f)];
        Call(t, "sceTouchPeek", 0, data, 1u);
        Assert.NotEqual(id, GuestMemory.Read<byte>(data + 16));
        Assert.Equal((ushort)1087, GuestMemory.Read<ushort>(data + 20));
        // force reports only once enabled
        Assert.Equal(0, GuestMemory.Read<byte>(data + 17));
        Assert.Equal(0, Call(t, "sceTouchEnableTouchForce", 0));
        Call(t, "sceTouchPeek", 0, data, 1u);
        Assert.Equal(128, GuestMemory.Read<byte>(data + 17));
        Assert.Equal(0, Call(t, "sceTouchDisableTouchForce", 0));
        _harness.OnGuest(_ => Assert.True(Call(t, "sceTouchRead", 0, data, 2u) >= 0));
        Assert.Equal(TOUCH_INVALID_ARG, Call(t, "sceTouchPeekRegion", 0, data, 1u, 0x100));
        Assert.True(Call(t, "sceTouchPeekRegion", 0, data, 1u, 1) >= 0);
        // the rear panel maps y into its active area
        Assert.Equal(0, Call(t, "sceTouchSetSamplingState", 1, 1u));
        Assert.Equal(1, Call(t, "sceTouchPeek", 1, data, 1u));
        Assert.Equal(0u, GuestMemory.R32(data + 12)); // the scripted input has no rear touches
    }

    /// <summary>
    /// The way the PSM runtime reads the panel (its scePssThread peeks one buffer at a time, many times a frame) sees a
    /// tap as down, hold, up: one contact with the same report id and panel position while the finger stays down, then
    /// reportNum 0. The "Gravar tudo" log keeps that sequence: one "[touch]" line each time what a read hands over
    /// changes (reportNum, id, x/y, force), none for the reads in between, so a capture shows what the game received.
    /// </summary>
    [Fact]
    public void APeekAtATimeSeesDownHoldUpAndTheLogKeepsTheSequence()
    {
        _harness.Emu.Host.Input = _input;
        Touch t = _harness.Module<Touch>();
        uint data = _harness.Alloc(0x90);
        Assert.Equal(0, Call(t, "sceTouchSetSamplingState", 0, 1u));
        var seen = new List<(uint Reports, byte Id, ushort X, ushort Y)>();
        void Peek()
        {
            Assert.Equal(1, Call(t, "sceTouchPeek", 0, data, 1u));
            uint reports = GuestMemory.R32(data + 12);
            seen.Add(reports == 0 ? (0, 0, 0, 0) : (reports, GuestMemory.Read<byte>(data + 16), GuestMemory.Read<ushort>(data + 18), GuestMemory.Read<ushort>(data + 20)));
        }

        void PeekATap()
        {
            TouchDiagnostics.Reset();
            seen.Clear();
            _input.Front = [];
            Peek();
            _input.Front = [new TouchPoint(1, 0.052f, 0.39f)]; // a level button of a PSM game's UI (960x544: x 50, y 212)
            for (int i = 0; i < 8; i++)
            {
                Peek();
            }

            _input.Front = [];
            Peek();
            Peek();
        }

        LogLevel level = Log.Level;
        Log.Level = LogLevel.Info;
        List<string> lines;
        try
        {
            lines = LogCapture.Lines(LogLevel.Info, PeekATap);
        }
        finally
        {
            Log.Level = level;
        }

        // the guest: nothing, then the same contact held over every peek, then nothing
        Assert.Equal(0u, seen[0].Reports);
        Assert.Equal(1u, seen[1].Reports);
        Assert.All(seen.Skip(1).Take(8), s => Assert.Equal(seen[1], s));
        Assert.InRange(seen[1].Id, (byte)1, (byte)127);
        Assert.Equal((ushort)99, seen[1].X); // 0.052 of 0..1919
        Assert.Equal((ushort)423, seen[1].Y); // 0.39 of 0..1087
        Assert.Equal(0u, seen[^2].Reports);
        Assert.Equal(0u, seen[^1].Reports);

        // the log: the three changes, in order, with what the guest got
        List<string> touch = [.. lines.Where(l => l.Contains("[touch] front peek(count=1) -> 1:", StringComparison.Ordinal))];
        Assert.Equal(3, touch.Count);
        Assert.EndsWith("reportNum=0", touch[0], StringComparison.Ordinal);
        Assert.EndsWith($"reportNum=1 [id {seen[1].Id} x 99 y 423 force 0]", touch[1], StringComparison.Ordinal);
        Assert.EndsWith("reportNum=0", touch[2], StringComparison.Ordinal);
    }
}
