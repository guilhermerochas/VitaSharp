using VitaSharp.Core.Util;
using Xunit;

namespace VitaSharp.Tests;

/// <summary>
/// The AUDIO summary gives the gaps between a port's outputs in guest time too (AudioDiagnostics.Output): the pace the
/// guest sees its sceAudioOutOutput calls return at. On the console a port takes one grain per grain played, so an
/// output that returns in under half a grain means the guest's audio thread runs ahead of the hardware (a question the
/// Dead Space analysis had to answer with a game run). Guest time comes from virtual host time: no host clock.
/// </summary>
[Collection("guest")]
public sealed class AudioGuestGapTests : IDisposable
{
    private readonly VirtualHostTime _host = new(lagClock: false);

    public void Dispose()
    {
        _host.Dispose();
    }

    [Fact]
    public void TheSummaryHasTheGuestTimeGapsAndTheShortOnes()
    {
        AudioDiagnostics.PortStats stats = AudioDiagnostics.OpenPort("guestgap", 512, 44100, 2, null);
        try
        {
            AudioDiagnostics.Output(stats, true);
            _host.Advance(11_610 * VirtualHostTime.Us); // a grain
            AudioDiagnostics.Output(stats, true);
            _host.Advance(2_000 * VirtualHostTime.Us); // back in 2 ms: under half a grain
            AudioDiagnostics.Output(stats, true);
            _host.Advance(20_000 * VirtualHostTime.Us); // late
            AudioDiagnostics.Output(stats, true);

            Assert.Equal(1, stats.GuestShortGaps);
            Assert.InRange(stats.GuestGapMin, 0.00199, 0.00201);
            Assert.InRange(stats.GuestGapMax, 0.01999, 0.02001);
            Assert.InRange(stats.GuestGapSum, 0.03360, 0.03362);
            string line = string.Join("\n", AudioDiagnostics.SummaryLines());
            Assert.Contains("1 under half a grain", line, StringComparison.Ordinal);
        }
        finally
        {
            AudioDiagnostics.ClosePort(stats);
        }
    }
}
