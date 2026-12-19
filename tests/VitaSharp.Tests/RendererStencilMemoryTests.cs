using System.Buffers.Binary;
using System.Reflection;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Gxm.Shader;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Memory;
using VitaSharp.Renderer.Vulkan;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// A separate stencil plane (S8) that a fragment program stores to and the next scene force-loads
/// (VulkanRenderer.StencilMemory.cs): Killzone Mercenary's light shafts. One scene's program writes a class of 0-3 per
/// pixel into the plane's memory, the next scene loads the surface and draws one quad per class with the stencil test
/// EQUAL. Before, the stores never reached the stencil image and only the class 0 quad drew, everywhere. Also the order
/// of the tests and the stores: a fragment that fails the stencil test must not store. And what else reaches that
/// memory around the stores: transfers, the CPU, a colour surface, a stencil texture, another use of the memory; and
/// stores addressed by the pixel's position below native scale.
/// </summary>
[Collection("guest")]
public sealed class RendererStencilMemoryTests(GuestMemoryFixture fx)
{
    private const int W = 64;
    private const int H = 64;
    private const int Classes = 4;
    private const uint PlaneBytes = W * H;
    /// <summary>Above the mapped-slot threshold: the buffer is read and written in place.</summary>
    private const uint BufferBytes = 0x40000;
    /// <summary>INT8 stores of one program (their index has 7 bits): two rows of the plane.</summary>
    private const uint StoresPerProgram = 128;
    private const uint FormatS8 = 0x00022000;
    private const uint Linear = 0;
    private const uint DepthAlways = 0x01C00000;
    private const uint StencilEqual = 2u << 25;
    private const uint StencilAlways = 7u << 25;
    private const uint ForceLoad = 2;
    private const uint ForceStore = 4;
    private const uint OutputUchar4 = 1;
    /// <summary>ShaderOptions.EarlyTestsWithStores (a literal: the test compiles without the fix).</summary>
    private const ulong EarlyTestsWithStores = 1ul << 13;
    /// <summary>ShaderOptions.PixelPositionRegisters.</summary>
    private const ulong PixelPositionRegisters = ShaderOptions.PixelPositionRegisters;
    private const string Mad32Pattern = "11010ppp-nssdercbooo00iga0000kttffhhjjjjjjjlllllllmmmmmmmqqqqqqq";
    private const string VldstPattern = "111oopppsnmycrbakkkkddeetgffihjlqquuvvvvvvvwwwwwwwxxxxxxxzzzzzzz";
    private const string KillPattern = "11111001--11000000000pp0000001101111----------------------------";
    private const string DepthfPattern = "11111011s-11recb----npp---tffa--kkddggggggghhhhhhhiiiiiiijjjjjjj";

    private static readonly (byte Red, byte Green, byte Blue)[] s_classColours = [(0xFF, 0, 0), (0, 0xFF, 0), (0, 0, 0xFF), (0xFF, 0xFF, 0)];

    private readonly record struct Picture(byte[] Rgb, int Width, int Height);

    /// <summary>
    /// Frame 0 only uses the surface (the renderer learns where the plane lies). Frames 1 and 2 store four bands of
    /// classes, turned by one band per frame, then load the plane and draw each class in its colour. Frame 3 loads the
    /// plane again without new stores: it reads what frame 2's scene stored back.
    /// </summary>
    [SoftwareVulkanTheory]
    [InlineData(1f, null)]
    [InlineData(0.75f, null)]
    [InlineData(2f, null)]
    [InlineData(1f, "+TileBased")]
    [InlineData(0.75f, "+TileBased")]
    public void AStencilPlaneAProgramStoredToIsLoadedByTheNextScene(float scale, string? gpuQuirks)
    {
        string report = "";
        List<Picture> pictures = Run($"stencilmem{scale}{gpuQuirks}", scale, gpuQuirks, (harness, workload) =>
        {
            uint plane = fx.Memory.Alloc(BufferBytes + PlaneBytes, "stencilplane", MemoryRegion.Cdram);
            uint colours = fx.Memory.Alloc(BufferBytes + 0x1000, "stencilcolours", MemoryRegion.User);
            try
            {
                GuestMemory.Fill(plane, 0, BufferBytes + PlaneBytes);
                WriteClassColours(colours);
                Gxm gxm = harness.Module<Gxm>();
                uint surface = StencilSurface(harness, gxm, plane);
                uint reading = workload.CreateFragmentProgram(RendererMemoryStoreTests.ReadingGxp(0), OutputUchar4);
                uint[] storing = ClassPrograms(workload);
                uint corner = CornerTriangle(harness);

                DrawClasses(harness, gxm, workload, surface, reading, colours);
                for (int turn = 1; turn <= 2; turn++)
                {
                    StoreBands(gxm, workload, storing, corner, plane, turn);
                    Invoke(gxm, "sceGxmDepthStencilSurfaceSetForceLoadMode", surface, ForceLoad);
                    Invoke(gxm, "sceGxmDepthStencilSurfaceSetForceStoreMode", surface, ForceStore);
                    DrawClasses(harness, gxm, workload, surface, reading, colours);
                }

                DrawClasses(harness, gxm, workload, surface, reading, colours);
            }
            finally
            {
                harness.Emu.Gpu.WaitIdle();
                fx.Memory.Free(colours);
                fx.Memory.Free(plane);
            }
        }, renderer => report = SeedReport(renderer));

        Assert.Equal(4, pictures.Count);
        string setup = $"scale {scale}, GPU quirks {gpuQuirks ?? "of the device"}";
        AssertBands(pictures[1], 1, $"{setup}, first frame with stores");
        AssertBands(pictures[2], 2, $"{setup}, second frame with stores");
        AssertBands(pictures[3], 2, $"{setup}, the frame after, without stores");
        int resampled = scale == 1f ? 0 : 2;
        Assert.Contains($"stencil planes programs stored to: 2 scenes stored, 2 loaded ({resampled} resampled), 0 not loaded", report, StringComparison.Ordinal);
        // the image covers the whole plane: nothing is uploaded from guest memory under the stores
        Assert.Contains("0 not loaded, 0 replaced, 0 KB of guest memory", report, StringComparison.Ordinal);
    }

    /// <summary>At native scale the image is copied for the stores too: a tiler must go on storing its stencil at a
    /// scene's end, as it does for the copy of a scaled image.</summary>
    [SoftwareVulkanTheory]
    [InlineData(1f)]
    [InlineData(0.75f)]
    public void TheImageUnderTheStoresCountsAsRead(float scale)
    {
        List<bool> read = [];
        RunOverPlane($"stencilmemread{scale}", scale, PlaneBytes, setup =>
        {
            DrawClasses(setup);
            StoreBands(setup, 1);
            EndAndPresentEmpty(setup);
        }, renderer =>
        {
            var targets = (System.Collections.IDictionary)Field(renderer, "_depthTargets");
            foreach (object target in targets.Values)
            {
                if ((uint)target.GetType().GetField("StencilAddress")!.GetValue(target)! != 0)
                {
                    read.Add((bool)target.GetType().GetField("EverRead")!.GetValue(target)!);
                }
            }
        });

        Assert.True(Assert.Single(read), $"scale {scale}: the surface's image was copied under the stores and is not marked as read");
    }

