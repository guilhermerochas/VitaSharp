# Bench of a drawing thread on the PC (TestGame area `bench`)

`build/testgame-bench.sh` / `build/testgame-bench.ps1` measure, on the PC and in minutes, what a large game's drawing
thread costs the emulator per frame, without the game and without a phone. The load is the test game's `bench` area
(`tests/VitaSharp.TestGame/src/test_bench.c`): a synthetic copy of the drawing thread of a football game measured on
the phone (December 2026, the phone's `last.log` with `VITASHARP_PHASE_PROF=1` and 10 s session reports). It is meant
for big changes whose effect a phone A/B shows only after an APK and several sessions: GXM work moved off the game's
thread, a faster code generator, less GC.

## The load (per frame)

| | phone, drawing thread (median of the 10 s reports) | bench defaults |
| --- | --- | --- |
| scenes | 1 | 1 (one in 16 presented, see below) |
| `sceGxmDrawPrecomputed` | 266-287 | 287 |
| `sceGxmPrecomputedVertexStateSetAllUniformBuffers` / `Fragment...` | 266-287 each | 287 each |
| `sceGxmDraw` / `sceGxmSetVertexStream` | 248-273 / 237-259 | 273 / 273 |
| `sceGxmSetVertexUniformBuffer` | 200-218 | 219 |
| `sceGxmSetFragmentTexture` | 90-97 | 100 |
| `sceGxmShaderPatcherCreateVertexProgram` / `Fragment...` | 76-82 each | 84 each (cached lookups) |
| `sceGxmReserveVertexDefaultUniformBuffer` / `Fragment...` | 73-79 each | 70 each |
| `sceKernelGetProcessTimeWide` | 72-79 | 78 |
| uniform bytes copied by the emulator | 5.0-5.6 MB | 5.6 MB |
| guest code | 2.3-2.4 M cycles (VFP/NEON skinning, game logic) | ~2.4 M cycles (`skin=34000`: VLDR / VMLA / VSTR loop) |

How the uniform volume is made without a shader compiler: the precompiled vita2d texture vertex program is copied at
run time with its matrix parameter (`wvp`, a float4 array of 4) and its container moved from the default uniform
buffer (14) to buffer 0 and the header's default buffer size cleared. The emulator then sizes buffer 0 as a buffer
that ends with an array (`ProgramInput.MaxUbArrayInFloat`: 16 KB, a bone palette) and copies it whole into every
draw that reads it, while the program still reads the matrix from the buffer's first 16 words (the container's
preload), so the picture is right. Every draw gets its own 16 KB of memory (no two draws of a frame share a buffer,
as in the game, unless `share=` says so), so nothing is shared in the scene (`VITASHARP_UB_SHARE`).

`ux0:data/VSTEST/bench.txt` (written by the script) sets `frames`, `warmup`, `present`, `precomputed`, `immediate`,
`palette_draws` (immediate draws that read a palette), `share` (consecutive draws that read the same palette, default 1;
3 is about the share of repeated uniform blocks of a football match, 63%), `queued` (1: presented frames do not wait
for the GPU, so scenes start while their buffer is still displayed and the thread copies their data at
`sceGxmEndScene`; use it with `--present=1`), `textures` and `skin`. Without the file (the regular TestGame
run) the area draws 10 frames, every other one presented, and checks that every GXM call returned 0 (`bench_draws`).

`present=N` (default 16): one frame in N is drawn to the display and presented (with the TestGame's
`sceGxmFinish`); the others draw into an off-screen target and end the scene without waiting. The thread then never
blocks on the GPU or the display, so its time is what it costs; on the phone the drawing thread is busy all the time
anyway (88% of a core, 30 fps). `--present=1` draws every frame on the display, paced at 60 Hz like a game.

## What the script prints

One table, medians of `--runs` runs per side (A B A B alternated), and `B-A %` with `--b=` (another build) or
`--env-b=K=V` (the same build with another runtime switch), and `phone` + `phone/PC A` with `--phone-log=`:

- `wall ms/frame`: the measured frames by the guest clock (`VSTEST bench measured`).
- `thread ms/frame`: the drawing thread's host time split by its `time-split` (end-of-run thread line): generated
  code (with the dispatcher's exits, without the guest clock's pacing sleeps, which come from `PERF phases`), HLE calls
  (wall clock: CPU and any blocking inside a call), waits (kernel waits). Over the run (the test game's boot before the
  bench is under 0.1 s of it).
- `guest M cycles/frame`, `ns per guest cycle`, `pacing sleeps ms/frame` (`PERF phases`).
- `HLE calls/frame` and the top 10 functions (the end-of-run call counts).
- `uniform KB/frame copied` (`PERF uniforms`, per drawn frame).
- GC over the measured frames (`PERF gc window`, which starts at `VITASHARP_WORKER_PROF_FROM`, set by the script to
  the first presented frame after the warm-up): KB allocated per frame, collections per 1000 frames, pause % and the
  longest pause in one frame.

