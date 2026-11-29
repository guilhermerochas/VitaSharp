using System.Diagnostics;
using VitaSharp.Core.Gpu;

namespace VitaSharp.Renderer.Vulkan;

/// <summary>
/// A display flip that reaches the GPU worker while a scene is open waits for the end of that scene.
/// <para>
/// On the Vita the display controller is not part of the GPU's command stream: the display queue flips to a buffer
/// once the scene that rendered it reached its fence, and the SGX keeps rendering whatever scene it is in (the scene
/// is submitted whole at sceGxmEndScene; the flip only changes the address the display reads). In the GPU queue the
/// flip of frame N lands where the display queue thread submitted it: behind the commands of scene N+1 the game had
/// already queued (Killzone Mercenary: 0.2-0.45 per frame on the phone). The renderer ends its frame at a present
/// (rendering ended, command buffer submitted), so such a present used to split the scene: on a tile-based GPU a 4X
/// 960x544 F16x4 scene stores and reloads its samples and its depth (~50 MB per split, 9-13 ms of GPU on a Mali-G57).
/// </para>
/// <para>
/// Like DXVK and vkd3d (a present never ends the open render pass: it goes out with the work submitted before it) and
/// the Android ports of Dolphin and yuzu (presents are queued), the present is held and runs right after the scene
/// ends, in its queue order with the other presents. A present that shows the open scene's own colour surface runs
/// at once, as before (its content is what is being drawn), after the ones held. A present also runs at once when no
/// rendering of the scene is open (nothing to split), and the held ones run before sceGxmFinish, before a process ends,
/// and when the worker has been idle with them for longer than <see cref="DeferredPresentIdleLimitMs"/> (a scene held
/// open across vblanks still shows its frames). VITASHARP_PRESENT_IN_SCENE=break: the old split (A/B).
/// </para>
/// </summary>
public sealed unsafe partial class VulkanRenderer
{
    /// <summary>The longest a held present waits on an idle worker before it runs anyway (host time, two vblanks).</summary>
    internal const double DeferredPresentIdleLimitMs = 33.4;

    private static readonly bool s_deferPresentInSceneDefault = DeferPresentInSceneSwitch(Environment.GetEnvironmentVariable(Core.Util.EnvVars.PresentInScene));
    /// <summary>The switch for this renderer (tests compare both ways in one process).</summary>
    private readonly bool _deferPresentInScene = s_deferPresentInSceneDefault;

    /// <summary>Presents held until the open scene ends, in queue order.</summary>
    private readonly List<PresentCommand> _deferredPresents = [];
    /// <summary>Host time (Stopwatch ticks) the oldest held present arrived.</summary>
    private long _deferredPresentSince;
    private long _statPresentsDeferred, _statPresentsInSceneAtOnce;

    /// <summary>VITASHARP_PRESENT_IN_SCENE: anything but "break" holds a present until the open scene ends.</summary>
    internal static bool DeferPresentInSceneSwitch(string? value) =>
        !string.Equals(value?.Trim(), "break", StringComparison.OrdinalIgnoreCase);

    /// <summary>A present waits for the end of the open scene: the scene has a rendering open (a present would split
    /// it) and the present does not show the scene's own colour surface.</summary>
    internal static bool DefersPresent(bool enabled, bool inScene, bool rendering, bool showsSceneSurface) =>
        enabled && inScene && rendering && !showsSceneSurface;

    /// <summary>The held presents run on an idle worker once the oldest waited longer than the limit.</summary>
    internal static bool DeferredPresentsOverdue(int held, double waitedMs) =>
        held > 0 && waitedMs >= DeferredPresentIdleLimitMs;

    /// <summary>The guest memory ranges [frameStart, frameEnd) and [sceneStart, sceneEnd) overlap.</summary>
    internal static bool RangesOverlap(ulong frameStart, ulong frameEnd, ulong sceneStart, ulong sceneEnd) =>
        frameStart < sceneEnd && sceneStart < frameEnd;