    /// <summary>
    /// Guest memory written after the surface's last scene is the plane's content: programs that store half of the plane
    /// leave the other half as written (before: as the older image had it). Written after the stores it replaces them
    /// where it was written and nowhere else: a transfer of one band keeps the other three, the CPU writing the whole
    /// plane leaves none.
    /// </summary>
    [SoftwareVulkanTheory]
    [InlineData(1f, false, false)]
    [InlineData(1f, true, false)]
    [InlineData(1f, false, true)]
    [InlineData(1f, true, true)]
    [InlineData(0.75f, false, true)]
    [InlineData(0.75f, true, false)]
    [InlineData(0.75f, true, true)]
    [InlineData(2f, false, true)]
    [InlineData(2f, true, true)]
    public void GuestMemoryWrittenAroundTheStoresStays(float scale, bool transfer, bool afterTheStores)
    {
        const uint Written = 3;
        List<Picture> pictures = RunOverPlane($"stencilmemguest{scale}{transfer}{afterTheStores}", scale, PlaneBytes, setup =>
        {
            DrawClasses(setup);
            StoreBands(setup, 1);
            LoadAndStoreFromNowOn(setup);
            DrawClasses(setup);
            if (afterTheStores)
            {
                StoreBands(setup, 2);
                if (transfer)
                {
                    TransferFill(setup, Written, H / Classes * 3, H / Classes);
                }
                else
                {
                    GuestMemory.Fill(setup.Plane, (byte)Written, PlaneBytes);
                }
            }
            else
            {
                if (transfer)
                {
                    TransferFill(setup, Written, 0, H);
                }
                else
                {
                    GuestMemory.Fill(setup.Plane, (byte)Written, PlaneBytes);
                }

                StoreBands(setup, 2, bands: 2);
            }

            DrawClasses(setup);
        });

        Assert.Equal(3, pictures.Count);
        int[] want = !afterTheStores ? [2, 3, 3, 3] : transfer ? [2, 3, 0, 3] : [3, 3, 3, 3];
        AssertBands(pictures[2], want, $"scale {scale}, {(transfer ? "transfer" : "CPU")} {(afterTheStores ? "after" : "before")} the stores");
    }

    /// <summary>A transfer writes its rectangle and nothing else: the columns beside it and the rows above and below keep
    /// the stores.</summary>
    [SoftwareVulkanTheory]
    [InlineData(1f, false)]
    [InlineData(1f, true)]
    [InlineData(0.75f, false)]
    [InlineData(2f, true)]
    public void ATransferReplacesOnlyItsRectangle(float scale, bool copy)
    {
        const int Left = 16;
        const int Top = 20;
        const int Side = 24;
        const uint Written = 1;
        const int Turn = 2;
        List<Picture> pictures = RunOverPlane($"stencilmemrect{scale}{copy}", scale, PlaneBytes, setup =>
        {
            DrawClasses(setup);
            LoadAndStoreFromNowOn(setup);
            StoreBands(setup, Turn);
            if (copy)
            {
                uint source = setup.Harness.Alloc(Side * Side);
                GuestMemory.Fill(source, (byte)Written, Side * Side);
                Assert.Equal(0, Call(setup.Gxm, "sceGxmTransferCopy", (uint)Side, (uint)Side, 0u, 0u, 0u, 0u, 0u, source, 0u, 0u, Side,
                    0u, 0u, setup.Plane, (uint)Left, (uint)Top, W, 0u, 0u, 0u));
            }
            else
            {
                Assert.Equal(0, Call(setup.Gxm, "sceGxmTransferFill", Written, 0u, setup.Plane, (uint)Left, (uint)Top, (uint)Side, (uint)Side, W, 0u, 0u, 0u));
            }

            DrawClasses(setup);
        });

        Assert.Equal(2, pictures.Count);
        Picture picture = pictures[1];
        List<string> wrong = [];
        for (int row = 2; row < H; row += 4)
        {
            for (int column = 2; column < W; column += 4)
            {
                // the middle of each 4x4 block: no border of a band or of the rectangle is nearer than two pixels
                bool inside = column >= Left && column < Left + Side && row >= Top && row < Top + Side;
                int want = inside ? (int)Written : (row * Classes / H + Turn) % Classes;
                int index = (row * picture.Height / H * picture.Width + column * picture.Width / W) * 3;
                if ((picture.Rgb[index], picture.Rgb[index + 1], picture.Rgb[index + 2]) != s_classColours[want])
                {
                    wrong.Add($"({column}, {row})");
                }
            }
        }

        Assert.True(wrong.Count == 0, $"scale {scale}, {(copy ? "copy" : "fill")}: {wrong.Count} of 256 blocks do not show their class, first {string.Join(" ", wrong.Take(8))}");
    }

    /// <summary>The CPU writes the plane and then a transfer writes a band of it, with no scene between: both stay. The
    /// two leave their marks in the same page.</summary>
    [SoftwareVulkanTheory]
    [InlineData(1f)]
    [InlineData(0.75f)]
    public void CpuWritesBeforeATransferStay(float scale)
    {
        List<Picture> pictures = RunOverPlane($"stencilmemcpufill{scale}", scale, PlaneBytes, setup =>
        {
            DrawClasses(setup);
            LoadAndStoreFromNowOn(setup);
            StoreBands(setup, 2);
            GuestMemory.Fill(setup.Plane, 1, PlaneBytes);
            TransferFill(setup, 3, H / Classes * 3, H / Classes);
            DrawClasses(setup);
        });

        Assert.Equal(2, pictures.Count);
        AssertBands(pictures[1], [1, 1, 1, 3], $"scale {scale}, the CPU and then a transfer");
    }

    /// <summary>
    /// What the CPU wrote before a scene that stores its stencil is gone once the scene ends: the bytes a program leaves
    /// alone are the scene's. <paramref name="sceneEndSweeps"/> false: nothing in the process stored to memory before
    /// (the first frame with stores of a session), so the guest takes no dirty-page sweep at a scene's end yet and the
    /// renderer's own writebacks moved the epoch between the CPU's write and its sweep. The flag is static: without this
    /// test only the first storing test of a run was in that state.
    /// </summary>
    [SoftwareVulkanTheory]
    [InlineData(1f, false)]
    [InlineData(0.75f, false)]
    [InlineData(1f, true)]
    [InlineData(0.75f, true)]
    public void CpuWritesBeforeTheSceneDoNotComeBack(float scale, bool sceneEndSweeps)
    {
        string report = "";
        List<Picture> pictures = RunOverPlane($"stencilmemfirst{scale}{sceneEndSweeps}", scale, PlaneBytes, setup =>
        {
            GpuQueue.SceneEndSweeps = sceneEndSweeps;
            GuestMemory.Fill(setup.Plane, 3, PlaneBytes);
            Invoke(setup.Gxm, "sceGxmDepthStencilSurfaceSetForceStoreMode", setup.Surface, ForceStore);
            DrawClasses(setup);
            StoreBands(setup, 2, bands: 2);
            LoadAndStoreFromNowOn(setup);
            DrawClasses(setup);
        }, renderer => report = SeedReport(renderer));

        Assert.Equal(2, pictures.Count);
        AssertBands(pictures[1], [2, 3, 0, 0], $"scale {scale}, scene-end sweeps {sceneEndSweeps}");
        Assert.Contains("0 not loaded, 0 replaced, 0 KB of guest memory", report, StringComparison.Ordinal);
    }

