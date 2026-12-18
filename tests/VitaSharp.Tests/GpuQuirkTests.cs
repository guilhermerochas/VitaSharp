using System.IO.Compression;
using VitaSharp.Core.Gpu;
using VitaSharp.Mobile.Core.Gpu;

namespace VitaSharp.Tests;

/// <summary>
/// The mobile GPU quirk layer (Core/Gpu/GpuQuirks.cs): which workarounds a vendor/driver/version tuple selects, what
/// the emulated --gpu-profile classes remove, the VITASHARP_GPU_QUIRKS overrides, and the custom driver package store.
/// </summary>
public sealed class GpuQuirkTests
{
    private const GpuFeature Desktop = GpuFeature.TextureCompressionBC | GpuFeature.ShaderStorageImageWriteWithoutFormat | GpuFeature.SampleRateShading
        | GpuFeature.DepthClamp | GpuFeature.FillModeNonSolid | GpuFeature.GeometryShader | GpuFeature.LogicOp | GpuFeature.Storage16Bit
        | GpuFeature.WideLines | GpuFeature.OcclusionQueryPrecise | GpuFeature.MemoryBudget | GpuFeature.Timestamps | GpuFeature.PushDescriptor
        | GpuFeature.IndependentBlend | GpuFeature.DepthBiasClamp | GpuFeature.SamplerMirrorClampToEdge | GpuFeature.SamplerAnisotropy
        | GpuFeature.DynamicRendering | GpuFeature.ExtendedDynamicState | GpuFeature.ShaderClipDistance;

    private static readonly GpuLimits s_desktopLimits = new()
    {
        MaxPushConstantsSize = 256,
        MaxBoundDescriptorSets = 32,
        MaxPerStageDescriptorSamplers = 1048576,
        MaxPerStageDescriptorSampledImages = 1048576,
        MaxPerStageDescriptorStorageBuffers = 1048576,
        MaxPerStageDescriptorInputAttachments = 1048576,
        MaxPerStageResources = 4294967295,
        MaxDescriptorSetSamplers = 1048576,
        FramebufferSampleCounts = 1 | 2 | 4 | 8,
        MaxImageDimension2D = 32768,
    };

    private static GpuDeviceInfo Device(uint vendor, uint driverId, uint version, GpuFeature? features = null, GpuLimits? limits = null, bool unified = false) => new()
    {
        VendorId = vendor,
        DeviceId = 0x1234,
        DriverId = driverId,
        DriverVersion = version,
        ApiVersion = GpuQuirkTable.MakeVersion(1, 3, 250),
        DeviceName = "test GPU",
        Features = features ?? Desktop,
        Limits = limits ?? s_desktopLimits,
        UnifiedMemory = unified,
    };

    // GTX 1650 on 5xx drivers (NVIDIA encodes 10.8.8.6 bits)
    private static readonly GpuDeviceInfo s_nvidia = Device(GpuQuirkTable.VendorNvidia, GpuQuirkTable.DriverNvidiaProprietary, (566u << 22) | (36u << 14));
    private static readonly GpuDeviceInfo s_adrenoBlob = Device(GpuQuirkTable.VendorQualcomm, GpuQuirkTable.DriverQualcommProprietary, GpuQuirkTable.MakeVersion(512, 744),
        Desktop & ~(GpuFeature.TextureCompressionBC | GpuFeature.MemoryBudget), s_desktopLimits with
        {
            FramebufferSampleCounts = 1 | 2 | 4
        }, unified: true);

    /// <summary>The split uniform slots (dynamic storage buffers holding the large bound uniform buffers) are avoided on
    /// the ARM proprietary driver only: on a Mali-G57 a vertex shader reading its bone palette from one lost the device
    /// (FIFA 13). Desktop drivers, the Qualcomm blob and Turnip keep them (they save the GPU worker ~2 ms a frame).</summary>
    [Fact]
    public void SplitUniformSlotsAreAvoidedOnTheArmDriverOnly()
    {
        GpuCapabilities mali = GpuQuirkTable.Select(Device(GpuQuirkTable.VendorArm, GpuQuirkTable.DriverArmProprietary, GpuQuirkTable.MakeVersion(54, 1)));
        Assert.True(mali.Has(GpuQuirk.AvoidSplitUniformSlots));
        Assert.False(GpuQuirkTable.Select(s_nvidia).Has(GpuQuirk.AvoidSplitUniformSlots));
        Assert.False(GpuQuirkTable.Select(s_adrenoBlob).Has(GpuQuirk.AvoidSplitUniformSlots));
        Assert.False(GpuQuirkTable.Select(Device(GpuQuirkTable.VendorQualcomm, GpuQuirkTable.DriverTurnip, GpuQuirkTable.MakeVersion(24, 1)))
            .Has(GpuQuirk.AvoidSplitUniformSlots));
        Assert.False(GpuQuirkTable.Select(Device(GpuQuirkTable.VendorImagination, GpuQuirkTable.DriverImaginationProprietary, GpuQuirkTable.MakeVersion(1, 0)))
            .Has(GpuQuirk.AvoidSplitUniformSlots));
    }

