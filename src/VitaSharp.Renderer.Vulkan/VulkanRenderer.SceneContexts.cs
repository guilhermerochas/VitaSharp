using Silk.NET.Vulkan;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Util;

namespace VitaSharp.Renderer.Vulkan;

/// <summary>
/// Scenes of several processes at once (<see cref="GpuQueue.InterleaveScenes"/>). On the Vita every process has its own
/// GXM context and the GPU interleaves their work: the shell can keep a scene open (its main thread waits for the vblank
/// with the scene begun) while an application renders its frames. Here the commands of all processes come through one
/// queue, so the renderer keeps the open scene of each process: when a command of another process arrives, the current
/// scene's rendering ends as for any mid-scene break (colour and depth stored, nothing resolved away) and its state is
/// put aside; the process's next command resumes it, and its next draw begins a rendering that loads what was stored.
/// Host work (pid 0) runs in whatever scene is current, as before.
/// </summary>
public sealed unsafe partial class VulkanRenderer
{
    private sealed class SuspendedScene
    {
        public BeginSceneCommand? Scene;
        public RenderTarget? Rt;
        public Format RtAttachFormat;
        public bool RtGamma, DepthNeedsClear, DepthSeedPending;
        public ClearDepthStencilValue DepthClearValue;
        public DepthTarget? Depth;
        public uint SceneW, SceneH;
        public long SceneSerial;
        public bool Ss, SsUnresolved, Ms, MsNeedsLoad, MsUnresolved, MsSceneRaw, MsaaNoDownscale;
        public SampleCountFlags MsSamples;
        public bool MsRtss;
        public bool Tw1Active;
        public TileWordImage? Tw1;
        public (uint X, uint Y, uint W, uint H)[] Regions = [];
    }

    /// <summary>The process whose scene state is current (0: none named yet).</summary>
    private int _scenePid;
    private readonly Dictionary<int, SuspendedScene> _suspendedScenes = new();
    private long _statSceneSwitches;
    /// <summary>Allocates <see cref="_sceneSerial"/>: a resumed scene keeps its serial, so new scenes cannot count on
    /// the current one's.</summary>
    private long _sceneSerialNext;

    /// <summary>Makes <paramref name="gpuCommand"/>'s process the current scene context (see the class comment).</summary>
    private void SwitchSceneProcess(GpuCommand gpuCommand)
    {
        int pid = gpuCommand.Pid;
        if (pid == 0 || pid == _scenePid)
        {
            return;
        }
        // a scene begun before processes were told apart (pid 0) stays the current one's
        if (_scenePid != 0 && _inScene)
        {
            SuspendScene(_scenePid);
        }

        _scenePid = pid;
        if (_suspendedScenes.Remove(pid, out SuspendedScene? suspendedScene))
        {
            ResumeScene(suspendedScene);
        }
    }

    private void SuspendScene(int pid)
    {
        // a mid-scene break: the rendering ends with its attachments stored (multisampled samples kept unresolved) and
        // the renderings waiting to be merged are begun now, before the other process's work is recorded
        // (a run of half-float draws is stored to the surface: its image may be the other process's next)
        EndRendering(resolve: !_multisampled);
        EndHalfTile();
        FlushChain(false);
        _suspendedScenes[pid] = new SuspendedScene
        {
            Scene = _scene,
            Rt = _renderTarget,
            RtAttachFormat = _rtAttachFormat,
            RtGamma = _rtGamma,
            DepthNeedsClear = _depthNeedsClear,
            DepthSeedPending = _depthSeedPending,
            DepthClearValue = _depthClearValue,
            Depth = _depth,
            SceneW = _sceneW,
            SceneH = _sceneH,
            SceneSerial = _sceneSerial,
            Ss = _supersampled,
            SsUnresolved = _ssUnresolved,
            Ms = _multisampled,
            MsNeedsLoad = _msNeedsLoad,
            MsUnresolved = _msUnresolved,
            MsSceneRaw = _msSceneRaw,
            MsaaNoDownscale = _msaaNoDownscale,
            MsSamples = _msSamples,
            MsRtss = _msRtss,
            Tw1Active = _tw1Active,
            Tw1 = _tileWord1,
            Regions = [.. _sceneRegions],
        };
        _inScene = false;
        _scene = null;
        _renderTarget = null;
        _depth = null;
        _supersampled = _ssUnresolved = _multisampled = _msUnresolved = _msaaNoDownscale = _msRtss = false;
        _sceneRegions.Clear();
        _sceneFloatCells.Clear();
        EndTileWord1();
        if ((++_statSceneSwitches & (_statSceneSwitches - 1)) == 0)
        {
            Log.Info($"[gpu] scenes of several processes interleaved: {_statSceneSwitches} open scenes suspended for another process's work");
        }
    }

