using VitaSharp.Core.Gpu;
using VitaSharp.Core.Gxm;
using VitaSharp.Core.Gxm.Shader;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Memory;
using VitaSharp.Renderer.Vulkan;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// The GXM rules that decide which pixels a draw covers, drawn on the software Vulkan device: region clip, the
/// viewport-disabled path (screen coordinates, z at the far plane), culling in window coordinates and the user clip
/// planes. Neighbour cases of fixes that changed one of these rules for one game and were tested only on that game
/// (580f464b near clip / Spider-Man, which broke Zero Time Dilemma; 4c5f3525 user clip planes / Ninja Gaiden Sigma 2
/// Plus; e17244a2 G16 only in culling draws / Tearaway; 03645f86 region clip and viewport kept in the context's guest
/// bytes): every case here is what another game does with the same rule, and each must keep drawing what it drew.
/// <para>Each case is one scene into its own 64x64 surface with a solid texture, so a pixel is either the texture's
/// colour (covered) or the zeroed surface (not covered).</para>
/// </summary>
[Collection("guest")]
public sealed class RendererRasterStateTests(GuestMemoryFixture fx)
{
    private const int W = 64, H = 64;
    private const uint DepthAlways = 0x01C00000;     // SCE_GXM_DEPTH_FUNC_ALWAYS
    private const uint TexAbgr = 0x0C000000;         // SCE_GXM_TEXTURE_FORMAT_U8U8U8U8_ABGR
    private const uint RegionClipNone = 0x00000000;  // SCE_GXM_REGION_CLIP_NONE
    private const uint RegionClipAll = 0x40000000;   // SCE_GXM_REGION_CLIP_ALL
    private const uint RegionClipOutside = 0x80000000; // SCE_GXM_REGION_CLIP_OUTSIDE
    private const uint RegionClipInside = 0xC0000000;  // SCE_GXM_REGION_CLIP_INSIDE
    private const uint GxmViewportEnabled = 0x00000000, GxmViewportDisabled = 0x00010000; // SCE_GXM_VIEWPORT_ENABLED / DISABLED
    private const uint CullNone = 0, CullCw = 1, CullCcw = 2; // SCE_GXM_CULL_NONE / CW / CCW

    /// <summary>The pixels a case must cover (the others must stay empty).</summary>
    private enum Cover
    {
        Full,
        Empty,
        /// <summary>Columns 32-63.</summary>
        RightHalf,
        /// <summary>Rows 32-63 (the second half of the surface in memory).</summary>
        BottomHalf,
        /// <summary>Columns 32-63 of rows 0-31.</summary>
        TopRight,
        /// <summary>Columns 0-31.</summary>
        LeftHalf,
        /// <summary>Rows 0-31.</summary>
        TopHalf,
        /// <summary>Everything but the rectangle (16, 16)-(47, 47).</summary>
        AroundCentre,
        /// <summary>Everything but the top-left quarter (columns 0-31 of rows 0-31).</summary>
        NotTopLeft,
        /// <summary>Not compared: the cull cases are checked against each other (<see cref="CullIsDecidedInWindowCoordinates"/>).</summary>
        Relational,
    }

    /// <summary>The vertex program of a case: the workload's (position and texture coordinate 0 = the vertex) or the
    /// same program with user clip planes (vo1 bits 0-7) whose distances are the vertex's components in order.</summary>
    private readonly record struct Case(string Name, Cover Cover, float[] Vertices, bool ViewportEnabled = true, float ViewportScaleY = -H / 2f,
        uint RegionMode = RegionClipNone, (uint X0, uint Y0, uint X1, uint Y1) Region = default, uint Cull = CullNone, uint ClipPlanes = 0);

    /// <summary>The triangle (-1, -1), (3, -1), (-1, 3) over the whole surface (clip coordinates, z 0.5, w 1).</summary>
    private static readonly float[] s_triangle = [-1, -1, 0.5f, 1, 3, -1, 0.5f, 1, -1, 3, 0.5f, 1];

    /// <summary><see cref="s_triangle"/> with its last two vertices swapped: the other winding.</summary>
    private static readonly float[] s_reversed = [-1, -1, 0.5f, 1, -1, 3, 0.5f, 1, 3, -1, 0.5f, 1];