    /// <summary>Graphics pipeline libraries: kept on desktop drivers that report fast linking, off on the phone
    /// blobs (precautionary quirk) and removed by the mobile profiles, so those paths compile whole pipelines.</summary>
    [Fact]
    public void PipelineLibraryIsDesktopOnly()
    {
        GpuFeature withLibrary = Desktop | GpuFeature.GraphicsPipelineLibrary;
        GpuCapabilities nvidia = GpuQuirkTable.Select(Device(GpuQuirkTable.VendorNvidia, GpuQuirkTable.DriverNvidiaProprietary, (566u << 22) | (36u << 14), withLibrary));
        Assert.True(nvidia.Has(GpuFeature.GraphicsPipelineLibrary));
        Assert.False(nvidia.Has(GpuQuirk.AvoidPipelineLibrary));
        foreach (uint vendorAndDriver in new[] { GpuQuirkTable.DriverQualcommProprietary, GpuQuirkTable.DriverArmProprietary, GpuQuirkTable.DriverImaginationProprietary })
        {
            uint vendor = vendorAndDriver == GpuQuirkTable.DriverQualcommProprietary ? GpuQuirkTable.VendorQualcomm
                : vendorAndDriver == GpuQuirkTable.DriverArmProprietary ? GpuQuirkTable.VendorArm : GpuQuirkTable.VendorImagination;
            GpuCapabilities mobile = GpuQuirkTable.Select(Device(vendor, vendorAndDriver, GpuQuirkTable.MakeVersion(512, 744), withLibrary));
            Assert.True(mobile.Has(GpuQuirk.AvoidPipelineLibrary), vendorAndDriver.ToString());
        }

        // Turnip (Mesa) is not a proprietary blob: the device decides
        Assert.False(GpuQuirkTable.Select(Device(GpuQuirkTable.VendorQualcomm, GpuQuirkTable.DriverTurnip, GpuQuirkTable.MakeVersion(24, 1), withLibrary))
            .Has(GpuQuirk.AvoidPipelineLibrary));
        foreach (GpuProfile profile in new[] { GpuProfile.Adreno, GpuProfile.AdrenoVulkan11, GpuProfile.Mali })
        {
            GpuCapabilities emulated = GpuQuirkTable.Select(Device(GpuQuirkTable.VendorNvidia, GpuQuirkTable.DriverNvidiaProprietary, (566u << 22) | (36u << 14), withLibrary), profile);
            Assert.False(emulated.Has(GpuFeature.GraphicsPipelineLibrary), profile.ToString());
        }
    }

    /// <summary>The Intel proprietary Windows driver crashes in its own shader compiler (igc64.dll) when it compiles
    /// graphics pipeline libraries (Iris Xe, driver 31.0.101.4502: Killzone with VITASHARP_PIPELINE_LIBRARY=1, and
    /// RendererPipelineLibraryTests lost the device 4 of 4 times): the renderer refuses them there, says so in the log and
    /// the F8 report, and VITASHARP_PIPELINE_LIBRARY=force still turns them on. The quirk table itself is unchanged
    /// (IntelIntegratedOnWindowsHasNoQuirks), and the default (off) compiles whole pipelines as before.</summary>
    [Fact]
    public void PipelineLibraryIsRefusedOnTheIntelWindowsDriver()
    {
        GpuFeature withLibrary = Desktop | GpuFeature.GraphicsPipelineLibrary;
        GpuCapabilities iris = GpuQuirkTable.Select(Device(GpuQuirkTable.VendorIntel, GpuQuirkTable.DriverIntelWindows, (101u << 14) | 4502, withLibrary, unified: true));
        const string Refused = "off on this driver (shader compiler crash on the Intel Windows driver); VITASHARP_PIPELINE_LIBRARY=force turns it on";
        Assert.Equal(GpuQuirk.None, iris.Quirks);
        Assert.Equal("shader compiler crash on the Intel Windows driver", PipelineLibraryChoice.DriverRefusal(iris));

        // VITASHARP_PIPELINE_LIBRARY=1 and the launcher's option: refused, whole pipelines
        (bool use, string state) = PipelineLibraryChoice.Decide(iris, PipelineLibraryChoice.Parse("1"), option: false, deviceCanLink: true, staticState: false);
        Assert.False(use);
        Assert.Equal(Refused, state);
        (use, state) = PipelineLibraryChoice.Decide(iris, PipelineLibraryChoice.Parse(null), option: true, deviceCanLink: true, staticState: false);
        Assert.False(use);
        Assert.Equal(Refused, state);

        // the default (option off, nothing set): whole pipelines, as before; the line says how to force them
        (use, state) = PipelineLibraryChoice.Decide(iris, PipelineLibraryChoice.Parse(null), option: false, deviceCanLink: true, staticState: false);
        Assert.False(use);
        Assert.Equal(Refused, state);
        (use, _) = PipelineLibraryChoice.Decide(iris, PipelineLibraryChoice.Parse("0"), option: true, deviceCanLink: true, staticState: false);
        Assert.False(use);

        // force: on, and the line keeps the warning
        Assert.Equal(PipelineLibrarySetting.Force, PipelineLibraryChoice.Parse(" FORCE "));
        (use, state) = PipelineLibraryChoice.Decide(iris, PipelineLibrarySetting.Force, option: false, deviceCanLink: true, staticState: false);
        Assert.True(use);
        Assert.Equal("first-use pipelines linked from shader libraries, optimised in the background (forced on this driver: shader compiler crash on the Intel Windows driver)", state);

        // elsewhere force is the same as 1
        GpuCapabilities nvidia = GpuQuirkTable.Select(Device(GpuQuirkTable.VendorNvidia, GpuQuirkTable.DriverNvidiaProprietary, (566u << 22) | (36u << 14), withLibrary));
        Assert.Equal(PipelineLibraryChoice.Decide(nvidia, PipelineLibrarySetting.On, option: false, deviceCanLink: true, staticState: false),
            PipelineLibraryChoice.Decide(nvidia, PipelineLibrarySetting.Force, option: false, deviceCanLink: true, staticState: false));

        // force cannot turn on what the device or the renderer's state cannot do
        Assert.False(PipelineLibraryChoice.Decide(iris, PipelineLibrarySetting.Force, option: false, deviceCanLink: false, staticState: false).Use);
        Assert.False(PipelineLibraryChoice.Decide(iris, PipelineLibrarySetting.Force, option: false, deviceCanLink: true, staticState: true).Use);
    }

