# Mobile GPUs: capability and quirk layer (branch feat/adreno)

Preparation for the Android port: the Vulkan renderer no longer assumes a desktop GPU. Every optional feature it
uses is checked against one capabilities object built at device creation, known driver bugs of Qualcomm's Adreno
driver (and of the other mobile blobs) are worked around behind quirk flags, and tile-based GPUs get per-scene
load/store ops. The mobile paths were first exercised on the GTX 1650 with emulated device profiles
(`--gpu-profile=adreno|mali`); since 30/10/2026 they have also run on a real Mali phone ([below](#real-device-mali-g57-mc2-30102026)).
No Adreno has run them yet.

## Where things are

| File | |
|---|---|
| `src/VitaSharp.Core/Gpu/GpuQuirks.cs` | `GpuQuirkTable` (the table, the test profiles, the selection logic), `GpuCapabilities`, `GpuDeviceInfo`. Pure C#, unit-tested (`tests/VitaSharp.Tests/GpuQuirkTests.cs`) |
| `src/VitaSharp.Renderer.Vulkan/VkCore.cs` | gathers features, extensions, limits and `VkPhysicalDeviceDriverProperties`, builds `VkCore.Caps`, enables only what `Caps` allows, logs `Caps.Describe()` once at startup |
| `VulkanRenderer.Mobile.cs` | texture-unit cap for small descriptor limits, the "Mobile paths" summary (info.txt) |
| `VulkanRenderer.Tiler.cs` | tile-based load/store ops, load/store counters (`PERF gpu` line, info.txt) |
| `VulkanRenderer.StaticState.cs` | static fallback for broken extended dynamic state |
| `BcSoftware.cs` | CPU BC decode with a content-addressed cache |
| `ShaderGenerator.LowerDynamicIndexing` | switch lowering of dynamically indexed register words |
| `src/VitaSharp.Core/Gpu/CustomGpuDriver.cs` | custom driver packages (meta.json + zip), store, settings |
| `src/VitaSharp.Renderer.Vulkan/IVulkanDriverProvider.cs`, `VulkanLoader.DriverProvider` | hook that replaces the system Vulkan driver |
| `src/VitaSharp.Android/Gpu/AdrenoToolsDriverLoader.cs` | libadrenotools implementation of the hook (in the app, not run yet) |

Switches: `--gpu-profile=adreno|adreno-vk11|mali|desktop` (`run`, `test`, scenario `args=`, `replay-gpu`) or
`VITASHARP_GPU_PROFILE`; `VITASHARP_GPU_QUIRKS=+Quirk,-Quirk,-Feature` forces quirks on/off or removes features
(for example `-StaticExtendedDynamicState` on a phone to check whether the workaround is still needed, or
`+TileBased,-Timestamps` on the desktop).

## Capabilities and fallbacks

Every optional feature the renderer touches, what it is used for, and what happens without it. "Not used" features
are queried so the log and info.txt say what the device has, and are never enabled.

| Feature / limit | Used for | Without it |
|---|---|---|
| `textureCompressionBC` | GXM UBC1-UBC5, SBC4/SBC5 sampled compressed | with `textureCompressionASTC_LDR`: transcoded to ASTC 4x4 (UBC1-3 RGB/RGBA, UBC4 luminance, UBC5 luminance+alpha behind a view swizzle), with a per-title disk cache ([mobile renderer notes](mobile-renderer.md#2-astc-transcoding-with-a-disk-cache-coregpuastccs-astctranscodercs-coregputranscodediskcachecs)); otherwise, and for SBC4/SBC5, CPU decode to RGBA8 (BC4: R001, BC5: RG01; SBC4/SBC5 to R8G8B8A8_SNORM, exact RGTC signed decode), cached by content hash (64 MB LRU). GXM has no BC6H/BC7. Android: libadrenotools' BCeNabler may enable BCn on Qualcomm drivers that hide it (`IVulkanDriverProvider.TryEnableBcn`) |
| `textureCompressionASTC_LDR` | BC/PVRTC transcoded to ASTC 4x4 on devices without BC (enabled only then) | RGBA8 (as before); `VITASHARP_ASTC=0` forces that |
| dynamic rendering (Vulkan 1.3) | single-sampled scene renderings | render passes and framebuffers (`RenderPasses`, the Vulkan 1.1 path: [mobile renderer notes](mobile-renderer.md#3-the-vulkan-11-path-vulkanrendererrenderpassescs)) |
| extended dynamic state 1/2 (Vulkan 1.3) | cull mode, topology, depth/stencil state, depth bias enable | baked into the pipelines (`StaticExtendedDynamicState`, `StaticDepthBiasEnable`) |
| `shaderStorageImageWriteWithoutFormat` | not used | - |
| `sampleRateShading` | programmable blending in MSAA scenes per sample (`gl_SampleID`) | shaders read sample 0 (part of the shader cache key, as before) |
| framebuffer sample counts | GXM 2X/4X downscale MSAA | 2X with 4 samples when the device has 4 but not 2 (Mali, `Msaa2xAs4x`); no usable count: 2x2 supersampling (existing fallback) |
| `VK_EXT_rasterization_order_attachment_access` / `VK_ARM_...` | programmable blending in MSAA render passes | input attachment + by-region barrier per draw, small draws split per triangle (as before). With it: the subpass and pipelines declare rasterization-order colour access, no barriers, no splitting. Not present on the GTX 1650 / Iris Xe: **untested** |
| `VK_EXT_multisampled_render_to_single_sampled` | only with `VITASHARP_MSAA_RTSS=1` (off by default; render-pass path with deferred renderings, the Mali-G57): native MSAA scenes render to the one-sample surface, LOAD fills every sample with its pixel and STORE resolves; depth/stencil keeps its multisampled image; no multisampled colour image, scene-start copy or sample-load draw (`VulkanRenderer.MsaaRtss.cs`). A surface whose scene needs the samples outside a rendering (mid-scene break, programmable blending, tile word, raw outputs) continues from the stored pixels and uses the default path from then on | the default path. No PC GPU here has it (GTX 1650, Iris Xe, SwiftShader): checked on the phone only |
| `VK_EXT_memory_budget` | eviction under memory pressure, VRAM logs | pressure = renderer bytes / 80% of the largest device heap; 50% on mobile/unified-memory devices (`ConservativeMemoryBudget`: Android kills apps before the heap is full) |
| `maxPushConstantsSize` | 32 bytes of push constants | 128 is the Vulkan minimum: always fits |
| per-stage samplers / sampled images, `maxDescriptorSetSamplers` | 16 vertex + 16 fragment texture units + 2 framebuffer-fetch samplers | fewer units bound (the Mali-G57 reports 8388608 per stage, so it binds all of them); a draw whose program samples a missing unit is skipped with a warning |
| `maxStorageBufferRange` | the 288 MB CDRAM mirror bound whole as the mapped-slot storage buffer (`VulkanRenderer.Mapped.cs`) | below 288 MB (the Vulkan minimum 128 MB of lavapipe/SwiftShader; the Mali-G57 reports 2 GB): each stage binds a window of at most the limit holding the ranges it reads (`MappedWindow.cs`), ranges farther apart are copied into the scratch area; `VITASHARP_GPU_MAX_STORAGE_RANGE=<MB>` forces it for testing (9 dumps, 5,782 frames pixel-identical at 128 MB) |
| `maxBoundDescriptorSets` | 4 sets | 4 is the Vulkan minimum: always fits |
| `geometryShader`, `logicOp`, 16-bit storage, `shaderInt16` | not used (GXM has no logic op; the generator packs halves with `packHalf2x16`) | - |
| `depthClamp` | only for fragment programs that write their own depth (DEPTHF, since 05/12/2026: Zero Time Dilemma's GL-style log depth has z < 0 near the camera; VkCore.FragmentDepthClamp). Every other program: off since 08/11/2026, GXM clips the near plane (The Amazing Spider-Man's loading screen and pause menu lost their lower half with depth clamp; VkCore.DepthClamp) | the near plane clips every program (a DEPTHF program in front of z = 0 is lost). A Mali without clip distances keeps the feature (until 06/12/2026 it was masked there and Zero Time Dilemma's rooms stayed black): its DEPTHF pipelines clamp and discard beyond the far plane (`ShaderGenerator.FragmentClipFar`) |
| `shaderClipDistance` | the GXM far plane (`gl_ClipDistance[0] = w - z`): depth clamp also turns off the hardware's far clip | nothing: the renderer never enables depth clamp (GXM clips the near plane), so the hardware clips the far plane; `+FarPlaneDiscard` (testing) passes w - z as a varying at location 14 and discards where it is negative, after the rest of the fragment shader. With depthClamp (Mali-G57) only the draws of fragment programs that write their own depth pass that varying and discard (their pipelines clamp depth, so the hardware no longer clips their far plane; `ShaderGenerator.FragmentClipFar`, in the key of those two shaders); every other shader is unchanged, keeps its cache entry, early depth/stencil and forward pixel kill. Mali Bifrost/Valhall has no clip distances (`maxClipDistances` 0) |
| `shaderClipDistance`, user clip planes | the planes a vertex program writes (vo1 bits 0-7) are `gl_ClipDistance[1..7]` | only for the draws of those programs: the distances go to the fragment shader as varyings (locations 15 and 0, four each) and it discards where one is negative, as Mesa's `nir_lower_clip` (`ShaderHints.FragmentClip`, in the key of both shaders; every other shader keeps its key and its early depth/stencil tests). F8: `fclip=` in draws.txt and in the draw ring, `N draws clipped by a fragment discard` in `PERF mobile` |
| colour formats that render but do not blend (`COLOR_ATTACHMENT` without `COLOR_ATTACHMENT_BLEND`; Mali: 32-bit float such as R32G32_SFLOAT) | GXM colour surfaces in their own format | the surface keeps its format (`RenderableFormat`); a blended draw into it is drawn unblended with a warning. Until fix/mali-g57 such surfaces fell back to RGBA8: half the bytes per pixel, raw 32-bit outputs skipped, no writeback (Uncharted's title background black) |
| `fillModeNonSolid` | GXM line/point polygon modes | drawn filled (as before) |
| `wideLines` | GXM line width | 1-pixel lines (as before) |
| timestamps | `PERF gpu` GPU time | "no timestamps" (the load/store counters are still printed) |
| pipeline cache | driver's `VkPipelineCache` blob per title | header checked against vendor, device, driver version and UUID (as before); Qualcomm drivers (`PipelineCachePerDriverBuild`) get one file per driver build (hash of driver ID, name, info string and version) because custom drivers replace the system one without changing the IDs |

Also checked but not a quirk: shaders are compiled for the Vulkan 1.0 SPIR-V environment (SPIR-V 1.0), which every
mobile driver accepts. The minimum is Vulkan 1.1 (`VK_KHR_sampler_mirror_clamp_to_edge` when present;
`shaderClipDistance` was required until branch fix/mali-g57): devices without the 1.3 features render with render passes and static pipeline state (Adreno 6xx on
older drivers exposes only Vulkan 1.1). Until branch feat/mobile-renderer the renderer required Vulkan 1.3.

## Quirk table

Selected by `GpuQuirkTable.Select` from the vendor ID, `VkPhysicalDeviceDriverProperties::driverID` and the driver
version (without driver properties: vendor plus Vita3K's rule, a Qualcomm major version below 100 is Turnip).
"All versions" means the references disable the feature on every version of that driver; no fixed version is known.

| Quirk | Applies to | Workaround | Source |
|---|---|---|---|
| `TileBased` | Qualcomm (blob and Turnip), ARM, Imagination, Apple, Broadcom | per-scene load/store ops (below) | architecture |
| `DynamicIndexLowering` | Qualcomm proprietary, all versions | USSE indexed operands (`r[i >> 2][i & 3]`, `OpVectorExtractDynamic`/`OpVectorInsertDynamic`) go through `dynR_<bank>`/`dynW_<bank>` switch helpers. VitaSharp has no sampler or UBO descriptor arrays (textures are separate bindings, uniforms one SSBO), so the register banks are the only dynamically indexed objects | Dolphin `BUG_BROKEN_DYNAMIC_SAMPLER_INDEXING` (lowered to a switch); yuzu `has_broken_spirv_subgroup_mask_vector_extract_dynamic` (Qualcomm) |
| `StaticExtendedDynamicState` | Qualcomm proprietary, all versions | cull mode, front face, topology, depth test/write/compare, stencil test/ops baked into the pipeline key and pipeline (`PipelineKey.Static`, 0 elsewhere); only Vulkan 1.0 dynamic state remains. Background pipeline prediction includes the static state; pipelines.list recording and prewarm are off (recipes do not record it) | yuzu: "Qualcomm drivers have broken VK_EXT_extended_dynamic_state" |
| `StaticDepthBiasEnable` | Qualcomm proprietary, all versions | depth bias always enabled in the pipeline, zero bias when the draw has none (exact) instead of `vkCmdSetDepthBiasEnable` | yuzu: VK_EXT_extended_dynamic_state2 reported but broken on newer Qualcomm drivers |
| `AvoidPushDescriptors` | Qualcomm, ARM, Imagination proprietary | none needed: the renderer allocates descriptor sets | yuzu (slow on Qualcomm), DuckStation ("broken on Adreno v502") |
| `AvoidClearAttachments` | Qualcomm, ARM proprietary | none needed: clears are load ops, or `vkCmdClearColorImage` outside renderings | precautionary; DuckStation avoids it in feedback passes / on NVIDIA |
| `DynamicRenderingSuspect` | Qualcomm, ARM, Imagination proprietary | selects `RenderPasses` (overridable with `-RenderPasses` where the driver has dynamic rendering) | DuckStation disables dynamic rendering on these blobs |
| `RenderPasses` | no Vulkan 1.3 dynamic rendering, `DynamicRenderingSuspect` drivers, `+RenderPasses` | every rendering is a render pass + framebuffer ([mobile renderer notes](mobile-renderer.md#3-the-vulkan-11-path-vulkanrendererrenderpassescs)) | Vulkan 1.1 devices; DuckStation |
| `PipelineCachePerDriverBuild` | Qualcomm (blob and Turnip) | one driver-cache file per driver build | custom drivers via libadrenotools (Vita3K, yuzu) |
| `TurnipDriver` | Qualcomm on Mesa Turnip | none of the blob quirks | Vita3K: "say it is a turnip driver if the major driver version is less than 100" |
| `CustomDriverCapable` | Qualcomm | the Android UI may offer custom drivers | Vita3K `support_custom_drivers()` |
| `Msaa2xAs4x` | any device with 4 but not 2 framebuffer samples | 2X scenes render with 4 samples | capability |
| `ConservativeMemoryBudget` | tile-based or unified-memory device without `VK_EXT_memory_budget` | eviction at 50% of the heap | capability |
| `AvoidNegativeVertexOffset` | "Apple Paravirtual device" (MoltenVK in a macOS virtual machine, as the CI runner) | a draw whose lowest index is not 0 is drawn with rewritten indices and `vertexOffset` 0 instead of a negative one | measured on the CI runner: draws lost when their vertices lie further into the upload ring |
| `FarPlaneDiscard` | only forced on (`+FarPlaneDiscard`, testing); until 09/11/2026 the default without `shaderClipDistance` (Mali) | far plane as a fragment `discard` (`ShaderGenerator.FarPlane`, part of the shader pack key). It repeated the hardware's far clip (depth clamp has been off since GXM's near plane is clipped) and, in every fragment shader, cost the early depth/stencil tests and forward pixel kill on Mali; the default now turns depth clamp off and lets the hardware clip both planes | measured on Mali-G57 |

Measured on real devices (the startup log's `Vulkan 1.x features missing`, `Vulkan limits`, `Vulkan formats` and
`Vulkan device extensions` lines, `VulkanCapabilityReport`, written before the device is created):

| Device | Driver | Missing (of what the renderer uses) | Quirks selected | Result |
|---|---|---|---|---|
| Mali-G57 MC2 (Redmi Note 14, MediaTek Helio G99), Vulkan 1.3, Android 16 | ArmProprietary 54.1.0 | `shaderClipDistance` (maxClipDistances 0), `textureCompressionBC`, `fillModeNonSolid`, `VK_EXT_memory_budget`; has depth clamp, sample-rate shading, geometry shaders, logic op, wide lines, 16-bit storage, `VK_ARM`/`VK_EXT_rasterization_order_attachment_access`, push descriptors, custom border colour, ASTC LDR (BC goes to ASTC 4x4), ETC2; D24S8; framebuffer samples 1/4/8; per-stage descriptor limits 8388608, 7 sets, 256 B push constants | `TileBased AvoidPushDescriptors AvoidClearAttachments Msaa2xAs4x DynamicRenderingSuspect ConservativeMemoryBudget RenderPasses` (`FarPlaneDiscard` until 09/11/2026) | before branch fix/mali-g57: no device ("lacks shaderClipDistance"). Now: Devious Dungeon, Knightin'+, F1 2011, Persona 4 Golden, Killzone Mercenary (into gameplay) and Uncharted render correctly ([device run](../android/README.md#phone-run-redmi-note-14-mali-g57-30102026)); no Mali driver bug seen. `-TileBased`, `-RenderPasses` (dynamic rendering), `-RasterizationOrderColor`, `-FarPlaneDiscard` and the `desktop` profile all ran F1 2011 the same |

The proprietary-only quirks key off the driver, not the vendor: a Turnip driver on the same Adreno gets none of
them. Shader-generator changes are opt-in through `ShaderGenerator.LowerDynamicIndexing`, which is part of the shader
pack key; with it off the generated GLSL is byte-identical to before (`GeneratorVersion` stays 13).

## Tile-based load/store ops

On `TileBased` devices single-sampled scene renderings are recorded into a secondary command buffer and begun in
the primary only when they end, as multisampled renderings always were, so the store ops are chosen knowing whether
the scene goes on:

- colour: always LOAD and STORE (the surface is guest memory and the Vita loads it into the tiles at scene start);
- depth/stencil: CLEAR unless the scene force-loads it, else LOAD; STORE while the scene continues; at the scene end
  DONT_CARE unless `SCE_GXM_DEPTH_STENCIL_FORCE_STORE` is set or the surface was ever read back (depth/stencil
  texture or mapped read; kept conservatively, GXM itself stores only when forced);
- MSAA scenes (unchanged): samples start DONT_CARE (the scene-start copy is drawn into them), resolve inside the
  render pass, are discarded at the scene end; depth as above.
- a force-loaded depth/stencil whose load surface no earlier scene rendered (sceGxmBeginSceneEx from an unrendered
  surface: Killzone Mercenary's main 4X scene, every frame) reads as zeroed memory; the scene's first rendering
  clears it to depth 0 / stencil 0 with its load op instead of a transfer clear before the scene and a load (on a
  tiler: a 960x544 4X D24S8 image, 8 MB written and 8 MB read per frame). Only when the render area covers the image
  and nothing is copied, packed or resampled into it; a scene without renderings still clears with a transfer.
  `VITASHARP_DEPTH_SEED_CLEAR=transfer` restores the transfer clear (A/B); the PERF gpu line ends with
  `depth seeds N cleared in the pass, N cleared by a transfer, N copied, N packed, N resampled`.
- a depth/stencil surface whose guest memory a GPU transfer (sceGxmTransferCopy/Fill) wrote is reloaded from that
  memory by the next scene that force-loads it (`VulkanRenderer.DepthMemory.cs`): on the Vita a scene without
  SCE_GXM_DEPTH_STENCIL_FORCE_STORE leaves its depth in the tile buffer, so the load reads what the transfer wrote,
  not what such scenes rendered into the renderer's one depth image per surface. Assassin's Creed III Liberation
  copies a depth image over its depth surface every frame, renders an occlusion pre-pass there without a store and
  then force-loads it for the G-buffer; loading the pre-pass's depth made a wall coplanar with an occluder flicker.
  One-sample S8D24/D16 surfaces, linear or tiled, at any internal resolution (nearest); uniform memory is a clear.
  A scene that stores the surface first drops the reload, and depth textures read guest memory until it happens.
  The log says `transfer writes depth surface ...` and `... force-loaded from guest memory a transfer wrote ...`;
  the PERF gpu line adds `depth surfaces loaded from guest memory a transfer wrote N (N as clears)`.
  `VITASHARP_DEPTH_MEMORY_LOAD=0` keeps the image (A/B).
- a display flip that reaches the GPU worker while a rendering of a scene is open (the display queue submits the flip
  of frame N at its fence, after the game queued the start of scene N+1: Killzone Mercenary 0.2-0.45 per frame on
  the phone) waits for the end of that scene and then runs in its queue order. On the Vita the flip only changes
  what the display reads and the scene is rendered whole; here a present ends the frame (rendering ended, command
  buffer submitted), so it used to split the scene: a 960x544 4X F16x4 scene stored and loaded back its samples and
  its depth (~50 MB per split). A present of the open scene's own colour surface still runs at once; held presents
  also run before sceGxmFinish, before a process ends and after 33 ms on an idle worker. GPU dumps number a present
  when the worker took it. `VITASHARP_PRESENT_IN_SCENE=break` restores the split (A/B); the PERF gpu line counts
  `presents held to the scene's end N, presents splitting a scene N`.

Since feat/mobile-renderer desktop GPUs defer their single-sampled renderings the same way (still storing depth), so
uploads and copies that do not read the scene are recorded before the rendering instead of ending it
([mobile renderer notes](mobile-renderer.md)); `VITASHARP_SCENE_BREAKS=strict` restores the old behaviour. The ops of every scene rendering are counted
and printed in the `PERF gpu` line and info.txt, e.g.
`load/store ops (tile-based, 2704 deferred renderings): colour load 2704/clear 0/dont-care 0, store 2704/dont-care 0; depth load 899/clear 1805/dont-care 0, store 899/dont-care 1805` (skullgirls_boot, adreno profile).

## The PSP compat core's GE device

The GE of the PSP compat core (pspemu) draws from the compat core's thread with `GeVulkanRasterizer`. It never submits
on the GXM renderer's queue (the renderer's worker and present thread own it):

- **the renderer's device has a second queue in its graphics family** (Adreno, Mali, NVIDIA, Intel): the GE shares the
  device and submits on that queue (`VkCore.SecondaryQueue`), with its own command pool, fence and allocations
  (counted in the renderer's memory budget, without the renderer's reclaim, which runs on the renderer's threads).
  `vkDeviceWaitIdle` goes through `VkCore.WaitIdle`, which holds the second queue's lock; the GE's end waits for its
  own queue only. The device lives until both are done with it (`VkCore.AddUser`);
- **one graphics queue** (AMD desktop, the software drivers) or `VITASHARP_GE_DEVICE=own`: a device of its
  own, as before.

Measured on a GTX 1650 (`GeDeviceCostBenchmarkTests`, by hand: `dotnet test --filter
FullyQualifiedName~GeDeviceCostBenchmarkTests`): a device of its own took 226-233 ms to make and +43-84 MB of private
bytes, +3.0-3.5 MB of device-local heap; on the renderer's second queue 138-140 ms (the shader compiler and the
rasterizer's buffers; no instance, no device) and +26 MB, +1.6 MB. Android drivers limit instances and devices per
process and each device has its own driver memory, so the shared device matters more there; the phone's numbers are
still to be measured.

Parity with the phone, on the software device (`GeVulkanRasterizerAdrenoTests`, `GeVulkanRasterizerMaliTests`: the
whole GE rasterizer suite with the `adreno` / `mali` profiles and `+TileBased`): the GE's render passes LOAD and
STORE colour and depth/stencil on every device (the PSP's framebuffer and depth buffer are memory, the stencil its
alpha); Adreno's profile has no logic op (the draw goes without it, logged once); the depth-stencil image is the first
of D24S8 (Adreno, Mali), D32S8 (PowerVR, the software drivers), D16S8 the device draws into and copies, and the
16-bit depth comes back unchanged from each (`GeVulkanDeviceTests`); the GE's push constants (96 bytes) fit Adreno's
128.

## Custom drivers (Android)

`VulkanLoader.DriverProvider` (`IVulkanDriverProvider`) replaces the system loader: `Open()` returns a library
handle exporting `vkGetInstanceProcAddr`, wrapped in a Silk.NET `LamdaNativeContext`; 0 falls back to the system
driver. `TryEnableBcn` is called when the device reports no `textureCompressionBC`; true makes the renderer sample
BCn without enabling the feature (BCeNabler patches `vkGetPhysicalDeviceFormatProperties`).

`VitaSharp.Android/Gpu/AdrenoToolsDriverLoader.cs` implements it with libadrenotools (`adrenotools_open_libvulkan`
with `ADRENOTOOLS_DRIVER_CUSTOM` / `FILE_REDIRECT`, `adrenotools_get_bcn_type` + `adrenotools_patch_bcn`,
`adrenotools_set_turbo`). Driver packages are the community format (zip with `meta.json`: `schemaVersion` 1, `name`,
`vendor`, `driverVersion`, `minApi`, `libraryName`), installed by `CustomDriverStore` into
`<internal>/gpu_drivers/<id>/` (the app's internal files folder: the linker refuses libraries on shared storage;
`meta.json` at the top of the zip or inside its one folder; nested paths and unsafe names skipped; files made
read-only, as Android 14 requires of dynamically loaded code); the choice lives in `GpuDriverSettings`
(`gpu_driver.json`: driver id, file redirect, turbo, BCn patch). Store, settings and the "Driver da GPU" model are
unit-tested on the desktop (`GpuQuirkTests`, `AndroidMediaDriverTests`).

libadrenotools is built from source by `build/build-android-adrenotools.ps1` (or `.sh`): the pinned commit
(8fae8ce, with liblinkernsbypass aa39758) is fetched into `third_party/android-adrenotools/src` and compiled with
ndk-build (`build/android-adrenotools/jni`, the upstream CMake modules without needing CMake; arm64-v8a, libc++ static
and hidden, 16 KiB-page aligned) into `third_party/android-adrenotools/libs/arm64-v8a/`: `libadrenotools.so` (283 KB)
and the hooks `libhook_impl.so`, `libmain_hook.so`, `libfile_redirect_hook.so`, `libgsl_alloc_hook.so`. The app
packages them when they exist (about 140 KB compressed) and declares `android:extractNativeLibs="true"`, because
libadrenotools loads the hooks by path from the native library directory.

The game session installs `AdrenoToolsDriverLoader` before the renderer starts. It uses the system loader directly
when nothing needs libadrenotools (system driver, no option), when the GPU is not an Adreno (`/dev/kgsl-3d0` absent),
when libadrenotools or a hook is missing from the native library directory, or when the package needs a newer API.
Otherwise `adrenotools_open_libvulkan` gets `ADRENOTOOLS_DRIVER_CUSTOM` for a package and
`ADRENOTOOLS_DRIVER_FILE_REDIRECT` with `<internal>/gpu_driver_files/` for the redirect option; BCeNabler runs from
`TryEnableBcn` (`adrenotools_get_bcn_type`, then `adrenotools_patch_bcn`), turbo with `adrenotools_set_turbo`. A
process loads one driver, so the game process records its configuration in `<internal>/run/game.json`; after a change,
"Driver da GPU" offers to restart a game that runs with another one (the UI kills the `:game` process and starts the
game again). None of this has run on a device.

## What was tested (GTX 1650, emulated profiles)

All on the GTX 1650 (driver 546.17), Release build. Game runs are not deterministic (timing: animations, loading
dots, menu cursors), so rendering was compared on GPU dumps replayed with `replay-gpu --compare` (the same
commands every time; pixel-exact) and the game runs were checked for crashes, new warnings and visible differences.
Other agents were running games on the same PC at the time, so frame rates and GPU times below are noisy.

**Desktop default path (no profile) against the base commit (fd26516):**

- GLSL of all 124 programs of Killzone, Skullgirls and Knightin'+ (`shadertest --dump`) byte-identical: the
  generator change is opt-in, `GeneratorVersion` stays 13.
- Killzone dump (frames 4200-4300, 31843 draws, 4X MSAA, BC1/3/4 textures): 101/101 frames pixel-identical.
  Skullgirls dump (frames 1300-1400): 101/101 pixel-identical.
- kz_skin, knightin_boot and skullgirls_boot game runs: same frames apart from timing, same warnings, no new log
  lines except the capability block at startup. The PERF report gains only the load/store counters.

**Each workaround alone on the Killzone dump** (desktop GPU, `VITASHARP_GPU_QUIRKS`): `+TileBased`,
`+StaticExtendedDynamicState,+StaticDepthBiasEnable` and `+DynamicIndexLowering` are pixel-identical (101/101);
`-SampleRateShading` (sample 0) mean difference 0.010; `-TextureCompressionBC` (CPU decode) mean difference at most
0.79 of 255, max 17 (rounding: the hardware decodes BC4/BC5 at more than 8 bits and NVIDIA rounds its BC1
interpolation differently; the first decoder version, truncating, was 1.03 / max 82). The lowered GLSL compiles for
all 3504 programs of the 22 titles `shadertest` can scan (24 of them use dynamic indexing).

**Profiles:**

| | Killzone dump | Skullgirls dump | game runs |
|---|---|---|---|
| `--gpu-profile=adreno` | 99/101 frames differ, worst mean 0.79 (BC decode only) | worst mean 0.15 (BC decode only) | kz_skin, knightin_boot, skullgirls_boot: run to the end, frames as on desktop |
| `--gpu-profile=mali` | as adreno | worst mean 4.3 on one frame: without depthClamp the near plane clips one of the white HUD triangles of the known Skullgirls white-box frame (that frame is already wrong on desktop); otherwise as adreno | knightin_boot as on desktop |

Fallback activity (adreno profile): Killzone 749 pipelines instead of 247 (static state; first session all compiled
on the GPU thread, 2.7 s total, worst frame stall 714 ms; this run predates the change that lets background prediction carry the static key; with it, skullgirls_boot built
all 13 static-state pipelines on the workers, 0 on the GPU thread), GPU-worker CPU 4.8 -> 6.7 ms/frame (BC decode + pipelines), 4525 BC levels
decoded of which 1182 came from the decode cache; Skullgirls 149 decoded, 162 from the cache. Mali profile on
Skullgirls: 14 fragment texture units, no draw skipped; 2X scenes would render with 4 samples (none in these games).

**Tile-based load/store (counters, adreno profile):** depth/stencil stores discarded at scene end - Knightin'+
2225 of 2241 renderings, Skullgirls 1805 of 2704, Killzone 6997 of 97821 (Killzone breaks each scene into ~13
renderings for texture uploads and copies; only the last one can discard, see the work plan item). Colour always
loads and stores.

**Frame rates** (noisy, shared PC): kz_skin 28.0 (branch) / 28.4 (base) / 27.2 fps (adreno profile), knightin_boot
29.3 / 29.3 / 29.4, skullgirls_boot 28.8 / 34.0 / 39.1. GPU time per frame within noise (kz 5.07 / 5.18 / 3.91 ms).

**F10 capture:** `--diag-at=1200` under the adreno profile writes the capability block, the "Mobile paths" line and
the load/store counters into info.txt (and renderer.txt).

## Real device: Mali-G57 MC2 (30/10/2026)

Redmi Note 14 (24117RN76L), MediaTek MT6789 (Helio G99: 2x Cortex-A76 2.2 GHz + 6x A55 2.0 GHz), Mali-G57 MC2 on the
r54 proprietary driver (`ArmProprietary 54.1.0`), Vulkan 1.3, Android 16. Capabilities and quirks: the table above.

- The far plane: `FarPlaneDiscard` alone on the Killzone dump (frames 4200-4300, desktop GPU,
  `VITASHARP_GPU_QUIRKS=+FarPlaneDiscard`) is 101/101 pixel-identical to the clip-distance path; the updated `mali`
  profile (no BCn, fill modes, memory budget, clip distance; depth clamp) differs only by the BC decode (worst mean
  0.79, as before). The desktop default path stays pixel-identical (101/101 against the base commit).
- The renderer paths the device selects were active: render passes (the blob is `DynamicRenderingSuspect`), tile-based
  load/store, BC to ASTC 4x4 (Killzone: UBC1-4, PVRTC-II), 2X MSAA as 4X (no 2X scene in these games), rasterization-order attachment access enabled (`VK_ARM_...`; whether a
  multisampled framebuffer-fetch scene used it was not checked), no draw skipped for texture units. Turning each workaround off
  (`-TileBased`, `-RenderPasses`, `-RasterizationOrderColor`, `-FarPlaneDiscard`, the `desktop` profile) changed
  nothing visible in F1 2011: none of them is known to be needed on this driver, none hurt.
- Black frames in F1 2011's movies on the phone are not a GPU problem: a GPU dump replayed on the desktop shows the
  same frames, and in each the game issues no draw of its movie picture. Its movie player drops a frame whenever its
  decoder thread is late, which happens when the emulated CPU cannot keep up (the phone runs F1 at about 20 fps); the
  desktop does the same with `--cpu-mhz=120`.

- Misaligned vertex attributes (31/10/2026, God of War Collection): GXM streams may place 16- and 32-bit attributes
  at addresses that are not multiples of their component size (a 19-byte stride with F16 at offsets 3 and 11); Vulkan
  forbids it, NVIDIA reads them anyway, the Mali-G57 returns garbage. Such attributes are fetched as R8 bytes and
  rebuilt in the vertex shader on every GPU (`ShaderGenerator.ByteFetchFlag`, [notes](gow-textures.md)).
- One-sample programmable blending keeps one fetch render pass per draw: sharing it between consecutive draws
  (`VITASHARP_FETCH_PASS_MERGE=1`, with `VK_ARM_rasterization_order_attachment_access`) cut Uncharted's renderings per
  scene from 5.4 to 1.6 but darkened about one frame in seven on the Mali-G57 (cause open).

## What needs a real device

- Everything Adreno/Mali-specific actually running: the profiles only remove features and pretend to be the vendor;
  they cannot reproduce the driver bugs themselves, so whether each quirk is still needed (or sufficient) has to be
  checked on devices, ideally old (512.5xx) and new (512.7xx+) Adreno blobs, Turnip, and older Mali (r3x/r4x;
  a Mali-G57 on r54 ran, see above). Use
  `VITASHARP_GPU_QUIRKS=-Quirk` to turn a workaround off.
- `VK_EXT/ARM_rasterization_order_attachment_access`: the code path (subpass flag, pipeline flag, no barriers or
  per-triangle splits) has never executed; neither desktop GPU here has the extension.
- Real tile-memory savings: the counters show which ops are chosen; bandwidth/power needs the device's profiler
  (Snapdragon Profiler, Arm Performance Studio).
- `DynamicRenderingSuspect` now selects the render-pass path on the proprietary blobs; whether a blob's dynamic
  rendering actually works (`VITASHARP_GPU_QUIRKS=-RenderPasses`) needs the device.
- Vulkan 1.1 devices (many Adreno 6xx on older drivers): the render-pass path and static state are implemented and
  were checked on the desktop with `--gpu-profile=adreno-vk11` (device created without any 1.2/1.3 feature struct);
  a real 1.1 driver has not run it.
- libadrenotools: building it for arm64-v8a, packaging the hook libraries, verifying that Silk.NET resolves all
  commands through the returned handle, the "Driver da GPU" screen, and BCeNabler on real blobs.
- ASTC transcoding of BCn/PVRTC with a disk cache: implemented and checked on the Iris Xe; the speed and quality on a
  phone CPU/GPU are unmeasured ([mobile renderer notes](mobile-renderer.md)).

## The phone's render path on the PC (SwiftShader)

The desktop GPUs here (NVIDIA) have no `VK_EXT_rasterization_order_attachment_access`, so a `replay-gpu` with
`--env=VITASHARP_GPU_PROFILE=mali` does not take the Mali's framebuffer-fetch path. SwiftShader has it: point the
system loader at the copy Microsoft Edge ships (`VK_DRIVER_FILES` and `VK_ICD_FILENAMES` =
`<Edge>\Application\<version>\vk_swiftshader_icd.json`; on Linux Mesa's lavapipe, through its ICD manifest) and the
replay runs the phone's path: render passes (`DynamicRenderingSuspect`), fetch passes kept open, the same renderings,
load/store ops and scene breaks in the `PERF gpu` line. Use it for exactness and for counting renderings and tile
traffic, not for time (SwiftShader runs on the CPU). `--trace-draws=N` writes a `[break] <reason> before draw id=K`
line where a rendering ends before its scene does (and `[raw]` where the colour view changes between raw-bit and float
outputs).

## Mali cost estimator (`vitasharp-perf mali-cost`)

Estimates what a GPU dump's frames cost on a Mali GPU, on the PC, without the phone. It lives in the developer tool
`tools/VitaSharp.PerfTools` (exe `vitasharp-perf`, [README](../../tools/VitaSharp.PerfTools/README.md)), which is
built with the solution but never packaged (`build/publish.*` publish VitaSharp.Desktop only). The renderer side
(`VulkanRenderer.DrawCost.cs`) is off unless `VulkanRendererOptions.DrawCostSink` is set: the emulator and
`replay-gpu` record nothing extra; with it the frames are the same apart from the occlusion queries. The dump replay
loop the tool shares with `replay-gpu` is `GpuDumpPlayer` (VitaSharp.Renderer.Vulkan; `replay-gpu` is pixel-identical
on the Tearaway dump before and after the move, 16/16 frames).

```
dotnet build tools/VitaSharp.PerfTools -c Release -m:2 -o <dir>
<dir>/vitasharp-perf mali-cost <dump.vsgd> [--gpu Mali-G57] [--frames a-b] [--fp16-whatif] [--gpu-profile mali]
    [--out <dir>] [--shader-cache <dir>] [--malioc <exe>] [--mhz 950] [--cores 2] [--gbps 8] [--scale 1]
```

- **malioc**: Arm's Mali Offline Compiler, part of Arm Performance Studio (free, no login: the installer is a direct
  download from `https://artifacts.tools.arm.com/arm-performance-studio/<version>/Arm_Performance_Studio_<version>_windows_x86-64.exe`,
  following the redirect; `7z x <installer> "mali_offline_compiler\*" -r` extracts just the compiler, nothing to
  install). Found through `--malioc`, `VITASHARP_MALIOC`, `PATH`, or `%ProgramFiles%\Arm\Arm Performance Studio*\mali_offline_compiler`.
- **Per draw** (`VulkanRenderer.DrawCost.cs`): a precise occlusion query around each draw (draws with a GXM visibility
  test reuse theirs, made precise while the sink is set) gives the samples that passed depth/stencil; vertices are index
  count x instances (an upper bound: no post-transform cache). Both shaders are kept per (program hash, hint
  key) as drawn (the variant actually used): the translator's SPIR-V module and its GLSL. Keep the default fresh
  `--shader-cache` (`<out>/shadercache`): shaders loaded from an existing pack have neither and are translated again with
  the default hints, which may not be the variant drawn.
- **malioc** (`Mali/MaliCost.cs`): `malioc -c <core> --vulkan --format json` on the module of every shader
  (`.vert.spv`, `.frag.spv`: malioc takes a Vulkan SPIR-V module and finds its stage and entry point, user guide 8.2,
  "Compiling Vulkan shaders"), or on its GLSL where the translator wrote no module, where the vertex shader writes
  `gl_ClipDistance` and with `--fp16-whatif`, which edits the text (the base too, so that both come from one
  compiler); two processes at a time
  (each with its own TEMP: malioc writes a fixed temp file name), cached in
  `<shader-cache>/malioc/<core>/<hash>_<hint>[_variant]_<sha1 of the module or GLSL>.json`. A shader's cost is the bound unit
  (max of arithmetic, load/store, varying, texture) of the longest path (the total when the path is unbounded); a
  vertex shader adds its position and varying variants. `gl_ClipDistance` writes are removed from the GLSL first: Mali has no clip
  distances (the device uses `FarPlaneDiscard`) and malioc 2026.3 crashes on them. The replay uses `--gpu-profile mali`
  by default, so the fragment shaders are the device's.
- **Estimate**: draw = fragments (samples / samples per pixel) x fragment cycles + vertices x vertex cycles, over
  cores x clock; frame = the draws + tile load/store bytes (scene renderings, from the load/store counters; 4 bytes per
  pixel for colour and for depth/stencil, MSAA samples not counted) over the bandwidth. Not modelled: hidden surface
  removal of later-overdrawn fragments (depth-failed ones are already excluded), helper quads, tiler and rasteriser
  limits, cache misses, DVFS, CPU/GPU overlap. `--scale` is the calibration factor.
- **Output** (`<out>/mali_cost.txt` and the console): one line per frame (draws, vertices, fragments, vertex/fragment/
  tile ms, Mali ms, the fp16 what-if), the average, the total tile bytes, the 10 most expensive draws of the worst frame
  (draw number, share, shader hashes, the stage and unit that bound it, fragment cycles A/LS/V/T), and the shaders that
  spill or run below 100% occupancy, weighted by their ms per frame.
- **Per surface and per pass** (since perf/andgpu1): every scene rendering is recorded with its area, colour format,
  samples and load/store/resolve ops (`PassCostRecord`: colour at its format's size, depth/stencil 4 bytes, both times
  the samples when loaded or stored; a resolve writes one colour value per pixel), and every transfer (copy, blit,
  upload, readback) with its bytes read + written and the renderer method that recorded it (`CopyCostRecord`). The
  report adds the scenes grouped by colour surface (address, size, format, samples) in ms per frame (vertex,
  fragment, tile bytes, transfers during those scenes, renderings, draws, overdraw), the transfers and the renderings
  by renderer site, and one frame's renderings and transfers in recording order. Not modelled: AFBC compression of the
  attachments, texture fetch bandwidth, the fixed cost of a render pass on the tiler.
- **fp16 what-if** (`--fp16-whatif`; the real generator is unchanged): `half` recompiles each shader with mediump on
  what the GXP holds in half registers: the translator's `unpackHalf2x16` temporaries, fragment inputs whose every use
  is a copy into such a temporary (varyings the GXP loads as F16; varyings used as F32 texture coordinates stay highp)
  and an F16/U8/C10 colour output. `allmp` (`precision mediump float` in the fragment shaders) is an upper bound only:
  it would break the 32-bit values the register arrays carry.

**Calibration run (31/10/2026, Tearaway dump `PCSF00476_20261030_111902.vsgd`, presents 1385-1515, mali profile,
Mali-G57 MC2 defaults).** No phone measurement of this dump exists, so the numbers are not calibrated yet. The frames
cost 3.0 ms on average (worst 8.6 ms, present 1466) against 0.44-0.52 ms of GPU time on the GTX 1650 (about 6x;
Uncharted's title screen measured 33.7 ms on the phone against 4.2 ms on the desktop, 8x). Nearly all of it is
fragment work: vertex 0.1-0.4 ms, fragments 1.2-5.7 ms, tile stores 4.5 MB per frame (0.3-2.6 ms at 8 GB/s). The top
draws are full-screen layers (522240 samples = 960x544) bound by the **varying** unit: fragment shader
`eb72b63ca2ea4b92` reads seven highp vec4 varyings (2.38 V cycles against 0.59 A). fp16 on half registers: 2.82 ms
(6.7% less; that shader drops to 2.0 V cycles); every fragment float mediump: 2.29 ms (24.4% less, upper bound). Two
vertex shaders run at 50% occupancy, none spills. Next: feed in the phone agent's Uncharted / F1 2011 / God of War
dumps, compare with the GPU time measured on the phone and set `--scale`.

## Vita3K Android comparison

Read from Vita3K's source (master, 55239f9; read only, nothing copied) for its Mali/mobile handling:

- **Shader precision**: the SPIR-V recompiler decorates `RelaxedPrecision` on everything narrower than 32 bits: loads
  and stores of F16/U8/fixed registers, pixel-attribute (varying) inputs of those types, texture sample results and
  samplers, colour outputs of half/8-bit formats, and the fract/LOD/bilinear helper maths. VitaSharp emits everything
  highp (half registers go through `unpackHalf2x16`/`packHalf2x16` at 32 bits).
- **BC textures without BC**: the Adreno BCeNabler patch where the driver hides BC (as VitaSharp); otherwise the
  texture cache decodes BCn to RGBA8 on the CPU at upload. ASTC is used only for GXM's own ASTC textures, with no
  transcoding to ASTC (VitaSharp already transcodes BC/PVRTC to ASTC 4x4).
- **Render passes**: render passes (not dynamic rendering) everywhere; colour LOAD/STORE except a transient colour
  (no colour surface: DONT_CARE); depth/stencil CLEAR unless the scene force-loads, DONT_CARE unless force-store (the
  same idea as VitaSharp's tile-based ops). Framebuffer fetch is a subpass input with
  `VK_EXT_rasterization_order_attachment_access` when present; shader interlock only in "high accuracy".
- **Surface sync / flicker**: `disable-surface-sync` defaults to on (desktop and Android): rendered surfaces are not
  copied back for CPU reads. With memory mapping, GXM sync objects are signalled at once unless "high accuracy" is on,
  so the guest never waits for the GPU. "Texture viewport" (sampling a sub-rectangle of a surface instead of copying
  it) is used unless high accuracy. Memory mapping defaults to `double-buffer` (Android hardware buffers / external
  memory, API 26+).
- **Per-vendor quirks**: Turnip detected by a Qualcomm driver major version below 100; stock Adreno draws the GUI in a
  separate render pass (the blob drops render passes with ImGui under load); no storage usage on the swapchain on
  Turnip (FSR); GPUs without scaled vertex formats convert attributes in the shader; RGB vertex formats padded to RGBA;
  the device name kept as a copied string (some Mali drivers overwrite it); `adrenotools_set_turbo` behind "turbo
  mode"; custom drivers through libadrenotools.
- **Frame pacing and audio**: present mode mailbox > FIFO relaxed > FIFO (no Swappy, no ADPF); an optional FPS hack
  and a resolution multiplier. Audio through SDL (a small device buffer) or cubeb at its minimum latency; the output
  thread sleeps only half of each buffer's duration to stay ahead of the host device.

**Ideas VitaSharp lacks** (for the phone agent to weigh; none implemented here):

1. `RelaxedPrecision` / mediump for half registers, F16 varyings and half/8-bit colour outputs. The estimator puts it
   at about 7% of Tearaway's Mali time with the conservative rule above, mostly varying bandwidth; texture results and
   sampler precision (not in the what-if) would add to it.
2. Signal GXM sync objects without waiting for the GPU (with an opt-out "accurate sync"), Vita3K's default: CPU/GPU
   overlap matters more on a phone than on the desktop.
3. A transient colour attachment (DONT_CARE load and store) for renderings without a colour surface, and dropping the
   colour LOAD at scene start when the scene's first operation covers the whole surface (VitaSharp always loads colour).
4. A resolution multiplier below 1 (Vita3K allows fractional ones): it cuts fragment and tile work, which the
   estimator shows dominates on Mali.
5. FIFO relaxed present mode where available, so a late frame tears instead of waiting a whole vblank.
6. Vertex format fallbacks for scaled/RGB attributes in case a mobile driver lacks them (not seen on the Mali-G57).