    private void ResumeScene(SuspendedScene suspendedScene)
    {
        // the current context has no open rendering (its scene ended, or it never had one)
        EndRendering();
        FlushChain(false);
        _inScene = true;
        (_scene, _renderTarget, _rtAttachFormat, _rtGamma, _depthNeedsClear, _depth, _sceneW, _sceneH, _sceneSerial) =
            (suspendedScene.Scene, suspendedScene.Rt, suspendedScene.RtAttachFormat, suspendedScene.RtGamma, suspendedScene.DepthNeedsClear, suspendedScene.Depth, suspendedScene.SceneW, suspendedScene.SceneH, suspendedScene.SceneSerial);
        (_supersampled, _ssUnresolved, _multisampled, _msNeedsLoad, _msUnresolved, _msSceneRaw, _msaaNoDownscale, _msSamples) =
            (suspendedScene.Ss, suspendedScene.SsUnresolved, suspendedScene.Ms, suspendedScene.MsNeedsLoad, suspendedScene.MsUnresolved, suspendedScene.MsSceneRaw, suspendedScene.MsaaNoDownscale, suspendedScene.MsSamples);
        (_tw1Active, _tileWord1) = (suspendedScene.Tw1Active, suspendedScene.Tw1);
        _msRtss = suspendedScene.MsRtss;
        _depthSeedPending = suspendedScene.DepthSeedPending;
        _depthClearValue = suspendedScene.DepthClearValue;
        _sceneRegions.Clear();
        _sceneFloatCells.Clear();
        _sceneRegions.AddRange(suspendedScene.Regions);
        _renderTarget?.LastTouchedFrame = FrameCount;
        _depth?.LastUsedFrame = _depth.LastTouchedFrame = FrameCount;
    }

    /// <summary>A process ended (<see cref="ProcessEndedCommand"/>, already made current): the scene it left open ends.</summary>
    private void EndProcessScene(ProcessEndedCommand processEndedCommand)
    {
        if (!processEndedCommand.HadOpenScene)
        {
            return;
        }

        if (_inScene)
        {
            EndScene(new EndSceneCommand { Space = processEndedCommand.Space, Pid = processEndedCommand.Pid });
        }

        _scenePid = 0;
    }

    /// <summary>Render targets, depth targets and textures the renderer holds (tests, reports).</summary>
    public (int RenderTargets, int DepthTargets, int Textures) HeldSurfaces => (_renderTargets.Count, _depthTargets.Count, _textures.Count);

    /// <summary>A surface a suspended scene renders into (never evicted).</summary>
    private bool InSuspendedScene(RenderTarget rt)
    {
        foreach (SuspendedScene s in _suspendedScenes.Values)
        {
            if (s.Rt == rt)
            {
                return true;
            }
        }

        return false;
    }

    private bool InSuspendedScene(DepthTarget dt)
    {
        foreach (SuspendedScene s in _suspendedScenes.Values)
        {
            if (s.Depth == dt)
            {
                return true;
            }
        }

        return false;
    }
}