    /// <summary>Neighbours of <see cref="PipelineLibraryIsRefusedOnTheIntelWindowsDriver"/>: every other driver keeps the
    /// old decision and the old log lines (NVIDIA, AMD, Intel on Mesa (Linux), RADV, Turnip, lavapipe, SwiftShader).</summary>
    [Theory]
    [InlineData(GpuQuirkTable.VendorNvidia, GpuQuirkTable.DriverNvidiaProprietary)]
    [InlineData(GpuQuirkTable.VendorAmd, GpuQuirkTable.DriverAmdProprietary)]
    [InlineData(GpuQuirkTable.VendorAmd, GpuQuirkTable.DriverRadv)]
    [InlineData(GpuQuirkTable.VendorIntel, GpuQuirkTable.DriverIntelMesa)]
    [InlineData(GpuQuirkTable.VendorQualcomm, GpuQuirkTable.DriverTurnip)]
    [InlineData(GpuQuirkTable.VendorMesa, GpuQuirkTable.DriverLavapipe)]
    [InlineData(0x1AE0u, GpuQuirkTable.DriverSwiftShader)]
    public void PipelineLibraryChoiceIsUnchangedOnOtherDrivers(uint vendor, uint driver)
    {
        GpuCapabilities caps = GpuQuirkTable.Select(Device(vendor, driver, GpuQuirkTable.MakeVersion(24, 1), Desktop | GpuFeature.GraphicsPipelineLibrary));
        Assert.Null(PipelineLibraryChoice.DriverRefusal(caps));
        const string Linked = "first-use pipelines linked from shader libraries, optimised in the background";
        Assert.Equal((true, Linked), PipelineLibraryChoice.Decide(caps, PipelineLibraryChoice.Parse("1"), option: false, deviceCanLink: true, staticState: false));
        Assert.Equal((true, Linked), PipelineLibraryChoice.Decide(caps, PipelineLibraryChoice.Parse(null), option: true, deviceCanLink: true, staticState: false));
        Assert.Equal((false, "off (VITASHARP_PIPELINE_LIBRARY=1 turns it on)"),
            PipelineLibraryChoice.Decide(caps, PipelineLibraryChoice.Parse(null), option: false, deviceCanLink: true, staticState: false));
        Assert.Equal((false, "off (VITASHARP_PIPELINE_LIBRARY=1 turns it on)"),
            PipelineLibraryChoice.Decide(caps, PipelineLibraryChoice.Parse("off"), option: true, deviceCanLink: true, staticState: false));
        Assert.Equal((false, "not available (whole pipelines)"),
            PipelineLibraryChoice.Decide(caps, PipelineLibraryChoice.Parse("1"), option: false, deviceCanLink: false, staticState: false));
        Assert.Equal((false, "available, not used (render passes or static pipeline state)"),
            PipelineLibraryChoice.Decide(caps, PipelineLibraryChoice.Parse("1"), option: false, deviceCanLink: true, staticState: true));
    }

    [Fact]
    public void DesktopNvidiaHasNoQuirks()
    {
        GpuCapabilities c = GpuQuirkTable.Select(s_nvidia);
        Assert.Equal(GpuVendor.Nvidia, c.Vendor);
        Assert.Equal(GpuDriver.NvidiaProprietary, c.Driver);
        Assert.Equal(GpuQuirk.None, c.Quirks);
        Assert.Equal(Desktop, c.Features);
        Assert.Equal(GpuFeature.None, c.Masked);
        Assert.Equal(2, c.MsaaSamples(2));
        Assert.Equal(4, c.MsaaSamples(4));
        Assert.Equal(0.8, c.FallbackBudgetFraction);
    }

    [Fact]
    public void IntelIntegratedOnWindowsHasNoQuirks()
    {
        // Iris Xe: unified memory, but VK_EXT_memory_budget present and an immediate-mode renderer
        GpuCapabilities c = GpuQuirkTable.Select(Device(GpuQuirkTable.VendorIntel, GpuQuirkTable.DriverIntelWindows, (101u << 14) | 5333, unified: true));
        Assert.Equal(GpuDriver.IntelWindows, c.Driver);
        Assert.Equal(GpuQuirk.None, c.Quirks);
    }

    [Fact]
    public void AdrenoProprietarySelectsTheBlobWorkarounds()
    {
        GpuCapabilities c = GpuQuirkTable.Select(s_adrenoBlob);
        Assert.Equal(GpuVendor.Qualcomm, c.Vendor);
        Assert.Equal(GpuDriver.QualcommProprietary, c.Driver);
        foreach (GpuQuirk q in new[] { GpuQuirk.TileBased, GpuQuirk.DynamicIndexLowering, GpuQuirk.StaticExtendedDynamicState, GpuQuirk.StaticDepthBiasEnable,
                     GpuQuirk.AvoidPushDescriptors, GpuQuirk.AvoidClearAttachments, GpuQuirk.PipelineCachePerDriverBuild, GpuQuirk.CustomDriverCapable,
                     GpuQuirk.DynamicRenderingSuspect, GpuQuirk.ConservativeMemoryBudget })
        {
            Assert.True(c.Has(q), q.ToString());
        }

        Assert.False(c.Has(GpuQuirk.TurnipDriver));
        Assert.False(c.Has(GpuQuirk.Msaa2xAs4x));
        Assert.Equal("512.744", GpuCapabilities.FormatDriverVersion(c.Vendor, c.Driver, c.DriverVersion));
        Assert.Contains(c.QuirkReasons, r => r.StartsWith("StaticExtendedDynamicState:") && r.Contains("yuzu"));
    }

