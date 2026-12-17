using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Host;
using VitaSharp.Core.Input;
using VitaSharp.Core.Memory;
using VitaSharp.Mobile.Core.Input;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// A game that reads the controller every 33 ms and an X pressed just after a read. The controller driver (SceCtrl 3.74)
/// stores a sample per vblank in a ring of 64 and hands out the newest ones asked for, so a press that ended before the
/// next read is in the older samples and a game that asks for one sample misses it on the console too.
/// </summary>
[Collection("guest")]
public sealed class ControllerShortPressTests(GuestMemoryFixture fixture)
{
    [Theory]
    [InlineData(10, 1u, false)]
    [InlineData(30, 1u, false)] // as on the console
    [InlineData(69, 1u, true)]
    [InlineData(69, 3u, true)]
    public void APressIsSeenWhenAReadFallsInIt(int heldMs, uint samples, bool expected) =>
        Assert.Equal(expected, PressIsSeen(heldMs, samples));

    /// <summary>Known difference: the console has the press in the older samples (true); here every sample is the
    /// state of the moment. The change that keeps a history of samples turns this into true.</summary>
    [Fact]
    public void KnownDifferenceTheOlderSamplesMissAShortPress() => Assert.False(PressIsSeen(30, 3));

    private bool PressIsSeen(int heldMs, uint samples)
    {
        using var harness = new HleHarness(fixture, "shortpress");
        using ControlledGuestClock clock = ControlledGuestClock.Stop();
        long hostUs = 1_000_000;
        var pad = new OnScreenPad(() => hostUs);
        harness.Emu.Host.Input = new AndroidInput(pad, new AndroidGamepads());
        Ctrl ctrl = harness.Module<Ctrl>();
        OnScreenControl cross = OnScreenPad.DefaultLayout.First(control => control.Control == VitaControl.Cross);
        uint data = harness.Alloc(32 * 4);
        bool seen = false;
        for (int ms = 0; ms <= 132; ms++)
        {
            if (ms == 2)
            {
                pad.Update([(0, cross.X + cross.Width / 2, cross.Y + cross.Height / 2)], hostUs);
            }

            if (ms == 2 + heldMs)
            {
                pad.Update([], hostUs);
            }

            if (ms % 33 == 0)
            {
                Assert.Equal((int)samples, Call(ctrl, "sceCtrlPeekBufferPositive", 0, data, samples));
                for (uint i = 0; i < samples; i++)
                {
                    seen |= (GuestMemory.R32(data + i * 32 + 8) & (uint)VitaButtons.Cross) != 0;
                }
            }

            hostUs += 1000;
            clock.Advance(1000);
        }

        return seen;
    }
}
