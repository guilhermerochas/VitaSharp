# VitaSharp test game

*[Português](README.pt-BR.md)*

A PS Vita homebrew that exercises the parts of the system an emulator has to get right, shows OK / FAIL for each
check on screen and writes the results to a machine-readable file. It was made to test the VitaSharp emulator
automatically, and runs the same way on a real homebrew-enabled PS Vita
(install the `.vpk` with a file manager).

It is a plain homebrew built with the open-source [VitaSDK](https://vitasdk.org): no Sony SDK, no Sony headers, no
decompiled code, no signing, no licence or DRM handling. The package is VitaSDK's normal `vita-make-fself` /
`vita-pack-vpk` output (title ID `VSTEST001`, safe homebrew).

## What it checks

At boot the app runs every check once (about 30 s, plus up to 20 s for the input window) and then shows a menu where
each area can be run again, the live input values can be watched and the results browsed.

| Area | Checks |
| --- | --- |
| `gfx` | raw `sceGxm`, drawn offscreen and read back by the CPU after `sceGxmFinish`: clear, triangles, strips, fans, lines, vertex colour interpolation, CW/CCW culling, region clip OUTSIDE (only the pixels in the rectangle drawn) and ALL (none), region clip INSIDE (the pixels in the rectangle clipped, four bands drawn around it), the vertex epilogue's clip of only the far plane (a draw at z -0.5 is drawn, at z above w is clipped), a programmable-blending draw (fragment colour read) behind nearer walls under depth less (only the gap between them shows it) and the same with the plain program, a draw partly outside the target (only its inside part drawn) and one wholly outside it (fully clipped, nothing drawn); 28 texture cases (U8U8U8U8 ABGR/ARGB/X8, U8U8U8, 565 RGB/BGR, 4444, 1555, 2-10-10-10, U8, U8U8, F16x4, P8 and P4 palettes, UBC1/2/3, ETC1) in linear, linear strided, swizzled and tiled layouts; PVRTC 4 bpp (the four modulation weights between the two block colours); YUV420 in two and three planes, U or V first, through the CSC0 converter (BT.601 standard); samplers (point, linear, repeat / mirror / clamp, mipmaps); alpha, additive and multiply blending, colour masks; depth less / greater / write off; the near plane clips (an invisible depth-writing quad between the eye and the near plane hides nothing behind it, as in The Amazing Spider-Man), geometry just inside it is drawn and geometry past the far plane is not; stencil replace + equal; render to texture; render to texture through tiled textures over whole tile rows of a tiled surface (`render_to_texture_tiled_rows`: the bottom 32 rows of a 64x64 surface, as the bloom passes of Table Top Tanks sample the thirds of one surface; the neighbour `render_to_texture_tiled_top_rows` over the top rows); U8U8U8U8 colour surfaces in each swizzle (ABGR, ARGB, RGBA, BGRA): the words the CPU wrote kept where nothing was drawn, the drawn colour in the swizzle's byte order, the surface sampled as a texture of the same swizzle; U4U4U4U4 surfaces in each order drawn once with a red glyph of alpha 0 and sampled in three later scenes that write only red (`surface_u4_*_draw`: the word in memory has red where the format names it, which is what a save state keeps; `surface_u4_*_kept`: the glyph shows every time, as the HUD texts of Killzone: Mercenary), and the same for the U5U6U5 and U1U5U5U5 orders (`surface_u565_bgr`, `surface_u565_rgb`, `surface_u1555_abgr`, `surface_u1555_argb`, `surface_u5551_rgba`, `surface_u5551_bgra`); a surface the CPU rewrote after the GPU used it (`surface_cpu_rewrite`: the same surface, `surface_cpu_rewrite_smaller`: a 64x48 surface over that memory) starts its next scene from what the CPU wrote, and one the CPU did not touch keeps the GPU's pixels (`surface_gpu_kept`); one texture object drawn again after its memory changed shows the new contents: rewritten by the CPU before each draw (`texture_rewrite_same_set`) or rendered into by a scene (`texture_rendered_same_set`), and the neighbour drawn again without a change (`texture_unchanged_same_set`); a texture over the memory of an older render target shows what the CPU wrote there after the scene: the whole target (`texture_over_old_target`), only its lower half, with the rendering above it (`texture_over_old_target_part`), and the target freed and its memory allocated again for the texture (`texture_over_freed_target`), and the neighbour, rendered again after the CPU, shows the rendering (`texture_over_old_target_rendered`); 4x MSAA edges; programmable blending of native-colour programs (`write_*` / `fetch_*`: a program writes constant output words, a second one in the same scene reads the pixel back through the fragment colour and XORs it; the words must be bit-exact): U32x2 words with NaN / Inf / signalling-NaN halves on F16F16F16F16 (Call of Duty: Black Ops Declassified's decals), one U32 word on F16F16, a half4 reader over +Inf / -Inf / NaN-with-payload halves on F16F16F16F16 (`fetch_half4_special`: the halves come back unconverted, as the register and the pixel have the same layout), and the neighbours that must not change, F16x4 halves on F16F16F16F16 and U8x4 on A8B8G8R8. These programs are built in `src/test_graphics_fetch.c` from the header of the precompiled `color_f` with hand-encoded USSE instructions (LIMM, VBW); the near plane (`near_*` / `far_*`, `src/test_graphics_near.c`): a rectangle at clip z -1.5 (screen z -0.25, in front of the near plane) is drawn when its fragment program writes the depth (DEPTHF, Zero Time Dilemma's rooms: `near_depthf_drawn`) and clipped when it does not (The Amazing Spider-Man's quad at the eye: `near_plain_clipped`); a DEPTHF program inside the volume is drawn (`near_depthf_inside_drawn`) and one past the far plane is still clipped (`far_depthf_clipped`). The DEPTHF program is the precompiled `color_f` with one hand-encoded instruction added (DEPTHF pa0.x). The same four cases decide the Mali path on a desktop GPU: run with `VITASHARP_GPU_PROFILE=mali` (no shaderClipDistance; the DEPTHF pipelines clamp depth and discard past the far plane) and they must give the same results; the facing register G16 of fragment programs (`face_g16_*`, `src/test_graphics_face.c`): a native-colour program writes G16 | 0xFF00 over two rectangles of opposite winding; without culling both store 0000FF00 (G16 = 0, Tearaway's two-sided paper: `face_g16_cull_none`), with CW and with CCW culling one rectangle is culled and the other stores 0000FF01 (a front face, Zero Time Dilemma's two-sided lighting: `face_g16_cull_cw`, `face_g16_cull_ccw`); one depth/stencil surface rendered at two sizes (`src/test_graphics_depthload.c`, 64x64 then 64x32 over the same memory, force-stored): the 64x64 target force-loading it takes, over the top 32 rows, the depth the newer 64x32 scene stored and keeps its own below (Injustice's HUD: `depth_forceload_newer_image`), and the neighbour, the 64x32 target force-loading it after it stored last, keeps its own depth (`depth_forceload_newest_kept`); scenes that sample their own depth surface (`src/test_graphics_owndepth.c`, 4x targets, force-stored, no display flip between them): a scene sees the depth it began with, not what it drew, also right after another scene that sampled it (FIFA 13's match: `depth_own_sample_two_scenes`, on VitaSharp with a tile-based profile: `--phone-profile`), a scene that samples before it draws sees what the previous one stored (`depth_own_sample_stored`), and the neighbour, both scenes sampling before they draw (`depth_own_sample_first`); C10 colours (`src/test_graphics_c10.c`): a C10 iterated colour (two registers) multiplied by itself with SOP2M operands numbered 64 (bit 6 = C10 format select, as Front Wars' sprites) and unpacked to F16 draws white (`c10_colour_sop2m`), and the neighbour, a U8 colour with U8 operands, too (`u8_colour_sop2m`); untextured half-float arithmetic (`src/test_graphics_alu.c`: `alu_multiply`, `alu_min`), and a loop and a discard that depend on a test (`flow_loop`, `flow_discard`, `flow_discard_kept`), and the bitwise, integer multiply-add, mask and select instructions and a depth written by the program (`alu_bitwise`, `alu_integer_mad`, `alu_mask`, `alu_select`, `alu_depth`), the shaders VitaSharp can write as SPIR-V itself (`VITASHARP_SHADER_SPIRV_DIRECT=1`: the same results); memory loads and stores and the index registers (`src/test_graphics_memory.c`, the same with `VITASHARP_SHADER_SPIRV_DIRECT=1`): a word loaded through the uniform buffer pointer from a small buffer copied into the draw (`mem_load_copied`) and from a 256 KB buffer read in place (`mem_load_mapped`), the third of four words loaded at once (`mem_load_quad`), a word a program stores read back by a later scene (`mem_store_load`), a temporary written and read through index register 1 (`idx_write_read`) and one only read through it (`idx_read`); the pixel-position global registers (`src/test_graphics_global.c`): a fragment program whose colour is G23 (QUADRANTX, the pixel's x inside its 16x16 tile, as Killzone Mercenary's luminance pass addresses its stores) draws 5 at x 5 (`global_quadrantx_pixel5`), 0 at x 0 (`global_quadrantx_pixel0`) and 5 at x 21 in the second tile (`global_quadrantx_tile1`), and the neighbour without a global register draws its immediate 7 (`global_none_immediate`); the tile register G43 through a byte pack draws the tile's x from byte 0 (`global_tilexy_x`: 1 at pixel (21, 40)) and its y from byte 1 (`global_tilexy_y`: 2 there, `global_tilexy_y_tile1`: 0 at (21, 8)), as Killzone Mercenary's light classes read it; a stencil plane a fragment program stores to, force-loaded by the next scene, where each class shows its rectangle (`stencilmem_class1`, `stencilmem_class2`), class 0 shows nowhere (`stencilmem_class0_none`) and a second load reads the same (`stencilmem_reload`), and a transfer into part of the plane after the stores changes its rows (`stencilmem_fill_band`) and no others (`stencilmem_fill_keeps`; the GXP is assembled by hand and these six results were not confirmed on a Vita yet); passes chained through regions of one target in one scene (`chain_*`, `src/test_graphics_chain.c`, quads placed by their vertices through a pass-through vertex program built in the file): a pass reads what an earlier pass of the same scene wrote elsewhere (Call of Duty: Black Ops Declassified's bloom: `chain_reads_earlier_pass`), and so does each pass of a chain of three (`chain_of_three_passes`); the neighbours that must not change: a pass that samples the area it writes reads the scene-start content (Killzone Mercenary's environment map: `chain_own_area_scene_start`) and a pass kept to one half by its viewport reads the other half as drawn so far (Croixleur Sigma: `chain_half_viewport`); user clip planes (none, 0, 0-3 and with a gap: 1 alone, 3 alone, 1-2, 0 and 2) (without `shaderClipDistance`, e.g. `VITASHARP_GPU_PROFILE=mali`, they cut by a fragment discard to the same pixels) through a vertex program built by the TestGame (`gfx_draw_clip_planes`); the same chain through the thirds of one tiled surface, each third sampled as a tiled texture over its whole tile row (Table Top Tanks' bloom: `chain_tiled_thirds`), and the neighbour, a third that samples itself, reads the scene-start content (`chain_tiled_own_third`); the chain again with quads whose vertex program transforms the position by a uniform matrix, as Table Top Tanks' bloom programs do (`chain_tiled_thirds_matrix`); scenes held behind the display (`held_*`, `src/test_graphics_held.c`): four scenes into the buffer the display shows draw from one vertex buffer the test keeps, then the display flips away: the buffer unchanged over three kicks is drawn (FIFA 13's static stadium geometry: `held_static_geometry`), rewritten between two kicks the later kick draws the new vertices (`held_rewritten_between_kicks`), and rewritten after the last kick no scene draws them (vita2d's vertex pool: `held_rewritten_after_kick`); then a held scene in each of six frames draws a rectangle from each page of one eight-page vertex buffer and only the sixth page is rewritten before the last: its rectangle has the new colour (`held_partial_rewrite`) and the other seven are drawn unchanged (`held_partial_rewrite_kept`); held scenes over one index buffer: unchanged since earlier frames (`held_index_kept`), rewritten before the next kick (`held_index_rewritten`) and rewritten right after a kick, which still draws the old indices (`held_index_rewritten_after`), and rewritten by another thread before the next kick, with the vertices they name rewritten right after it (`held_index_rewritten_thread`); a held scene whose pool is rewritten right after the next `sceGxmBeginScene` draws the pool of its kick (`gxm_held_kick`, also when the GPU worker makes the copy, `VITASHARP_GXM_KICK=worker`) and the next scene the rewritten one (`gxm_held_kick_next_scene`); the per-draw binding setters (`gxm_bindings_*`, `src/test_graphics_bindings.c`, guest code on the phone and in the desktop's phone profile): a texture switched between two draws (`gxm_bindings_texture_first`, `gxm_bindings_texture_switched`), two vertex buffers switched between draws (`gxm_bindings_stream_switched`), index 16 / 14, NULL pointer and NULL context refused with INVALID_VALUE / INVALID_POINTER (`gxm_bindings_errors`) and a draw after them (`gxm_bindings_after_errors`), one precomputed draw and fragment state drawn in two scenes with the texture and the vertices rewritten in between (`gxm_bindings_precomputed_calls`, `gxm_bindings_precomputed`, `gxm_bindings_precomputed_set`); scenes recorded in turns by three threads, each on a core of its own, into one target, with a display frame queued every third scene (`src/test_graphics_threads.c`): every scene began and ended (`gxm_threads_recorded`), no scene is lost (`gxm_threads_no_scene_lost`), they reach the target in the order they were recorded (`gxm_threads_order`) and each one exactly once (`gxm_threads_once`); a fragment program released and created again every frame for 300 frames (`src/test_graphics_programs.c`): no call fails (`gxm_programs_recreated`), each one draws its colour (`gxm_programs_draw`), and one created before them still draws after (`gxm_programs_kept`) |
| `exposure` | a game's light loop: a dark picture of three known luminances reduced to 30x17 floats at (128, 162) of a 384x512 target, one float in the four bytes of each pixel, read by the CPU, averaged into the exposure of the next frame, four frames. Every float is the one drawn (`exposure_block_values`), the exposure is the one of the known luminances within 0.5 % (`exposure_settles`) and so is the next picture (`exposure_next_frame`); a 32x16 block on whole pixels is the neighbour (`exposure_whole_pixels`). As Killzone Mercenary measures its picture: at 0.75x internal resolution the block's last column was not drawn and the game stayed dark |
| `visibility` | GXM visibility tests read by the CPU, in a small target as Killzone Mercenary uses: 16 boxes of one pixel at every phase of a 4x4 block of a 384x192 target, with SET (`visibility_one_pixel_set`) and INCREMENT (`visibility_one_pixel_increment`), a 20x10 box that counts 200 pixels (`visibility_large_box`) and the same boxes behind an occluder, which answer 0 (`visibility_hidden`). At 0.75x internal resolution a one-pixel box could cover no pixel centre and answered 0 |
| `input` | `sceCtrl` peek and sampling mode, sticks at rest; every button, both sticks, front and rear touch and a tilt seen during a 20 s window (ends early when all were seen; START+SELECT stops it; in the automatic run it also lasts at least 600 presented frames, because the scripted input is fed by frame number and a busy host presents them slowly, and a frozen run is cut after 300 s and reported as a timeout, not as buttons not pressed); touch panel info; a motion read between a stop and a start refused (`motion_read_needs_start`: 0x80360206); motion state and 1 g at rest; 32 raw sensor records (`sceMotionGetSensorState`, what an AR tracker reads) still: about 1 g each, gyro still, no jump over 0.25 g between records, timestamps increasing; the `SceSystemGesture` contact lock (a touch with `info` 1 leaves once in state 4 and begins no other primitive until released) and the plain touch that does not change (BEGIN, ACTIVE, END); its panel delay lock (a sample more than 200 ms after the previous update's, by the `timeStamp` the test writes, locks the contact: state 4 once, with 3 frames presented in between; 150 ms stays ACTIVE; one frame per update 300 ms apart, a game the host runs slowly, stays ACTIVE); its NULL arguments (a NULL events buffer, a capacity of 0 or a NULL recognizer rectangle give 0x80890001, a valid buffer and rectangle still give 0); `libsystemgesture` primitive IDs (`test_input_gesture.c`): two front fingers (touch report ids 5 and 9) and one rear finger (id 70) in one update are primitives 5, 9 and 0x146 (`(port << 8) \| report id`, as FW 3.74) at their own positions, BEGIN then ACTIVE then END, and a front id 70 alone is primitive 70; a live screen with every value |
| `audio` | `sceAudioOut` MAIN 48 kHz and BGM 44.1 kHz ports playing a 1 kHz and a 1.5 kHz tone at the same time from two threads, the block period of each (never faster than the port plays; how much slower is reported, as it depends on how busy the machine is), volume and config calls, bad-rate error, rest samples, VOICE mono port; NGS streams fed by a low-priority reader that may run on any core while the other cores are busy: every block is refilled in time (`ngs_stream_refilled_*`), and a clip announced to the sound thread has its first block when that thread looks (`ngs_stream_splice_header_then_block`: FIFA 13's commentary repeated its last words), also when every thread wakes by its own clock and none is woken between the two steps (`ngs_stream_splice_nobody_woken`; `ngs_stream_splice_two_loaders`: with a second loader of the same priority); a draw thread that shares core 0 with a sound thread, the other two cores busy with threads of their own: it is off its core no longer than the sound works (`draw_share_beside_sound`: the time, the stops and the longest one; more than that is a SKIP, as a busy machine stops threads too); NGS routing: a simple voice (two outputs) playing PCM16 reaches the master buss from its output 1 as from its output 0 (`ngs_output1_reaches_master`, `ngs_output0_reaches_master`: Rayman Legends routes its sound effects from output 1), a mixer buss (one output) routed from output 1 carries nothing (`ngs_buss_output1_silent`); the G.729 voice codec (internal sysmodule 0x80000004) loaded, one frame decoded and 80 samples encoded into exactly one 10-byte frame (`g729_hle_without_firmware_*`: without the firmware VitaSharp answers in HLE, with it the firmware's libg729 module); a looping NGS voice whose blocks the lowest-priority thread reads from a file (`src/test_ngs_deadline.c`), with the cores free (`ngs_deadline_free_delivered`) and behind three threads that take the three cores at once for 25 ms of every 40 (`ngs_deadline_cores_taken_delivered`): every block is read whole and in order; a block heard late is a SKIP with the measures (blocks late, longest refill, longest read), since the console's card speed is not known |
| `video` | `sceAvPlayer`: active from init (before the source), a 4 s H.264 movie with B frames and AAC queued and left unread for 2 s (the decoder runs ahead with a full queue), then played to its end: every picture in order up to the last one, audio frames, `sceAvPlayerIsActive` 0 at the end; a second run skips the movie halfway (`sceAvPlayerStop` returns, the player is inactive right after it, `sceAvPlayerClose` returns); pacing and jumps as libsceavplayer 3.74: one `GetVideoData` per vblank gets every picture with timestamps only going forward (`paced_*`), a late caller gets the next picture on each call, none skipped (`late_one_picture_per_call`), and a hold loop that jumps back to 1.5 s whenever `sceAvPlayerCurrentTime` passes 3 s sees the jump's time in `CurrentTime` right after the jump, a second jump at once refused with 0x806A0002, nothing from before 1.5 s after a jump and one jump per loop with the pictures animating (`jump_*`); the video export library (sysmodule 0x32) is refused to a game (0xC05A1000, FW 3.74: system and non-game programs only) and the game's movie keeps its size (`export_from_file_refused_for_a_game`) |
| `camera` | The rear camera read as an AR game reads it (back camera, 640x480, ABGR = format 5, 60 fps, buffer given at open, `sceCameraRead` waiting for the next frame): open and start return 0, three reads each give a new frame (status 0, the frame number going up, `back_frames_advance`), the frame is ABGR with the alpha byte 255 (`back_abgr_alpha`), stop and close return 0; the front camera follows the same contract (`front_*`) |
| `files` | `sceIo` mkdir, 64 KB write / read back, `getstat` size / type / time, `lseek` set / end / cur, append, `dopen` / `dread`, rename, remove, rmdir, missing file error; a file read only in part (4 KB of 64 KB) next to one read to the end (the F8 capture's `io_failures.txt` says how far each opened file was read: checked by `LibretroCoreTests.TheTestGameCaptureSaysHowFarEachFileWasRead`, below); `app0:` reads (and that it is read-only); no game card in the slot: `gro0:` not mounted (`getstat` and `dopen gro0:app` fail); `savedata0:` write / read, save slot create / get param; save data removal as apputil 3.74 (an empty list or a bad item — `sce_sys`, a `savedata0:` prefix, `..` — refused with nothing removed, valid items removed with a missing path accepted, the empty path empties `savedata0:` but keeps its root, `sce_sys` and the slot params); the system save data dialog |
| `dlc` (run with `files`) | additional content as a game sees it, with synthetic content folders the check makes under `ux0:addcont/VSTEST001` and removes (no real content, no licence; SKIP when the app cannot write there): `sceAppUtilDrmOpen` of an installed DLC, a file read through `addcont0:`, close and open again, opening it twice is 0x80010078 (SceAppMgr's table of the process) and closing what is not open 0x80100604; a missing DLC fails; a bad name, a NULL name and a mount point other than `addcont0:`-`addcont2:` are 0x80100600 (apputil 3.74); a DLC installed while the game runs opens at once and one removed (the shell's delete) no longer opens; `sceAppUtilAddcontMount` refuses a title ID that is not four capitals and five digits and a NULL one (0x80100600) and fails for missing content; `sceAppUtilAddcontUmount` with nothing mounted is 0x80100604; the download side: `sceAppUtilBgdlGetStatus` offline (empty queue, the type passed in kept; type 2 or NULL 0x80100600) and `sceAppUtilStoreBrowse` argument errors (type 6, NULL; the store itself is not opened: on a console it leaves the app) |
| `threads` | thread create / start / exit status, a thread with a 4 MiB stack made and deleted 512 times (the stack goes back with the thread: `delete_gives_back_stack`), a thread ending with `sceKernelExitDeleteThread` has its stack back before the thread waiting for its end runs again: the next thread of the same stack size gets the same stack, 20 times in a row (`exit_delete_stack_back_before_wake`), mutex (two threads, try-lock, recursive), lightweight mutex, semaphores (producer / consumer, poll, info, wait timeout), event flags (AND wait, OR + clear poll, set / clear), message pipe (32 messages in order, empty try-receive; a pipe of size 0 without a buffer: a Try send alone moves nothing, a send goes straight to a waiting receiver, a polling and a blocking receive take a waiting sender's data in order), condition variable, a higher-priority thread making only trophy service calls (IPC) ends after the thread that started it recorded the start, a lower- or equal-priority thread started on another core reads the byte its starter sets right after the start as 1 (Rayman Legends' audio thread), a signal sent round a ring of three threads 200 times, each thread on its own core and working on after it (`signal_ring`: every signal taken once; the slowest round is reported, and one over 80 ms, as three threads waiting for each other's progress made here, turns it into a SKIP), `sceKernelDelayThread` 1 / 10 / 100 ms (never returning early; the lateness is reported, as it depends on how busy the machine is), RTC against the process clock, monotonic process time; a mixer round deadline (an output thread sleeps 11 ms and signals a mixer through a semaphore polled with 500 us waits, as pthread-embedded does; each round hands four jobs of VFP short-vector code to worker threads: every round, the first included, ends within the 11 ms in guest time, and the vector results show the vector length applied); wake-up latency in guest time (a semaphore signal to the waiting thread running again, with a plain wait and with 500 us polling waits, and the lateness of 500 / 1000 us delays: p50 / p99 / max, p99 within 1 ms); four 1 ms delays in a row (the 1 ms sleeps of a pthread-embedded mixer round): never shorter than 4 ms, median within 4.4 ms (a host timer half a millisecond late made it 4.5-4.6 ms); a managed runtime taking aborts as Mono does (`SceKernelForMono`: a thread waiting in `sceKernelWaitExceptionForMono`): a Thumb copy's preloads (PLD / PLI) past its block into unmapped memory never abort and the runtime gets nothing, a real load of an unmapped address goes to the runtime, which resumes the thread in its handler; Mono's ARM JIT code reading a null object's field goes to the runtime, which sends it to a Thumb function of its own with CPSR.T set and sp - 0x10 as the PlayStation Mobile runtime does (`psm_jit_null_to_thumb_throw_path`); a thread jumping to an address without code (pc and lr = 0x10) takes a prefetch abort that goes to a runtime waiting for the process's prefetch aborts with pc and lr as they were, and ends in the runtime's handler (`prefetch_abort_jump_to_0x10`); a VMSR that keeps the FPSCR mode and only writes the cumulative flags, 60000 times (`vfp_vmsr_same_mode_store`: the flags read back as written, the next VFP op runs in that mode: FZ flushes a denormal sum, round toward zero makes VCVTR of 2.5 a 2); VFP NaN results in IEEE mode, 60000 times each so every CPU backend runs them: the sign and order of VMLA / VMLS / VNMLA / VNMLS / VNMUL / VNEG NaNs, and the default NaN a product generates (-inf * 0: 0x7FC00000, negated by VMLS / VNMLA; VMUL / VNMUL too: 0x7FC00000 / 0xFFC00000), and the default NaN 0x7FC00000 a sum generates (inf + -inf in VADD / VSUB and in the sum of VMLA) next to inf - -inf, which stays inf; the FPSCR rounding mode (`vfp_round_mode_*`: VDIV 1 / 3, VADD 1 + 2^-24, VMUL and VSQRT rounded toward +infinity, -infinity or zero as RMode says, an exact zero difference -0 toward -infinity, and the same operations to nearest, which must not change), and the default NaN 0x7FC00000 a division or a square root generates (0 / 0, -inf / inf, sqrt(-1), sqrt(-inf): `vfp_vdiv_default_nan`, `vfp_vsqrt_default_nan`) next to the results that must not change (-1 / 0, sqrt(-0), sqrt(4), a NaN operand of VDIV); guest registers kept by the CPU backends across blocks (`jit_state_*`: a loop with eleven live values, the same loop with an HLE call every few iterations, two threads running it at once with sleeps in between: every checksum equal to the one the same C code gives on a PC; on the PC this checks the x64 backend's results, the ARM64 static registers are checked by the unit tests under qemu-arm64 and on the phone); condition flags set before a guest call or a jump and read after it (`jit_state_flags_*`: hi, mi, vs and the carry of adc, in one thread and in two that switch, equal to the same arithmetic in C; code written outside every module, run, written again and run again (`jit_state_code_outside_modules`); 64 functions that run for the first time one after the other, as after a save state is loaded (`jit_state_first_calls`); doubleword VFP loads and stores (`jit_state_vfp_*`): 4x4 matrix products with VLDM, NEON multiplications by a scalar and VSTM on matrices aligned to 4 bytes only, equal to the same product in C, and 32-byte VLDM/VSTM copies at every word offset around a page boundary, the bytes next to them untouched; runs of VSTM, STM and single stores through one base register around a page boundary, every word checked, before and after the program has a data abort handler (`jit_state_store_groups_no_handler`, `jit_state_store_groups`); on the phone this covers the flags kept in the host's); code the program writes itself (`vm_code_*`): ARM and Thumb functions in the memory of `sceKernelAllocMemBlockForVM`, run, rewritten at the same address, synchronised with `sceKernelSyncVMDomain` and run again 150 times, a block that branches to or falls through into a rewritten one, one instruction changed in the middle of a long function with memory accesses, calls from another thread after the synchronisation, and a neighbour function in the same page that a third thread keeps calling and that must not change; functions whose translation can come from an earlier run (`code_store_*`, run the game twice with the same data folder and `VITASHARP_JIT_CODE_STORE=1` on an ARM64 host): calls and returns, conditional chains, an exclusive counter, saturating NEON, and code in VM memory at the same address with another content in each run; and a branch that takes one side in the first run with a data folder and the other side in the next one (`code_store_other_side`, for `VITASHARP_PRECOMPILE_LISTED_ONLY=1`: what an earlier run did not take still runs right), next to one that always takes the same side (`code_store_same_side`) |
| `system` | RTC local time, tick, resolution, leap years, days in month, day of week, tick round trip; system parameters (language, enter button, date / time format, time zone, daylight savings, user name length); battery and clocks; the power callbacks (notified at once on registration with only the bits a game may see, ScePower's errors for a second registration, a UID that is not a callback and an unregistered one); display refresh rate and 30 vblanks (in the console's clocks: every wait on a new vblank, some wait on the very next one (up to 300 waits when the machine is busy), the process time matching the vblanks seen, read as unpreempted pairs; how many waits came late is reported); a vcount polling wait (a display callback spinning on `sceDisplayGetVcount`, as Wipeout 2048's does) ends on the very next vblank (`display_vcount_poll_next_vblank`: some of up to 300 waits; one paced in large debts saw it jump by 8); free memory and model; network module, `sceNetCtl` state (no traffic); PSP ad hoc PTP with no ad hoc network (`adhoc_ptp_no_medium`: `sceNetAdhocPtpOpen` opens, a non-blocking `sceNetAdhocPtpConnect` gives WOULD_BLOCK, a send before any connection NOT_CONNECTED, the close 0); the registry syscalls (`sceRegMgrGetRegVersion`, the callback calls, the reset / backup / restore `sceRegMgrResetRegistryLv`, `sceRegMgrDbBackup`, `sceRegMgrDbRestore`) refused to a game (0x80010058); the system shader compiler (`sceSysmoduleLoadModule` 0x3E) refused to a game (0xC05A1000); the PS TV HDMI settings (`sceAVConfigHdmiSetResolution`, `sceAVConfigHdmiGetMonitorInfo`) refused to a game (0x80010058, the block left untouched: the monitor information a system program reads after the resolution is applied does not reach a game); the SceAppMgr calls kept for system programs refused to the app (`sceAppMgrSuspendUntilActivated`, `sceAppMgrEnableCoredumpForTest`) and the PlayStation Mobile data mounts (`sceAppMgrAppDataMountById` 106/107, 0x80800009 before the arguments are read), the shell's mounts (`sceAppMgrAppDataMountById` 110, `_sceAppMgrTrophyMount` 302: 0x80800009, also without arguments) while the photo folder (`sceAppMgrAppDataMount` 100) still mounts and unmounts; the application cache (`sceAppMgrWorkDirMountById` 205, what apputil's `cache0:` mount calls) asked with another title mounts `ux0:cache/` of the app's own title, as SceAppMgr 3.74 (`appmgr_cache_mount_own_title`: a file written through it is in `ux0:cache/VSTEST001`, not under the title asked); launch requests by URI (`sceAppMgrLaunchAppByUri`/`2` with a scheme nothing handles: answered 0, no notification without a launch parameter callback, the parameter's callback told 0x8080201B once with one); the MagicGate video and Marlin syscalls (SceMgVideo, SceMarlinHci: open and release, mutex lock and unlock, key kind, key object, state) refused to a game (0x80010058); Near without a shell (`sceSysmoduleLoadModule` 0x2B, `sceNearInitialize` 0, no neighbours and no discovered gifts: what a console without the Near server answers; with the shell and NPXS10032's service running, the firmware's client and that service answer); the game card slot's block device (`sdstor0:gcd-lp-ign-entire`) reaches no device with no image in the slot (`sdstor_gcd_not_found_without_image`; the image-backed slot, an SD card through an adapter or a game card dump, is covered by `SdstorBlockDeviceTests`); SceNpBasic's friend list (`npbasic_friend_list_contract`: before `sceNpBasicInit` 0x80551D04, a second init 0x80551D05, initialised the count is 0, a start past 99 0x80551D02, after `sceNpBasicTerm` 0x80551D04 again, as FW 3.74's np_basic answers); the store's empty store check signed out (`commerce2_empty_store_check_signed_out`: `sceSysmoduleLoadModule` 0x18, `sceNpCommerce2StartEmptyStoreCheck` with a valid category 0x80550006 SIGNED_OUT and `*isEmpty` untouched, type 3 or a NULL `isEmpty` 0x80550F03, the stop 0; signed in with the local services the check answers 0 and `*isEmpty` 1, covered by the unit tests); the message library (`sceSysmoduleLoadModule` 0x26, `sceNpMessageInit` / `sceNpMessageTerm`, `npmessage_init_hle_without_firmware`: without the firmware VitaSharp answers in HLE, 0 and 0; the firmware's np_message module, on the console or with the firmware installed, refuses this test game, which has no `NP_COMMUNICATION_ID`, with 0x80551E08, and Term then gives 0x80551E02); the USB cable never seen by a game (`udcd_state_cable_unplugged_for_game`: `sceUdcdGetDeviceState` refused, 0x80010058 on the console, or answered without the cable-connected bit 0x20 at +8, also with the emulator's USB host for the system's Content Manager plugged in); message dialog; IME dialog; the system fonts of ScePvf (jpn0 and ltn0 open and have letters, also without the font package) |
| `kplugin` | the test game's own kernel module and user plugins (see [Plugins](#plugins)) listed in a plugin configuration, read back through their exports: syscalls into the kernel module with four arguments and a result, a refused size, a user string copied in and out, a user buffer read and a NULL one refused; which configuration was read (ur0:tai or ux0:tai, by the path the module manager keeps); the caller's process and title ID as the kernel sees them; the `*KERNEL` modules started in file order, a module whose module_start fails and one that asks not to stay both unloaded, a module importing a library nobody exports never started, a missing and a corrupt file skipped without stopping the boot; a kernel memory block, a kernel thread's exit status and a resident kernel worker thread; a hook on a kernel module's export and on its import, code written over with the text-domain copy and the caches flushed, data injected and released; the `*ALL` plugin and the plugin of the title's section loaded into the process (in its module list, after the kernel modules), the plugin of another title's section not, no kernel module in the process's list; a user plugin's syscall from its module_start, its lookup of the main module, its hook on the main module's import and on another plugin's export. With the plugins expected off, the same calls must find nothing: no answer, no hook, no plugin module in the process |
| `perf` | a heavy GXM scene (about 6000 depth-tested rotating triangles, four full-screen alpha layers, text) with an fps / frame-time counter: average fps (OK at 29 or more), worst frame, frames over 34 ms. 5 s in the automatic run, where they are only measured (SKIP with the value: an emulator's frame rate depends on the host and its load) and the check is that the scene renders; 60 s from the menu, which passes or fails them |
| `bench` | a synthetic copy of a large game's drawing thread, for measuring the emulator's speed without a game (`src/test_bench.c`, [docs/notes/testgame-bench.md](../../docs/notes/testgame-bench.md)): per frame one scene of 287 precomputed draws (`sceGxmPrecomputed*StateSetAllUniformBuffers` + `sceGxmDrawPrecomputed`, each with its own 16 KB uniform buffer, a bone palette) and 273 immediate draws (vertex streams, uniform buffers, texture changes, default uniform buffers, shader patcher lookups, the process time), and a skinning loop in VFP/NEON code (VLDR / VMLA / VSTR) that writes the palettes. The uniform buffer program is the precompiled texture vertex program with its matrix moved to buffer 0 as an array, so the emulator copies 16 KB for each of those draws (about 5.6 MB a frame, as the measured game). In the automatic run it draws 10 frames: `bench_setup` and `bench_draws` (every GXM call returned 0) are OK or FAIL, `bench_frame_time` is only measured (SKIP). `build/testgame-bench.sh` runs only this area for hundreds of frames with `ux0:data/VSTEST/bench.txt` (see [Run](#run)). Then three scenes whose draws read a uniform buffer in turn, checked by pixels: the same buffer twice and another one twice, the buffer rewritten between two draws of a scene (both draws see the last contents, the hardware reads it when the scene runs), and the next scene with the first contents back (`uniform_blocks_*`) |
| `results` | the results table checks itself, before anything else: filled past its end it must write the line `results table_full FAIL` with the number of checks that did not fit, counted in the `# done` line, so a run never ends as if every check had been written (`src/test_results.c`) |
| `display` | the GXM display queue, run first, before the app initialises GXM (it initialises and terminates GXM itself, once with `displayQueueMaxPendingCount` 1 and once with 2): a thread (priority 129, first core) adds 6 entries as fast as it can, and the callback holds the display queue thread for 2 vblanks. As libgxm 3.74, entry *i* returns only once *i* - count callbacks have returned (`display_queue_<n>_pending_limit`: with 1 the call waits for the previous callback, with 2 one entry more waits in the queue); with 1, a thread of lower priority on the same core runs while the caller waits and before the call returns (`display_queue_1_other_thread_runs`: the wait is a thread manager wait); every entry is flipped (`display_queue_<n>_frames_delivered`: 6 callbacks); the frames are paced by the callback, 2 vblanks each in the vblank counter (4 with a count of 1; its first callback waits instead for the lower priority thread to have run, so however long a busy host holds the caller back, entry 2 still finds it pending), 29.97 fps at 59.94 Hz (14.98 with a count of 1) (`display_queue_<n>_vblanks_per_frame`, with the fps in the value: fewer vblanks is FAIL, more is SKIP, a busy host) |

Not covered (recorded as SKIP): cube textures. Sampling one needs a fragment program with a `samplerCUBE`, and the
test game only has the precompiled vita2d programs: VitaSDK has no shader compiler, and the ones that exist (Sony's
`psp2cgc`, the system's `libshacccg`) cannot be redistributed, so no cube program can be built into the VPK. The
renderer's cube sampling is covered by the suite's renderer tests instead. YUV through CSC1 is not checked either:
its default conversion (libgxm 3.74 starts it as BT.709 standard) is still an open renderer question. A vitaGL path
was left out: the raw GXM path already covers what vitaGL would draw, and vitaGL's own shader compiler needs a
system module that homebrew has to extract from the console.

### Results file

`ux0:data/VSTEST/results.txt` is rewritten after each area. One line per check, tab separated:

```
area<TAB>check<TAB>OK|FAIL|SKIP<TAB>measured value
```

Lines starting with `#` are comments; the second one, `# firmware <version> 0x<version>`, names the firmware the run saw
(`sceKernelGetSystemSwVersion`), and a complete run ends with `# done ok=N fail=N skip=N`. Every line is also
printed to the system log (`sceClibPrintf`) prefixed with `VSTEST`, so an emulator log shows them too. The user name
is never written (only its length).

SKIP means the check could not be decided without the user (input items when the window is stopped with
START+SELECT, battery values a console without a battery reports as 0, `app0:` writable when installed as unsafe) or is a measurement that depends on the host (the frame rate of the automatic `perf` run). The timing checks
(`delay_*`, `wake_*`, `delay_round_4x1ms`, `mixer_round_deadline*`, `sema_wait_timeout`) split in two: the console's
contract (a delay or a timeout never ends early in guest time, every mixer round runs) is OK or FAIL, and the bound that
depends on how busy the host is (how late it ends) only turns an OK into a SKIP with the value.

### Results recorded on a real PS Vita

The checks decide by the contract written in this app; a run on a real console decides whether that contract is the
console's. As in PPSSPP's pspautotests (whose `.expected` files come from a real PSP), the `results.txt` a real PS
Vita writes is kept as the expected results, `expected/vita-<firmware>.txt`, and every VitaSharp run is compared
with it: a divergence is an emulator bug, or an assumption of this app the console refutes (the texture layouts
below, MSAA coverage, error codes, defaults), found without any game.

Recording it (once per firmware, by someone with a homebrew-enabled PS Vita):

1. Install the VPK (CI artifact `testgame-vpk`, or `./build.sh`) with a file manager and start *VitaSharp Test*. Do not
   create `ux0:data/VSTEST/kplugin_expect.txt` (the `kplugin` area is then SKIP).
2. When the input window opens, press every button, move both sticks, touch both panels and tilt the console; in the
   dialogs, confirm (cross / OK) and type `VitaSharp` in the keyboard.
3. When the screen shows the menu, copy `ux0:data/VSTEST/results.txt` to the PC (file manager FTP or USB). The file has
   only results and the firmware version: no user name (only its length), no account, no serial.
4. `build/testgame-compare.sh --record <that results.txt> tests/VitaSharp.TestGame/expected/vita-<firmware>.txt`
   (Windows: `build/testgame-compare.ps1 -Record ...`) writes the recording. The values that depend on the moment,
   the host or the console's settings and input ([`expected/volatile.txt`](expected/volatile.txt)) become `<*>`; the
   kernel object IDs in a value become `<uid>`, so the rest of it is still compared.

Comparing: `build/testgame-run.sh` / `.ps1` compares every run with each `expected/vita-*.txt` (`compare.txt` in the
output folder) and fails on a divergence; by hand, `build/testgame-compare.sh <results.txt> <recording>`. A line is
compared when both sides have it: its status when both are OK or FAIL (SKIP on either side is not compared, as a
host-dependent timing SKIP on VitaSharp), its value too unless the recording has `<*>`. A check recorded on the
console and missing from the run is a divergence; a check newer than the recording is only counted (record again to
cover it). Without any recording the run says so and the checks decide alone, as before. After a divergence that is
the console's real variation (not an emulator bug), the line's value becomes `<*>` in the recording (or a rule in
`volatile.txt`), with the reason in the commit.

### Layout conventions the test assumes

- Swizzled textures: Morton order with y in bit 0 and x in bit 1 (block-compressed formats swizzle whole 4x4 blocks).
- Tiled textures: 32x32-texel tiles stored row by row, texels inside a tile row by row.
- P4 textures: the even texel in the low nibble.

These follow how Vita3K decodes the formats; a run on a real console confirms or refutes them.

## Build

The build needs VitaSDK (`arm-vita-eabi-gcc`, `vita-elf-create`, `vita-make-fself`, `vita-mksfoex`,
`vita-pack-vpk`), `make`, `git`, `curl` and `bash`. CMake is not needed. The output is
`build/VitaSharpTest.vpk`.

### Linux

```sh
sudo apt install git curl make python3     # Debian / Ubuntu (Fedora: dnf, Arch: pacman)
./build.sh --install-sdk                   # first time: installs VitaSDK into ~/vitasdk with the official vdpm bootstrap
./build.sh                                 # later builds
```

### macOS

```sh
xcode-select --install                     # git, make, curl
./build.sh --install-sdk
./build.sh
```

### Windows (WSL)

VitaSDK runs inside WSL 2 (Debian or Ubuntu; `wsl --install -d Debian`). Inside the distribution:
`sudo apt install git curl make python3`. Then, from PowerShell in this folder (`tests/VitaSharp.TestGame`):

```powershell
.\build.ps1 -InstallSdk                    # first time: installs VitaSDK into ~/vitasdk inside WSL
.\build.ps1                                # later builds (-Clean rebuilds everything, -Distro picks another distribution)
```

`build.ps1` runs `build.sh` inside WSL. Set `VITASDK` to use a VitaSDK installed elsewhere.

## Run

- **Real PS Vita** (homebrew-enabled, any firmware it supports): copy `build/VitaSharpTest.vpk` to the console,
  install it with a file manager and start *VitaSharp Test*. Results: `ux0:data/VSTEST/results.txt`.
- **VitaSharp**: `VitaSharp.Desktop run build/VitaSharpTest.vpk` installs and boots it in a window. For an automatic
  run without a window and without touching your own data folder:

  ```sh
  VitaSharp.Desktop run build/VitaSharpTest.vpk --reinstall --data=<scratch folder> --vulkan --seconds=75 \
      --dialogs=auto --ime-text=VitaSharp --dump-frames=<frames folder> --dump-every=120 --log=<log file> \
      --input=cross@f120:10,circle@f135:10,square@f150:10,triangle@f165:10,up@f180:10,down@f195:10,left@f210:10,right@f225:10,ltrigger@f240:10,rtrigger@f255:10,start@f270:10,select@f285:10,lstick@f300:1:0:15,rstick@f320:0:-1:15,tap@f340:0.5:0.5:15,btap@f360:0.3:0.6:15,tilt@f380:40:20:60
  ```

  `--vulkan` is needed headless (without a renderer nothing is drawn and the read-back checks fail). The results
  file is then `<scratch folder>/fs/ux0/data/VSTEST/results.txt`, and the log has every `VSTEST` line. The input
  window opens a few frames after the automatic dialogs (the log says at which frame: `VSTEST input window opens at
  frame N`), so the steps above, timed in presented frames, land inside it. Firmware is optional: with the
  `os0`, `vs0` and `sa0` folders of an installed firmware in the scratch folder (junctions or copies) the run is the
  same.
- **Exit after the run**: with a file `ux0:data/VSTEST/exit_after_run` (any content; on VitaSharp
  `<scratch folder>/fs/ux0/data/VSTEST/exit_after_run`) the app calls `sceKernelExitProcess(0)` right after the
  automatic run, as a game's Quit does. A real Vita goes back to the LiveArea; VitaSharp without the shell ends the
  session: the window closes, a headless run stops well before its `--seconds` and the log has `VSTEST exit after the
  run` followed by `the game exited (0x0)`. A run that keeps going until `--seconds` is the regression.
- **Checked run** (what the CI's test-game job runs on Windows, Linux and macOS): `build/testgame-run.sh` /
  `build/testgame-run.ps1 <VitaSharp.Desktop executable or .dll> build/VitaSharpTest.vpk <output folder>` does the
  automatic run above (scratch data folder, `exit_after_run`, `--vulkan`, the input steps) and fails when a line is
  FAIL, the run does not reach `# done` or it diverges from a recording made on a real PS Vita
  ([above](#results-recorded-on-a-real-ps-vita); an optional fifth argument picks another recordings folder). The `video` checks need FFmpeg on the host (Windows and Linux: downloaded
  by the build; macOS: `brew install ffmpeg`, which the CI's macOS job installs); without it the log says `FFmpeg
  libraries not found` and the script turns their FAIL lines into SKIP lines that say so.
- **Through the libretro core, with "Gravar tudo" off and on**: `build/testgame-core-capture.sh` /
  `build/testgame-core-capture.ps1 build/VitaSharpTest.vpk [output folder]` runs the suite's test
  `LibretroCoreTests.TheTestGameHasTheSameResultsWithTheCaptureOnAndOff` (Category=Slow; skipped without
  `VITASHARP_TESTGAME_VPK`, which the scripts set): the core installs the VPK and runs the automatic run twice in
  scratch data folders, once without the capture and once with the core option "Gravar tudo" on from the start to
  `# done`, and `build/testgame-compare.sh` compares the second `results.txt` with the first as with a recording
  (the values in [`expected/volatile.txt`](expected/volatile.txt) are not compared, nor the checks it lists as
  `measured time`: how late a delay or a wake-up ends depends on the host's load in any two runs). The capture only watches: any
  divergence is a regression of the capture. The same scripts run `LibretroCoreTests.TheTestGameCaptureSaysHowFarEachFileWasRead`:
  only the `files` area (`only_areas`) with the capture on, and its `io_failures.txt` must list the file the game read
  4 KB of as `opened 2, read 4096 of 65536, ... not read to the end` and the one it read whole as `read 65536 of 65536`,
  with no `window: boot picture` line in `context.txt` nor a `boot-picture` finding (the game presents its frames at
  once). Same requirements as the checked run, plus bash.
- **Bench of a drawing thread** (no game, no phone): `build/testgame-bench.sh` / `build/testgame-bench.ps1
  --a=<VitaSharp.Desktop executable or .dll> --vpk=build/VitaSharpTest.vpk [--b=<other build> | --env-b=K=V]
  [--runs=3] [--frames=600] [--phone-log=<a phone's last.log>]` runs only the `bench` area (`only_areas`), with
  `bench.txt` asking for the frames, under `--phone-profile` (two host cores, `VITASHARP_PHONE_AFFINITY`), and prints
  the guest thread's frame (generated code x HLE calls x waits, guest cycles, ns per cycle), HLE calls per frame and the
  top functions, uniform KB per frame and the GC, as medians of the runs; with `--b`/`--env-b` the two sides alternate
  and the table has B - A, with `--phone-log` the ratio phone / PC. One frame in 16 is presented: the others draw
  off-screen and never wait, so the thread's time is its cost (`--present=1`: every frame, paced by the display).
  [docs/notes/testgame-bench.md](../../docs/notes/testgame-bench.md) has the calibration against the phone.

## Plugins

The `kplugin` area tests a system's plugin loading with the test game's own modules, built with the app and packed
into the VPK (`app0:plugins/`). Everything is VitaSDK code of this folder (`plugins/`); no third-party module is
used.

| File | Kind | What it does |
| --- | --- | --- |
| `testkmod.skprx` | kernel module | keeps the record of the boot (its module_start, a kernel memory block, a thread started with two arguments, a resident worker thread, the module_start of the modules after it); exports `VsTestKmod` (syscalls the app and the user plugins call) and `VsTestKmodForKernel` |
| `testkorder.skprx` | kernel module | listed last in `*KERNEL`: records its start, hooks `testkmod`'s export `vstk_kadd` and `testkmod`'s import of `strnlen` (plugin framework calls) |
| `testkfail.skprx` | kernel module | records its start and returns `SCE_KERNEL_START_FAILED`: must be unloaded |
| `testknores.skprx` | kernel module | records its start and returns `SCE_KERNEL_START_NO_RESIDENT`: must be unloaded |
| `testkorphan.skprx` | kernel module | imports a library no module exports: must never start |
| `testkcorrupt.skprx` | not a module | a text file the configuration names: must be skipped |
| `testumod_all.suprx` | user plugin, `*ALL` | exports `VsTestUmodAll`; records its start through a syscall |
| `testumod.suprx` | user plugin, `*VSTEST001` | calls `testkmod` from module_start, looks up the main module, hooks the main module's import of `sceClibStrnlen` and `testumod_all`'s export; exports `VsTestUmod` |
| `testumod_other.suprx` | user plugin, `*NPXS19999` | another title's plugin: must never be in the test game |

The configuration (`plugins/setup_plugins.sh` or `.ps1` writes it) lists, in `*KERNEL`, `testkmod`, a missing
module, `testkcorrupt`, `testkorphan`, `testkfail`, `testknores` and `testkorder`. The app imports the plugins'
libraries weak, so it starts without them, and reads what to expect from `ux0:data/VSTEST/kplugin_expect.txt`:
`on ur0`, `on ux0` (loaded from that configuration) or `off` (nothing loaded); without the file the area is SKIP.

```sh
plugins/setup_plugins.sh <scratch folder> ur0 on     # ur0:tai/config.txt, the plugins expected loaded
plugins/setup_plugins.sh <scratch folder> ux0 on     # ux0:tai/config.txt
plugins/setup_plugins.sh <scratch folder> both on    # both: ux0:tai is the one read
plugins/setup_plugins.sh <scratch folder> ux0 off    # a configuration, the plugins expected not loaded
echo kplugin > <scratch folder>/fs/ux0/data/VSTEST/only_areas     # optional: run only this area
VitaSharp.Desktop run build/VitaSharpTest.vpk --reinstall --data=<scratch folder> --seconds=30 --kernel-plugins=on     --log=<log file>
```

On VitaSharp the plugins load only with the option "Enable Kernel Plugins" (`--kernel-plugins=on`); `off` is the
expectation with the option off. Both mismatches fail the area: plugins expected but the option off fails every
"loaded" check, and the option on with `off` expected fails every "nothing loaded" check. A run on a real PS Vita
needs the modules copied to `ur0:tai` (`app0:plugins/` has them after the install), the configuration written and a
reboot: kernel modules load only at boot. `config_source` reads the module's path with the FW 3.60 NID of
`ksceKernelGetModuleInfo` (imported weak), so on firmware 3.65 and later it fails there.

The five configurations that cover the area, each in a fresh scratch folder (`setup_plugins` arguments, then the
option); every one must end with all `kplugin` cases OK:

| Configuration | `setup_plugins` | `--kernel-plugins` | What it checks |
| --- | --- | --- | --- |
| off, ur0 | `ur0 off` | `off` | the pure firmware: a configuration and nothing loaded |
| off, both | `both off` | `off` | the same with both configurations |
| on, ur0 | `ur0 on` | `on` | every loaded case, read from `ur0:tai` |
| on, ux0 | `ux0 on` | `on` | the same from `ux0:tai` |
| on, both | `both on` | `on` | `ux0:tai` wins over `ur0:tai` (`config_source`) |

After each run the configuration files must still be where `setup_plugins` wrote them, unchanged: the plugin loader
only reads them.

- **Only some areas**: with a file `ux0:data/VSTEST/only_areas` (the area names, e.g. `kplugin files`) the automatic
  run runs only those areas.
  `TESTGAME_ONLY_AREAS` writes that file for `build/testgame-run`, and `TESTGAME_RES_SCALE` gives the run an internal
  resolution: `TESTGAME_ONLY_AREAS="exposure visibility" TESTGAME_RES_SCALE=0.75 build/testgame-run.sh ...`, as the CI does.
  The checks whose exact value depends on it (`global_*`, `mipmap_levels`) read it from `ux0:data/VSTEST/res_scale`,
  written by the same script; without the file they ask for the console's values.

## Folder layout

```
src/                  the app (C11, VitaSDK)
  main.c              boot, automatic run, menu
  app.c, app.h        pad, progress frames, result lists, dialog loop, test entry points
  gfx.c, gfx.h        raw sceGxm renderer: display, shader patcher, offscreen targets + readback, rectangles, text
  results.c, .h       results table, log lines, results.txt
  test_*.c            one file per area (graphics, input, audio, video, camera, files, dlc, threads, system, perf, bench, kplugin)
  savedata_dialog.h   sceSaveDataDialog declarations (VitaSDK has the stubs but no header)
  shaders.S           embeds the precompiled shaders
plugins/              the test game's kernel module and user plugins ([Plugins](#plugins)): testkmod.c,
                      testkaux.c, testumod.c, an exports yml per module, vstest_plugins.h (shared with the
                      app), plugin_framework.h + plugin_stubs.yml (plugin framework imports), setup_plugins.sh / .ps1
stubs/firmware_stubs.yml  import stubs by NID for firmware libraries VitaSDK has none for (built by the Makefile
                      with vita-libs-gen into build/stubs)
third_party/
  vita2d-shaders/     precompiled GXP shaders (+ their Cg sources) from libvita2d, MIT
  font8x8/            8x8 bitmap font, public domain
expected/             results recorded on a real PS Vita (vita-<firmware>.txt) and volatile.txt, the values a
                      recording does not compare
assets/icon0.png      LiveArea icon (generated, 128x128 indexed)
assets/vstest.mp4     the video area's movie (make_movie.sh / make_movie.ps1, FFmpeg with libx264)
Makefile              build rules (no CMake)
build.sh, build.ps1   build scripts (Linux / macOS; Windows through WSL)
```

## Dependencies and licences

| Dependency | Used for | Licence |
| --- | --- | --- |
| [VitaSDK](https://github.com/vitasdk) toolchain, newlib and stub libraries | compiler, C library, system call stubs, packaging tools | MIT / GPL (tools) / newlib licences, as each VitaSDK package states; nothing of it is copied into this repository |
| [libvita2d](https://github.com/xerpi/libvita2d) shaders (`third_party/vita2d-shaders`) | the four precompiled GXP shader pairs (clear, colour, texture, tinted texture) | MIT (`third_party/vita2d-shaders/LICENSE`) |
| [font8x8](https://github.com/dhepper/font8x8) (`third_party/font8x8`) | the on-screen text | public domain |

The shader binaries were extracted from libvita2d's prebuilt objects (`libvita2d/shader/compiled/*_gxp.o`); their Cg
sources are next to them.

## Licence

Part of the VitaSharp repository, under its licence (GNU GPL v3, see `LICENSE` at the repository root).
The third-party files keep their own licences listed above.
