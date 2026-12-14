using VitaSharp.Core.Gpu;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Memory;
using VitaSharp.Renderer.Vulkan;

namespace VitaSharp.Tests;

/// <summary>
/// VITASHARP_TEXHASH_STATS=1 on the Vulkan renderer (software device): every hash is counted with its reason, and only the
/// ones whose contents changed as uploads.
/// </summary>
[Collection("guest")]
public sealed class RendererTextureCheckTests(GuestMemoryFixture fx)
{
    [SoftwareVulkanFact]
    public void EachHashHasItsReasonAndOnlyChangedContentsCountAsUploads()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        using var h = new HleHarness(fx, "renderer-texture-checks");
        var renderer = new VulkanRenderer(new VulkanRendererOptions { VSync = false, AsyncShaders = false, AsyncPipelines = false });
        var checks = new TextureCheckStats();
        renderer.TextureChecks = checks;
        try
        {
            h.Emu.Gpu.Backend = renderer;
            var workload = new RendererTextureTests.Workload(h);
            uint page = GuestMemory.PageSize;
            uint texels = (h.Alloc(64 * 64 * 4 + 3 * page) + 2 * page - 1) & ~(page - 1), texture = h.Alloc(16);
            Assert.Equal(0, HleHarness.Call(h.Module<Gxm>(), "sceGxmTextureInitLinear", texture, texels, 0x0C000000u, 64u, 64u, 1u));
            GuestMemory.W32(texels + page, 0xFF00FF00u);

            void Frame()
            {
                workload.RunWith(workload.Fp, texture);
                h.Emu.Gpu.WaitIdle();
            }

            long Counted() => Enum.GetValues<TextureCheckReason>().Sum(checks.HashesFor);

            long hashedBefore = renderer.TexturesHashed;
            Frame();
            Assert.Equal((1L, 1L), (checks.HashesFor(TextureCheckReason.FirstTime), checks.UploadsFor(TextureCheckReason.FirstTime)));
            Frame();
            Frame(); // past the grace of the first contents
            long settled = Counted();
            Frame();
            Assert.Equal(settled, Counted()); // unchanged memory: not hashed

            GuestMemory.W32(texels + page, 0xFF00FF00u); // the same word again: hashed, not uploaded
            Frame();
            Assert.Equal((1L, 0L), (checks.HashesFor(TextureCheckReason.PageWritten), checks.UploadsFor(TextureCheckReason.PageWritten)));
            Frame();
            Frame();
            GuestMemory.W32(texels + page, 0xFFFF00FFu);
            Frame();
            Assert.Equal((2L, 1L), (checks.HashesFor(TextureCheckReason.PageWritten), checks.UploadsFor(TextureCheckReason.PageWritten)));
            Assert.Equal(renderer.TexturesHashed - hashedBefore, Counted()); // none left out
            Assert.Contains("PERF texhash", renderer.Report());
            renderer.TextureChecks = null;
            Assert.DoesNotContain("PERF texhash", renderer.Report());
            workload.Terminate();
        }
        finally
        {
            h.Emu.Gpu.WaitIdle();
            h.Emu.Gpu.Backend = null;
            renderer.Dispose();
        }
    }
}