    /// <summary>A scene without draws stores its surface too; what the CPU writes after it is newer than it.</summary>
    [SoftwareVulkanFact]
    public void CpuWritesAfterASceneWithoutDrawsStay()
    {
        List<Picture> pictures = RunOverPlane("stencilmemempty", 1f, PlaneBytes, setup =>
        {
            LoadAndStoreFromNowOn(setup);
            DrawClasses(setup);
            StoreBands(setup, 1);
            DrawClasses(setup);
            BeginScene(setup.Gxm, setup.Workload, setup.Surface);
            EndAndPresent(setup.Harness, setup.Gxm, setup.Workload);
            GuestMemory.Fill(setup.Plane, 3, PlaneBytes);
            StoreBands(setup, 2, bands: 2);
            DrawClasses(setup);
        });

        AssertBands(pictures[^1], [2, 3, 3, 3], "the CPU after an empty scene");
    }

    /// <summary>The stores are the plane's stencil for a texture read too, also when the stencil texture was made from
    /// the image before them.</summary>
    [SoftwareVulkanTheory]
    [InlineData(1f)]
    [InlineData(0.75f)]
    [InlineData(2f)]
    public void AStencilTextureReadsTheStores(float scale)
    {
        const uint Step = 40;
        const uint FormatU8RRRR = 0x3000;
        List<Picture> pictures = RunOverPlane($"stencilmemtex{scale}", scale, PlaneBytes, setup =>
        {
            uint texture = setup.Harness.Alloc(16);
            Assert.Equal(0, Call(setup.Gxm, "sceGxmTextureInitLinear", texture, setup.Plane, FormatU8RRRR, (uint)W, (uint)H, 1u));
            uint[] levels = ClassPrograms(setup.Workload, Step);
            DrawClasses(setup);
            SetStencil(setup.Gxm, setup.Workload, StencilAlways, 0);
            setup.Workload.RunWith(setup.Workload.Fp, texture);
            StoreBands(setup with { Storing = levels }, 1);
            setup.Workload.RunWith(setup.Workload.Fp, texture);
        });

        Assert.Equal(3, pictures.Count);
        AssertRed(pictures[1], [0, 0, 0, 0], $"scale {scale}, before the stores");
        AssertRed(pictures[2], [(int)Step, 2 * (int)Step, 3 * (int)Step, 0], $"scale {scale}, after the stores");
    }

    /// <summary>A colour surface used the memory first, then it became the stencil plane: what programs store is the
    /// plane's, not the old colour surface's.</summary>
    [SoftwareVulkanTheory]
    [InlineData(1f)]
    [InlineData(0.75f)]
    [InlineData(2f)]
    public void AnOlderColourSurfaceDoesNotHideThePlane(float scale)
    {
        List<Picture> pictures = RunOverPlane($"stencilmemcolour{scale}", scale, PlaneBytes, setup =>
        {
            uint colour = setup.Harness.Alloc(0x40);
            Assert.Equal(0, Call(setup.Gxm, "sceGxmColorSurfaceInit", colour, 0u, 0u, 0u, 0u, (uint)W, (uint)H, (uint)W, setup.Plane));
            RendererTextureTests.Workload workload = setup.Workload;
            Assert.Equal(0, Call(setup.Gxm, "sceGxmBeginScene", workload.Ctx, 0u, workload.Rt, 0u, 0u, 0u, colour, 0u));
            SetStencil(setup.Gxm, workload, StencilAlways, 0);
            Draw(setup.Gxm, workload, workload.Verts, setup.Reading, setup.Colours);
            Assert.Equal(0, Call(setup.Gxm, "sceGxmEndScene", workload.Ctx, 0u, 0u));
            DrawClasses(setup);
            StoreBands(setup, 1);
            LoadAndStoreFromNowOn(setup);
            DrawClasses(setup);
        });

        Assert.Equal(2, pictures.Count);
        AssertBands(pictures[1], Turned(1), $"scale {scale}, after a colour surface at the plane's address");
    }

    /// <summary>The memory of a surface no scene uses any more is ordinary memory: a program that stores there finds
    /// what the CPU put there since, not the old stencil. The plane has eight pages and the new use lies in the first
    /// one, which the CPU-write check leaves out as shared.</summary>
    [SoftwareVulkanTheory]
    [InlineData(1f, 40)]
    [InlineData(2f, 40)]
    public void AnOldPlanesMemoryIsOrdinaryMemoryAgain(float scale, int presents)
    {
        const uint Stride = 512;
        byte[] memory = new byte[8];
        RunOverPlane($"stencilmemold{scale}", scale, Stride * H, setup =>
        {
            DrawClasses(setup);
            for (int present = 0; present < presents; present++)
            {
                BeginScene(setup.Gxm, setup.Workload, 0);
                EndAndPresent(setup.Harness, setup.Gxm, setup.Workload);
            }

            GuestMemory.Fill(setup.Plane, 0x11, BufferBytes);
            uint storing = setup.Workload.CreateFragmentProgram(RendererMemoryStoreTests.StoringGxp(), 0);
            BeginScene(setup.Gxm, setup.Workload, 0);
            SetStencil(setup.Gxm, setup.Workload, StencilAlways, 0);
            Draw(setup.Gxm, setup.Workload, setup.Workload.Verts, storing, setup.Plane);
            EndAndPresent(setup.Harness, setup.Gxm, setup.Workload);
            GuestMemory.ReadSpan(setup.Plane, memory.Length).CopyTo(memory);
        }, stride: Stride);

        Assert.Equal("0000E040112A1500", Convert.ToHexString(memory));
    }

    /// <summary>A plane programs stored to, freed and allocated again: the memory is its new owner's, and a program reads
    /// what the CPU wrote there, also when the GPU worker is behind and the CPU writes the memory once more after the
    /// scene's end (a page remembers its last write only). The scene over the new memory has no stencil surface.</summary>
    [SoftwareVulkanTheory]
    [InlineData(1f, false)]
    [InlineData(1f, true)]
    [InlineData(2f, false)]
    [InlineData(2f, true)]
    public void AFreedPlanesMemoryIsItsNewOwners(float scale, bool workerBehind)
    {
        List<Picture> pictures = RunOverPlane($"stencilmemfree{scale}{workerBehind}", scale, 0, setup =>
        {
            DrawClasses(setup);
            StoreBands(setup, 1);
            EndAndPresentEmpty(setup);
            using ManualResetEventSlim released = new(!workerBehind);
            setup.Harness.Emu.Gpu.Submit(new CallbackCommand { Action = released.Wait });
            fx.Memory.Free(setup.Plane);
            Assert.Equal(setup.Plane, fx.Memory.Alloc(BufferBytes, "stencilplane", MemoryRegion.Cdram));
            GuestMemory.Fill(setup.Plane, 0x44, BufferBytes);
            BeginScene(setup.Gxm, setup.Workload, 0);
            SetStencil(setup.Gxm, setup.Workload, StencilAlways, 0);
            Draw(setup.Gxm, setup.Workload, setup.Workload.Verts, setup.Reading, setup.Plane);
            Assert.Equal(0, Call(setup.Gxm, "sceGxmEndScene", setup.Workload.Ctx, 0u, 0u));
            setup.Harness.Emu.Gpu.Submit(new PresentCommand { Frame = new DisplayFrame(setup.Workload.Data, W, W, H, DisplayPixelFormat.A8B8G8R8) });
            GuestMemory.Fill(setup.Plane, 0x44, BufferBytes);
            BeginScene(setup.Gxm, setup.Workload, 0); // its end sweeps the second write
            Assert.Equal(0, Call(setup.Gxm, "sceGxmEndScene", setup.Workload.Ctx, 0u, 0u));
            released.Set();
            setup.Harness.Emu.Gpu.WaitIdle();
        });

        Assert.Equal(3, pictures.Count);
        int wrong = pictures[2].Rgb.Count(value => value != 0x44);
        Assert.True(wrong == 0, $"scale {scale}, worker behind {workerBehind}: {wrong} of {pictures[2].Rgb.Length} bytes are not the new owner's; first pixel {pictures[2].Rgb[0]:X2} {pictures[2].Rgb[1]:X2} {pictures[2].Rgb[2]:X2}");
    }