    /// <summary><see cref="s_triangle"/> with its vertices multiplied by 1, 2 and 3: the same pixels, w not constant.</summary>
    private static readonly float[] s_trianglePerspective = [-1, -1, 0.5f, 1, 6, -2, 1, 2, -3, 9, 1.5f, 3];

    /// <summary><see cref="s_triangle"/> where the viewport (y scale -H/2) puts it, in surface pixels, for draws with
    /// the viewport disabled: the same on-screen triangle, vertex order and winding.</summary>
    private static readonly float[] s_triangleOnScreen = [0, H, 0.5f, 1, 2 * W, H, 0.5f, 1, 0, -H, 0.5f, 1];

    private static readonly Case[] s_cases =
    [
        new("reference", Cover.Full, s_triangle),
        // region clip (sceGxmSetRegionClip, inclusive pixel bounds): kept in the context's guest bytes since 03645f86
        new("region clip none", Cover.Full, s_triangle, RegionMode: RegionClipNone, Region: (0, 0, 31, 31)),
        new("region clip all", Cover.Empty, s_triangle, RegionMode: RegionClipAll, Region: (0, 0, W - 1, H - 1)),
        new("region clip outside, right half", Cover.RightHalf, s_triangle, RegionMode: RegionClipOutside, Region: (32, 0, W - 1, H - 1)),
        new("region clip outside, bottom half", Cover.BottomHalf, s_triangle, RegionMode: RegionClipOutside, Region: (0, 32, W - 1, H - 1)),
        new("region clip outside, the whole surface", Cover.Full, s_triangle, RegionMode: RegionClipOutside, Region: (0, 0, W - 1, H - 1)),
        // INSIDE clips the pixels inside the rectangle (inclusive bounds) and keeps the ones around it: the rectangle's
        // side that touches the border leaves one band, a corner two, a rectangle in the middle four
        new("region clip inside, right half", Cover.LeftHalf, s_triangle, RegionMode: RegionClipInside, Region: (32, 0, W - 1, H - 1)),
        new("region clip inside, bottom half", Cover.TopHalf, s_triangle, RegionMode: RegionClipInside, Region: (0, 32, W - 1, H - 1)),
        new("region clip inside, a corner", Cover.NotTopLeft, s_triangle, RegionMode: RegionClipInside, Region: (0, 0, 31, 31)),
        new("region clip inside, the centre", Cover.AroundCentre, s_triangle, RegionMode: RegionClipInside, Region: (16, 16, 47, 47)),
        new("region clip inside, the whole surface", Cover.Empty, s_triangle, RegionMode: RegionClipInside, Region: (0, 0, W - 1, H - 1)),
        // viewport disabled (2D HUDs and copies in screen coordinates): z is put at w, on the far plane, which the far
        // clip (gl_ClipDistance[0] = w - z, or the FarPlaneDiscard varying) must keep; without depth clamp (580f464b)
        // nothing else may move it out of the clip volume
        new("viewport disabled, screen coordinates", Cover.Full, s_triangleOnScreen, ViewportEnabled: false),
        // culling (SCE_GXM_CULL_CW/CCW) is decided by the winding on the screen: the same triangle seen through a
        // flipped viewport, or given in screen coordinates, is culled by the mode that culls its on-screen winding
        new("cull none", Cover.Full, s_triangle, Cull: CullNone),
        new("cull none, other winding", Cover.Full, s_reversed, Cull: CullNone),
        new("cull cw", Cover.Relational, s_triangle, Cull: CullCw),
        new("cull ccw", Cover.Relational, s_triangle, Cull: CullCcw),
        new("cull cw, other winding", Cover.Relational, s_reversed, Cull: CullCw),
        new("cull ccw, other winding", Cover.Relational, s_reversed, Cull: CullCcw),
        new("cull cw, viewport disabled", Cover.Relational, s_triangleOnScreen, ViewportEnabled: false, Cull: CullCw),
        new("cull ccw, viewport disabled", Cover.Relational, s_triangleOnScreen, ViewportEnabled: false, Cull: CullCcw),
        new("cull cw, y scale positive", Cover.Relational, s_triangle, ViewportScaleY: H / 2f, Cull: CullCw),
        new("cull ccw, y scale positive", Cover.Relational, s_triangle, ViewportScaleY: H / 2f, Cull: CullCcw),
        // user clip planes (4c5f3525): plane distances are the vertex components x, y, z, w in plane order
        new("user clip plane 0 = x", Cover.RightHalf, s_triangle, ClipPlanes: 0x01),
        new("user clip planes 0-3 = x, y, z, w", Cover.TopRight, s_triangle, ClipPlanes: 0x0F),
        new("user clip plane 0 = x, other winding", Cover.RightHalf, s_reversed, ClipPlanes: 0x01),
        // planes with a gap below the highest one (only plane 3; planes 1-2): the planes the program does not output
        // clip nothing, the ones it does read the next components in plane order
        new("user clip plane 3 alone = x", Cover.RightHalf, s_triangle, ClipPlanes: 0x08),
        new("user clip planes 1-2 = x, y", Cover.TopRight, s_triangle, ClipPlanes: 0x06),
        new("user clip planes 0 and 2 = x, y", Cover.TopRight, s_triangle, ClipPlanes: 0x05),
        // all eight planes (planes 4-7 read registers the program leaves at 0: distance 0 keeps the pixel)
        new("user clip planes 0-7 = x, y, z, w, 0, 0, 0, 0", Cover.TopRight, s_triangle, ClipPlanes: 0xFF),
        // the same triangle on the screen with another w per vertex: the distance is interpolated with perspective, so
        // the plane still cuts where x is 0
        new("user clip plane 0 = x, w 1, 2 and 3", Cover.RightHalf, s_trianglePerspective, ClipPlanes: 0x01),
    ];

