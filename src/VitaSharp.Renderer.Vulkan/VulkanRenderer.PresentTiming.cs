using Silk.NET.Vulkan;
using VitaSharp.Core.Input;

namespace VitaSharp.Renderer.Vulkan;

/// <summary>
/// The window's present mode, and when the frames really reached the screen (VK_GOOGLE_display_timing, Android devices
/// that declare it) for the input latency line. Only a run of <see cref="TimedPresents"/> presents in every
/// <see cref="TimingPeriod"/> is followed, and the reports are read every <see cref="TimingReadEvery"/> of them: the
/// loader keeps few, and a read may ask the compositor. No present time is asked for, so the frames are shown as without
/// it. Used by the thread that presents.
/// </summary>
public sealed unsafe partial class VulkanRenderer
{
    private const int TimingPeriod = 64, TimedPresents = 16, TimingReadEvery = 4, TimingsKept = 32, TimingsPerRead = 16;

    private readonly (uint Id, long ReadUs, long PresentUs)[] _timedPresents = new (uint, long, long)[TimingsKept];
    private long _timingPresents;
    private uint _timingId;

    /// <summary>The present mode of the window's images. With <paramref name="newestImage"/> a synchronised window
    /// replaces an image that waits for the display by the next one (MAILBOX) where the surface offers it; with FIFO a
    /// finished image waits a whole refresh behind the one before it.</summary>
    internal static PresentModeKHR ChoosePresentMode(bool vsync, bool newestImage, ReadOnlySpan<PresentModeKHR> modes)
    {
        bool mailbox = modes.Contains(PresentModeKHR.MailboxKhr);
        if (vsync)
        {
            return newestImage && mailbox ? PresentModeKHR.MailboxKhr : PresentModeKHR.FifoKhr;
        }

        if (mailbox)
        {
            return PresentModeKHR.MailboxKhr;
        }

        return modes.Contains(PresentModeKHR.ImmediateKhr) ? PresentModeKHR.ImmediateKhr : PresentModeKHR.FifoKhr;
    }

    /// <summary>Whether this present is followed to the screen, and its number (from 1).</summary>
    private bool FollowsPresent(long readUs, long presentUs, out uint id)
    {
        id = 0;
        if (!_core.DisplayTiming || _timingPresents++ % TimingPeriod >= TimedPresents)
        {
            return false;
        }

        id = ++_timingId;
        _timedPresents[id % TimingsKept] = (id, readUs, presentUs);
        return true;
    }

    /// <summary>Reads what the display reported since the last time, after the followed present <paramref name="id"/>.</summary>
    private void ReadPresentTimes(SwapchainKHR swapchain, uint id)
    {
        if (id % TimingReadEvery != 0)
        {
            return;
        }

        PastPresentationTimingGOOGLE* timings = stackalloc PastPresentationTimingGOOGLE[TimingsPerRead];
        uint count = TimingsPerRead;
        if (_core.GetPastPresentationTiming(_dev, swapchain, &count, timings) is not (Result.Success or Result.Incomplete))
        {
            return;
        }

        for (uint i = 0; i < count; i++)
        {
            PastPresentationTimingGOOGLE timing = timings[i];
            (uint Id, long ReadUs, long PresentUs) present = _timedPresents[timing.PresentID % TimingsKept];
            if (present.Id == timing.PresentID && timing.PresentID != 0)
            {
                InputLatency.Shown(present.ReadUs, present.PresentUs, (long)(timing.ActualPresentTime / 1000), (long)(timing.EarliestPresentTime / 1000));
            }
        }

        if (id % TimedPresents == 0 && _core.GetRefreshCycleDuration(_dev, swapchain, out ulong periodNs) == Result.Success)
        {
            InputLatency.Refresh((long)(periodNs / 1000));
        }
    }
}
