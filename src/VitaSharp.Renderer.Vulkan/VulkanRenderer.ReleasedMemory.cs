using System.Runtime.CompilerServices;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Memory;

namespace VitaSharp.Renderer.Vulkan;

/// <summary>
/// Memory the guest freed (<see cref="ReleasedMemory"/>), at its place in the command order: what the mirror keeps for
/// it goes (the ranges programs stored to, VulkanRenderer.Mapped.cs; the stencil planes, VulkanRenderer.StencilMemory.cs)
/// and a program that reads the memory in place gets guest memory, not the image of a surface that was there, until a
/// scene uses that surface again. On the Vita the GPU reads memory itself: nothing of a freed block survives for its next
/// owner. The check of the CPU's writes (<see cref="ExpireGpuWritten"/>) is not enough there: a page keeps only its last
/// write, so the new owner's data written before a scene's end and again after it, with the worker behind, looked
/// unwritten for that scene.
/// </summary>
public sealed unsafe partial class VulkanRenderer
{
    private readonly ReleasedMemory.Block[] _freedBlocks = new ReleasedMemory.Block[64];
    private long _statFreedBlocks, _statFreedRanges, _statFreedPlanes, _statFreedSurfaces, _statFreedSurfaceReads;

    /// <summary>Before a scene begins and before each of its draws (the commands that read or write the mirror).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void DropFreedMemory(GpuCommand command)
    {
        if (GuestMemory.Instance?.Released is { } released && released.Due(command))
        {
            DropFreedMemory(command, released);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void DropFreedMemory(GpuCommand command, ReleasedMemory released)
    {
        int taken;
        do
        {
            taken = released.Take(command, _freedBlocks);
            for (int i = 0; i < taken; i++)
            {
                ReleasedMemory.Block block = _freedBlocks[i];
                _statFreedBlocks++;
                DropFreedRanges(block.Address, block.Address + block.Size);
                if (block.Address < GuestMemory.CdramEnd && (ulong)block.Address + block.Size > GuestMemory.CdramStart)
                {
                    DropFreedPlanes(block);
                    DropFreedSurfaces(block);
                }
            }
        }
        while (taken == _freedBlocks.Length);
    }

    /// <summary>The parts of the shader-written ranges inside [<paramref name="start"/>, <paramref name="end"/>) go; the
    /// rest of each range stays as it is.</summary>
    private void DropFreedRanges(uint start, uint end)
    {
        for (int i = _gpuWritten.Count - 1; i >= 0; i--)
        {
            uint rangeStart = _gpuWritten.Keys[i];
            (uint rangeEnd, uint stamp, uint delta) = _gpuWritten.Values[i];
            if (rangeEnd <= start || rangeStart >= end)
            {
                continue;
            }

            _gpuWritten.RemoveAt(i);
            if (rangeStart < start)
            {
                _gpuWritten[rangeStart] = (start, stamp, delta);
            }

            if (rangeEnd > end)
            {
                _gpuWritten[end] = (rangeEnd, stamp, delta);
            }

            _statFreedRanges++;
            if (_diagActive != null)
            {
                TraceLine($"[mirror] range 0x{rangeStart:X8}-0x{rangeEnd:X8} stored by a program: 0x{start:X8}-0x{end:X8} was freed, guest memory is read there (before draw id={NextDrawId})");
            }
        }
    }

    /// <summary>The stencil planes that start in the freed block go (a plane's size is an estimate from its surface: the
    /// block after it does not count), but for one the open scene uses.</summary>
    private void DropFreedPlanes(in ReleasedMemory.Block block)
    {
        for (int i = _stencilPlanes.Count - 1; i >= 0; i--)
        {
            StencilPlane plane = _stencilPlanes[i];
            if (plane.Address - block.Address >= block.Size || (_inScene && plane.LastScene == _sceneSerial))
            {
                continue;
            }

            SetStencilPlaneNewer(plane, false);
            _stencilPlanes.RemoveAt(i);
            if (_stencilPlaneToStamp == plane)
            {
                _stencilPlaneToStamp = null;
            }

            _statFreedPlanes++;
            if (_diagActive != null)
            {
                TraceLine($"[mirror] stencil plane 0x{plane.Address:X8} was freed: its stores go (before draw id={NextDrawId})");
            }
        }
    }

    /// <summary>The surfaces that start in the freed block: the mirror no longer takes their images (until a scene uses
    /// them again). Everything else that uses the images is as before.</summary>
    private void DropFreedSurfaces(in ReleasedMemory.Block block)
    {
        foreach (RenderTarget renderTarget in _renderTargets.Values)
        {
            if (!renderTarget.Freed && renderTarget.Address - block.Address < block.Size && !(_inScene && renderTarget == _renderTarget))
            {
                renderTarget.Freed = true;
                _mirroredRt.Remove(renderTarget);
                _statFreedSurfaces++;
            }
        }

        foreach (DepthTarget depthTarget in _depthTargets.Values)
        {
            if (_inScene && depthTarget == _depth)
            {
                continue;
            }

            if (!depthTarget.DepthFreed && depthTarget.Address != 0 && depthTarget.Address - block.Address < block.Size)
            {
                depthTarget.DepthFreed = true;
                _mirroredDepth.Remove((depthTarget, false));
                _statFreedSurfaces++;
            }

            if (!depthTarget.StencilFreed && depthTarget.StencilAddress != 0 && depthTarget.StencilAddress - block.Address < block.Size)
            {
                depthTarget.StencilFreed = true;
                _mirroredDepth.Remove((depthTarget, true));
                _statFreedSurfaces++;
            }
        }
    }

    /// <summary>A program reads memory at <paramref name="address"/> where a freed surface was: guest memory, counted.</summary>
    private void NoteFreedSurfaceRead(uint address)
    {
        _statFreedSurfaceReads++;
        if (_diagActive != null)
        {
            TraceLine($"[mirror] 0x{address:X8} lies in a surface whose memory was freed: read from guest memory (before draw id={NextDrawId})");
        }
    }

    /// <summary>"freed memory" for the PERF gpu line (and so the F8 capture's log).</summary>
    private string FreedMemoryReport() =>
        $"freed memory: {_statFreedBlocks} blocks, {_statFreedRanges} stored ranges, {_statFreedPlanes} stencil planes and {_statFreedSurfaces} surfaces dropped from the mirror, {_statFreedSurfaceReads} reads where a freed surface was, {GuestMemory.Instance?.Released?.Lost ?? 0} frees missed";
}