    /// <summary>
    /// Every case covers the pixels its rule gives. Desktop, pipelines with the extended dynamic state baked in (as on
    /// drivers with the StaticExtendedDynamicState quirk), the fragment-discard far plane and the Mali profile, the two
    /// without shaderClipDistance: there the user clip planes cut in the fragment shader, to the same pixels.
    /// </summary>
    [SoftwareVulkanTheory]
    [InlineData("-TileBased", null)]
    [InlineData("+StaticExtendedDynamicState", null)]
    [InlineData("+FarPlaneDiscard", null)]
    [InlineData("", "mali")]
    public void EachCaseCoversThePixelsItsRuleGives(string gpuQuirks, string? gpuProfile)
    {
        using IDisposable driver = SoftwareVulkan.Use();
        List<byte[]> images = Render("rasterstate", gpuQuirks, out byte[] empty, gpuProfile: gpuProfile);
        byte[] reference = images[0];
        int centre = (H / 2 * W + W / 2) * 3;
        Assert.False(reference.AsSpan(centre, 3).SequenceEqual(empty.AsSpan(centre, 3)), "the reference draw left the surface empty: covered and empty pixels cannot be told apart");

        var failures = new List<string>();
        for (int i = 0; i < s_cases.Length; i++)
        {
            Case c = s_cases[i];
            if (c.Cover == Cover.Relational)
            {
                continue;
            }

            string? mismatch = Compare(images[i], reference, empty, c.Cover);
            if (mismatch != null)
            {
                failures.Add($"{c.Name}: {mismatch}");
            }
        }

        CullIsDecidedInWindowCoordinates(images, reference, empty, failures);
        Assert.True(failures.Count == 0, string.Join(" | ", failures));
    }

    /// <summary>The F8 clip distances of each plane set of <see cref="s_cases"/> (desktop: the far plane is element 0):
    /// written / filled with 1.0 masks and the array size, worked out by hand from the plane bits.</summary>
    private static readonly Dictionary<uint, string> s_expectedClipDistances = new()
    {
        [0x01] = "cd=03/00:2",
        [0x0F] = "cd=1F/00:5",
        [0x08] = "cd=1F/0E:5",
        [0x06] = "cd=0F/02:4",
        [0x05] = "cd=0F/04:4",
        [0xFF] = "cd=FF/00:8",
    };