On the phone side the same rows come from the 10 s reports (`PERF cycles <thread>`, `PERF hle calls` (only the
top 12 functions are listed there), `PERF thread window`, `PERF gc window`). The `PERF hle calls` line also ends
with `GXM context syncs N/frame, groups re-read X/sync`: the draws' syncs of the context state and how many of its six
guest-memory groups (programs, state, streams, vertex and fragment uniform buffers, fragment textures) each one read
again; only the groups a setter marked since the previous draw are read, so 0 means no setter between two draws.

## Calibration against the phone

PC: release/20261129 (`be441582a`), Release developer build (CoreCLR), `--phone-profile`, affinity 0x50, 3 runs of
600 frames (+60), one in 16 presented, with other builds sharing the PC (CPU ~85%). Phone: the drawing thread
(`RenderThread`) of the football game in a match, the 10 s reports of one session (medians).

| per frame | PC (median, spread of 6 runs) | phone | phone / PC |
| --- | --- | --- | --- |
| guest code | 2.33 M cycles | 2.33 M cycles | 1.00 (calibrated: `skin=34000`) |
| uniform bytes copied | 5,629 KB | 5,008 KB (5,622 in the last reports) | 0.89-1.00 |
| precomputed / immediate draws | 287 / 273 | 266 / 248 | 0.93 / 0.91 |
| drawing thread: generated code | 3.7 ms (2.7-4.7) | 13.5 ms | 3.6 (2.9-5.1) |
| drawing thread: HLE calls | 6.1 ms (4.7-8.1) | 15.1 ms (with ~2.7 ms of display waits) | 2.5 (1.9-3.2) |
| drawing thread: total | 9.8 ms (7.4-12.0) | 28.4 ms | 2.9 (2.4-3.8) |
| ns per guest cycle (generated code) | 1.6 | 5.9 | 3.7 |
| frame (wall) | 11.3 ms (with 3.2 ms of the 333 MHz guest clock's pacing) | 30.6 ms | 2.7 |

So a change that saves X ms of the drawing thread on this PC saves about 3x X on the phone (3.6x in generated code,
2.5x in HLE); the GPU worker's own factor, measured by the GPU replay bench, was 2.65. The run-to-run spread on a
shared PC is about +-25% (a null A/B, `--env-b=VITASHARP_UB_SHARE=0`, which changes nothing in this load, gave
-14% on the total): for an A/B, run with the PC idle (or inside a measurement window that fences other jobs) and
with `--runs=5` or more, and trust only differences well above the spread of the null A/B.

## Limits

- The PC runs the x64 code generator under CoreCLR's JIT; the phone runs the ARM64 one under Native AOT. The x64
  backend leaves generated code for every HLE call (an `Svc` exit, ~2,560 a frame here); the ARM64 one calls HLE from
  the generated code. The rows are the same, the split inside "generated code" is not.
- HLE time is wall clock: a call that blocks (a GXM throttle, a display wait) counts in it. With `present=16` the
  thread does not block, so on the PC it is CPU time; the phone's number includes its display waits (~2.7 ms a frame
  in the reference session).
- The GPU is not part of the comparison: the PC's GPU worker and Vulkan driver are not the phone's.
- The numbers depend on the host's load: run it in a heavy-job slot, and compare A/B only from the same run.

## Missing to split a guest thread's frame into HLE CPU and blocked time

What the bench cannot print today without a change to the emulator (each is an F8 / log item):

1. HLE time per call is wall clock only (`time-split` "calls", `PERF phases` "hle", `PERF hle time`): there is no
   per-thread CPU time around an HLE call, so a call's CPU work and its blocking (a throttle wait inside
   `sceGxmEndScene`, `sceGxmDisplayQueueAddEntry` holding the caller, `sceGxmFinish`) are one number. Needed: the
   host thread's CPU time (Windows `QueryThreadCycleTime`, Linux/Android `CLOCK_THREAD_CPUTIME_ID`, macOS
   `thread_info`) sampled at HLE entry and exit, summed per guest thread next to the wall time; or the blocking parts
   of those calls counted as waits.
2. The desktop's end-of-run report has no `PERF hle calls` (per frame, with uniforms) nor `PERF hle time` (time per
   HLE function) lines: they are only in the periodic summary (`SessionReport.PeriodicLines`), which the Android app
   and the libretro core print and `VitaSharp.Desktop` does not. The bench divides the whole-run call counts by its
   frames instead, and has no time per function.
3. Host CPU per guest thread (`PERF thread` / `PERF steady thread`) names host threads (`host#N`) on the desktop, and
   a guest thread can move between them (two host cores of the phone profile): the per-guest-thread CPU time is not
   in the log.