    [Theory]
    [InlineData(GpuQuirkTable.DriverTurnip, 24u)]  // driverID MESA_TURNIP
    [InlineData(0u, 24u)]                           // no driver properties: Mesa-style major version (< 100)
    public void TurnipGetsNoProprietaryWorkarounds(uint driverId, uint major)
    {
        GpuCapabilities c = GpuQuirkTable.Select(Device(GpuQuirkTable.VendorQualcomm, driverId, GpuQuirkTable.MakeVersion(major, 1, 0)));
        Assert.Equal(GpuDriver.Turnip, c.Driver);
        Assert.True(c.Has(GpuQuirk.TurnipDriver));
        Assert.True(c.Has(GpuQuirk.TileBased));
        Assert.True(c.Has(GpuQuirk.CustomDriverCapable));
        Assert.True(c.Has(GpuQuirk.PipelineCachePerDriverBuild));
        Assert.False(c.Has(GpuQuirk.DynamicIndexLowering));
        Assert.False(c.Has(GpuQuirk.StaticExtendedDynamicState));
        Assert.False(c.Has(GpuQuirk.AvoidPushDescriptors));
    }

    [Fact]
    public void QualcommWithoutDriverPropertiesAndBlobVersionIsProprietary()
    {
        Assert.Equal(GpuDriver.QualcommProprietary, GpuQuirkTable.DriverOf(GpuQuirkTable.VendorQualcomm, 0, GpuQuirkTable.MakeVersion(512, 615)));
        Assert.Equal(GpuDriver.Turnip, GpuQuirkTable.DriverOf(GpuQuirkTable.VendorQualcomm, 0, GpuQuirkTable.MakeVersion(99, 0)));
    }

    [Fact]
    public void MaliWithoutTwoSamplesRendersTwoXAsFour()
    {
        GpuCapabilities c = GpuQuirkTable.Select(Device(GpuQuirkTable.VendorArm, GpuQuirkTable.DriverArmProprietary, GpuQuirkTable.MakeVersion(38, 1),
            Desktop & ~GpuFeature.TextureCompressionBC, s_desktopLimits with
            {
                FramebufferSampleCounts = 1 | 4
            }));
        Assert.Equal(GpuDriver.ArmProprietary, c.Driver);
        Assert.True(c.Has(GpuQuirk.TileBased));
        Assert.True(c.Has(GpuQuirk.Msaa2xAs4x));
        Assert.True(c.Has(GpuQuirk.AvoidPushDescriptors));
        Assert.True(c.Has(GpuQuirk.DynamicRenderingSuspect));
        Assert.False(c.Has(GpuQuirk.DynamicIndexLowering));
        Assert.False(c.Has(GpuQuirk.StaticExtendedDynamicState));
        Assert.False(c.Has(GpuQuirk.CustomDriverCapable));
        Assert.Equal(4, c.MsaaSamples(2));
        Assert.Equal(4, c.MsaaSamples(4));
    }

    [Fact]
    public void NoMultisamplingAtAllFallsBack()
    {
        GpuCapabilities c = GpuQuirkTable.Select(Device(GpuQuirkTable.VendorArm, GpuQuirkTable.DriverArmProprietary, 1, limits: s_desktopLimits with
        {
            FramebufferSampleCounts = 1
        }));
        Assert.False(c.Has(GpuQuirk.Msaa2xAs4x));
        Assert.Equal(0, c.MsaaSamples(2));
        Assert.Equal(0, c.MsaaSamples(4));
    }

    [Fact]
    public void PowerVrIsTileBasedWithMobileBlobQuirks()
    {
        GpuCapabilities c = GpuQuirkTable.Select(Device(GpuQuirkTable.VendorImagination, GpuQuirkTable.DriverImaginationProprietary, GpuQuirkTable.MakeVersion(1, 426, 234)));
        Assert.Equal(GpuVendor.Imagination, c.Vendor);
        Assert.True(c.Has(GpuQuirk.TileBased));
        Assert.True(c.Has(GpuQuirk.AvoidPushDescriptors));
        Assert.False(c.Has(GpuQuirk.AvoidClearAttachments));
    }

    [Theory]
    [InlineData(GpuQuirkTable.VendorSamsung)]
    [InlineData(GpuQuirkTable.VendorAmd)]
    public void SamsungXclipseIsImmediateMode(uint vendor)
    {
        GpuCapabilities c = GpuQuirkTable.Select(Device(vendor, GpuQuirkTable.DriverSamsungProprietary, GpuQuirkTable.MakeVersion(2, 0)));
        Assert.Equal(GpuDriver.SamsungProprietary, c.Driver);
        Assert.False(c.Has(GpuQuirk.TileBased));
        Assert.Equal(GpuQuirk.None, c.Quirks);
    }

    [Fact]
    public void AdrenoProfileOnDesktopRemovesFeaturesAndActsAsTheBlob()
    {
        GpuCapabilities c = GpuQuirkTable.Select(s_nvidia, GpuProfile.Adreno);
        Assert.Equal(GpuVendor.Qualcomm, c.Vendor);
        Assert.Equal(GpuDriver.QualcommProprietary, c.Driver);
        Assert.False(c.Has(GpuFeature.TextureCompressionBC));
        Assert.False(c.Has(GpuFeature.SampleRateShading));
        Assert.False(c.Has(GpuFeature.MemoryBudget));
        Assert.False(c.Has(GpuFeature.ShaderStorageImageWriteWithoutFormat));
        Assert.True(c.Has(GpuFeature.DepthClamp));
        Assert.True(c.Has(GpuFeature.Timestamps));
        Assert.True((c.Masked & GpuFeature.TextureCompressionBC) != 0);
        Assert.Equal(128u, c.Limits.MaxPushConstantsSize);
        Assert.Equal(1u | 2 | 4, c.Limits.FramebufferSampleCounts);
        Assert.True(c.Has(GpuQuirk.StaticExtendedDynamicState));
        Assert.True(c.Has(GpuQuirk.DynamicIndexLowering));
        Assert.True(c.Has(GpuQuirk.TileBased));
        Assert.True(c.Has(GpuQuirk.ConservativeMemoryBudget));
        Assert.Contains("emulating Qualcomm", c.Describe());
    }