    /// <summary>The layout the F8 shows is the one the shader has: for every plane set (all 256) and far plane mode,
    /// <see cref="ShaderGenerator.ClipDistances"/> names exactly the elements the generated vertex shader writes and the
    /// ones it fills with 1.0; the size is the highest written element + 1.</summary>
    [Fact]
    public void TheClipDistanceLayoutIsTheOneTheGlslWrites()
    {
        for (uint planes = 0; planes <= 0xFF; planes++)
        {
            foreach (ShaderGenerator.FarPlaneClip mode in new[] { ShaderGenerator.FarPlaneClip.ClipDistance, ShaderGenerator.FarPlaneClip.Discard })
            {
                SpirvReader module = VertexModule(planes, mode);
                int written = 0, filled = 0, size = 0;
                for (int index = 0; index < 8; index++)
                {
                    string[] values = module.ValuesOf($"ClipDistance[{index}]");
                    if (values.Length > 0)
                    {
                        written |= 1 << index;
                        size = index + 1;
                    }

                    if (values.Contains("1"))
                    {
                        filled |= 1 << index;
                    }
                }

                ShaderGenerator.ClipDistanceLayout layout = ShaderGenerator.ClipDistances(planes, mode);
                Assert.True(layout == new ShaderGenerator.ClipDistanceLayout((byte)written, (byte)filled, size), $"planes {planes:X2} {mode}: layout {layout}, the module writes {written:X2} fills {filled:X2} size {size}");
                // the device clips on every element of the array: none past the written ones
                Assert.Equal(size == 0 ? null : $"float[{size}]", module.Variables().GetValueOrDefault("ClipDistance"));
            }
        }
    }

    /// <summary>The draw ring (F8 drawring/*.txt) prints the same cd= as the draw list, and nothing without clip distances.</summary>
    [Fact]
    public void TheDrawRingPrintsTheClipDistancesOfADraw()
    {
        var sb = new System.Text.StringBuilder();
        ShaderGenerator.ClipDistanceLayout gap = ShaderGenerator.ClipDistances(0x08, ShaderGenerator.FarPlaneClip.ClipDistance);
        VulkanRenderer.AppendClipDistances(sb, System.Globalization.CultureInfo.InvariantCulture, gap.Written, gap.Filled);
        Assert.Equal(" " + s_expectedClipDistances[0x08], sb.ToString());
        sb.Clear();
        ShaderGenerator.ClipDistanceLayout discard = ShaderGenerator.ClipDistances(0x08, ShaderGenerator.FarPlaneClip.Discard);
        VulkanRenderer.AppendClipDistances(sb, System.Globalization.CultureInfo.InvariantCulture, discard.Written, discard.Filled);
        Assert.Equal("", sb.ToString());
    }

    /// <summary>The F8 draw list (draws.txt) names the user clip planes each draw's vertex program turns on (ucp=, vo1 bits
    /// 0-7 in hex; absent without planes), so a draw clipped wrongly can be told from the capture alone; with them how
    /// they cut: the clip distances (cd=) or, without shaderClipDistance, the distances its fragment shader discards by
    /// (fclip=, one bit per plane). The renderer counts the latter draws (the PERF mobile line), and no other draw is one.</summary>
    [SoftwareVulkanTheory]
    [InlineData("-TileBased", null)]
    [InlineData("", "mali")]
    public void TheDrawTraceNamesTheUserClipPlanesOfEachDraw(string gpuQuirks, string? gpuProfile)
    {
        using IDisposable driver = SoftwareVulkan.Use();
        string traceDir = Path.Combine(Path.GetTempPath(), "vitasharp-rasterstate-trace-" + Guid.NewGuid().ToString("N"));
        try
        {
            long discarding = -1;
            Render("rasterstatetrace", gpuQuirks, out _, traceDir, gpuProfile, renderer => discarding = renderer.FragmentClipDraws);
            // one draw per case, numbered from 1 in case order; a draw the renderer skips (region clip all) has no line
            string[] lines = File.ReadAllLines(Path.Combine(traceDir, "draws.txt"));
            int planeDraws = 0;
            for (int i = 0; i < s_cases.Length; i++)
            {
                string? draw = lines.FirstOrDefault(l => l.StartsWith($"[draw] id={i + 1} ", StringComparison.Ordinal));
                if (draw == null)
                {
                    Assert.True(s_cases[i].Cover == Cover.Empty, $"{s_cases[i].Name}: no draw line");
                    continue;
                }

                // with the planes, the clip distances the vertex shader writes: cd=written/filled:size (element 0 the far plane)
                string expected = s_cases[i].ClipPlanes == 0 ? ""
                    : gpuProfile == null ? $" ucp={s_cases[i].ClipPlanes:X2} {s_expectedClipDistances[s_cases[i].ClipPlanes]}"
                    : $" ucp={s_cases[i].ClipPlanes:X2} fclip={(1 << System.Numerics.BitOperations.PopCount(s_cases[i].ClipPlanes)) - 1:X2}";
                Assert.True(expected.Length == 0 ? !draw.Contains(" ucp=", StringComparison.Ordinal) : draw.Contains(expected, StringComparison.Ordinal), $"{s_cases[i].Name}: {draw}");
                Assert.True((gpuProfile != null && expected.Length != 0) == draw.Contains(" fclip=", StringComparison.Ordinal), $"{s_cases[i].Name}: {draw}");
                planeDraws += expected.Length == 0 ? 0 : 1;
            }

            Assert.Equal(s_cases.Count(c => c.ClipPlanes != 0), planeDraws);
            Assert.Equal(gpuProfile == null ? 0 : planeDraws, discarding);
        }
        finally
        {
            TempFolder.DeleteQuietly(traceDir);
        }
    }