    /// <summary>More surfaces than the renderer remembers: the stores of one not loaded yet stay.</summary>
    [SoftwareVulkanFact]
    public void ManySurfacesDoNotDropStoresNotLoadedYet()
    {
        const uint Others = 70;
        List<Picture> pictures = RunOverPlane("stencilmemmany", 1f, PlaneBytes * (Others + 1), setup =>
        {
            DrawClasses(setup);
            StoreBands(setup, 1);
            for (uint other = 1; other <= Others; other++)
            {
                uint surface = StencilSurface(setup.Harness, setup.Gxm, setup.Plane + BufferBytes + other * PlaneBytes, W);
                BeginScene(setup.Gxm, setup.Workload, surface);
                Assert.Equal(0, Call(setup.Gxm, "sceGxmEndScene", setup.Workload.Ctx, 0u, 0u));
            }

            LoadAndStoreFromNowOn(setup);
            DrawClasses(setup);
        });

        Assert.Equal(2, pictures.Count);
        AssertBands(pictures[1], Turned(1), $"{Others} other surfaces between the stores and the load");
    }

    /// <summary>Stores into a plane outside CDRAM are not loaded back: the report counts them (one warning in the log)
    /// instead of saying nothing.</summary>
    [SoftwareVulkanFact]
    public void StoresIntoAPlaneOutsideCdramAreReported()
    {
        string report = "";
        RunOverPlane("stencilmemuser", 1f, PlaneBytes, setup =>
        {
            DrawClasses(setup);
            StoreBands(setup, 1);
            EndAndPresentEmpty(setup);
        }, renderer => report = SeedReport(renderer), region: MemoryRegion.User);

        Assert.Contains("stencil planes programs stored to: 0 scenes stored, 0 loaded (0 resampled), 1 not loaded", report, StringComparison.Ordinal);
    }

    /// <summary>
    /// A program that stores one byte per 16-pixel tile, addressed by the tile's number (global register 43): all 16
    /// tiles of the 64x64 surface are stored at every internal resolution. Below native scale the surface's image had
    /// fewer pixels than the guest's and the last tiles were never stored; its target is kept native from its second
    /// scene on, so the first scene's stores are not looked at.
    /// </summary>
    [SoftwareVulkanTheory]
    [InlineData(1f)]
    [InlineData(0.75f)]
    [InlineData(0.5f)]
    [InlineData(2f)]
    public void StoresAddressedByThePixelPositionCoverTheSurface(float scale)
    {
        const int Tiles = W / 16;
        byte[] memory = new byte[Tiles * 256];
        string report = "";
        RunOverPlane($"stencilmemtile{scale}", scale, PlaneBytes, setup =>
        {
            uint storing = setup.Workload.CreateFragmentProgram(StoringPerTileGxp(), 0);
            for (int frame = 0; frame < 3; frame++)
            {
                GuestMemory.Fill(setup.Plane, 0x11, BufferBytes);
                BeginScene(setup.Gxm, setup.Workload, 0);
                SetStencil(setup.Gxm, setup.Workload, StencilAlways, 0);
                Draw(setup.Gxm, setup.Workload, setup.Workload.Verts, storing, setup.Plane);
                EndAndPresent(setup.Harness, setup.Gxm, setup.Workload);
            }

            GuestMemory.ReadSpan(setup.Plane, memory.Length).CopyTo(memory);
        }, renderer => report = ScaleReport(renderer));

        List<string> missing = [];
        for (int tileY = 0; tileY < Tiles; tileY++)
        {
            for (int tileX = 0; tileX < Tiles; tileX++)
            {
                if (memory[tileY * 256 + tileX] != 0x2A)
                {
                    missing.Add($"({tileX}, {tileY})");
                }
            }
        }

        Assert.True(missing.Count == 0, $"scale {scale}: no store from {missing.Count} of {Tiles * Tiles} tiles: {string.Join(" ", missing)}");
        Assert.Equal(scale < 1f, report.Contains("(1 targets kept native)", StringComparison.Ordinal));
    }

    /// <summary>Neighbours: a storing program that does not read the pixel's position leaves its target at the internal
    /// resolution, and a target that becomes native keeps the pixels it had.</summary>
    [SoftwareVulkanTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void OnlyTargetsStoredByPixelPositionBecomeNative(bool byPosition)
    {
        string report = "";
        List<Picture> pictures = RunOverPlane($"stencilmemnative{byPosition}", 0.75f, PlaneBytes, setup =>
        {
            byte[] gxp = byPosition ? StoringPerTileGxp() : RendererMemoryStoreTests.StoringGxp();
            uint storing = setup.Workload.CreateFragmentProgram(gxp, 0);
            BeginScene(setup.Gxm, setup.Workload, 0);
            SetStencil(setup.Gxm, setup.Workload, StencilAlways, 0);
            Draw(setup.Gxm, setup.Workload, setup.Workload.Verts, setup.Reading, setup.Colours + 2 * 16);
            EndAndPresent(setup.Harness, setup.Gxm, setup.Workload);
            for (int frame = 0; frame < 2; frame++)
            {
                BeginScene(setup.Gxm, setup.Workload, 0);
                Draw(setup.Gxm, setup.Workload, setup.Corner, storing, setup.Plane);
                EndAndPresent(setup.Harness, setup.Gxm, setup.Workload);
            }
        }, renderer => report = ScaleReport(renderer));

        Assert.Equal(byPosition, report.Contains("kept native", StringComparison.Ordinal));
        Assert.Equal(3, pictures.Count);
        Picture picture = pictures[2];
        int far = (picture.Height * 3 / 4 * picture.Width + picture.Width * 3 / 4) * 3;
        Assert.Equal(s_classColours[2], (picture.Rgb[far], picture.Rgb[far + 1], picture.Rgb[far + 2]));
    }

    /// <summary>The F8 capture's targets/ has the plane a program stored to, as a picture and as samples per value.</summary>
    [SoftwareVulkanFact]
    public void TheF8CaptureHasThePlaneAProgramStoredTo()
    {
        MethodInfo? dump = typeof(VulkanRenderer).GetMethod("DumpStencilPlanes", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.True(dump != null, "the capture does not write the stencil planes");
        string folder = Path.Combine(Path.GetTempPath(), "vitasharp-stencildump-" + Guid.NewGuid().ToString("N"));
        uint address = 0;
        try
        {
            RunOverPlane("stencilmemf8", 1f, PlaneBytes, setup =>
            {
                address = setup.Plane;
                DrawClasses(setup);
                StoreBands(setup, 1);
                EndAndPresentEmpty(setup);
            }, renderer => typeof(VulkanRenderer).GetMethod("DumpAllTargets", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(renderer, [folder, null]));

            string line = Assert.Single(File.ReadAllLines(Path.Combine(folder, "targets.txt")), text => text.StartsWith("stencil plane", StringComparison.Ordinal));
            Assert.Equal($"stencil plane 0x{address:X8} {W}x{H} stored by programs, samples per value: 0:1024 1:1024 2:1024 3:1024", line);
            Assert.True(File.Exists(Path.Combine(folder, $"stencil_{address:X8}_{W}x{H}.png")));
        }
        finally
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, true);
            }
        }
    }