    [Fact]
    public void MaliProfileOnDesktopShrinksLimits()
    {
        GpuCapabilities c = GpuQuirkTable.Select(s_nvidia, GpuProfile.Mali);
        Assert.Equal(GpuVendor.Arm, c.Vendor);
        // as the Mali-G57 MC2 (r54) reports: depth clamp but no clip distance. Depth clamp stays: only the pipelines of
        // programs that write their own depth use it (their far plane is a fragment discard), the hardware clips the
        // far plane of every other one (no fragment discard)
        Assert.True(c.Has(GpuFeature.DepthClamp));
        Assert.False(c.Has(GpuFeature.ShaderClipDistance));
        Assert.False(c.Has(GpuQuirk.FarPlaneDiscard));
        Assert.False(c.Has(GpuFeature.TextureCompressionBC));
        Assert.False(c.Has(GpuFeature.FillModeNonSolid));
        // the real device's limits: no texture-unit cap (Nvidia's own limits win), 7 sets, no 2x framebuffers
        Assert.Equal(1048576u, c.Limits.MaxPerStageDescriptorSamplers);
        Assert.Equal(7u, c.Limits.MaxBoundDescriptorSets);
        Assert.Equal(1u | 4 | 8, c.Limits.FramebufferSampleCounts);
        Assert.True(c.Has(GpuQuirk.Msaa2xAs4x));
        Assert.False(c.Has(GpuQuirk.StaticExtendedDynamicState));
    }

    [Fact]
    public void FarPlaneWithoutClipDistance()
    {
        GpuFeature mali = GpuFeature.DepthClamp | GpuFeature.DynamicRendering | GpuFeature.ExtendedDynamicState;
        // depth clamp, no clip distance: the hardware clips both planes for every pipeline without depth clamp (no
        // fragment discard: on Mali it turned off the early depth/stencil tests of every draw); depth clamp stays for the
        // programs that write their own depth, which discard past the far plane (masking it left Zero Time Dilemma black)
        GpuCapabilities c = GpuQuirkTable.Select(Device(GpuQuirkTable.VendorArm, GpuQuirkTable.DriverArmProprietary, GpuQuirkTable.MakeVersion(54, 1), mali));
        Assert.False(c.Has(GpuQuirk.FarPlaneDiscard));
        Assert.True(c.Has(GpuFeature.DepthClamp));
        Assert.True((c.Masked & GpuFeature.DepthClamp) == 0);
        Assert.Contains("hardware clips the far and the near plane; only programs that write their own depth clamp depth and discard past the far plane", c.Describe());
        // forced on (testing the discard path): depth clamp stays
        GpuCapabilities on = GpuQuirkTable.Select(Device(GpuQuirkTable.VendorArm, GpuQuirkTable.DriverArmProprietary, 1, mali), overrides: "+FarPlaneDiscard");
        Assert.True(on.Has(GpuQuirk.FarPlaneDiscard));
        Assert.True(on.Has(GpuFeature.DepthClamp));
        // neither: the hardware clips the far plane, nothing to emulate
        GpuCapabilities none = GpuQuirkTable.Select(Device(GpuQuirkTable.VendorArm, GpuQuirkTable.DriverArmProprietary, 1, GpuFeature.DynamicRendering));
        Assert.False(none.Has(GpuQuirk.FarPlaneDiscard));
        // a desktop GPU has both: clip distance, no quirk
        Assert.False(GpuQuirkTable.Select(s_nvidia).Has(GpuQuirk.FarPlaneDiscard));
        // forced on a desktop GPU (testing the discard path)
        Assert.True(GpuQuirkTable.Select(s_nvidia, overrides: "+FarPlaneDiscard").Has(GpuQuirk.FarPlaneDiscard));
    }

    [Fact]
    public void ProfilesNeverAddWhatTheDeviceLacks()
    {
        GpuDeviceInfo weak = Device(GpuQuirkTable.VendorNvidia, GpuQuirkTable.DriverNvidiaProprietary, 1, GpuFeature.Timestamps, s_desktopLimits with
        {
            FramebufferSampleCounts = 1 | 4,
            MaxPerStageDescriptorSamplers = 8
        });
        GpuCapabilities c = GpuQuirkTable.Select(weak, GpuProfile.Adreno);
        Assert.Equal(GpuFeature.Timestamps, c.Features);
        Assert.Equal(1u | 4, c.Limits.FramebufferSampleCounts);
        Assert.Equal(8u, GpuQuirkTable.Select(weak, GpuProfile.Mali).Limits.MaxPerStageDescriptorSamplers);
    }

    [Fact]
    public void DesktopProfileOnAPhoneDisablesVendorQuirks()
    {
        GpuCapabilities c = GpuQuirkTable.Select(s_adrenoBlob, GpuProfile.Desktop);
        Assert.Equal(GpuDriver.QualcommProprietary, c.Driver);
        Assert.False(c.Has(GpuQuirk.StaticExtendedDynamicState));
        Assert.False(c.Has(GpuQuirk.TileBased));
        Assert.False(c.Has(GpuFeature.TextureCompressionBC)); // the device still lacks it
    }