    /// <summary>The generated vertex shader writes one clip distance per user clip plane, after the far plane's
    /// (index 0), from the output registers after the varyings; a program without planes writes only the far plane's.</summary>
    [Fact]
    public void UserClipPlanesWriteTheirClipDistances()
    {
        SpirvReader none = VertexModule(0, ShaderGenerator.FarPlaneClip.ClipDistance);
        Assert.Equal([SpirvModules.FarDistance], none.ValuesOf("ClipDistance[0]"));
        Assert.Empty(none.ValuesOf("ClipDistance[1]"));

        SpirvReader four = VertexModule(0x0F, ShaderGenerator.FarPlaneClip.ClipDistance);
        for (int plane = 0; plane < 4; plane++)
        {
            Assert.StartsWith("o[", Assert.Single(four.ValuesOf($"ClipDistance[{plane + 1}]")), StringComparison.Ordinal);
        }

        Assert.Empty(four.ValuesOf("ClipDistance[5]"));
    }

    /// <summary>A program whose planes leave a gap (plane 3 without planes 0-2) still writes every clip distance below
    /// its highest one: an unwritten gl_ClipDistance element is undefined and may clip the whole draw (seen on the
    /// software device: the right half of a draw with plane 3 alone vanished in one run of two).</summary>
    [Fact]
    public void AGapInTheUserClipPlanesLeavesNoClipDistanceUndefined()
    {
        SpirvReader module = VertexModule(0x08, ShaderGenerator.FarPlaneClip.ClipDistance);
        for (int index = 0; index <= 4; index++)
        {
            Assert.NotEmpty(module.ValuesOf($"ClipDistance[{index}]"));
        }
    }

    /// <summary>The contract per plane set: every element up to the highest plane is written once, a plane the program
    /// outputs from its register, a plane it does not output (a gap) with 1.0 (inside: no plane on the Vita); nothing
    /// above the highest plane is written, so sets without a gap (none, 0, 0-3, 0-7) keep the shader they had.</summary>
    [Theory]
    [InlineData(0x00u)]
    [InlineData(0x01u)]
    [InlineData(0x02u)]
    [InlineData(0x0Fu)]
    [InlineData(0x06u)]
    [InlineData(0x08u)]
    [InlineData(0x05u)]
    [InlineData(0x80u)]
    [InlineData(0xFFu)]
    public void EachClipDistanceUpToTheHighestPlaneIsWrittenOnce(uint planes)
    {
        SpirvReader module = VertexModule(planes, ShaderGenerator.FarPlaneClip.ClipDistance);
        uint mapped = planes & 0x7F; // plane 7 has no element (8 clip distances, index 0 the far plane)
        int highest = mapped == 0 ? -1 : 31 - System.Numerics.BitOperations.LeadingZeroCount(mapped);
        Assert.Single(module.ValuesOf("ClipDistance[0]"));
        for (int plane = 0; plane < 8; plane++)
        {
            int index = plane + 1;
            string[] values = module.ValuesOf($"ClipDistance[{index}]");
            int writes = values.Length;
            bool filled = values.Contains("1");
            if (index >= 8 || plane > highest)
            {
                Assert.True(writes == 0, $"planes {planes:X2}: gl_ClipDistance[{index}] written above the highest plane");
            }
            else
            {
                Assert.True(writes == 1, $"planes {planes:X2}: gl_ClipDistance[{index}] written {writes} times");
                Assert.True(filled == ((planes & (1u << plane)) == 0), $"planes {planes:X2}: gl_ClipDistance[{index}] filled with 1.0 = {filled}");
            }
        }
    }

