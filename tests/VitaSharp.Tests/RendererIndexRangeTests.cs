using VitaSharp.Core.Gpu;
using VitaSharp.Core.Memory;
using VitaSharp.Renderer.Vulkan;

namespace VitaSharp.Tests;

/// <summary>
/// The index ranges carried from the kick on the Vulkan renderer (software device): a held scene's draws are drawn from the range
/// their kick found, the same pixels as with the switch off, and the worker reads none of their indices to find it.
/// </summary>
[Collection("guest")]
public sealed class RendererIndexRangeTests(GuestMemoryFixture fx)
{
    private const int Draws = 6;

    /// <summary>The kick of each draw as if its scene were held: its geometry is copied, then the game reuses the index
    /// buffer, then the renderer runs the draw from the copy. The queue gives the copy back with the draw.</summary>
    private sealed class HeldKickBackend(VulkanRenderer renderer) : IGpuBackend
    {
        private readonly IGpuBackend _inner = renderer;
        private readonly List<DrawCommand> _scene = [];
        public uint Indices;

        public void Execute(GpuCommand command)
        {
            if (command is not DrawCommand { Geometry: null } draw || draw.IndexAddress != Indices)
            {
                _inner.Execute(command);
                return;
            }

            DirtyPages.Sweep();
            DirtyPages.Sweep();
            _scene.Clear();
            _scene.Add(draw);
            GeometrySnapshot.Take(_scene);
            for (uint i = 0; i < draw.IndexCount; i++)
            {
                GuestMemory.Write(Indices + i * 2, (ushort)0); // a draw reading this memory covers nothing
            }

            GeometrySnapshot.Current = draw.Geometry;
            _inner.Execute(command);
            GeometrySnapshot.Current = null;
            for (uint i = 0; i < draw.IndexCount; i++)
            {
                GuestMemory.Write(Indices + i * 2, (ushort)i);
            }
        }

        public void Idle() => _inner.Idle();
        public void Attach(GpuQueue queue) => _inner.Attach(queue);
        public bool DeferSignal(Action signal) => _inner.DeferSignal(signal);
        public void BeforeCallback(CallbackCommand command) => _inner.BeforeCallback(command);
        public bool DeferCallback(CallbackCommand command) => _inner.DeferCallback(command);
        public void Dispose() => _inner.Dispose();
    }

    private (byte[] Pixels, long Carried, long Scanned) Run(bool carry)
    {
        bool saved = GeometrySnapshot.CarryIndexRanges;
        bool savedPages = GeometrySnapshot.PageCopies;
        GeometrySnapshot.PageCopies = true;
        GeometrySnapshot.CarryIndexRanges = carry;
        try
        {
            using IDisposable driver = SoftwareVulkan.Use();
            using var h = new HleHarness(fx, "renderer-index-range");
            var renderer = new VulkanRenderer(new VulkanRendererOptions { VSync = false, AsyncShaders = false, AsyncPipelines = false });
            try
            {
                var backend = new HeldKickBackend(renderer);
                h.Emu.Gpu.Backend = backend;
                var workload = new RendererTextureTests.Workload(h);
                backend.Indices = workload.Idx;
                (long carried, long scanned) = (IndexRangeStats.CarriedDraws, IndexRangeStats.ScannedDraws);
                for (int i = 0; i < Draws; i++)
                {
                    workload.RunWith(workload.Fp, workload.Textures[0]);
                }

                h.Emu.Gpu.WaitIdle();
                (carried, scanned) = (IndexRangeStats.CarriedDraws - carried, IndexRangeStats.ScannedDraws - scanned);
                byte[] pixels = GuestMemory.ReadSpan(workload.Data, 64 * 64 * 4).ToArray();
                workload.Terminate();
                return (pixels, carried, scanned);
            }
            finally
            {
                h.Emu.Gpu.WaitIdle();
                h.Emu.Gpu.Backend = null;
                renderer.Dispose();
            }
        }
        finally
        {
            GeometrySnapshot.CarryIndexRanges = saved;
            GeometrySnapshot.PageCopies = savedPages;
        }
    }

    [SoftwareVulkanFact]
    public void AHeldDrawIsTheSamePictureWithTheRangeOfItsKick()
    {
        (byte[] expected, long carriedOff, long scannedOff) = Run(carry: false);
        Assert.Equal((0L, (long)Draws), (carriedOff, scannedOff)); // the switch off: the worker reads every draw's indices
        Assert.Contains(expected, value => value != 0);
        (byte[] pixels, long carried, long scanned) = Run(carry: true);
        Assert.Equal(((long)Draws, 0L), (carried, scanned));
        Assert.Equal(expected, pixels);
    }
}