    [Fact]
    public void OverridesForceQuirksAndRemoveFeatures()
    {
        GpuCapabilities c = GpuQuirkTable.Select(s_adrenoBlob, GpuProfile.Native, "-StaticExtendedDynamicState, +Msaa2xAs4x ,-timestamps,bogus,+SampleRateShading");
        Assert.False(c.Has(GpuQuirk.StaticExtendedDynamicState));
        Assert.True(c.Has(GpuQuirk.Msaa2xAs4x));
        Assert.True(c.Has(GpuQuirk.DynamicIndexLowering));
        Assert.False(c.Has(GpuFeature.Timestamps));
        Assert.True((c.Masked & GpuFeature.Timestamps) != 0);
        // features can only be removed: "+SampleRateShading" names no quirk
        Assert.Equal(["bogus", "+SampleRateShading"], c.UnknownOverrides);
        Assert.Contains(c.QuirkReasons, r => r.StartsWith("StaticExtendedDynamicState: forced off"));
        Assert.DoesNotContain(c.QuirkReasons, r => r.StartsWith("StaticExtendedDynamicState: Qualcomm"));
        Assert.Contains("'bogus' is not a quirk", c.Describe());

        GpuCapabilities on = GpuQuirkTable.Select(s_nvidia, GpuProfile.Native, "TileBased");
        Assert.Equal(GpuQuirk.TileBased, on.Quirks);
    }

    [Fact]
    public void Vulkan11DeviceUsesRenderPassesAndStaticState()
    {
        GpuDeviceInfo old = Device(GpuQuirkTable.VendorQualcomm, GpuQuirkTable.DriverQualcommProprietary, GpuQuirkTable.MakeVersion(512, 454),
            Desktop & ~(GpuFeature.DynamicRendering | GpuFeature.ExtendedDynamicState | GpuFeature.TextureCompressionBC)) with
        {
            ApiVersion = GpuQuirkTable.MakeVersion(1, 1, 128)
        };
        GpuCapabilities c = GpuQuirkTable.Select(old);
        Assert.True(c.Has(GpuQuirk.RenderPasses));
        Assert.True(c.Has(GpuQuirk.StaticExtendedDynamicState));
        Assert.True(c.Has(GpuQuirk.StaticDepthBiasEnable));
        Assert.Contains(c.QuirkReasons, r => r.StartsWith("RenderPasses:"));
        // what the device cannot do is not overridable; Turnip on the same phone (no blob quirks) still needs them
        Assert.True(GpuQuirkTable.Select(old, GpuProfile.Native, "-RenderPasses,-StaticExtendedDynamicState").Has(GpuQuirk.RenderPasses | GpuQuirk.StaticExtendedDynamicState));
        GpuCapabilities turnip = GpuQuirkTable.Select(old with
        {
            DriverId = GpuQuirkTable.DriverTurnip,
            DriverVersion = GpuQuirkTable.MakeVersion(24, 1)
        });
        Assert.True(turnip.Has(GpuQuirk.RenderPasses | GpuQuirk.StaticExtendedDynamicState));
    }

    [Fact]
    public void RenderPassesFollowSuspectDriversAndOverrides()
    {
        Assert.False(GpuQuirkTable.Select(s_nvidia).Has(GpuQuirk.RenderPasses));
        Assert.Equal(GpuQuirk.RenderPasses, GpuQuirkTable.Select(s_nvidia, GpuProfile.Native, "+RenderPasses").Quirks);
        // proprietary mobile blobs with suspect dynamic rendering get render passes (DuckStation); a phone whose
        // driver has working dynamic rendering can turn them off
        Assert.True(GpuQuirkTable.Select(s_adrenoBlob).Has(GpuQuirk.RenderPasses));
        Assert.False(GpuQuirkTable.Select(s_adrenoBlob, GpuProfile.Native, "-RenderPasses").Has(GpuQuirk.RenderPasses));
        Assert.False(GpuQuirkTable.Select(Device(GpuQuirkTable.VendorQualcomm, GpuQuirkTable.DriverTurnip, GpuQuirkTable.MakeVersion(24, 1))).Has(GpuQuirk.RenderPasses));
    }

    [Fact]
    public void AdrenoVulkan11ProfileRemovesDynamicRendering()
    {
        GpuCapabilities c = GpuQuirkTable.Select(s_nvidia, GpuProfile.AdrenoVulkan11);
        Assert.Equal(GpuVendor.Qualcomm, c.Vendor);
        Assert.False(c.Has(GpuFeature.DynamicRendering));
        Assert.False(c.Has(GpuFeature.ExtendedDynamicState));
        Assert.False(c.Has(GpuFeature.TextureCompressionBC));
        Assert.True(c.Has(GpuQuirk.RenderPasses | GpuQuirk.StaticExtendedDynamicState | GpuQuirk.StaticDepthBiasEnable | GpuQuirk.TileBased));
        Assert.Contains("emulating Qualcomm", c.Describe());
    }

    [Theory]
    [InlineData("adreno-vk11", GpuProfile.AdrenoVulkan11)]
    [InlineData("adreno", GpuProfile.Adreno)]
    [InlineData(" Mali ", GpuProfile.Mali)]
    [InlineData("desktop", GpuProfile.Desktop)]
    [InlineData("", GpuProfile.Native)]
    [InlineData(null, GpuProfile.Native)]
    [InlineData("powervr", GpuProfile.Native)]
    public void ParsesProfiles(string? s, GpuProfile p) => Assert.Equal(p, GpuQuirkTable.ParseProfile(s));

    [Fact]
    public void DescribeListsFeaturesLimitsAndQuirks()
    {
        string d = GpuQuirkTable.Select(s_nvidia, GpuProfile.Adreno).Describe();
        Assert.Contains("GPU profile: adreno", d);
        Assert.Contains("TextureCompressionBC(profile)", d);
        Assert.Contains("GPU limits: pushConstants 128", d);
        Assert.Contains("GPU quirks: TileBased DynamicIndexLowering", d);
    }

    // ------------------------------------------------------------------ colour read in the draw (programmable blending)

    private const GpuFeature Interlock = GpuFeature.FragmentShaderPixelInterlock | GpuFeature.FragmentShaderSampleInterlock
        | GpuFeature.ShaderStorageImageMultisample | GpuFeature.FragmentStoresAndAtomics;