    /// <summary>Without clip distances (FarPlaneDiscard) the planes write none: the shader still builds on a device
    /// without shaderClipDistance.</summary>
    [Fact]
    public void WithoutClipDistancesThePlanesWriteNone()
    {
        const uint ClipDistanceCapability = 32;
        SpirvReader discarding = VertexModule(0x0F, ShaderGenerator.FarPlaneClip.Discard), clipping = VertexModule(0x0F, ShaderGenerator.FarPlaneClip.ClipDistance);
        Assert.DoesNotContain("ClipDistance", discarding.Variables().Keys);
        Assert.DoesNotContain(discarding.Find(SpirvOp.Capability), capability => capability.Operands[0] == ClipDistanceCapability);
        Assert.Contains(clipping.Find(SpirvOp.Capability), capability => capability.Operands[0] == ClipDistanceCapability);
    }

    private static SpirvReader VertexModule(uint planes, ShaderGenerator.FarPlaneClip mode)
    {
        ShaderGenerator.FarPlaneClip saved = ShaderGenerator.FarPlane;
        ShaderGenerator.FarPlane = mode;
        try
        {
            return SpirvModules.Read(new GxpProgram(ClipPlaneVertexGxp(planes), 0x81000000), new ShaderHints([], [], 0x00000000, false, 0));
        }
        finally
        {
            ShaderGenerator.FarPlane = saved;
        }
    }

    /// <summary>CW and CCW each cull exactly one of the two windings; the triangle given in screen coordinates (same
    /// on-screen order) is culled by the same mode; a positive y scale mirrors it on the screen, so the other mode culls it.</summary>
    private static void CullIsDecidedInWindowCoordinates(List<byte[]> images, byte[] reference, byte[] empty, List<string> failures)
    {
        bool Culled(string name)
        {
            byte[] image = images[Array.FindIndex(s_cases, c => c.Name == name)];
            if (image.SequenceEqual(empty))
            {
                return true;
            }

            if (!image.SequenceEqual(reference))
            {
                failures.Add($"{name}: partly drawn, expected drawn or culled whole");
            }

            return false;
        }

        bool cw = Culled("cull cw"), ccw = Culled("cull ccw");
        bool cwOther = Culled("cull cw, other winding"), ccwOther = Culled("cull ccw, other winding");
        if (cw == ccw)
        {
            failures.Add($"cull cw / ccw: both {(cw ? "culled" : "drawn")}, expected one of them to cull the triangle");
        }

        if (cwOther == cw || ccwOther == ccw)
        {
            failures.Add("the other winding is culled by the same mode as the triangle");
        }

        if (Culled("cull cw, viewport disabled") != cw || Culled("cull ccw, viewport disabled") != ccw)
        {
            failures.Add("the same on-screen triangle in screen coordinates (viewport disabled) is culled by another mode");
        }

        if (Culled("cull cw, y scale positive") != !cw || Culled("cull ccw, y scale positive") != !ccw)
        {
            failures.Add("a positive y scale (the triangle mirrored on the screen) is culled by the same mode as the unmirrored one");
        }
    }