    /// <summary>The frame shows (part of) the memory of the open scene's colour surface.</summary>
    private bool ShowsSceneSurface(DisplayFrame frame)
    {
        if (_renderTarget is not { } rt || frame.Address == 0)
        {
            return false;
        }

        ulong frameBytesPerPixel = frame.Format == DisplayPixelFormat.A1B5G5R5 ? 2u : 4u;
        ulong frameStart = frame.Address;
        ulong frameEnd = frameStart + (ulong)frame.Pitch * frameBytesPerPixel * frame.Height;
        ulong sceneBytesPerPixel = (ulong)Math.Max(1, Formats.ColorBytesPerPixel(rt.ColorFormat));
        ulong sceneStart = rt.Address;
        ulong sceneEnd = sceneStart + (ulong)Math.Max(rt.Stride, rt.Width) * sceneBytesPerPixel * rt.Height;
        return RangesOverlap(frameStart, frameEnd, sceneStart, sceneEnd);
    }

    /// <summary>Runs a present command now or holds it until the open scene ends.</summary>
    private void ExecutePresent(PresentCommand presentCommand)
    {
        bool showsScene = _inScene && ShowsSceneSurface(presentCommand.Frame);
        if (DefersPresent(_deferPresentInScene, _inScene, _rendering, showsScene))
        {
            if (_deferredPresents.Count == 0)
            {
                _deferredPresentSince = Stopwatch.GetTimestamp();
            }

            _deferredPresents.Add(presentCommand);
            _statPresentsDeferred++;
            if (TracingScenes)
            {
                TraceLine($"[scene] present 0x{presentCommand.Frame.Address:X8} held until the scene of rt=0x{_renderTarget?.Address ?? 0:X8} ends (next draw id={NextDrawId})");
            }

            return;
        }

        if (_inScene && _rendering)
        {
            _statPresentsInSceneAtOnce++; // shows the open scene's surface (or the switch is off): the scene is split
        }

        RunDeferredPresents(); // the presents keep their queue order
        RunPresent(presentCommand);
    }

    private void RunPresent(PresentCommand presentCommand)
    {
        _presentCmd = presentCommand;
        try
        {
            Present(presentCommand.Frame);
        }
        finally
        {
            _presentCmd = null;
        }
    }

    /// <summary>Runs the held presents in their queue order.</summary>
    private void RunDeferredPresents()
    {
        if (_deferredPresents.Count == 0)
        {
            return;
        }

        for (int i = 0; i < _deferredPresents.Count; i++)
        {
            RunPresent(_deferredPresents[i]);
        }

        _deferredPresents.Clear();
    }

    /// <summary>After a command: the held presents run once no scene is open any more (it ended, was dropped or
    /// suspended).</summary>
    private void RunDeferredPresentsAfter(GpuCommand command)
    {
        if (_deferredPresents.Count > 0 && !_inScene && command is not PresentCommand)
        {
            RunDeferredPresents();
        }
    }

    /// <summary>The idle worker: held presents that waited too long run (the scene is split as before).</summary>
    private void RunOverdueDeferredPresents()
    {
        if (_deferredPresents.Count == 0)
        {
            return;
        }

        double waitedMs = Stopwatch.GetElapsedTime(_deferredPresentSince).TotalMilliseconds;
        if (DeferredPresentsOverdue(_deferredPresents.Count, waitedMs))
        {
            RunDeferredPresents();
        }
    }

    /// <summary>"presents held to the scene's end N, split the scene M" for the PERF gpu line.</summary>
    private string DeferredPresentReport() =>
        $"; presents held to the scene's end {_statPresentsDeferred}, presents splitting a scene {_statPresentsInSceneAtOnce}{(_deferPresentInScene ? "" : " (VITASHARP_PRESENT_IN_SCENE=break)")}";
}