    [Fact]
    public void ColourReadPathIsRasterizationOrderWhenTheDeviceHasIt()
    {
        GpuCapabilities c = GpuQuirkTable.Select(Device(GpuQuirkTable.VendorQualcomm, GpuQuirkTable.DriverQualcommProprietary, GpuQuirkTable.MakeVersion(512, 744),
            Desktop | GpuFeature.RasterizationOrderColor), GpuProfile.Native);
        Assert.Equal(ColourReadPath.RasterizationOrder, c.ColourReadPath);
        Assert.Contains("GPU colour read in the draw: rasterization-order", c.Describe());
    }

    [Fact]
    public void ColourReadPathWithoutRasterizationOrderNamesTheMissingFeaturesAndTheInterlockOption()
    {
        // GTX 1650 / Iris Xe: no rasterization-order attachment access, but pixel and sample interlock
        GpuCapabilities withInterlock = GpuQuirkTable.Select(Device(GpuQuirkTable.VendorNvidia, GpuQuirkTable.DriverNvidiaProprietary, (566u << 22) | (36u << 14),
            Desktop | Interlock), GpuProfile.Native);
        Assert.Equal(ColourReadPath.Undefined, withInterlock.ColourReadPath);
        string line = withInterlock.ColourReadPathLine();
        Assert.StartsWith("GPU colour read in the draw: undefined", line);
        Assert.Contains("interlock possible (1x and MSAA)", line);
        Assert.EndsWith("missing: RasterizationOrderColor", line);
        Assert.Contains(line, withInterlock.Describe());

        // pixel interlock without multisampled storage images: only the 1x scenes could use it
        GpuCapabilities pixelOnly = GpuQuirkTable.Select(Device(GpuQuirkTable.VendorIntel, 0, 0,
            Desktop | GpuFeature.FragmentShaderPixelInterlock | GpuFeature.FragmentStoresAndAtomics), GpuProfile.Native);
        Assert.Contains("interlock possible (1x only)", pixelOnly.ColourReadPathLine());
        Assert.EndsWith("missing: RasterizationOrderColor FragmentShaderSampleInterlock ShaderStorageImageMultisample", pixelOnly.ColourReadPathLine());

        // nothing at all (SwiftShader/lavapipe class)
        GpuCapabilities none = GpuQuirkTable.Select(Device(0x1AE0, 0, 0, Desktop), GpuProfile.Native);
        Assert.Contains("interlock not possible", none.ColourReadPathLine());
        Assert.EndsWith("missing: RasterizationOrderColor FragmentShaderPixelInterlock FragmentShaderSampleInterlock ShaderStorageImageMultisample FragmentStoresAndAtomics",
            none.ColourReadPathLine());
    }

    [Fact]
    public void ColourReadPathSaysInterlockWhenTheRendererEnabledIt()
    {
        GpuCapabilities c = GpuQuirkTable.Select(Device(GpuQuirkTable.VendorNvidia, GpuQuirkTable.DriverNvidiaProprietary, (566u << 22) | (36u << 14),
            Desktop | Interlock), GpuProfile.Native);
        c.PixelInterlockEnabled = true;

        Assert.Equal(ColourReadPath.Interlock, c.ColourReadPath);
        string line = c.ColourReadPathLine();
        Assert.StartsWith("GPU colour read in the draw: interlock (one-sample scenes", line);
        // (sample interlock for MSAA: possible on this device, enabled only by the renderer)
        Assert.Contains("MSAA scenes undefined (sample interlock possible, off)", line);
        Assert.Contains(line, c.Describe());
        c.SampleInterlockEnabled = true;
        Assert.Contains("MSAA scenes: the same per sample in a sample-interlock critical section", c.ColourReadPathLine());
    }

    [Theory]
    [InlineData(GpuProfile.Adreno)]
    [InlineData(GpuProfile.Mali)]
    public void MobileProfilesRemoveTheInterlock(GpuProfile profile)
    {
        GpuCapabilities c = GpuQuirkTable.Select(Device(GpuQuirkTable.VendorNvidia, GpuQuirkTable.DriverNvidiaProprietary, (566u << 22) | (36u << 14),
            Desktop | Interlock), profile);
        Assert.False(c.Has(GpuFeature.FragmentShaderPixelInterlock));
        Assert.False(c.Has(GpuFeature.FragmentShaderSampleInterlock));
        Assert.Contains("FragmentShaderPixelInterlock(profile)", c.ColourReadPathLine());
        Assert.Contains("interlock not possible", c.ColourReadPathLine());
    }

    // ------------------------------------------------------------------ custom drivers

    private static string MakeZip(string dir, string meta, params string[] files)
    {
        string zip = Path.Combine(dir, $"pkg{Guid.NewGuid():N}.zip");
        using ZipArchive z = ZipFile.Open(zip, ZipArchiveMode.Create);
        using (var w = new StreamWriter(z.CreateEntry("meta.json").Open()))
        {
            w.Write(meta);
        }

        foreach (string f in files)
        {
            using (var w = new StreamWriter(z.CreateEntry(f).Open()))
            {
                w.Write("ELF");
            }
        }

        return zip;
    }

    private const string TurnipMeta = """{"schemaVersion":1,"name":"Turnip v24.1","description":"Mesa Turnip","author":"K11MCH1","packageVersion":"1","vendor":"Mesa","driverVersion":"Vulkan 1.3.274","minApi":27,"libraryName":"vulkan.ad07XX.so"}""";