    /// <summary>Null when every pixel of <paramref name="image"/> is the reference's (covered) or the empty
    /// surface's (not covered) as <paramref name="cover"/> says.</summary>
    private static string? Compare(byte[] image, byte[] reference, byte[] empty, Cover cover)
    {
        int wrongCovered = 0, wrongEmpty = 0;
        for (int y = 0; y < H; y++)
        {
            for (int x = 0; x < W; x++)
            {
                bool covered = cover switch
                {
                    Cover.Full => true,
                    Cover.RightHalf => x >= 32,
                    Cover.BottomHalf => y >= 32,
                    Cover.TopRight => x >= 32 && y < 32,
                    Cover.LeftHalf => x < 32,
                    Cover.TopHalf => y < 32,
                    Cover.AroundCentre => x < 16 || x > 47 || y < 16 || y > 47,
                    Cover.NotTopLeft => x >= 32 || y >= 32,
                    _ => false,
                };
                int index = (y * W + x) * 3;
                ReadOnlySpan<byte> pixel = image.AsSpan(index, 3);
                if (covered && !pixel.SequenceEqual(reference.AsSpan(index, 3)))
                {
                    wrongCovered++;
                }
                else if (!covered && !pixel.SequenceEqual(empty.AsSpan(index, 3)))
                {
                    wrongEmpty++;
                }
            }
        }

        return wrongCovered == 0 && wrongEmpty == 0 ? null : $"{wrongCovered} pixels not covered and {wrongEmpty} covered against {cover}";
    }

    /// <summary>The workload's vertex program with user clip planes <paramref name="planes"/> (vo1 bits 0-7): the
    /// third instruction writes the vertex to o8-o11, the registers after position and texture coordinate 0 where
    /// the plane distances are read in plane order.</summary>
    internal static byte[] ClipPlaneVertexGxp(uint planes)
    {
        byte[] plain = RendererTextureTests.VertexGxp();
        ulong[] code = [.. RendererTextureTests.s_vertexCode, UsseEncoding.MovF32OutputFromPa(8, 0)];
        byte[] d = new byte[0x100 + code.Length * 8];
        plain.AsSpan(0, 0x100).CopyTo(d);
        void W32(int offset, uint value) => System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(offset), value);
        W32(8, (uint)d.Length);
        W32(0x60 + 16, planes);     // vertex outputs 1: the user clip planes
        W32(0x3C, (uint)code.Length);
        for (int i = 0; i < code.Length; i++)
        {
            W32(0x100 + i * 8, (uint)code[i]);
            W32(0x104 + i * 8, (uint)(code[i] >> 32));
        }