    /// <summary>Each pixel shows the byte of the tile register a pack asks for (G43: byte 0 the tile's x, byte 1 its y,
    /// nothing above), on a target with 4x4 tiles: only where x = y could one pass for the other.</summary>
    [SoftwareVulkanTheory]
    [InlineData(0u)]
    [InlineData(1u)]
    [InlineData(2u)]
    public void APackShowsTheByteOfTheTileItAsksFor(uint component)
    {
        const int TileSize = 16;
        ulong[] code = [GlobalRegisterPixelTests.PackGlobal(43, 0, component), RendererMemoryStoreTests.s_movPa0ToO0];
        List<Picture> pictures = RunOverPlane($"stencilmemtile{component}", 1f, PlaneBytes, setup =>
        {
            uint tile = setup.Workload.CreateFragmentProgram(RendererMemoryStoreTests.BufferProgramGxp(code, nativeColour: true), OutputUchar4);
            BeginScene(setup.Gxm, setup.Workload, 0);
            SetStencil(setup.Gxm, setup.Workload, StencilAlways, 0);
            Draw(setup.Gxm, setup.Workload, setup.Workload.Verts, tile, setup.Colours);
            EndAndPresent(setup.Harness, setup.Gxm, setup.Workload);
        });

        Picture picture = Assert.Single(pictures);
        List<string> wrong = [];
        for (int tileY = 0; tileY < H / TileSize; tileY++)
        {
            for (int tileX = 0; tileX < W / TileSize; tileX++)
            {
                int pixel = (tileY * TileSize + TileSize / 2) * picture.Width + tileX * TileSize + TileSize / 2;
                int want = component == 0 ? tileX : component == 1 ? tileY : 0;
                int got = picture.Rgb[pixel * 3];
                if (got != want)
                {
                    wrong.Add($"tile ({tileX}, {tileY}) shows {got}, want {want}");
                }
            }
        }

        Assert.True(wrong.Count == 0, $"byte {component} of G43: {wrong.Count} of 16 tiles wrong: {string.Join("; ", wrong)}");
    }

    /// <summary>The per-tile program really reads the register the renderer looks for, and the others do not.</summary>
    [Fact]
    public void ThePerTileProgramReadsItsPosition()
    {
        GeneratedShader perTile = ShaderGenerator.Generate(new GxpProgram(StoringPerTileGxp(), 0x81000000), new ShaderHints([], [], 0, false, 0));
        Assert.True(perTile.WritesMemory);
        Assert.Contains(43, perTile.GlobalRegistersRead);
        Assert.NotEqual(0ul, perTile.OptionsRead & perTile.OptionValues & PixelPositionRegisters);

        GeneratedShader plain = Translate([RendererMemoryStoreTests.StoreImmediate(0, 0, 7)]);
        Assert.Equal(0ul, plain.OptionsRead & PixelPositionRegisters);
    }