    [Fact]
    public void DriverStoreInstallsListsAndRemoves()
    {
        string root = Path.Combine(Path.GetTempPath(), $"vs-drivers-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var store = new CustomDriverStore(Path.Combine(root, "gpu_drivers"));
            InstalledGpuDriver d = store.Install(MakeZip(root, TurnipMeta, "vulkan.ad07XX.so", "../evil.so", "sub/x.so"), deviceApiLevel: 33);
            Assert.Equal("Turnip_v24.1", d.Id);
            Assert.True(File.Exists(d.LibraryPath));
            Assert.EndsWith(Path.DirectorySeparatorChar.ToString(), d.Directory);
            Assert.False(File.Exists(Path.Combine(store.Root, "evil.so")));
            Assert.False(Directory.Exists(Path.Combine(d.Directory, "sub")));
            IReadOnlyList<InstalledGpuDriver> list = store.List();
            Assert.Single(list);
            Assert.Equal("Vulkan 1.3.274", list[0].Meta.DriverVersion);
            Assert.NotNull(store.Find("Turnip_v24.1"));
            Assert.Null(store.Find(""));
            // reinstall replaces
            store.Install(MakeZip(root, TurnipMeta, "vulkan.ad07XX.so"));
            Assert.Single(store.List());
            Assert.True(store.Remove("Turnip_v24.1"));
            Assert.False(store.Remove("../.."));
            Assert.Empty(store.List());
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Theory]
    [InlineData("""{"schemaVersion":2,"name":"x","libraryName":"a.so"}""", "schemaVersion")]
    [InlineData("""{"schemaVersion":1,"name":"","libraryName":"a.so"}""", "no name")]
    [InlineData("""{"schemaVersion":1,"name":"x","libraryName":"../a.so"}""", "libraryName")]
    [InlineData("""{"schemaVersion":1,"name":"x","libraryName":"a.dll"}""", "libraryName")]
    [InlineData("""not json""", "JSON")]
    public void BadMetaIsRejected(string json, string why)
    {
        Assert.Null(CustomDriverMeta.Parse(json, out string? err));
        Assert.Contains(why, err);
    }

    [Fact]
    public void DriverStoreRejectsUnusablePackages()
    {
        string root = Path.Combine(Path.GetTempPath(), $"vs-drivers-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var store = new CustomDriverStore(Path.Combine(root, "d"));
            Assert.Contains("not in the package", Assert.Throws<InvalidDataException>(() => store.Install(MakeZip(root, TurnipMeta))).Message);
            Assert.Contains("API 27", Assert.Throws<InvalidDataException>(() => store.Install(MakeZip(root, TurnipMeta, "vulkan.ad07XX.so"), deviceApiLevel: 26)).Message);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void DriverSettingsRoundTrip()
    {
        string path = Path.Combine(Path.GetTempPath(), $"vs-gpu-{Guid.NewGuid():N}.json");
        try
        {
            Assert.Equal("", GpuDriverSettings.Load(path).Driver);
            new GpuDriverSettings { Driver = "Turnip_v24.1", Turbo = true, PatchBcn = false }.Save(path);
            var s = GpuDriverSettings.Load(path);
            Assert.Equal("Turnip_v24.1", s.Driver);
            Assert.True(s.Turbo);
            Assert.False(s.PatchBcn);
            Assert.False(s.FileRedirect);
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>The "Driver da GPU" screen's information block (VitaSharp.Mobile.Core.Gpu.GpuInfoView): the rows, the
    /// feature chips and the quirk lines, workarounds first.</summary>
    [Fact]
    public void GpuInfoViewDescribesTheDeviceFeaturesAndQuirks()
    {
        GpuCapabilities adreno = GpuQuirkTable.Select(s_adrenoBlob);
        IReadOnlyList<GpuInfoRow> rows = VitaSharp.Mobile.Core.Gpu.GpuInfoView.Rows(adreno);
        Assert.Equal(["GPU", "Driver", "Vulkan"], rows.Take(3).Select(r => r.Label));
        Assert.Equal("test GPU", rows[0].Value);
        Assert.EndsWith("512.744", rows[1].Value);
        Assert.Equal("1.3.250", rows[2].Value);
        Assert.Contains("tile-based", rows[3].Value);
        Assert.DoesNotContain("VK_EXT_memory_budget", rows[4].Value); // the blob has no budget extension: a heap fraction
        Assert.Equal("Turnip 24.1", VitaSharp.Mobile.Core.Gpu.GpuInfoView.Rows(adreno, "Turnip 24.1")[1].Value);

        IReadOnlyList<GpuFeatureChip> chips = VitaSharp.Mobile.Core.Gpu.GpuInfoView.Features(adreno);
        Assert.False(chips.Single(c => c.Name == "BCn").Present);
        GpuFeatureChip patched = VitaSharp.Mobile.Core.Gpu.GpuInfoView.Features(adreno, bcnPatched: true).Single(c => c.Name == "BCn");
        Assert.True(patched.Present);
        Assert.Equal("via BCeNabler", patched.Note);

        IReadOnlyList<GpuQuirkLine> quirks = VitaSharp.Mobile.Core.Gpu.GpuInfoView.Quirks(adreno);
        Assert.Contains(quirks, q => q.Quirk == GpuQuirk.TileBased && q.Workaround);
        Assert.Contains(quirks, q => q.Quirk == GpuQuirk.CustomDriverCapable && !q.Workaround);
        Assert.All(quirks, q => Assert.False(string.IsNullOrEmpty(q.Description)));
        int lastWorkaround = quirks.ToList().FindLastIndex(q => q.Workaround), firstOther = quirks.ToList().FindIndex(q => !q.Workaround);
        Assert.True(lastWorkaround < firstOther, "workarounds come first");

        GpuCapabilities nvidia = GpuQuirkTable.Select(s_nvidia);
        Assert.Empty(VitaSharp.Mobile.Core.Gpu.GpuInfoView.Quirks(nvidia));
        Assert.Contains("VK_EXT_memory_budget", VitaSharp.Mobile.Core.Gpu.GpuInfoView.Rows(nvidia)[4].Value);
        Assert.True(VitaSharp.Mobile.Core.Gpu.GpuInfoView.Features(nvidia).Single(c => c.Name == "BCn").Present);
    }
}