        return d;
    }

    private List<byte[]> Render(string tag, string gpuQuirks, out byte[] empty, string? traceDir = null, string? gpuProfile = null,
        Action<VulkanRenderer>? inspect = null)
    {
        string frames = Path.Combine(Path.GetTempPath(), "vitasharp-rasterstate-" + Guid.NewGuid().ToString("N"));
        try
        {
            VulkanRenderer renderer = new(new VulkanRendererOptions
            {
                VSync = false,
                AsyncShaders = false,
                AsyncPipelines = false,
                GpuQuirks = gpuQuirks,
                GpuProfile = gpuProfile,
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
                        DiagnosticCaptureResult? trace = null;
                        using var traceDone = new ManualResetEventSlim();
                        if (traceDir != null)
                        {
                            harness.Emu.Gpu.Submit(new CallbackCommand { Action = () => renderer.BeginDrawTrace(traceDir, "raster state trace", renderer.PresentCount, result => { trace = result; traceDone.Set(); }) });
                        }

                        DrawCases(harness, workload);
                        if (traceDir != null)
                        {
                            harness.Emu.Gpu.Submit(new CallbackCommand { Action = renderer.EndDrawTrace });
                        }

                        harness.Emu.Gpu.WaitIdle();
                        if (traceDir != null)
                        {
                            Assert.True(traceDone.Wait(60_000), "the draw trace did not complete");
                            Assert.Null(trace!.Error);
                        }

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

            string[] files = [.. Directory.GetFiles(frames, "frame_*.png").Order()];
            Assert.Equal(s_cases.Length + 1, files.Length);
            List<byte[]> images = [.. files.Select(Pixels)];
            empty = images[^1];
            images.RemoveAt(images.Count - 1);
            return images;
        }
        finally
        {
            TempFolder.DeleteQuietly(frames);
        }
    }

    private static byte[] Pixels(string png)
    {
        using var bitmap = SkiaSharp.SKBitmap.Decode(png);
        byte[] image = new byte[bitmap.Width * bitmap.Height * 3];
        for (int y = 0; y < bitmap.Height; y++)
        {
            for (int x = 0; x < bitmap.Width; x++)
            {
                SkiaSharp.SKColor pixel = bitmap.GetPixel(x, y);
                int index = (y * bitmap.Width + x) * 3;
                image[index] = pixel.Red;
                image[index + 1] = pixel.Green;
                image[index + 2] = pixel.Blue;
            }
        }

        return image;
    }

    /// <summary>One scene and present per case, each into a fresh colour surface, then one scene without draws.</summary>
    private static void DrawCases(HleHarness harness, RendererTextureTests.Workload workload)
    {
        Gxm gxm = harness.Module<Gxm>();
        uint texture = SolidTexture(harness, gxm, 0xFF4080C0u);
        var programs = new Dictionary<uint, uint> { [0] = workload.Vp };
        foreach (Case c in s_cases)
        {
            if (!programs.TryGetValue(c.ClipPlanes, out uint vertexProgram))
            {
                vertexProgram = workload.CreateVertexProgram(ClipPlaneVertexGxp(c.ClipPlanes));
                programs[c.ClipPlanes] = vertexProgram;
            }

            Scene(harness, workload, gxm, c, vertexProgram, texture);
        }

        Scene(harness, workload, gxm, null, 0, 0);
    }

    private static uint SolidTexture(HleHarness harness, Gxm gxm, uint abgr)
    {
        uint texture = harness.Alloc(16), texels = harness.Alloc(8 * 8 * 4);
        for (uint i = 0; i < 64; i++)
        {
            GuestMemory.W32(texels + i * 4, abgr);
        }

        Assert.Equal(0, Call(gxm, "sceGxmTextureInitLinear", texture, texels, TexAbgr, 8u, 8u, 1u));
        return texture;
    }

    private static void Scene(HleHarness harness, RendererTextureTests.Workload workload, Gxm gxm, Case? draw, uint vertexProgram, uint texture)
    {
        uint data = harness.Alloc(W * H * 4);
        uint color = harness.Alloc(0x40);
        Assert.Equal(0, Call(gxm, "sceGxmColorSurfaceInit", color, 0u, 0u, 0u, 0u, (uint)W, (uint)H, (uint)W, data));
        Assert.Equal(0, Call(gxm, "sceGxmBeginScene", workload.Ctx, 0u, workload.Rt, 0u, 0u, 0u, color, 0u));
        if (draw is { } c)
        {
            Invoke(gxm, "sceGxmSetViewport", workload.Ctx, W / 2f, W / 2f, H / 2f, c.ViewportScaleY, 0.5f, 0.5f);
            Invoke(gxm, "sceGxmSetViewportEnable", workload.Ctx, c.ViewportEnabled ? GxmViewportEnabled : GxmViewportDisabled);
            Invoke(gxm, "sceGxmSetRegionClip", workload.Ctx, c.RegionMode, c.Region.X0, c.Region.Y0, c.Region.X1, c.Region.Y1);
            Invoke(gxm, "sceGxmSetVertexProgram", workload.Ctx, vertexProgram);
            Invoke(gxm, "sceGxmSetFragmentProgram", workload.Ctx, workload.Fp);
            Invoke(gxm, "sceGxmSetFrontDepthFunc", workload.Ctx, DepthAlways);
            Invoke(gxm, "sceGxmSetCullMode", workload.Ctx, c.Cull);
            uint vertices = harness.Alloc(48);
            for (int i = 0; i < c.Vertices.Length; i++)
            {
                GuestMemory.Write(vertices + (uint)i * 4, c.Vertices[i]);
            }

            Assert.Equal(0, Call(gxm, "sceGxmSetVertexStream", workload.Ctx, 0u, vertices));
            Assert.Equal(0, Call(gxm, "sceGxmSetFragmentTexture", workload.Ctx, 3u, texture));
            Assert.Equal(0, Call(gxm, "sceGxmDraw", workload.Ctx, 0u, 0u, workload.Idx, 3u));
        }

        Assert.Equal(0, Call(gxm, "sceGxmEndScene", workload.Ctx, 0u, 0u));
        harness.Emu.Gpu.Submit(new PresentCommand { Frame = new DisplayFrame(data, W, W, H, DisplayPixelFormat.A8B8G8R8) });
        Assert.Equal(0, Call(gxm, "sceGxmFinish", workload.Ctx));
    }
}