    /// <summary>A shader pack of an older version: only the fragment programs that store and whose record predates the
    /// tests-before-stores rule are translated again.</summary>
    [Fact]
    public void OnlyOldRecordsOfStoringFragmentProgramsAreTranslatedAgain()
    {
        MethodInfo? predates = typeof(VulkanRenderer).GetMethod("PredatesTestsBeforeStores", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.True(predates != null, "the renderer has no check for records older than the rule");
        bool Predates(bool vertex, bool stores, ulong optionsRead) => (bool)predates!.Invoke(null, [vertex, stores, optionsRead])!;

        Assert.True(Predates(false, true, 0));
        Assert.True(Predates(false, true, PixelPositionRegisters));
        Assert.False(Predates(false, true, EarlyTestsWithStores));
        Assert.False(Predates(false, false, 0));
        Assert.False(Predates(true, true, 0));
    }

    /// <summary>The F8 draw lines' tests=early|late: from the translation, and from the module of a cached shader.</summary>
    [Fact]
    public void TheF8KnowsWhetherAStoringShaderTestsFirst()
    {
        PropertyInfo? testsEarly = typeof(GeneratedShader).GetProperty("TestsEarly");
        MethodInfo? method = typeof(VulkanRenderer).GetMethod("SpirvTestsEarly", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.True(testsEarly != null && method != null, "the order of the tests and the stores is not recorded");
        ulong store = RendererMemoryStoreTests.StoreImmediate(0, 0, 7);
        Assert.True((bool)testsEarly.GetValue(Translate([store]))!);
        Assert.False((bool)testsEarly.GetValue(Translate([store, UsseEncoding.Encode(KillPattern)]))!);

        SpirvCheck check = method.CreateDelegate<SpirvCheck>();
        uint[] header = [0x07230203, 0x00010000, 0, 8, 0];
        uint[] capability = [2u << 16 | 17, 1];
        uint[] originUpperLeft = [3u << 16 | 16, 4, 7];
        uint[] early = [3u << 16 | 16, 4, 9];
        uint[] function = [5u << 16 | 54, 2, 4, 0, 3];
        Assert.True(check(Words([.. header, .. capability, .. originUpperLeft, .. early, .. function])));
        Assert.False(check(Words([.. header, .. capability, .. originUpperLeft, .. function])));
        Assert.False(check(Words([.. header, .. function, .. early])));
        Assert.False(check(Words(header)));
    }

    private delegate bool SpirvCheck(ReadOnlySpan<byte> spirv);

    private static byte[] Words(uint[] words)
    {
        byte[] bytes = new byte[words.Length * 4];
        for (int index = 0; index < words.Length; index++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(index * 4), words[index]);
        }

        return bytes;
    }

    /// <summary>Neighbour: a scene that does not force-load the surface starts from its background stencil, whatever a
    /// program stored in the plane.</summary>
    [SoftwareVulkanTheory]
    [InlineData(1f)]
    [InlineData(0.75f)]
    public void ASceneThatDoesNotLoadKeepsTheBackgroundStencil(float scale)
    {
        List<Picture> pictures = Run($"stencilmembg{scale}", scale, null, (harness, workload) =>
        {
            uint plane = fx.Memory.Alloc(BufferBytes + PlaneBytes, "stencilplane", MemoryRegion.Cdram);
            uint colours = fx.Memory.Alloc(BufferBytes + 0x1000, "stencilcolours", MemoryRegion.User);
            try
            {
                GuestMemory.Fill(plane, 0, BufferBytes + PlaneBytes);
                WriteClassColours(colours);
                Gxm gxm = harness.Module<Gxm>();
                uint surface = StencilSurface(harness, gxm, plane);
                uint reading = workload.CreateFragmentProgram(RendererMemoryStoreTests.ReadingGxp(0), OutputUchar4);
                uint[] storing = ClassPrograms(workload);
                uint corner = CornerTriangle(harness);
                DrawClasses(harness, gxm, workload, surface, reading, colours);
                StoreBands(gxm, workload, storing, corner, plane, 1);
                DrawClasses(harness, gxm, workload, surface, reading, colours);
            }
            finally
            {
                harness.Emu.Gpu.WaitIdle();
                fx.Memory.Free(colours);
                fx.Memory.Free(plane);
            }
        });

        Assert.Equal(2, pictures.Count);
        Picture picture = pictures[1];
        int wrong = 0;
        for (int index = 0; index < picture.Rgb.Length; index += 3)
        {
            if ((picture.Rgb[index], picture.Rgb[index + 1], picture.Rgb[index + 2]) != s_classColours[0])
            {
                wrong++;
            }
        }

        Assert.True(wrong == 0, $"scale {scale}: {wrong} of {picture.Width * picture.Height} pixels did not test the background stencil 0");
    }

    /// <summary>The Vita tests every fragment before its program runs: one that fails the stencil test stores nothing.
    /// The control draw, whose fragments pass, stores.</summary>
    [SoftwareVulkanTheory]
    [InlineData(1u, false)]
    [InlineData(0u, true)]
    public void AFragmentThatFailsTheStencilTestStoresNothing(uint reference, bool stores)
    {
        byte[] memory = new byte[8];
        Run($"stencilmemearly{reference}", 1f, null, (harness, workload) =>
        {
            uint plane = fx.Memory.Alloc(PlaneBytes, "stencilplane", MemoryRegion.Cdram);
            uint buffer = fx.Memory.Alloc(BufferBytes, "stencilstores", MemoryRegion.Cdram);
            try
            {
                GuestMemory.Fill(plane, 0, PlaneBytes);
                GuestMemory.Fill(buffer, 0x11, BufferBytes);
                Gxm gxm = harness.Module<Gxm>();
                uint surface = StencilSurface(harness, gxm, plane);
                uint storing = workload.CreateFragmentProgram(RendererMemoryStoreTests.StoringGxp(), 0);
                BeginScene(gxm, workload, surface);
                SetStencil(gxm, workload, StencilEqual, reference);
                Draw(gxm, workload, workload.Verts, storing, buffer);
                EndAndPresent(harness, gxm, workload);
                GuestMemory.ReadSpan(buffer, memory.Length).CopyTo(memory);
            }
            finally
            {
                harness.Emu.Gpu.WaitIdle();
                fx.Memory.Free(buffer);
                fx.Memory.Free(plane);
            }
        });

        string want = stores ? "0000E040112A1500" : "1111111111111111";
        Assert.True(Convert.ToHexString(memory) == want, $"stencil 0 EQUAL {reference}: memory {Convert.ToHexString(memory)}, want {want}");
    }

    /// <summary>The shader side of the same rule, and which programs it changes: only fragment programs that store, and of
    /// those not the ones that discard or write their depth. The option is part of the cache key of the storing fragment
    /// programs alone, so no other cached shader is rebuilt.</summary>
    [Fact]
    public void OnlyStoringFragmentProgramsTestBeforeTheirStores()
    {
        ulong store = RendererMemoryStoreTests.StoreImmediate(0, 0, 7);
        GeneratedShader storing = Translate([store]);
        GeneratedShader reading = Translate([RendererMemoryStoreTests.LoadWordToPa0(0)]);
        GeneratedShader discarding = Translate([store, UsseEncoding.Encode(KillPattern)]);
        GeneratedShader writingDepth = Translate([store, UsseEncoding.Encode(DepthfPattern)]);

        Assert.True(storing.WritesMemory);
        Assert.True(SpirvModules.Read(storing).HasMode(SpirvModules.EarlyFragmentTests));
        Assert.NotEqual(0ul, storing.OptionsRead & EarlyTestsWithStores);

        Assert.False(reading.WritesMemory);
        Assert.False(SpirvModules.Read(reading).HasMode(SpirvModules.EarlyFragmentTests));
        Assert.Equal(0ul, reading.OptionsRead & EarlyTestsWithStores);

        Assert.True(discarding.WritesMemory);
        Assert.NotEmpty(SpirvModules.Read(discarding).Find(SpirvOp.Kill));
        Assert.False(SpirvModules.Read(discarding).HasMode(SpirvModules.EarlyFragmentTests));

        Assert.True(writingDepth.WritesMemory);
        Assert.True(writingDepth.WritesDepth);
        Assert.False(SpirvModules.Read(writingDepth).HasMode(SpirvModules.EarlyFragmentTests));
    }

    /// <summary>The F8 scene lines name where each scene's stencil came from; a load that missed a program's stores
    /// stands out.</summary>
    [Fact]
    public void TheSceneLinesNameTheStencilSource()
    {
        Type? source = typeof(VulkanRenderer).GetNestedType("StencilSource", BindingFlags.NonPublic);
        Assert.True(source != null, "the renderer does not record where a scene's stencil comes from");
        MethodInfo name = typeof(VulkanRenderer).GetMethod("StencilSourceName", BindingFlags.Static | BindingFlags.NonPublic)!;
        string[] names = Enum.GetValues(source).Cast<object>().Select(value => (string)name.Invoke(null, [value])!).ToArray();

        Assert.Equal(["none", "background", "image", "zero", "transfer", "shader-stores", "image(shader-stores-NOT-loaded)", "image(shader-stores-replaced)"], names);
    }

    private static GeneratedShader Translate(ulong[] code)
    {
        var program = new GxpProgram(RendererMemoryStoreTests.BufferProgramGxp(code, nativeColour: false), 0x81000000);
        return ShaderGenerator.Generate(program, new ShaderHints([], [], 0, false, 0), ShaderGenerator.CaptureDeviceOptions(), spirvDirect: true);
    }

    /// <summary>
    /// Stores the byte 0x2A at buffer + (tile x | tile y &lt;&lt; 8): I32MAD2 pa0 = pa0 * #0 + G43, I32MAD2 pa0 = pa0 * #1 +
    /// sa1 (the literal 0x10000 a VLDST register offset is based at), VLDST.U8 [sa0 + pa0] = #0x2A.
    /// </summary>
    private static byte[] StoringPerTileGxp()
    {
        byte[] gxp = RendererMemoryStoreTests.BufferProgramGxp(StorePerTileCode(), nativeColour: false);
        RendererMemoryStoreTests.OffsetLiteral(gxp, 0xE8, 0);
        return gxp;
    }

    internal static ulong[] StorePerTileCode()
    {
        ulong tile = UsseEncoding.Encode(Mad32Pattern, ('r', 1), ('c', 1), ('k', 1), ('t', 2), ('f', 2), ('h', 1), ('m', 0), ('q', 0x40 | 43));
        ulong offset = UsseEncoding.Encode(Mad32Pattern, ('r', 1), ('c', 0), ('k', 1), ('t', 2), ('f', 2), ('h', 3), ('m', 1), ('q', 1));
        ulong store = UsseEncoding.Encode(VldstPattern,
            ('o', 2), ('f', 2), ('m', 1), ('r', 1), ('h', 1), ('w', 0), ('b', 0), ('q', 2), ('x', 0), ('a', 1), ('u', 2), ('z', 0x2A));
        return [tile, offset, store];
    }

    private static object Field(VulkanRenderer renderer, string name) =>
        typeof(VulkanRenderer).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(renderer)!;

    /// <summary>The internal resolution part of the renderer's report.</summary>
    private static string ScaleReport(VulkanRenderer renderer) =>
        (string)typeof(VulkanRenderer).GetMethod("ResScaleReport", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(renderer, null)!;

    /// <summary>The depth/stencil part of the PERF gpu line.</summary>
    private static string SeedReport(VulkanRenderer renderer) =>
        (string)typeof(VulkanRenderer).GetMethod("DepthSeedReport", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(renderer, null)!;

    // ------------------------------------------------------------------ the scenes

    /// <summary>What the scenes of one test share: the plane's memory, its surface and the programs.</summary>
    private sealed record Setup(HleHarness Harness, Gxm Gxm, RendererTextureTests.Workload Workload, uint Plane, uint Surface, uint Reading, uint Colours, uint[] Storing, uint Corner);

    /// <summary>Runs <paramref name="scenes"/> over a zeroed plane followed by <paramref name="extraBytes"/> past the
    /// buffer a program declares.</summary>
    private List<Picture> RunOverPlane(string tag, float scale, uint extraBytes, Action<Setup> scenes, Action<VulkanRenderer>? inspect = null, uint stride = W, MemoryRegion region = MemoryRegion.Cdram)
    {
        return Run(tag, scale, null, (harness, workload) =>
        {
            uint plane = fx.Memory.Alloc(BufferBytes + extraBytes, "stencilplane", region);
            uint colours = fx.Memory.Alloc(BufferBytes + 0x1000, "stencilcolours", MemoryRegion.User);
            try
            {
                GuestMemory.Fill(plane, 0, BufferBytes + extraBytes);
                WriteClassColours(colours);
                Gxm gxm = harness.Module<Gxm>();
                uint surface = StencilSurface(harness, gxm, plane, stride);
                uint reading = workload.CreateFragmentProgram(RendererMemoryStoreTests.ReadingGxp(0), OutputUchar4);
                scenes(new Setup(harness, gxm, workload, plane, surface, reading, colours, ClassPrograms(workload), CornerTriangle(harness)));
            }
            finally
            {
                harness.Emu.Gpu.WaitIdle();
                fx.Memory.Free(colours);
                fx.Memory.Free(plane);
            }
        }, inspect);
    }

    private static void DrawClasses(Setup setup) =>
        DrawClasses(setup.Harness, setup.Gxm, setup.Workload, setup.Surface, setup.Reading, setup.Colours);

    private static void StoreBands(Setup setup, int turn, uint bands = Classes) =>
        StoreBands(setup.Gxm, setup.Workload, setup.Storing, setup.Corner, setup.Plane, turn, bands);

    private static void LoadAndStoreFromNowOn(Setup setup)
    {
        Invoke(setup.Gxm, "sceGxmDepthStencilSurfaceSetForceLoadMode", setup.Surface, ForceLoad);
        Invoke(setup.Gxm, "sceGxmDepthStencilSurfaceSetForceStoreMode", setup.Surface, ForceStore);
    }

    /// <summary>sceGxmTransferFill of rows of the plane with a byte (SCE_GXM_TRANSFER_FORMAT_U8_R).</summary>
    private static void TransferFill(Setup setup, uint value, int firstRow, int rows) =>
        Assert.Equal(0, Call(setup.Gxm, "sceGxmTransferFill", value, 0u, setup.Plane, 0u, (uint)firstRow, (uint)W, (uint)rows, W, 0u, 0u, 0u));

    /// <summary>A scene without draws, and a present.</summary>
    private static void EndAndPresentEmpty(Setup setup)
    {
        BeginScene(setup.Gxm, setup.Workload, 0);
        EndAndPresent(setup.Harness, setup.Gxm, setup.Workload);
    }

    private static void WriteClassColours(uint colours)
    {
        for (int index = 0; index < Classes; index++)
        {
            (byte red, byte green, byte blue) = s_classColours[index];
            GuestMemory.W32(colours + (uint)index * 16, 0xFF000000u | (uint)blue << 16 | (uint)green << 8 | red);
        }
    }

    /// <summary>An S8 surface over <paramref name="plane"/>, linear, with neither force load nor force store.</summary>
    private static uint StencilSurface(HleHarness harness, Gxm gxm, uint plane, uint stride = W)
    {
        uint surface = harness.Alloc(0x20);
        Assert.Equal(0, Call(gxm, "sceGxmDepthStencilSurfaceInit", surface, FormatS8, Linear, stride, 0u, plane));
        Invoke(gxm, "sceGxmDepthStencilSurfaceSetBackgroundStencil", surface, 0u);
        return surface;
    }

    /// <summary>Per class, the program that stores it (times <paramref name="step"/>) into two rows of the plane.</summary>
    private static uint[] ClassPrograms(RendererTextureTests.Workload workload, uint step = 1)
    {
        uint[] programs = new uint[Classes];
        for (uint value = 0; value < Classes; value++)
        {
            ulong[] code = new ulong[StoresPerProgram];
            for (uint index = 0; index < StoresPerProgram; index++)
            {
                code[index] = RendererMemoryStoreTests.StoreImmediate(2, index, value * step);
            }

            programs[value] = workload.CreateFragmentProgram(RendererMemoryStoreTests.BufferProgramGxp(code, nativeColour: false), 0);
        }

        return programs;
    }

    /// <summary>A triangle over the surface's corner: each store draw repeats its stores for a few pixels only.</summary>
    private static uint CornerTriangle(HleHarness harness)
    {
        uint vertices = harness.Alloc(48);
        float[] values = [-1f, -1f, 0.5f, 1f, -0.5f, -1f, 0.5f, 1f, -1f, -0.5f, 0.5f, 1f];
        for (int index = 0; index < values.Length; index++)
        {
            GuestMemory.Write(vertices + (uint)index * 4, values[index]);
        }

        return vertices;
    }

    /// <summary>The scene without depth/stencil surface whose programs store band b = class (b + turn) % 4, the first
    /// <paramref name="bands"/> bands only.</summary>
    private static void StoreBands(Gxm gxm, RendererTextureTests.Workload workload, uint[] storing, uint corner, uint plane, int turn, uint bands = Classes)
    {
        BeginScene(gxm, workload, 0);
        SetStencil(gxm, workload, StencilAlways, 0);
        uint pieces = PlaneBytes / StoresPerProgram;
        for (uint piece = 0; piece < pieces * bands / Classes; piece++)
        {
            uint band = piece * Classes / pieces;
            uint value = (band + (uint)turn) % Classes;
            Draw(gxm, workload, corner, storing[value], plane + piece * StoresPerProgram);
        }

        Assert.Equal(0, Call(gxm, "sceGxmEndScene", workload.Ctx, 0u, 0u));
    }

    /// <summary>The scene with the stencil surface: one full-screen draw per class, EQUAL, in the class's colour.</summary>
    private static void DrawClasses(HleHarness harness, Gxm gxm, RendererTextureTests.Workload workload, uint surface, uint reading, uint colours)
    {
        BeginScene(gxm, workload, surface);
        for (uint value = 0; value < Classes; value++)
        {
            SetStencil(gxm, workload, StencilEqual, value);
            Draw(gxm, workload, workload.Verts, reading, colours + value * 16);
        }

        EndAndPresent(harness, gxm, workload);
    }

    private static void BeginScene(Gxm gxm, RendererTextureTests.Workload workload, uint surface)
    {
        Assert.Equal(0, Call(gxm, "sceGxmBeginScene", workload.Ctx, 0u, workload.Rt, 0u, 0u, 0u, workload.Color, surface));
    }

    private static void SetStencil(Gxm gxm, RendererTextureTests.Workload workload, uint function, uint reference)
    {
        Invoke(gxm, "sceGxmSetFrontStencilFunc", workload.Ctx, function, 0u, 0u, 0u, 7u, 0xFFu);
        Invoke(gxm, "sceGxmSetFrontStencilRef", workload.Ctx, reference);
    }

    private static void Draw(Gxm gxm, RendererTextureTests.Workload workload, uint vertices, uint fragmentProgram, uint buffer)
    {
        Invoke(gxm, "sceGxmSetVertexProgram", workload.Ctx, workload.Vp);
        Invoke(gxm, "sceGxmSetFragmentProgram", workload.Ctx, fragmentProgram);
        Invoke(gxm, "sceGxmSetFrontDepthFunc", workload.Ctx, DepthAlways);
        Invoke(gxm, "sceGxmSetCullMode", workload.Ctx, 0u);
        Assert.Equal(0, Call(gxm, "sceGxmSetVertexStream", workload.Ctx, 0u, vertices));
        Assert.Equal(0, Call(gxm, "sceGxmSetFragmentUniformBuffer", workload.Ctx, 0u, buffer));
        Assert.Equal(0, Call(gxm, "sceGxmDraw", workload.Ctx, 0u, 0u, workload.Idx, 3u));
    }

    private static void EndAndPresent(HleHarness harness, Gxm gxm, RendererTextureTests.Workload workload)
    {
        Assert.Equal(0, Call(gxm, "sceGxmEndScene", workload.Ctx, 0u, 0u));
        harness.Emu.Gpu.Submit(new PresentCommand { Frame = new DisplayFrame(workload.Data, W, W, H, DisplayPixelFormat.A8B8G8R8) });
        Assert.Equal(0, Call(gxm, "sceGxmFinish", workload.Ctx));
        harness.Emu.Gpu.WaitIdle();
    }

    // ------------------------------------------------------------------ the pictures

    private static int[] Turned(int turn)
    {
        int[] classes = new int[Classes];
        for (int band = 0; band < Classes; band++)
        {
            classes[band] = (band + turn) % Classes;
        }

        return classes;
    }

    private static void AssertBands(Picture picture, int turn, string setup) => AssertBands(picture, Turned(turn), setup);

    /// <summary>Every band's red channel is the level stored there. The workload's texture coordinate is the vertex
    /// position (v = 1 at the top of the picture, 0 in the middle, -1 at the bottom) and sceGxmTextureInitLinear clamps:
    /// the upper half of the picture shows the whole texture, its last row first, and the lower half only its first row.
    /// Each band is read in the middle of its rows there.</summary>
    private static void AssertRed(Picture picture, int[] levels, string setup)
    {
        int[] got = new int[Classes];
        for (int band = 0; band < Classes; band++)
        {
            int row = (2 * Classes - 1 - 2 * band) * picture.Height / (4 * Classes);
            got[band] = picture.Rgb[(row * picture.Width + picture.Width * 3 / 4) * 3];
        }

        Assert.True(got.SequenceEqual(levels), $"{setup}: red per band {string.Join(", ", got)}, want {string.Join(", ", levels)}");
    }

    /// <summary>Every band shows its class's colour. One row on each side of a border between bands is left out away
    /// from native scale (the presented picture may be filtered).</summary>
    private static void AssertBands(Picture picture, int[] classes, string setup)
    {
        int bandRows = picture.Height / Classes;
        int margin = picture.Height == H ? 0 : 1;
        int[] wrong = new int[Classes];
        string sample = "";
        for (int band = 0; band < Classes; band++)
        {
            (byte, byte, byte) want = s_classColours[classes[band]];
            for (int y = band * bandRows + margin; y < (band + 1) * bandRows - margin; y++)
            {
                for (int x = 0; x < picture.Width; x++)
                {
                    int index = (y * picture.Width + x) * 3;
                    (byte, byte, byte) got = (picture.Rgb[index], picture.Rgb[index + 1], picture.Rgb[index + 2]);
                    if (got == want)
                    {
                        continue;
                    }

                    wrong[band]++;
                    if (sample.Length == 0)
                    {
                        sample = $"; first at ({x}, {y}): {got}, want {want}";
                    }
                }
            }
        }

        Assert.True(wrong.Sum() == 0, $"{setup}: wrong pixels per band of {bandRows * picture.Width}: {string.Join(", ", wrong)}{sample}");
    }

    private List<Picture> Run(string tag, float scale, string? gpuQuirks, Action<HleHarness, RendererTextureTests.Workload> scenes, Action<VulkanRenderer>? inspect = null)
    {
        using IDisposable driver = SoftwareVulkan.Use();
        string frames = Path.Combine(Path.GetTempPath(), "vitasharp-stencilmem-" + Guid.NewGuid().ToString("N"));
        try
        {
            VulkanRenderer renderer = new(new VulkanRendererOptions
            {
                VSync = false,
                AsyncShaders = false,
                AsyncPipelines = false,
                GpuQuirks = gpuQuirks,
                ResScale = scale,
                DumpFramesDir = frames,
                DumpEvery = 1,
            });
            using (HleHarness harness = new(fx, tag))
            {
                try
                {
                    harness.Emu.Gpu.Backend = renderer;
                    RendererTextureTests.Workload workload = new(harness);
                    try
                    {
                        scenes(harness, workload);
                        inspect?.Invoke(renderer);
                    }
                    finally
                    {
                        workload.Terminate();
                    }
                }
                finally
                {
                    harness.Emu.Gpu.WaitIdle();
                    harness.Emu.Gpu.Backend = null;
                    renderer.Dispose();
                }
            }

            List<Picture> pictures = [];
            foreach (string file in Directory.GetFiles(frames, "frame_*.png").Order())
            {
                pictures.Add(ReadPicture(file));
            }

            return pictures;
        }
        finally
        {
            TempFolder.DeleteQuietly(frames);
        }
    }

    private static Picture ReadPicture(string file)
    {
        using var bitmap = SkiaSharp.SKBitmap.Decode(file);
        byte[] rgb = new byte[bitmap.Width * bitmap.Height * 3];
        for (int y = 0; y < bitmap.Height; y++)
        {
            for (int x = 0; x < bitmap.Width; x++)
            {
                SkiaSharp.SKColor pixel = bitmap.GetPixel(x, y);
                int index = (y * bitmap.Width + x) * 3;
                rgb[index] = pixel.Red;
                rgb[index + 1] = pixel.Green;
                rgb[index + 2] = pixel.Blue;
            }
        }

        return new Picture(rgb, bitmap.Width, bitmap.Height);
    }
}
