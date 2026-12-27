# Diagnostics: the detailed log, diagnostic captures, watchdog, session logs

Goal: when a user sees a problem while playing normally, the evidence exists without reproducing the scene. Everything
here is generic (no title-specific code).

**For the player there is one debugging tool: F8 "Gravar tudo"** (Shift+F8 marks the problem; Android: the pause
menu), plus a plain screenshot and the log. The apps have no debug mode switch, no F9, no F10 and no Ctrl+F8: what
they gave is part of the F8 capture (`docs/notes/session-capture.md`). The detailed log described below ("debug
mode", `DebugMode.Enabled`) is on while a capture records or keeps its pre-roll (`DebugMode.CaptureStarted` /
`CaptureStopped`, called by `SessionCapture` with the "waiting for input" detector), so the capture's `log.txt` has
its lines; the launcher's Configurações > Avançado > "Pré-gravação" (Android: pause menu > Ajustes) keeps it on from
the moment the pre-roll is armed. The capture records the GPU dump itself. The rest of this page is for developers:
the diagnostic capture and the whole-run detailed log stay as terminal switches (`--diag-at`, an `--input` script's
`F10` / `Ctrl+F8` steps, `--debug-mode`, `--debug-mode-at`, `VITASHARP_DEBUG_MODE=1`).

## Where things go

| What | Where |
|---|---|
| Current session log | `<DataRoot>/logs/last.log` |
| Previous sessions | `<DataRoot>/logs/<yyyyMMdd_HHmmss>_<TITLEID>.log` (start time + title of that session, newest 10 kept) |
| Diagnostic captures | `<DataRoot>/diagnostics/<TITLEID>_<yyyyMMdd_HHmmss>/` and the same name `.zip` next to it |

`--log=<file>` (test scenarios) bypasses the rotation. If another VitaSharp holds `last.log`, the session writes
`logs/<now>_<TITLEID>.log` instead. The first line of every session log is
`VitaSharp session <TITLEID> <yyyyMMdd_HHmmss> VitaSharp <version>+<commit>, built <date>`.

The log is buffered and flushed every 250 ms (warnings and errors immediately, and at process exit), so a crash or a
kill loses at most a quarter of a second. Unhandled exceptions (any thread) and unobserved task exceptions are logged
as `UNHANDLED EXCEPTION ...` / `Unobserved task exception` and flushed. A Vulkan device loss logs
`[gpu] VULKAN DEVICE LOST in <call> at present #N` with the renderer state and the last 20 frame summaries.
On Windows x64 native heap corruption (0xC0000374, e.g. a driver freeing a bad block) logs
`FATAL native exception 0xC0000374 (native heap corruption) at <address> on thread <id>: the process ends with exit
code 0xC0000374` and a `FATAL native exception detail:` line with the module and the thread name
(`Util/NativeCrashLog.cs`; a pc in a module that was already unloaded, such as a driver thread still running after
the Vulkan loader freed the driver, reads `name.dll (unloaded)+0x<offset>`, the module Windows Error Reporting calls
`name.dll_unloaded`); the process then ends through Windows Error Reporting with that exit code (Git Bash shows
exit codes mangled, e.g. 127 or 139: read them from PowerShell, `$p.ExitCode`, or from the Application Error event).
An access violation in native code (0xC0000005, e.g. a Vulkan call on a destroyed object) logs the same two lines,
`FATAL native exception 0xC0000005 (access violation) at <address> ...: unless the native code handles it, the process
ends with exit code 0xC0000005` (the handler runs after the runtime's and the guest memory's, which resume the faults
they own, so a null reference in managed code is not reported; native code that handles its own access violations
would be reported once). When the pc is in the JIT's code arena (x64 backend) the line says where, as the Linux record
does: `at 0x<pc> (generated code +0x<offset>, guest block 0x<address> thumb|arm +0x<offset in the block>) on thread
<id>, guest R15=0x<r15> thumb|arm (state rbx=0x..), guest r0=0x.. ... r12=0x.. sp=0x.. lr=0x.., block clean|dirty,
rsp=0x.. rbp=0x..` (the guest registers as the generated code last wrote them back to the state; the host registers
read from the crashing thread's context while it waits for the reporter; `state rbx=0x.. unreadable` when rbx is no
state). `block clean` / `block dirty (guest code hash 0x.... at compile, 0x.... now: ...)` compares the bytes the
decoder read for the block (their length and a 16-bit hash, kept in the block table) with the same bytes read now from
the state's guest memory (MemBase): dirty is guest code rewritten without the block being invalidated (self-modifying
code the JIT missed, Box64's "dirty" block); `block unknown (...)` when the block, the state's memory base or the bytes
cannot be read. Then `FATAL last log lines before the crash (oldest first):` quotes the last 16 log lines (one
per line, `  | <line>`), from a ring of the last 64 lines kept by the log (one reference stored per line, no
allocation): what the process was doing, also when the log file lost its buffered Info lines. Last,
`FATAL native exception call chain (innermost first): <pc> <- <return address> <- ...` walks the crashing thread's
stack with the system unwinder (up to 48 frames: `module+0x..`, generated code with its guest block, or the address of
managed code), through the JIT's code arena up to the managed caller (docs/notes/native-jit.md). The test host
installs the same log (`tests/VitaSharp.Tests/TestHostCrashLog.cs`) and also writes the lines to the standard error,
which `dotnet test` prints under "Test host process crashed". A fast fail (0xC0000409) is not logged: its exit code and the Application Error event tell
it. The log's `Host process CET:` line (also in the F8 `context.txt`) says whether Windows applies the shadow stack and
SetContextIpValidation, which end a process that way. Every orderly exit logs
`Process exit at guest frame N`; a log without it and without a FATAL line ended in such a crash or from outside (a
kill), and the next start says so (below).

**A session that died with no handler run** (a fast fail, a kill, an unhandled exception; Windows, Linux, Android,
macOS). Every session keeps `native-crash.bin` in the log folder mapped shared: the system writes it back however the
process ends. It says that the session runs (until `Process exit`), and holds its last 64 log lines (cut to 126 bytes; the user's
folder, login and computer names as the F8 capture's placeholders) and its host fault data aborts. The process holds the file
open, so a second emulator running at once uses `native-crash-2.bin` (up to 4). The next start on the same log folder logs, as warnings:

```
previous session ended without "Process exit" and without a crash record: a fast fail (0xC0000409), an unhandled exception, a kill or the computer going off (pid 1234, Windows, started 2026-12-03 20:11:05 UTC)
previous session's last log lines (oldest first):
  | [20:15:02.113] [Info ] [main] ...
previous session's data aborts through host faults (the thread resumed at another address): 2; the last ones, oldest first:
  #1 guest pc 0x81000104, read of 0x0000DEA0, thread 'main' (host thread 4120)
  #2 guest pc 0x81000200, write to 0x0000DEA4, thread 'main' (host thread 4120) (the block's pc: the thread had NOT gone on yet)
```

A game started by the launcher has its end in its own log too, as soon as it dies: the launcher appends
`FATAL the game process ended without "Process exit": exit code 0xC0000409 (fast fail)` (Linux and macOS: the signal, `137 (SIGKILL)`), the
`Host process CET:` line (Windows) and the last 16 log lines. It also writes the exit code into `native-crash.bin`, so the next start says
`previous session's exit code ...`. The exit code does not say which fast fail it was; `FAST_FAIL_SET_CONTEXT_DENIED` is named only when
Windows refuses address changes in that process (SetContextIpValidation on) and its last host fault had NOT gone on.

The F8 capture has the same lines (context.txt `previous-session:`, report.txt "Previous session"). Reading them: on Windows
x64 a last entry that had NOT gone on means the process ended while the fault handler was resuming that thread at another address,
which is what CET refuses (0xC0000409). `none`, or a last entry that went on, rules that handler out as the direct cause.

**Data aborts through host faults** (`Cpu/Native/HostFaultLedger.cs`): the guest accesses to unmapped pages that the host
fault handler turned into a data abort by resuming the thread at another address. The log has a line for the 1st, 10th,
100th... of the session (`Data aborts through host faults: 10 in this session; this one: guest pc ...`); the F8 capture
has the count and the last 16 (context.txt `host-faults:`, report.txt "Host faults"). On Linux and Android the entry is
written once the thread took the abort (the signal handler only marks it), so an entry there has always gone on. macOS
and 16 KB page hosts use guards, which change no address: always `none`.

Linux, Android and macOS (x86-64, ARM64): a signal handler cannot run managed code, so a SIGSEGV, SIGILL or SIGBUS
is written by a handler in machine code (`Util/NativeCrashRecord.cs`, installed in front of the runtime's and chained
to it: a managed null reference still becomes an exception, Android's crash report still runs) into
the first page of `native-crash.bin` (above), which outlives the process. The next start (desktop:
when the log opens; Android: the game session) logs it as
`FATAL previous session crashed: native exception SIGSEGV (segmentation fault) at 0x<pc> (generated code +0x<offset>,
guest block 0x<address> thumb|arm +0x<offset in the block>) on thread <tid> '<name>': address 0x<fault address>,
x16=0x.. x30=0x.., guest R15=0x<r15> thumb|arm (state x19=0x..), guest r0=0x.. ... r12=0x.. sp=0x.. lr=0x.., block
clean|dirty (pid <pid>, <system>, started
<UTC time>)`, then `FATAL previous session's last log lines (oldest first):` with its last 16 log lines, and
keeps it for the F8 capture. `block clean|dirty` as on Windows: the handler copies the block's guest code word (length
and hash at compile time, from the block table) and reads the block's guest bytes (MemBase of the state in x19/rbx
plus the block's address) into the record by `process_vm_readv` of its own pid on Linux/Android, by
`mach_vm_read_overwrite` on `mach_task_self()` on macOS (what KSCrash's `ksmem_copySafely` uses; a Mach call, not on
the POSIX async-signal-safe list, but it takes no lock of the process): a bad address is an error, not a second fault;
the next start hashes them. `block unknown (guest code not compared)` when nothing could be read. The guest r0-r14
are copied from the state with R15 (the values the generated code last wrote back, as on Windows). A fatal fault
also writes one line straight to stderr from the handler (`write(2)`, async-signal-safe; libc's on macOS), so a
process with no next start (a test host) still says where it crashed:
`FATAL native exception (crash record): signal 0x0B at pc 0x<16 hex> address 0x<16 hex> generated code +0x<offset>
guest block 0x<key> thread 0x<tid> guest R15=0x<r15> thumb=<0|1> r0=0x.. ... sp=0x.. lr=0x.. (hex; the full record is
in native-crash.bin)` (all values in hex, zero when unknown: `guest block 0xFFFFFFFF` is none). The last lines come from a ring of 64 slots of 128 bytes after the
record page of `native-crash.bin` (each log line's UTF-8, cut to the slot, written under the log's lock with no
allocation), which the kernel keeps with the file when the process dies: also the buffered Info lines the log file lost.
The test host installs the record too (`tests/VitaSharp.Tests/TestHostCrashLog.cs`): it maps `native-crash.bin` in
`<temp>/vitasharp-testhost-crash-<pid>` and unlinks it at once (nothing is left behind; the mapping stays the handler's
page), so a test that ends the host in native code leaves that stderr line in the output of `dotnet test`, under
"Test host process crashed". `VITASHARP_DEBUG_NATIVE_CRASH=testhost` makes `NativeCrashRecordTests.TheTestHostCrashSelfTest`
end its host that way (the child run of `ATestHostThatCrashesInGeneratedCodePrintsTheFatalLine`).
The record line goes to the F8 capture (context.txt `previous-session:`, report.txt "Previous session"). What it says:
- the pc: `generated code +0x..` is a fault in the JIT's code arena (its block from a table of the arena's 256-byte
  granules; `guest block unknown` when two small blocks share the granule); `outside the generated code` is native
  code (the runtime, a driver, a library);
- the address: what was read, written or jumped to (equal to the pc when the jump itself went to unmapped memory);
- x16/x30 on ARM64 (the target of the last `br`/`blr` veneer and the return address: a jump to garbage leaves the pc
  outside the arena and x30 inside it), rsp/rbp on x86-64;
- the guest R15/Thumb last written to the state (x19 on ARM64, rbx on x86-64): it lags the block that runs, the
  block names the code.
A fault in the code arena is recorded as fatal at once; any other one is fatal only when the runtime's handler
returns without moving the pc (it runs again and kills the process). A record a session left without a clean exit
(`Process exit`, or the Android session's end) and not known fatal is logged as a WARN: `previous session ended
without a clean exit; its last native fault, which the runtime may have handled (a managed null reference): ...`.
Developer self-test: `VITASHARP_DEBUG_NATIVE_CRASH=heap` (or `=access`) crashes the front-end right after the log opens
(Windows x64); `=jit` with a fault in a page standing in for the generated code (one block, guest 0x81000100 thumb,
R15 0x81000120): on Windows x64 the FATAL line of that run names them (`block clean`, and the last log lines with the
self-test's own last line), on Linux/Android/macOS the next start logs the record (`block clean`, the guest registers and the last lines; the crashing run also writes the stderr line); `=jit-dirty` rewrites a
byte of the block's guest code before the crash, and the line says `block dirty`.
`=fastfail` ends it with no handler run (0xC0000409 on Windows, SIGKILL elsewhere), which the next start reports.
A session that starts after another ended in the same host process (Android: leave the game, open another; the
test host) logs `previous sessions: N ended in this process, none held` (INFO), or, as a WARN, `... K still held in
memory after full collections (a leak: something process-wide keeps them)`: an ended emulator something process-wide
still points at (a static, an event, a cache) two full GCs after its end (Util/SessionLifetime.cs). The F8 capture's
context.txt has the same line. Each held session keeps its whole system (hundreds of MB).
`PERF managed heap` (periodic PERF lines and context.txt, Util/ManagedHeapGrowth.cs): the generations after the
last full GC (gen0, gen1, gen2, LOH, POH), committed and fragmented memory, and the heap left by the first, the
largest and the last full GC with the growth per minute. `PERF allocated` gives the heap's size now, garbage included;
a heap left by full GCs that keeps climbing is memory something holds (a leak), not garbage.

It also splits the heap by the owners that count what they hold (code blocks, idle geometry copy arrays, BC decode cache,
ASTC encoded levels). The periodic PERF lines follow it with the previous sessions line, `previous sessions: none ended
in this process` when there was none. The totals that count from the start carry the values since the last report too:
`PERF guest waits ... since the last line (N frames): ...`, `PERF lag clock: ... ; since the last line: ...` (periodic
summary) and a second `PERF display pace: ... vblanks between flips since the last line: ...` line per process.
The line ends with what holds them among the known process-wide holders (`held by the HLE call trace of the last F8
recording`; `SessionLifetime.s_knownHolders`), or `none of the known holders: find the root with dotnet-dump
gcroot`. To find such a root: `dotnet-dump collect -p <pid>
--type Heap`, then `dotnet-dump analyze` with `dumpheap -stat -type VitaSharp.Core.Emulator` (the exact class's MT),
`dumpheap -mt <MT> -short` and `gcroot <address>` of one of them (the static named next to the array may be a guess of
the tool: look for the static of that array's element type).
Above 256 M characters in one session, info lines are dropped (warnings/errors still written) so a runaway log cannot
fill the disk.

## Diagnostic capture (developers)

`--diag-at=FRAME[,FRAME...]` or an `--input` script's `key@fN:F10` step (no key of the window: the player has F8),
and automatically on an anomaly with `--debug-mode` (below). The title bar shows `Capturando diagnóstico...` then `Diagnóstico salvo: <zip>` for 6 s; the log gets
`[diag] capture requested ...`, `[diag] capture armed at present #N ...`, `[diag] frame traced: ...` and
`[diag] saved: <dir> and <zip>`. Requests during a capture are ignored (`[diag] <reason>: ignored, a capture is in progress`).

The renderer arms the trace at the next present and traces the **whole following frame** (present #N to #N+1); the
frame is presented normally, then every render target is read back. The game stalls for the readbacks (typically
0.5-2 s for a 3D scene) and then continues; the trace mode is switched off again afterwards.

The traced frame is the one *after* the request, so a glitch that lasts a few frames is usually gone by then. In
debug mode the capture therefore also contains `replay/`: the last ~128 presented frames before the traced one (see
"Replay ring" below), written when the trace is armed. An automatic capture waits 30 more presents (~1 s) before it
arms, so `replay/` holds both sides of the frame that triggered it.

Folder contents:

| File | Content |
|---|---|
| `info.txt` | reason, title, guest frame, build (version+commit), runtime/OS, command line, CPU backend, debug mode, window size, GPU/driver/Vulkan version, MSAA mode, shader settings, shader cache state, GPU queue counters, every `VITASHARP_*` environment variable |
| `screenshot.png` | the presented frame at the end of the traced frame |
| `replay/` | debug mode only: `frame_<present>.png` for each of the last ~128 presented frames (480x272), `sheet_<first>-<last>.png` contact sheets of 30 frames (6 per row, oldest top left; red border = the trigger frame, yellow = a frame over a per-frame threshold), `replay.txt` (below) |
| `drawring/` | debug mode only: `frame_<present>.txt`, the draw list of each of the last 128 presented frames (one per `replay/` image, same format as draws.txt), `index.txt` and `diff.txt` (see "Draw ring" below) |
| `draws.txt` | every `[scene] begin` (render target, GXM MSAA mode, downscale, depth surface) and `[draw]` of the frame, in order |
| `shaders/` | every program drawn, named `<gxp hash>_<hint key>`, in three files: `.gxp` (the game's program as the game gave it: keep it local, it is the game's content), `.usse.txt` (where the module came from, the translator's warnings, the program's inputs with the texture reads made before it runs, its parameters and literals, and its USSE instructions) and `.spv` (the SPIR-V module the draw ran; `spirv-dis` reads it). A shader loaded from the pack and one that failed have the `.gxp` and the `.usse.txt` too; one that failed has no `.spv`, and its `.usse.txt` says why. There is no GLSL: the translator writes the SPIR-V directly |
| `targets/` | every render target as `rt_<addr>_<w>x<h>.png` (replaced targets with `_<fmt>`), plus `targets.txt` |
| `textures/` | every texture sampled in the frame as PNG plus `textures.txt` |
| `frames.txt` | the last 120 presented frames (rolling summary, below) |
| `renderer.txt` | GPU/driver/settings, renderer state (frame slots, writebacks), texture cache and GPU time statistics so far |
| `state.txt` | guest threads (status, wait object, pc/lr/backtrace; last 16 HLE calls each in debug mode), held mutexes with waiters, GPU queue (submitted/completed, command executing), last 30 frames |
| `audio.txt` | audio device and buffering, open and released ports (outputs/s, gaps, underruns, silent grains, host queue), NGS systems and decoder streams (see Audio below) |
| `log.txt` | the session log up to the capture |

To read a shader of a capture: the `.usse.txt` lists the game's USSE instructions; the `.spv` is what the draw ran (`spirv-dis`, from SPIRV-Tools, turns it into text, `spirv-val` checks it); the `.gxp` is the program itself.
An instruction of a `.usse.txt` reads `12: VMAD 18A0...  if !p0 a=1 d=3`: its index, the opcode, the 64-bit word, `-> N` = the target of a branch, its predicate, and the fields that
are not zero by the letter they have in the patterns of `UsseDecoder.cs`. `origin:` is `translated, SPIR-V written
directly`, `from the shader pack` or `FAILED`.

If no frame is presented within 15 s after the request (a hang), the GPU part is skipped and `info.txt` says
`NOTE: no frame was presented within 15 s (hang?)`; `state.txt`, `frames.txt` and the log are still written, which is
exactly what a hang needs.

### Reading draws.txt

```
[scene] begin present=N rt=0x65C78000 960x544 msaa=1 downscale=True ds=0x... load=... bgDepth=...
[draw] id=12 f=N rt=0x65C78000:0x0... ds=0x.../960x544 vs=<hash> fs=<hash> prim=... n=<indices>x<instances>
       blend=<mask>:<func>/<src>/<dst> fragEn cull twoSided depth=<func>/<write> bias st vp=(...) clip=...
       t0=0x<addr>:<fmt>:<w>x<h>:T<type>:S<stride>:G<gamma>:F<mag><min><mip>:B<lodbias>:L<lodmin>:M<mips>:A<u><v>:W0=...
       a[r<reg> s<stream>+<off> f<fmt>x<n>] st[<stride>/<indexsource>] v0@..=<raw vertex bytes> v1=...
       vu/fu (uniform sizes) fub<n>=<buffer>+<bytes> vuf=<first vertex uniforms> fuh=<first fragment uniforms as half>
       msaa=<off|ss2x|4x>  (how the scene is actually rendered: native MSAA samples, 2x supersampling, off)
```

To find the draw that produced a glitch: look at `screenshot.png`, find the target in `targets/` that shows it first
(the HDR scene, a quarter-res buffer, the post atlas...), then the draws whose `rt=` is that address; their `fs=` hash
names the files in `shaders/`, their `tN=` the textures in `textures/`. `targets.txt` has, per target, its guest format, host format and memory path (`load .. store ..`: a store
that is not the inverse of the load changes the bytes of a surface no draw wrote) and numeric per-channel
min/max/mean and NaN/Inf counts, so NaN-propagation or a saturated channel shows up without looking at the PNGs.
A target whose memory the CPU rewrote after the GPU rendered it adds `(memory written by the CPU after the GPU:
reloaded Nx, kept Mx)`: reloaded = a later scene started from what the CPU wrote (video frames, loading screens,
software-drawn UI); kept = the CPU wrote only part of it over pixels that exist only on the GPU, so they were kept.

**Draw id.** `id=` is the renderer's `_drawSerial`: the 1-based number of the guest draw command within the frame
(every `sceGxmDraw*` counts, also draws the renderer skips, e.g. outside a scene or with clip-all), reset at each
present. `(present, id)` names a draw within a session; the same number is in the push constants (`DrawId`, used by
`VITASHARP_DEBUG_TEX0=id`), in `drawring/` and in draws.txt. `f=` is the present counter while the draw was issued, so
the draws with `f=N` are shown by present #N+1 (`replay/frame_<N+1>.png`).

### Draw ring (debug mode): the draw list of the glitch frame

draws.txt is the frame *after* the request; a transient glitch is gone by then. While debug mode is on the renderer
also keeps a compact record of every draw and scene of the last 128 presented frames, and a capture writes it to
`drawring/`, aligned with `replay/`:

- `drawring/frame_<present>.txt`: the draws issued between presents #present-1 and #present, i.e. the draw list of
  `replay/frame_<present>.png` (same 6-digit names). The ring ends at the present the capture was armed at, and
  draws.txt continues with the next frame, so the draw lists are contiguous. The last ring frame has no replay image
  (it was still on the GPU when the capture was armed; replay/ ends one present earlier).
- Lines use the draws.txt format (`[scene] begin ...`, `[draw] id= f= rt= ds= vs= fs= prim= n= blend= ... tN= ... msaa=`)
  without the vertex data and uniforms (`a[]`, `st[]`, `v0/v1`, `vu/fu`, `fub`, `vuf/fuh`, `fu0`), which are not
  recorded. Added fields: `vh=`/`fh=` hint keys (the `shaders/<hash>_<hint>` names; those files exist only for programs of
  the traced frame), `scene=` (index in the file), `rtsize=`, failed shaders as `FAILED=vs|fs`; on textures `:Z<swizzle>`
  and `:K<source>`; vertex textures as `vtN=`; scenes add `fmt= rtsize= st= dsfmt= store= bgStencil= gamma= path=
  scale=` (the internal resolution of the scene's attachments).
  Numbers are culture-invariant (draws.txt still uses the current culture for floats).
- Texture sources (`K`): `mem` guest memory, `rt@A` colour target A used directly, `region@A` a region of A copied
  out, `reinterp@A` A read with another format, `rtmip@A` A with generated mips, `depth@A` a depth/stencil target,
  `memcube` a 2D texture read as a cube, `memover@A` guest memory the CPU wrote over A after the GPU did, `none` nothing bound; `+scenestart` = the target being rendered, read through
  its scene-start copy, `+lodmin` = LOD min over a rendered surface, `+FAILED` = the dummy texture was bound. Above
  or below native, `*2x` = the source target renders at 2x and is read at 2x, `*2x>1x` = it is read through its
  guest-size copy (the internal resolution is lost there). The draw trace (draws.txt of F8/F10 and
  `replay-gpu --trace-draws=N`) has the same source after each draw as `[tex] id=<draw> tN=<addr>:<fmt>:<w>x<h>
  src=<source>`, and `scale=` on its `[scene] begin` lines. The F8 report's "Where" says the session's internal
  resolution (context.txt `gpu: internal resolution ...` at the start and the stop).
- context.txt `theme:` (Firmware/SystemTheme.cs): the home screen's applied theme (`/CONFIG/THEME/current_theme`):
  `the default`, `built-in, folder vs0:...`, or `installed <id>, folder ux0:theme/<id>` with whether
  its `theme.xml` and its licence (`ux0:license/theme/<id>/`) are where the shell opens them. Guest paths
  only, never the host's.
- `index.txt`, one line per frame:

```
p4297 f4297 draws=313/313 scenes=6 tex=1196 drop=0 new=fs:27B02A0B5D7F2A74,fs:3D4F971D6249FBD8,vs:0B2ED936DD0AC492 rts=0x66332000,0x65C78000,0x663D6000,0x654D0000,0x66272000,0x65000000 fb=0x65000000 replay=mean=0.369 hits=-
p4300 f4300 draws=303/303 scenes=6 tex=1190 drop=0 new=- rts=0x66332000,0x65C78000,0x663D6000,0x654D0000,0x66272000,0x64E00000 fb=0x64E00000 replay=mean=0.551 hits=S
p4301 f4301 draws=297/297 scenes=6 tex=1189 drop=0 new=- rts=0x66332000,0x65C78000,0x663D6000,0x654D0000,0x66272000,0x65000000 fb=0x65000000 replay=mean=0.551 hits=S  <== trigger
```

  (Killzone kz_skin gameplay with `VITASHARP_DEBUG_INJECT=green@4300:2`: the injection only paints the replay copies,
  so the draw lists of p4300/p4301 are normal.) `draws` = recorded/issued (issued counts every guest draw), `tex` =
  texture bindings, `drop` = over the per-frame caps (`<d>d/<t>t/<s>s`), `new` = programs not drawn in the previous
  frame, `rts` = colour targets of the frame's scenes, `fb` = the presented framebuffer, `replay` = the replay ring's
  mean brightness and hits (M/S/B/K) for the same present, `<== trigger` = the trigger present. `TRANSIENT` = the
  frame's programs, targets or texture sources differ from both neighbours, the neighbours match each other, and it
  also differs from the frames two away. The presented framebuffers are left out of the target comparison (Killzone
  swaps 0x65000000/0x64E00000 in an irregular order), so a game's double/triple buffering never counts as a change.
- `diff.txt`, each frame against the previous one (also at the top of every frame file):

```
p4297 f4297 vs p4296
  draws 313 (+7), scenes 6 (=), textures 240 (+3 -6), framebuffer 0x65000000 (was 0x64E00000)
  fs added: 27B02A0B5D7F2A74(1 draws), 3D4F971D6249FBD8(1 draws)
  vs added: 0B2ED936DD0AC492(2 draws)
  draw count by program: fs DF006A8AA781EE03/vs 584C9EF4A276D56C +6, fs DF006A8AA781EE03/vs 35B5D7F7A4DE9B62 +3, ...
p4298 f4298 vs p4297  (same programs, targets and texture sources)
  draws 313 (=), scenes 6 (=), textures 240 (+4 -4), framebuffer 0x64E00000 (was 0x65000000)
```

  `textures` = distinct (address, format) pairs sampled, with how many appeared/disappeared. When there are
  structural changes, more lines follow: `fs/vs removed: ...`, `targets added/removed: 0x<addr>:<fmt> WxH` and
  `textures switched source (n): 0x<addr>:<fmt> rt@0x66272000 -> mem (first draw id=204); ...` (the same texture
  resolved differently than in the previous frame, e.g. a render target before and guest memory now).

A draw line in a frame file, with a texture read from a region of the target being rendered:

```
[draw] id=2 f=4300 rt=0x66332000:00000000 ds=0x65480000/384x192 vs=445BFFFF6687EEB9 fs=BC785352377B2E9A prim=3 n=4x1 blend=none fragEn=True cull=0 twoSided=False depth=7/False bias=0/0 st=7/7 vp=True(192,160,192,-32,0.5,0.5) clip=2[0,128-383,191] t0=0x66362000:0C000000:384x64:T3:S15876:G1:F000:B31:L0:M1:A22:W0=0BE00090:Z0:Kregion@0x66332000+scenestart vh=29CF703CEE176868 fh=A5EE9DF6C1F7979F scene=0 rtsize=384x192 msaa=4x
```

Recording (GPU worker, per draw that reaches shader lookup, the same draws the trace lists): a ~190-byte struct
(ids, GXP hashes and hint keys, colour/depth target, MSAA path, primitive and counts, the whole `DrawState`, blend)
written into a preallocated pool, plus a 24-byte record per bound texture (the raw 16-byte `SceGxmTexture` words,
the source kind and target, unit); a small record per scene. No strings, no allocation. Pools: 65536 draws, 262144
texture bindings, 8192 scenes shared by the 128 frames (~19 MB of managed memory, allocated at the first present with
debug mode on, dropped at the first present with it off): 512 draws per frame on average, Killzone gameplay needs
300-420. Per frame at most 4096 draws, 16384 textures, 512 scenes and 16 textures per draw are kept, the rest is
counted as dropped; frames whose records were overwritten by later ones are left out of the capture (logged as
`overwritten`). The log says `[dbg] ... draw ring on: ...` and, per capture, `[diag] draw ring: N frames (presents
#a-#b)` and `[diag] draw ring written: ...`; info.txt has a `Draw ring:` line, the report a `PERF drawring` line.

## Rolling frame summaries (always on)

A ring of the last 120 presents (a few field writes per frame) goes into every capture as `frames.txt`, into hang and
device-lost reports:

```
p4301 f4301 33.4ms draws=812 scenes=9 newSh=0 newPipe=2 newRT=0 newTex=1 hitch=fence(3.1) fb=0x60000000 960x544
```

`intervalMs` = host time since the previous present; `newSh/newPipe/newRT/newTex` = shaders, pipelines, render targets,
textures first used in that frame; `hitch` = the biggest stall cause of the frame from the FrameLedger (shTrans,
shPack, pipeline, texUpload, fence, writeback, guestGpuWait, fileIo, shWait) with its milliseconds.

**GPU worker split (every build, Gpu/GpuWorkerMeter.cs).** The worker's host time per kind of command (draw, beginScene, endScene,
present, callback, other, and idleWork = the backend's work while the queue is empty), each without the fence waits, display holds
and GPU dump writer waits inside it, and the worker thread's own CPU, read once per present (Linux/Android/macOS: the thread CPU
clock; Windows: its cycles, turned into time with the ratio of its thread times to its cycles once it has 0.5 s of CPU). Cost: two
timestamps and one interlocked add per command (about 40 ns: 0.08 ms for 2000 draws), no allocation (GpuWorkerMeterTests);
`VITASHARP_GPU_WORKER_SPLIT=0` turns it off (no clock read). It appears in:
- the `PERF window` line and `libretro: speed` line: `GPU worker in commands X ms/frame (draw a, beginScene b, endScene c, present d,
  callback e, other f, idleWork g), its CPU Y ms/frame` (the speed line adds `outside commands Z ms` = worked minus the commands);
- the `[hitch]` line: `gpuWorker` (its commands without the GPU-thread causes inside them: shTrans, shaderc, shPack, pipeline, texUpload,
  writeback, shWait), `dumpWait` (the GPU dump writer, a capture recording the GPU), `displayHold`, and at the end
  `unattributed N ms` = the interval minus the worker's timeline (idle, display holds, fence and dump writer waits, commands): worker
  time nothing counts (between commands, or a command still running when the frame was presented);
- the capture's timeline.tsv columns `workerMs` and `workerCpuMs` (docs/notes/session-capture.md).
Read: a slow window whose worker time is CPU in one kind of command is that command's work; wall time with little CPU is a blocking
call (driver, a wait inside a callback) or the thread preempted by a busy machine (see `machine cpu` in the same line).

The `[hitch]` log line (a present more than `VITASHARP_HITCH_MS` after the previous one, `Util/FrameLedger.cs`) names
apart the time that is not the game's, after `; not the game's:`:

```
[hitch] present 6539: 290 ms since the previous one; guestGpuWait 22 ms; not the game's: frontendAway 256 ms
[hitch] present 10828: 340 ms since the previous one; not the game's: dumpWait 310 ms
[hitch] present 11034: 120 ms since the previous one; no measured cause (...); not the game's: gcPaused 175 ms (104 collections while the emulation was paused, outside the interval)
```

`frontendAway` = the libretro frontend did not ask for a frame for longer than a vblank period (its menu, a dragged
window), until the core pauses itself 250 ms later (`Libretro/FramePace.cs`); `dumpWait` = the GPU worker waited for
the GPU dump's writer (a capture recording, `Gpu/GpuDumpRecorder.cs`; compressors that fall behind do not stop it:
the writer compresses those chunks itself at the same quality, so the dump keeps its size; the "[gpudump] saved" line
and the capture report count who compressed the chunks and split the wait between the writer's compression and the
disk); `gcPaused` = GC done while the
emulation was paused (a capture being saved, the frontend away), kept out of the game's `gc`. The three are FrameLedger
categories too, so the PROFILE lines and the per-frame ledger show them by name.

After the causes the line says what the emulated card, the GPU and the game's threads did in the interval, e.g.
`; card: 16 device reads, 1.05 MB, 158 ms of device time; GPU worker busy 12 ms, GPU 9 ms (work finished in the interval);
threads: main (presents) waited 160 ms (longest 158 ms in sceKernelWaitSema), loader waited 2 ms and 157 ms for the card;
14 threads waited all of it`. A long interval that is mostly `for the card` is the game's own loading at the Vita memory
card's speed, not a host cost. `GPU worker busy` is the interval less the worker's waits for commands, the open one
included. The periodic summary has the storage totals (`storage: ...`) too.

## Hang / stall watchdog (always on)

Checked once per second. When no frame was presented for 5 s (after the first frame), no frame at all 20 s after the
boot, or the GPU worker did not complete a command for 5 s while commands are pending, it logs a warning

```
[watchdog] STALL: no frame presented for 5 s (frame 1275)
good run: ...
hang cause: probable impasse: each thread waits with no timeout for an object the next one signalled last, and that one waits too: 'main' 0x40010003 waits eventflag End Frame Event, last signalled by 'End Frame' 0x40010011 (no timeout); 'End Frame' 0x40010011 waits eventflag Frame Start, last signalled by 'main' 0x40010003 (no timeout) (back to 'main' 0x40010003)
  host: the GPU worker is executing nothing, 0 commands pending (submitted 912345, completed 912345)
guest frame 1275; GPU queue: submitted 912345, completed 912300, executing DrawCommand
renderer: present #1275, GPU frames ..., in scene True, rt 0x..., draws this frame 431, device lost False, ...
  frame slot 0: recording True, submitted True (seq ...), retired False, writebacks 2, signals 1
thread 'main' uid=0x... Waiting wait=[sema ...] pc=... lr=... bt:...
    hle f1275 sceGxmNotificationWait(0x81A5C84C, ...) lr=0x... (not returned)
mutex 'X' held by 'Y' (Waiting) count 1, 2 waiting
wait 'main' 0x400100F5 -> end of 'pthread' 0x4001022F (Running in sceKernelLoadStartModule)
wait 'a' 0x... -> mutex 'm2' held by 'b' 0x... (Waiting) -> mutex 'm1' held by 'a' 0x... (Waiting) (DEADLOCK: cycle)
wait 'pthread' 0x4001032F -> sema '' 0x40010325 count 0, last signalled by 'pthread' 0x4001033D
history of semaphore  0x40010325: last ops: -2210 ms [cycle 81234567] signal by 0x4001033D found no waiter (count 1), -2203 ms [cycle 2210456] 0x4001032F took units at once (count 0), -0 ms [cycle 2290001] 0x4001032F timed out x4012
history of eventflag Frame Start 0x40010041: last ops: -40 ms [cycle 9012345] 0x40010003 waits 0x3 AND (pattern 0x0), -33 ms [cycle 7712000] set 0x2 by 0x40010011 (0x0 -> 0x2, woke 0)
last frames: ...
```

and repeats it at 30 s and 120 s of the same stall. A hang that still presents frames (a logo or loading screen that
never ends while the display keeps flipping) gets the same dump headed `[watchdog] STALL: frames presented but the game
does not advance: 'main' 0x.. has been in a busy loop for 5 s (N HLE calls with no wait, pc=0x.., calling sceA(0x..)
lr=0x.. and sceB(0x..) lr=0x..) (frame F)`: a thread in a busy loop (below) for 5 s, again at 30 s and 120 s of the
same loop (`Kernel/FramesWithoutProgress.cs`; a wait starts it over). The `hang cause:` line (`Kernel/HangCause.cs`) is the verdict, per
process (the shell's other processes on indented lines, named), the first that holds of:
- `DEADLOCK: each thread holds what the next one waits for: 'a' .. waits mutex 'm2' held by 'b' ..; 'b' .. waits mutex
  'm1' held by 'a' .. (back to 'a' ..)`: a cycle of owned objects (mutex owners, thread-end waits);
- `probable impasse: ...`: threads that wait with no timeout for objects without an owner (event flag, semaphore, cond,
  message pipe) whose last signaller is the next thread of a cycle, itself waiting with no timeout: no thread of the
  cycle will signal again (the last signaller stands in for "the thread that would signal it");
- `every guest thread waits with no timeout (N): none runs until a host event (vblank, an I/O or audio completion, a
  callback) or another process signals one` (or `every guest thread waits (N, M with a timeout: ...)`), then one line
  per waited object: its state and last signaller (or owner), and its waiters with their timeouts (`(it signalled it
  last itself)` marks a waiter that set the flag it waits on); `every guest thread waits or sleeps (N, M waits with a
  timeout, K in a delay: ...)` when some sleep in sceKernelDelayThread (a deadline armed: `'x' .. sleeps N us`), so a
  real hang (no deadline anywhere) reads apart from threads that wait for a long timer;
- `no guest wait holds it: K of N threads run: 'x' .. (Running in sceFoo)`, `(Running in guest code pc=0x...)`,
  `, blocked in the host`: the hang is not a guest wait (a loop in guest code, an HLE call or host call that does not
  return). A thread that runs guest code with no HLE call for more than 1 s (`HangCause.LoopWithoutCallMs`) is a loop
  with no kernel call: the line becomes `K of N threads run, L in a loop of guest code with no kernel call for over
  1000 ms:` and that thread's entry adds `, no HLE call for <gap>` (host ms, pacing sleep, guest cycles, host late).
  A thread that made over 1 M HLE calls (`HangCause.BusyLoopCalls`) with no wait and no core release since it last
  blocked is a busy loop (polling a word under a lock: lock, read, unlock, again): the line adds `, L in a busy loop
  (...)` and the entry `, busy loop: N HLE calls with no wait, pc=0x.., calling sceA(0x<arg0>) lr=0x.. and
  sceB(0x<arg0>) lr=0x.., word at 0x<arg0>: 0x..` (the loop's two calls and the first word of what they take).
  Below it, one line per thread that waits with no timeout for an object no thread ever signalled (`'loader' .. waits
  with no timeout for eventflag f ..., never signalled by a thread [last op: ...]`): a wait nothing in the process
  ends, while other threads keep running (a loading screen that never ends);
then `host: the GPU worker is executing <command>, N commands pending` when the GPU queue is not idle. When the worker
waits inside a command, ` waiting N ms for <what>` follows the command: `sync object 0x.. to leave the display
(sceGxmBeginScene's fragment sync object: displays released R, the scene needs T)` (the GPU holds a scene until the
display flips away from its buffer) or `the guest to end the open scene of a held draw (scene gate)`; `; K of its sync
waits ran out of time (last: ...)` counts the waits that hit their limit (250 ms); `; M threads wait for the GPU's
progress (up to command S)` counts the threads blocked until the GPU finishes a command (`sceGxmFinish`, a flip). The thread
lists of the F8 capture (`threads_start.txt`, `threads_stop.txt`), the Android session's `[session] STALL` (which
also carries the thread list) and context.txt (`hang:` lines; report.txt section "Hang cause", with the last stall's
verdict from the log) have the same lines. `executing` is the GPU command the worker is inside, from its callback and a held draw's scene gate on (stuck in the
backend when it stays the same), `(not returned)` marks the HLE call a thread is blocked in (debug mode only; the last 6 calls per thread here, 16 in
a capture's state.txt). The `wait` lines are the wait graph (`Kernel/WaitGraph.cs`): each waiting thread, the object
it waits on and the thread that holds it (mutex owner) or that it waits for (thread end), followed to the end of the
chain; a chain back to a thread already in it is a deadlock. Semaphores and event flags name their last signaller.
After the `wait` lines, one `history of <kind> <name> <uid>: last ops: ...` line per object a thread waits on
(semaphore, event flag, mutex and lightweight mutex, cond and lightweight cond, message pipe, rwlock, simple event,
timer) lists its last 6 operations (`Kernel/SyncHistory.cs`: a ring of 40-byte entries kept in the object, written
under the lock the operation already holds, no allocation, ~3 ns per operation), oldest first, each with its host
time before the dump in ms (the host tick count, in ~16 ms steps on Windows; a pause of the emulation counts), the
calling thread's guest cycles (`[cycle N]`) and the thread:
- semaphore: `signal by T found no waiter (count N)` (the unit stayed in the count) or `found K waiting`, `T took units
  at once`, `T woken with its units`, `T timed out`;
- event flag: `set 0xB by T (0xP -> 0xQ, woke K)` (Q: what the woken waiters' clear modes left), `clear to &0xM by T`,
  `T waits 0xB AND|OR[|CLEAR|CLEARPAT] (pattern 0xP)`, `T took 0xB ... at once`, `T woken for 0xB ... (got 0xP)`,
  `T polled 0xB ..., not set`, `T timed out waiting 0xB ...`;
- mutex: `T locked at once (count N)`, `T waits (held by O)`, `T try-lock refused (held by O)`, `T timed out`,
  `unlock by T handed to W (K waiting)` or `(free, no waiter)`, `T got it after waiting`; a lightweight mutex's
  uncontended lock and unlock run in guest code and never reach the kernel, so only its contended operations are there;
- cond: `signal by T found no waiter` (the classic lost wake-up: the signal is gone and the thread that waits after it
  sleeps), `signal by T woke W`, `signal all by T woke K`, `signal to W by T: woke it|not waiting`, `T waits (mutex M
  unlocked, K ahead)`, `T woken by a signal`, `T timed out`;
- message pipe: `T sent|received N bytes at once (buffer B)`, `T waits to send|receive N bytes`, `... after waiting`,
  `T try-send|try-receive N bytes refused`, `T timed out`;
- rwlock: `T locked for reading|writing at once (count N)`, `T waits to lock for writing (K readers hold it)` or `(held
  for writing by O)`, `T try-lock for ... refused`, `read|write unlock by T (count N, handed to K waiting)` or
  `handed to nobody`, `T got it for ... after waiting`, `T timed out`;
- simple event and timer: `set|pulse 0xB by T (0xP -> 0xQ, woke K)`, `clear to &0xM by T`, `T waits 0xB (pattern
  0xP)`, `T took 0xB at once`, `T woken for 0xB (got 0xG)`, `T polled 0xB, not set`, `T timed out`; a timer also has
  `set event every N us by T (repeat|once[, pulse])`, `start|stop by T` and `timer fired xN on T (0xP -> 0xQ, woke K)`
  (T: the thread that found the event due, often `host`, the timer dispatcher);
- any of them: `cancel by T (now 0xV, released K)`.
The `hang cause:` line cites the last operation of each object it names, in brackets: every hop of a `DEADLOCK` or
`probable impasse` cycle (`... waits mutex 'm2' held by 'b' .. [last op: -3 ms [cycle N] 0x.. waits (held by
0x..)]`), and, when the threads wait with a timeout (a deadline armed), the first timed wait's object
(`every guest thread waits (1, 1 with a timeout: ...); eventflag F [last op: ... set 0x1 by 0x.. (0x0 -> 0x1, woke 0)]`:
the bit that was set is not the one waited for); each waited-object line under it ends with the same bracket.
Repeated refusals of the same thread fold into one entry (`timed out xN`, `polled ... xN`, `try-lock refused ... xN`).
The dump takes the object's lock for at most 50 ms; when a host thread holds it longer, the ring is read as it is and
the line ends with `(read without the lock)`, so the dump never hangs with the emulator. The history is not part of
save states (it starts empty after a load). A wake-up lost for good reads from it: a signal that found no waiter, the
unit taken at once a round later, then only timeouts (Dead Space's mixer). The
same lines are in the F8 capture's thread state and in the end-of-run report. The `PERF lag clock` line names each
thread with its UID (`by: pthread 0x400102F9 12.3 ms (40 cut)`): a port's threads all share one name.

### Host costs of a guest thread (always on)

A thread line's `longest-hle-gap=` (its longest stretch of guest code between two HLE calls) also says what the host
spent there that is not guest work (`Util/HostCosts.cs`): `host JIT X ms` (the .NET JIT compiling emulator methods
the guest reached for the first time, on that thread; JIT builds only: `dotnet build`/`run` on the desktop, NativeAOT
and Android read 0) and `runtime pauses X ms` (stop-the-world collections). The PERF cycles lines name each thread with
its uid (`PERF cycles pthread 0x40010301: ...`, threads often share a name) and end with `host JIT on the thread X ms in
the span` when there was some; `PERF host: N page faults since the last report (X/s, whole process)` comes with the
PERF cpu lines (Windows: all faults; Linux and Android: minor + major from /proc/self/stat; macOS: not reported).
`PERF timer: requested 1 ms (timeBeginPeriod), ignore-timer-resolution opt-out on, system resolution X ms (range
...), Sleep(1) p50 Y ms` (start of the run, end of the run, debug-mode periodic lines, F8 `context.txt`;
`Util/HostTimerResolution.cs`): the host timer the run's millisecond waits get. Windows 11 drops a process's 1 ms
request once its window is minimized or hidden (Sleep(1) 2.0 -> 15.6 ms ~20 s later on the reference PC) unless the
process opts out (`SetProcessInformation(ProcessPowerThrottling, IGNORE_TIMER_RESOLUTION)`, which the emulator does;
`VITASHARP_TIMER_OPTOUT=0` leaves it off for an A/B). `Sleep(1) p50` is measured when the line is written: ~2 ms =
the 1 ms timer holds, ~15.6 ms = Windows dropped it. Off Windows the line only has the Sleep(1) figure.
Dead Space's mixer worker spent 12-14 ms of its first job in the JIT (17 methods of the VFP vector-mode interpreter).

`VITASHARP_GAP_TRACE=<uid>[-<last uid>]` (hex) adds a `GAPTRACE` line for every stretch of guest code longer than
300 us and every non-wait HLE call longer than 1.5 ms of those threads, with host and guest time, guest cycles
(interpreted ones apart), pacing, the thread's own host CPU time (us; Windows: K cycles), host time in native code,
runtime pauses and collections, the lag clock's share, the JIT time, the process page faults and the native exits that
found no code. A range covers threads whose uid changes between runs (the 3rd to 5th `pthread`).

Each line also splits the stretch's cycles into `interpreted=` and `compiled=` and counts the blocks translated ahead
that the thread was the first to run: `blocks-from-code-cache=` (recorded by an earlier session) and `other-ahead=`
(the analysis or the frontier); the thread's first job with interpreted cycles and no blocks from the code cache ran
code the cache did not have (`interpreted-why=` says why). The F8 thread descriptions carry the same totals.
The same lines also give the cycles run in VFP short-vector mode (`vector-interpreted=`, `vector-compiled=`) and the
host time the thread was ready without an emulated core (`ready-no-core=X us (cores-taken=Y us)`: Y with every one of
the three application cores held, the rest from a core being handed to the thread to the host running it). The PERF
cycles lines carry each thread's priority and affinity mask, its VFP short-vector blocks per frame (interpreted and
compiled) and `ready without an emulated core since start`; a thread line of the F8 report adds `prio=`, `affinity=`,
`core=held` or `core=in-line` (the thread runs on an emulated core, or is ready and in line for one, at the capture),
`cpu=N` (the emulated core it holds) or `last-cpu=N` (the core it last ran on; threadmgr places it there again on a tie),
`line=N` (in line: its place in the ready queue, 1 = the next to get a core; priority first, then arrival; a thread whose
priority changes goes to the tail of its new priority),
`preempted=N` (times a higher-priority thread took its core while it ran; threadmgr has no time slice among equal
priorities, so a thread only loses its core by waiting, exiting or this),
`core-waits=N (X ms, Y ms of them with every core taken, longest Z ms behind [...])`, the list being the threads on
the cores of the waiter's mask during its longest wait (seen as it got in line and at each 100 ms poll), each as
`'name' 0xUID prio N cpu=C in <HLE call|guest code>` plus `(blocked in the host)`, `(pacing)` and
`(preemption asked, not taken)` when they apply, and,
in `longest-hle-gap=`, the interpreted cycles of the gap (of them in VFP short-vector mode).

Where all of a thread's time went, also the stretches under the 300 us of a GAPTRACE line (`GuestThread.TimeSplit.cs`,
always on, no allocation): a thread line of the F8 report and of the end-of-run dump has `time-split=[code n h/g/l, calls
n h/g/l, waits n h/g/l (n host/guest/lag ms), core releases n]`: the guest code between two HLE calls, the HLE calls
that do not wait in the scheduler and the ones that do (by their declared cost), each with how many there were, their
host time, the guest time the clock moved over them and what the lag clock left out meanwhile (process-wide), and how
many times the thread gave its core away. Every GAPTRACE line ends with `since-last-line=[...]`, the same split since
the thread's previous GAPTRACE line: summed over a window it covers every stretch, the short ones too (Dead Space's
first mixer round on the phone: ~11.5 ms of guest time, most of it in stretches no GAPTRACE line showed).

## Process ends (always on)

Every process end is one log line and one context.txt line (`process-end:`; report.txt section "Process ends",
`Kernel/ProcessEndLedger.cs`, the last 32 ends): the process, how it ended (`exited (0x..)` with its status, or the
call that ended it: `ended itself (sceAppMgrDestroyAppByName)`, `ended by <process> (sceAppMgrDestroyAppByName)`, the
shell's destroy, `ksceAppMgrKillProcess`; a kill says `killed (no status)`) and who asked: `asked by thread '<name>'
0x<uid> of <process>, called from <module>+0x<offset>` (the return address of the call, found in the thread's process
or in the kernel process; `the host (no guest thread)` when the host ended it). A title that closes as soon as it
opens is read here: which module ended it and with what code (the compat-layer bubble: `PSPEMUCFW ... ended by shell
... (sceAppMgrDestroyAppByName)`, asked from `CompatVsh+0x..` inside the shell).

The same section ends with "Application requests" (context.txt `app-request:`, `Kernel/AppLaunchLedger.cs`): per
application asked for by name or URI, how many times and by whom last, how many processes started, how many requests went
to the process already running, how many processes a newer one replaced (and which), and how the last one ended. A service
the shell asks for again and again shows here. The log line of each request has its number.

## Waiting for input / loading / busy (`[input-wait]`)

`Input/InputWaitMonitor.cs` (detector: `Input/InputWaitDetector.cs`) tells from the run itself whether the game in
front waits for the player, loads, or is busy, so a still screen is not guessed at. It runs in debug mode, while a
"Gravar tudo" (F8) capture records (pre-roll included), or with `VITASHARP_INPUT_WAIT=1`; off, each hook is one static
read. Desktop and Android alike (the renderer feeds it the debug copy of every presented frame).

Over a window of `VITASHARP_INPUT_WAIT_FRAMES` presented frames (default 60):

- **still picture**: identical frames, a loop over at most 8 pictures (blinking "Press X"), or at most 6% of a 32x18
  luminance grid changing against the first picture of the run (a pulse, a small spinner, a scan line);
- **partly animated picture**: the picture keeps changing, but at most 25% of the grid differs from the first picture
  of the run, and that holds for 10 windows (600 presented frames, 10-20 s): an animation in place (Killzone:
  Mercenary's SECURITY SCAN, a looped video waiting for a thumb held on the panel; God of War II's main menu over its
  waving banner; standing still in gameplay); with input read and nothing loading it is WAITING FOR INPUT (the line
  ends screen partly animated since frame F (at most N% of it moved)), without input reads it stays ACTIVE. Videos,
  cutscenes and gameplay that change a part of the screen at a time drift past 25% sooner (measured at most 431
  frames: Killzone's star map video; God of War II combat 200) and stay ACTIVE;
- **loading**: file reads of at least 256 KB/s (streamed music, ~40 KB/s, stays below), 2 file opens/s, any module
  load, any shader compiled, or 200 code blocks/s compiled by the JIT; opening again one of the last 8 files opened is
  not counted (a looped video reopens its file on every jump back), and the LOADING line ends with the last file opened;
- **input reads**: sceCtrl Peek/Read calls (any port) and sceTouchPeek/Read per panel (front, rear), at least 10/s.

| State | Rule | Line |
|---|---|---|
| WAITING FOR INPUT | still, no loading, input read | `[input-wait] WAITING FOR INPUT: <title> — reads front touch N/s, ctrl buttons N/s, rear touch N/s; screen static since frame F` |
| LOADING | still, loading | `[input-wait] LOADING: <title> — file reads N KB/s, N opens/s, N modules loaded, N shaders compiled, N code blocks/s; reads ...; screen static since frame F` |
| BUSY | still, nothing loaded, no input read | `[input-wait] BUSY: <title> — no input read, no file I/O or compilation (the CPU/GPU works or the game hangs); screen static since frame F` |
| ACTIVE | the picture changes (more than 25% of the screen, or a partly animated one with no input read) | `[input-wait] ACTIVE: <title> — the picture changes (frame F, N% of the screen against frame G); reads ...` (N: how much of the screen changed, to tell a waiting screen with a large animation from gameplay in an F8 capture) |

A change is logged once it holds for a quarter of the window. To calibrate the thresholds on real screens,
`VITASHARP_INPUT_WAIT_TRACE=<file>` appends every frame the detector is fed to a binary file (present, guest frame,
guest µs, picture hash, the 8 counters and the 32x18 grid: 672 bytes per frame, no pixels; `Input/InputWaitTrace.cs`),
which `InputWaitTrace.Read` + `InputWaitDetector.FeedGrid` replay offline. The F8 capture writes the state at its start and stop
in `context.txt` (`screen:`) and `report.txt` has a "Screen state" section (the state at the stop, whether the keyboard a game
opens itself is open, with its caret and the length of its text (`game keyboard:`), and the last 8 `[input-wait]` changes of the log), followed by "Screen text (last frame)": the text the OCR reads on the last
recorded frame, each line with its box and centre (`Capture/ScreenText.cs`; the same as
`VitaSharp.Desktop screen-text <capture folder>`). The OCR is Windows.Media.Ocr on Windows and the `tesseract` command
on Linux/macOS (docs/development.md "Test requirements"); without one the section says `(no OCR: ...)`. What to do on
a known screen: `docs/games/screens.json` (docs/notes/screens.md).

## The detailed log ("debug mode")

On while "Gravar tudo" records or keeps its pre-roll (the player's way: no switch in the apps). Developers can keep it
on for a whole run with `--debug-mode` or `VITASHARP_DEBUG_MODE=1` (Android: `config/env.txt`); the log then says
`[dbg] debug mode on` at the start. (`--debug` is unrelated: it sets the log level to Debug, which is far more
verbose.) `--debug-mode-at=FRAME[,FRAME...]` toggles it at those guest frames (tests). Turned on mid-game (a capture
started, `--debug-mode-at`), the first-use lines report every shader, pipeline, target and texture format used from
that frame on, and the per-thread HLE rings start filling then.

All lines carry the log timestamp; `[dbg]` lines also `f<guest frame> p<renderer present>`.

| Line | When |
|---|---|
| `[dbg] ... new vertex shader <hash> hint <key>: N attributes, M streams, translated / from the shader pack / FAILED` | first use of each vertex program + hint variant |
| `[dbg] ... new fragment shader <hash> hint <key>: output fmt 0x.. param <type>x<n> start <reg>, program msaa mode, raw colour bits, framebuffer fetch, writes depth, textures mask, rt 0x.. fmt 0x.. (<vk format>), scene msaa <path>` | first use of each fragment program + variant |
| `[dbg] ... new pipeline vs .. fs .. <topology> colour <vk format> samples <n> blend ... mask ... layout ...` | first use of each pipeline (incl. prewarmed ones) |
| `[dbg] ... new render target 0x.. WxH stride fmt 0x.. -> <vk format> (load <how> store <how>); replaces ...; overlaps ...` | every new colour surface; `load`/`store` = how guest memory enters and leaves the image (load `Raw`, `LogicalOrder`, `FourBitWidened`, `TenBitFloat` or `Cleared`; store `None` = the bytes as they are, a conversion name, or `none` = not written back; the same words are in the F8 `targets.txt`); `replaces` = same address with another size/format (reinterpretation), `overlaps` = other targets sharing memory (aliasing) |
| `[gpu] render target 0x.. WxH fmt 0x..: the CPU wrote all/part of its memory after the GPU did; the next scene loads the memory / its pixels are only on the GPU, kept` | once per surface and outcome (normal log): the CPU stored into a colour surface between two of its scenes; counts in the F8 `targets.txt` |
| `[dbg] ... new scene setup: rt ... gxm msaa <mode> downscale <b> -> <native Nx / supersampled 2x / off>, depth ..., gamma` | first time each target/MSAA/depth combination is rendered |
| `[dbg] ... new texture format 0x.. (<base>, swizzle bits 0x..) type 0x.. first seen at 0x.. WxH mips gamma` | first texture of each format+swizzle and type |
| `[dbg] ... texture 0x.. fmt .. lies in N render targets, tried in this order: [...]` | a sampled address inside several colour targets (ResolveTexture uses the first compatible one in that order) |
| `[dbg] ... address 0x.. lies in N depth/stencil targets: [...]; picked 0x.. (most recently used)` | DepthTargetContaining with several candidates |
| `[dbg] f.. HLE-ERR [thread] func(a0, a1, a2, a3) = 0x80xxxxxx lr=0x..` | an HLE function returned an SCE error (0x80000000-0x80FFFFFF; user memory starts at 0x81000000, so pointers are not counted). First 3 per (function, code), then the 10th, 100th, ... with `(#n)` |
| `[dbg] f.. HLE-UNIMPL [thread] lib::func (NID ..) lr=.. (#n)` | unimplemented calls, same rate limit |
| `PERF lag clock: X ms left out for guest threads behind their emulated CPU (Y ms not given back yet), in N steps; C asks cut by the budget (a budget per thread, 100 ms refilled at 1/D of real time); by: thread ms (cut) ...` | end of the run, the periodic summary, an F8 capture's context.txt. Time the guest clock stood still for threads holding a core that fell behind their emulated CPU (Util/GuestClock.Lag.cs). Each thread has its own budget (`VITASHARP_LAG_BUDGET=global` = one for all, `=none` = no budget, A/B; `VITASHARP_LAG_REFILL` = D, default 100); a thread with many cuts is late throughout |
| `PERF scenes per process (ms per scene; ms/frame): pid 0x.. TITLEID: N scenes (S/frame), open by the guest avg A max M, on the worker avg B max W; draws held H ms/frame (T times, X released by the gate timeout, Y by a guest wait); display queue E entries (F/frame), R ms each for the frame to render, at most P pending of L; W waited for an earlier callback (Q ms each); scenes waited for the display D ms/frame (K); GPU waits G ms/frame (C);` | the periodic summary, the end of the run, an F8 capture's context.txt (Gpu/GpuQueue.SceneTimes.cs). Per process sharing the GPU (an application and the shell's keyboard or notifications): how long its scenes stay open (BeginScene to EndScene submitted, and executed on the GPU worker), how long its draws waited for their own scene's end and what let them run, and its threads' waits for the GPU. Many gate-timeout releases = the process's scenes only close through the worker's 250 ms fallback; high GPU waits while another process has a scene open = the scenes stopped interleaving. Display queue entries = the process's own frame pace; a high R while its scenes are short = another process delays its flips; P above L = the queue accepted more frames than the displayQueueMaxPendingCount of sceGxmInitialize; W = entries whose sceGxmDisplayQueueAddEntry waited for the callback of the entry before them to return (a count of 1, as libgxm does: the caller sleeps on the SceGxmDisplayQueueComplete event flag, shown as its wait in the thread list) and Q the time each waited |
| `PERF work clock: on|off; H timed-wait checks held by a thread made ready and not yet run, S held slices (X ms), C ready threads past the 50 ms cap; N scans, U us each` | end of the run, the periodic summary, an F8 capture's context.txt. With `VITASHARP_GUEST_CLOCK=work` (Kernel/WorkClock.cs) a timed wait whose deadline passed ends only once no guest thread made ready before it (signalled, its host block ended, a core handed to it) is still waiting for its host thread, and that wait counts as the thread's lateness for the lag clock. C > 0 means the cap ended waits (a host thread late by 50 ms or more); U is the cost of a check |
| `PERF periodic f..: fps, process cpu ms/frame, allocated KB/frame, GC counts, working set, GPU queue pending, threads` | every 60 s |
| `PERF window (frames A-B, S s): GPU X ms/frame (busy Y% of the time); machine cpu M% of N logical CPUs, this process P%` (then `; GPU worker in commands X ms/frame (draw ...), its CPU Y ms/frame; off its CPU in commands X ms/frame: ready without a core Y, blocked Z, voluntary switches N/frame, involuntary M/frame` when the worker counted anything; the last part comes from the worker's `/proc/self/task/<tid>/schedstat` and `status`, read only when the line is written, Linux and Android only: Windows and macOS say `off its CPU in commands: not available on this system`. Y and the switches are the whole worker thread's, so `blocked` = X - Y (not below 0) is a lower bound) | every 60 s with the PERF periodic line (desktop), the Android periodic summary, an F8 capture's context.txt (the stop section covers the recording). Util/PerfWindow.cs: the GPU time of the window (the PERF gpu line averages the whole run, boot and loads included) and the load of the whole machine, every process (Windows `GetSystemTimes`, Linux `/proc/stat`, macOS `host_statistics`; Android apps cannot read it: `unknown`), so a slow stretch on a machine busy with other programs is told apart from an emulator slowdown. On NVIDIA it ends with the GPU's clocks and performance state (Util/GpuClocks.cs, the driver's NVML) |
| `PERF exceptions: X/s over the last N s, T first-chance in total (Y/frame); by type: ...; by site: Type at Class.Method[ via Class.Method] ~count` | end of the run, the periodic summary (every 60 s), an F8 capture's report ("managed exceptions thrown"). Every managed throw of the process, caught or not (Util/FirstChanceExceptions.cs): a try costs ~nothing while nothing throws, a throw costs microseconds, so an exception used as control flow on a hot path shows here as hundreds or thousands per second. A throw from a library (int.Parse, Convert, the file system) also names the emulator method that called it (`via`), so the site points at our code. Sites past the first 16 throws of a type are sampled 1 in 256 (`~` = estimate). Killzone gameplay on the PC (29/11/2026): 10 in 7,900 frames (thread exits, files not found) |
| `PERF heap blocks: N blocks in C code caches, P translated ahead and not reached, R without their decoded instructions, K compiled; ~X MB of the Y MB managed heap (Z%; instructions I MB)` | with every PERF report (log and F8 report): the translated guest code is the largest part of the managed heap after a precompilation (Devious Dungeon: 60%), and a large heap is what makes each full GC long |
| `[dbg] WARN x<n>: <warning with numbers as #>`, `[dbg] HLE-ERR summary: ...`, `[dbg] HLE-UNIMPL summary: ...` | every 10 minutes and at the end of the session |
| `[frame-metrics] p.. mean white black magenta green blue` | every 300 presents |
| `[clip] presents #A-#B: D draws in S scenes measured (U not measured); primitives in P, into clipping C, out of clipping O, fragments F; draws with 0 fragments Z (fully clipped K: p<present>#<draw id>@0x<surface> ...; R rasterized with no fragment); depthf draws N (clamped M); by scene target: 0x<surface> WxH N scenes M draws: in .., clipping .. -> .., fragments .., 0-fragment draws .. (fully clipped ..), depthf draws .. (clamped ..), ...` | every 60 presents while the detailed log is on (an F8 capture records or keeps its pre-roll, or --debug-mode); the F8 report.txt turns the lines into its "Clipping and fragments by scene" section, which starts with `ALERT: N draws fully clipped ...` when any draw lost every primitive to clipping. VulkanRenderer.ClipStats.cs: every draw in a Vulkan pipeline statistics query of its own (input assembly primitives, clipping invocations, clipping primitives, fragment shader invocations: the counters RenderDoc's pipeline statistics show), read when its frame retired, summed per scene target. **Fully clipped** = primitives went in and none came out of clipping (outside the view volume: left/right/top/bottom, behind the near plane or past the far one: the B15 Zero Time Dilemma case); **rasterized with no fragment** = primitives were rasterized and made no fragment shader invocation (culled by facing, outside the region clip, too small, or every fragment failed the early depth/stencil test; drivers may count helper invocations). The draw ids are the drawring/ ids (`drawring/frame_<present>.txt`). A driver without the `pipelineStatisticsQuery` feature (SwiftShader, some mobile GPUs) logs once `[clip] not measured: the GPU driver has no pipeline statistics queries ...` and the report shows that line. **depthf draws N (clamped M)** (only when a fragment program wrote its own depth, in total and per target) = draws whose fragment program writes the depth (DEPTHF, gl_FragDepth) and how many of them ran with depth clamp instead of the near-plane clip (`VkCore.FragmentDepthClamp`); clamped below N on a device with depthClamp is the Zero Time Dilemma on Mali case (DEPTHF rooms clipped at z < 0). The z/w range of the draws of a vertex program with a fully clipped draw is the `[clip-zw]` line below |
| `[clip-zw] presents #A-#B: N draws measured (vertex programs with a fully clipped draw), measuring draws X ms of GPU per frame: p<present>#<draw id>@0x<surface> vs <program hash> z [min,max] w [min,max] z/w [min,max]; ...` | every 60 presents while the detailed log is on, when a draw was measured; the F8 report.txt lists the lines under "Vertex z/w range of the measured draws", starting with `Capture cost: clip z/w measuring draws X ms/frame on the GPU` (the windows weighted by their presents). VulkanRenderer.ClipZw.cs: after each draw of such a program a second draw (rasterizer discard, the PositionRange variant of its vertex shader) folds the clip-space z, w and z/w of every vertex into a buffer; each fold reads the word first and runs the atomic min/max only when the vertex changes it (the same words, a few atomics per draw instead of six per vertex on one address). **measuring draws X ms** = GPU timestamps after the game's draw and after its measuring draw (the time the capture adds, an upper bound when the GPU overlaps the two); missing on a device without timestamps. The pipeline statistics queries of the `[clip]` line wrap the game's own draws and have no time of their own to measure |
| `[anomaly] p.. f.. <kind>: <details>` / `... cleared (after n frames)` | see below |

Warnings are deduplicated by their text with numbers masked (`#`): the first three of a kind are written, then the
10th, 100th, ... with `(repeated n times)`.

Texture inspection (the test harness's TEXTURE SUSPECT check: noise ~0.33 = random data, seams > 1.8 = broken block
decoding) runs on at most 2 texture uploads per frame.

### Replay ring, per-frame anomaly checks and automatic captures

While the detailed log is on (a capture, or the whole run; switching it off frees it), **every** present blits the presented image,
downscaled to fit 480x272, into a small device-local staging image and copies it into the next slot of a ring of
128 host-visible (cached) staging slots, all with the frame's own command buffer: nothing waits for the GPU. When
the frame retires (non-blocking, `VulkanRenderer.Sync.cs`), its slot is measured on every 4th pixel of every 4th row
(~8K samples, a 120x68 grid of the 960x544 frame) and fed to the anomaly rules. The log says `[dbg] ... replay ring on: 128 frames at up to 480x272
(64 MB host memory)`.

Size: 128 slots = 4.3 s at 30 fps, 2.1 s at 60 fps; 480x272 RGBA8 is 510 KB per slot, 64 MB of system memory in
all (no VRAM besides one 510 KB staging image). Full 960x544 would be 255 MB for the same time span, and half
resolution is plenty to see what a glitch looks like (the PNGs in `targets/` of the traced frame are full size).

Per-frame metrics (same thresholds as the test harness): mean brightness, white (all channels > 235), black (all
< 10), magenta (r,b > 200, g < 80: missing/garbage textures), green (g > 180, r,b < 60) and blue (b > 180, r,g < 60:
garbage render target / effect).

| Kind | Rule | Auto capture |
|---|---|---|
| `magenta` | > 5% magenta in 2 of 3 consecutive frames | yes |
| `saturated` | > 8% pure green + pure blue in 2 of 3 consecutive frames (a 2-frame burst, or on/off/on) | yes |
| `flicker` | the mean brightness jumps by > 0.35 for 1-3 frames and then comes back to within 0.12 of the frame before (a transient flash or black frame; a cut or fade that stays is not one). The frames before and after must not be black | yes |
| `blown-out` | > 35% saturated white, or mean brightness > 0.85, on 60 frames that differ from the frame before, without a frame that is not bright in between. A bright still image (a white splash screen with a logo: Sonic Mania's SEGA screen is 81% pure white for 2 s) does not count; a moving scene washed out by a wrong exposure (Gravity Rush's dream intro before `fix/gr-exposure`) does | yes |
| `black` | > 97% black for 30 frames | no (loading screens) |
| `frozen` | identical image for 600 presents | no (pause menus) |

A single-frame spike is ignored. Lines: `[anomaly] p<present> f<guest frame> <kind>: <details>` when confirmed,
`... <kind> cleared` / `cleared after n frames` when it ends, `[frame-metrics] p.. mean white black magenta green
blue` every 300 presents.

A confirmed anomaly is logged (`[anomaly] ...`: in a "Gravar tudo" capture, that line in `log.txt` and the capture's
GPU dump are the report). With `--debug-mode` (developers), one with "auto capture" also triggers the diagnostic
capture (`[diag] capture requested (auto: <kind> at present #N - <details>)`), at most one every 5 minutes and 3 per
session (`[diag] anomaly ...: skipped` otherwise).
The renderer keeps filling the ring for 30 more presents (~1 s) before it arms the trace, so `replay/` covers about
3 s before the spike and 1 s after it. `--diag-at` and the script's F10 step arm at the next present as before (their `replay/` ends
at the present before the traced frame).

At arm time the renderer retires the frames in flight (a wait of at most a frame's GPU work, during a capture that
stalls anyway), copies the measured slots out of the ring (~64 MB memcpy) and writes the PNGs on a worker thread
while the next frame is traced; the capture is zipped once both are done (`[diag] replay: N frames (presents
#a-#b), trigger #t` and `[diag] replay written: ...`; info.txt says `Replay: N presented frames ...`, or `off` when
debug mode was off).

`replay/replay.txt`:

```
# present guestFrame time(local) dt_to_trigger_ms size(src) mean white black magenta green blue hits
p2999 f2999 23:58:01.402 -33 480x272(960x544) 0.312 0.000 0.020 0.000 0.000 0.001 -
p3000 f3000 23:58:01.435 0 480x272(960x544) 0.512 0.000 0.010 0.000 0.500 0.001 S  <== trigger
...
# recent anomaly events (debug mode, newest last)
p3001 saturated [capture]: 50% pure green and 0% pure blue pixels (...), in 2 of the last 3 frames
```

`hits` = per-frame thresholds the frame is over (M magenta, S saturated, B blown-out, K black); the trigger is the
present the anomaly was confirmed on (auto) or the present when the request arrived (--diag-at / the script's F10); `dt` is
relative to it.

Test switch: `VITASHARP_DEBUG_INJECT=<kind>@<present>[:<count>]` (kind = green, blue, magenta, black, white; count
default 4) paints the replay copies of those presents (green/blue/magenta over the top half, black/white over the
whole frame) before they are measured (`[anomaly] test injection (green) into present #N`), so both the detector and
the saved `replay/` see it; the rendered frame is untouched. `kz_replay.txt` with
`VITASHARP_DEBUG_INJECT=green@3000:2` checks a 2-frame burst end to end (auto capture with the green frames in
`replay/`) and the `--diag-at` path. The rules themselves are unit-tested (`FrameAnomalyDetectorTests`).

### NaN/Inf detection

Branch `feat/diag-nan`, `src/VitaSharp.Renderer.Vulkan/VulkanRenderer.NanCheck.cs`. Meant for glitches that look
like NaN/Inf spreading through post-processing (saturated blocky areas growing out of bloom/blur/exposure passes),
which the presented image alone does not explain.

**Layer 1, per-scene target scan (debug mode: follows the detailed log).** At the end of every scene whose colour surface is a float
format (host F16x4: guest F16x4 HDR and U2F10F10F10; F11F11F10; F16/F16x2/F32/F32x2), a 16x16 compute shader reads
**every** pixel of the surface and counts the pixels with a NaN, an Inf, a huge finite value (>= 65000 for 16-bit and
packed formats, >= 1e30 for F32) or a negative value, plus the first NaN/Inf (and first huge) pixel in raster order.
It is recorded into the frame's own command buffer (barrier, dispatch, barrier); the 2 KB result buffer of the frame
slot is host-visible and read when the frame retires (non-blocking retire path, `VulkanRenderer.Sync.cs`), so the GPU
worker never waits for it. Up to 64 scans per submission. Surfaces written with raw register bits (packed data in an
F16x4 surface, see `RawOutputBits`) are skipped: their bits are not colours. A scene that does not render into a
float surface costs nothing.

A target is *bad* in a scan when it has NaN, Inf or huge values, or negative values in a guest format that cannot
hold them (U2F10F10F10, F11F11F10: the hardware stores 0 there, so a negative value in our F16 image is itself an
emulation difference). Per target (address, size, format) the renderer keeps a history:

```
[nan] f4321 p4321 rt 0x65C78000 960x544 F16x4: 1234 NaN, 56 Inf, 0 huge, 0 negative of 522240 px (first NaN/Inf at 312,140) after scene 3 (draws 120-410) - first time in this target
[nan] f4621 p4621 rt 0x65C78000 960x544 F16x4: still 980 NaN, ... (since present 4321)
[nan] f4700 p4700 rt 0x65C78000 960x544 F16x4: clean again (bad in presents 4321-4697, 377 bad presents in all so far)
```

`after scene N` = the N-th scene of that present (`draws a-b` = the draw ids of that scene, as in draws.txt).
Rate limits per target: a new episode is logged when it is the first one or at least 30 presents after the
previous line (shorter ones are counted and mentioned in the next line), an ongoing one repeats every 300 presents,
and a target is clean again after 3 presents without a bad scan.

A target going from clean to NaN/Inf (not huge/negative alone) is an anomaly of kind `nan`: `[anomaly] p.. f.. nan:
<the line above>`, listed in replay.txt's events, and an automatic capture under the usual limits (one every 5
minutes, 3 per session; the renderer itself raises at most one `nan` anomaly every 300 presents). Unlike the
presented-image anomalies it arms at the **next** present (no 1 s post-roll), so the traced frame, `targets/` and
`targets.txt` (NaN/Inf counts of F16x4 targets) are taken right after the NaN appeared, while `replay/` holds the
~4 s before. Every capture taken while scans ran has `nan.txt`: per float target the scans, bad presents, episodes
(present ranges), maxima and the last scan result; in draws mode also the program list below.

**Layer 2, "which draw produced it": `VITASHARP_DEBUG_NAN=draws`** (environment, chosen at launch; heavier, works with
or without debug mode, use both for captures). Every generated fragment shader gets, after its output (and after
the `VITASHARP_DEBUG_TEX0` override):

```glsl
if (any(isnan(out_color)) || any(isinf(out_color))) { atomics into nan_hits[draw_id]: fragments, NaN/Inf flags, first pixel }
```

`draw_id` is the existing push constant (the draw id of draws.txt, per present); the table (4096 entries, ids above
share the last one) is set 0 binding 4, a 64 KB region of the frame slot's NaN buffer, read at retire. The draws of
each submission are remembered (programs, hints, render target, textures), and every hit is logged:

```
[nan-draw] f4321 p4321 draw id=211 scene 3: 4096 fragments NaN (first at 312,140) vs=... fs=94A7330124AABFB7 fsHint=... rt=0x65C78000 960x544 F16x4 prim=0 n=6x1 msaa=off t0=0x...:fmt:WxH ...
[nan-draw] p4321 3 draws with NaN/Inf output in this submission: id=211:fs=...(4096) ...
```

Per vs/fs/render-target combination, the presents 1-3, 10, 100, ... in which it produced NaN are logged with all
its draws (40 lines per submission at most); the per-submission summary at most every 30 presents. Notes:
- it counts *shaded* fragments: a fragment later rejected by the depth/stencil test, a colour mask of 0 or
  blending with a zero factor still counts (the atomics make the shader run late-Z). Compare with layer 1 to see
  whether the NaN lands in a target.
- only the components the colour surface stores are checked (an F32F32/F16F16 target ignores .zw, F11F11F10 has
  no alpha): Uncharted writes NaN into the unused .zw of an F32x2 target in thousands of draws, which is harmless.
  A per-draw colour mask is not taken into account.
- raw-bit outputs (packed data) are not checked unless a debug override replaced them.
- outputs into 16-bit and packed float surfaces are also flagged when finite but huge (>= 65000, the scan's
  threshold; the line says `huge`, `NaN+huge`, ...): a value past the F16 range is stored as Inf or clamped to
  65504 depending on the host GPU (the GTX 1650 clamps, so its scans show `huge` rather than `Inf`). Programs that
  blend in the shader (they read the destination) repeat the huge values of earlier draws, so the first draw of the
  present in the list is the one to look at.
- the instrumented module counts as a debug override (`ShaderGenerator.DebugOverridesActive`): `shaders.pack`,
  `programs.pack` and `pipelines.list` are bypassed exactly as for `VITASHARP_DEBUG_TEX0`, the SPIR-V is not written to
  the loose `.spv` cache and the driver pipeline cache file is loaded but not saved, so the normal caches never
  see an instrumented shader. The normal generator output is unchanged (no `GeneratorVersion` bump), and with the
  variable unset the set 0 layout keeps its 4 bindings.
- it is a launch switch rather than a runtime toggle (Shift+F9) because switching would need a second variant of
  every shader and pipeline at runtime.

**Test injection.** `VITASHARP_DEBUG_FS=<fragment program hash>:<GLSL expression>` forced a NaN output in one fragment
program (all its draws); it went with the GLSL path and is accepted without effect. With `--debug-mode` the scan reports the target and auto-captures;
with `VITASHARP_DEBUG_NAN=draws` as well, the `[nan-draw]` lines name exactly that program's draws.

Verified on Killzone kz_skin with `91AB29A92F527931` (vs 8029D59D2F677BE2, 30-index sprites into the HDR scene): the
scan reported 13 NaN pixels in `0x65C78000` and the NaN reaching the luminance target `0x663D6000`, the `nan`
anomaly auto-captured (replay/ with 127 frames, nan.txt); draws mode named each of that program's draws, then the
propagation: luminance downsample `87AA82B962069A7A` (rt 0x663D6000), RGBM encode `94A7330124AABFB7` and
`1A2ADF5414A841E0` into the post atlas `0x66272000`.

**Natural findings (2026-10-23).**
- Killzone (kz_skin, kzl_walk3), default native 4x MSAA: from the first 3D scene (~f3083) the HDR scene
  `0x65C78000` holds 1-2 NaN or Inf pixels in ~5% of the presents (kz_skin: 49 bad presents in f3093-f3945;
  kzl_walk3: 18 NaN/Inf episodes over 10500 frames), and the 240x136 luminance target `0x663D6000` (U2F10F10F10)
  picks them up through the downsample (`87AA82B962069A7A`), i.e. they reach auto-exposure and the post atlas. Draws
  mode: ~30 different scene fragment programs each emit a single NaN/Inf fragment now and then
  (`A4BEB71A61321C78` with vs `C8D905EEB7CFE2E6` most often, `66DF0A5D1E0FAA67`, `A3025415177842D0`,
  `F2E38FC6C187C762`, `BEF0ABB514D82E6B`, ...): a shared cause, not one shader. With `VITASHARP_MSAA=off` (same route
  to f3700): no NaN/Inf draw output and no NaN/Inf in any target. Prime suspect: varyings evaluated outside the
  triangle on partly covered pixels (inputs not `centroid`) feeding normalize/rsq/log (followed up on
  `fix/kz-nan-msaa`). The MSAA-off run also had one burst of 7085 huge (>= 65000) pixels in the HDR target (f3411).
  The luminance target regularly holds a few negative pixels, which its unsigned guest format cannot store.
- Killzone in combat (after the centroid fix): bursts of up to ~150K huge (+-65504) and ~100K negative pixels in
  `0x65C78000`, blocky green/blue in the post chain. Draws mode with the huge flag: ~30 lit scene and particle
  programs at once (`D2D69337D6698F05`, `31F9EB2EF8209855`, `2D7155C0CE3E47D7`, `C2D044F0077FEB91`, ...). They take
  the draw's two light indices from SA 0, which the driver preloads from uniform buffer 4 (a `UNIFORM_BUFFER`
  parameter with container 4: SA 0, one word); the generator never copied it, so SA 0 was an uninitialised host
  register and the light table was indexed with garbage (hence the warp-shaped blocks). Fixed on
  `fix/kz-combat-nan` (`ProgramInput`: register-resident containers of whole uniform buffers).
- Uncharted (uc_walk): 8 float targets, never NaN/Inf/huge in any of them. Draws mode: fs `B5F1A9DDE7A45CCD`
  (vs `2D58FB908DF9D2B4`, rt `0x60600000` 720x408 U2F10F10F10) outputs a single NaN fragment near the left edge in
  a few presents, which never lands in the target.
- God of War (gow_game, into gameplay): no float render targets at all; no NaN/Inf output.

## Audio

`src/VitaSharp.Core/Util/AudioDiagnostics.cs` counts, for every sceAudioOut port, the guest outputs, the gaps
between them, silent (all-zero) grains and host underruns. Counting is always on (a few field writes per output); what
gets logged depends on debug mode, which is checked on every call, so a capture starting or stopping takes effect immediately.

**Host device line** (start of every session): `Audio: OpenAL Soft, OpenAL '<device>' mixer 48000 Hz, update 960
samples (20,0 ms)`. OpenAL Soft mixes in updates of that size and only gives back a buffer once it is fully played,
so each port's host queue holds `2 x update + 2 grains` (at least 4 grains) and playback starts or resumes once
`update + 1 grain` is queued. The per-stream part (`stream 48000 Hz grain 256: up to 10 grains queued (53,3 ms), starts
at 5, latency ~47 ms, underruns N`) appears in the summary, the snapshot and audio.txt.

**Always logged:**

| Line | When |
|---|---|
| `Audio: underrun burst #n on port 1 MAIN at f..: host queue ran dry, X ms since the previous output (grain Y ms), host queue N samples` | first underrun of a burst (underruns less than 1 s apart are one burst). With debug mode off: bursts 1-3, 10, 100, ... |
| `AUDIO summary: device ...` and `AUDIO summary: port <id> <MAIN/BGM/VOICE> grain G F Hz stereo volume l/r: N outputs in T s (R/s while active, expected E), gap avg/max, underruns n (n/min) in b bursts, silent s` | end of the session (window and test runs; test reports include them). `while active` = outputs over the time spent between outputs, so a port that is idle for a while is not penalised; `(guest time: min/avg/max, n under half a grain)` = the same gaps on the guest clock, the pace the guest sees its outputs return at (the console takes one grain per grain played). The desktop device part ends each stream with `blocked grains N, W wake-ups/grain, B ms blocked/grain`: the outputs that found the host queue full, how often their wait woke (1 per grain when OpenAL Soft's buffer events wake it, `a full queue waits for buffer events`; ~5 per grain when it polls every 1 ms, `by polling 1 ms`, with `VITASHARP_AUDIO_BUFFER_EVENTS=0` or an OpenAL without AL_SOFT_events) and how long they held the guest's audio thread |

**Debug mode adds** (all `[dbg] f<frame> AUDIO ...`):

| Line | When |
|---|---|
| `AUDIO open port 1 MAIN grain 256 48000 Hz stereo volume 1,00/1,00, expected 187,5 outputs/s` / `AUDIO release ...: <totals>` / `AUDIO config ...` | sceAudioOutOpenPort / OpenExtPort, ReleasePort, SetConfig |
| `AUDIO open NGS system 0x..: granularity 256, 48000 Hz, 64 voices` | sceNgsSystemInit (and `release` at sceNgsSystemRelease) |
| `AUDIO open Audiodec decoder N: AAC 2 ch` / `Atrac handle N: ATRAC9 2 ch 48000 Hz, ... samples, loop ..` / `AvPlayer <file>: audio 2 ch 48000 Hz, video WxH fps, duration` | decoder streams created / deleted (Audiodec, Atrac, HLE SceAvPlayer). Games that link their own AvPlayer show up through Audiodec and their audio port instead |
| `AUDIO snapshot: device ...`, one line per open port (with host queue and totals so far), one per NGS system / decoder stream | the detailed log switched on mid-game (a capture started, `--debug-mode-at`): the open events already happened, so their state is listed once |
| `AUDIO port 1 MAIN: R outputs/s (expected E), gap avg A ms max M ms (grain G ms), host queue Q samples, underruns u, silent s/N over T s` | every 10 s per open port while debug mode is on (stops when it is turned off) |
| `AUDIO underrun burst #n on <port> ended: k underruns over T ms` | a burst is over (no underrun for 1 s; checked with the periodic line) |

Reading them: `outputs/s` below `expected` with underruns = the guest produces too slowly (emulated CPU, a starved
audio thread, or host blocking); `expected` reached but underruns anyway = host buffering too small for the device
update; large `gap max` with no underruns = the queue absorbed a stall; a high `silent` share is normal in menus and
loading screens (CRI/NGS keep outputting zeros).

**Diagnostic capture:** `audio.txt` = device and buffering, every open port (host queue, time since the last output, totals),
the ports released earlier in the session, NGS systems and decoder streams.

**Tests:** `--audio` uses the OpenAL device in headless runs. For a silent run that records the mixed output, set
`ALSOFT_CONF` to a file with `[general]` `drivers=wave`, `sample-type=int16` and `[wave]` `file=<path>.wav` (OpenAL
Soft's wave writer runs in real time, like a device). `--audio-dump=<dir>` instead writes exactly what the game sent to each port, one
WAV per opened port (`NN_portP_TYPE_RATE.wav`, after port volume, no device timing), the input for content analysis
(clipping, clicks, pitch, comparison with a reference decode). `--debug-mode-at=FRAME[,FRAME...]` toggles the detailed log at those frames
when the guest frame is reached (`[dbg] debug mode on (--debug-mode-at) at guest frame N`).

## Cost

Measured on Killzone, the kz_skin route (4500 frames, paced, GTX 1650, 2026-10-22):

| Build / mode | fps | process cpu ms/frame | GPU worker ms/frame | steady alloc KB/frame | shader cache |
|---|---|---|---|---|---|
| main 429721a | 28.7 | 31.4 | 4.83 | 482 | pack + 509 prewarmed pipelines, 0 compiled on the GPU thread |
| this branch, debug off (2 runs) | 28.9 / 28.8 | 28.5 / 30.7 | 4.10 / 4.67 | 486 / 485 | same |
| this branch, debug on | 28.8 | 31.6 | 5.02 | 490 | same |

Run-to-run noise is about 2-3 ms/frame of process cpu, so debug off is not measurable and debug on costs about 3%
(one more ms of process cpu, ~0.4 ms on the GPU worker). A debug-mode log of that route is ~340 KB for 2.5 minutes.
A capture stalls the game while it writes: 4.2 s for a 298-draw gameplay frame (209 textures and 15 targets as PNG;
the zip was 68 MB), 0.3 s for a menu frame.

- Debug mode off: per present a few counter reads and field writes (frame summary ring) and one null check for a
  pending capture; per HLE call one static flag read; per GPU command two field writes; the watchdog wakes once per
  second. The shader/pipeline cache is not touched (only `--trace-draws` still bypasses it, as before: it is chosen at
  launch and needs every shader translated again).
- Debug mode on: per present a 960x544 -> 480x272 blit and a 510 KB copy into the replay ring (GPU, no wait) and, when
  the frame retires, an ~8K-sample scan plus the anomaly rules on the GPU worker; 64 MB of host memory for the ring; a
  16-entry HLE call ring per thread; the rate-limited lines above. Measured cost: see "Replay ring cost" below.

### Replay ring cost

Killzone kz_skin route (4500 frames, paced, `--shader-cache` in `args=`, GTX 1650, 2026-10-23), branch
`feat/diag-replay` against main 00ffb73. Other agents were running emulators on the same machine during these
runs, so the GPU time per frame in particular swings by 2-3 ms between identical runs; each line is one run.

| Build / mode | fps | process cpu ms/frame | GPU worker ms/frame | main thread ms/frame | GPU ms/frame |
|---|---|---|---|---|---|
| main, debug off | 28.4 / 28.4 | 33.6 / 33.8 | 4.59 / 5.06 | 13.2 / 12.7 | 3.07 / 5.25 |
| this branch, debug off | 27.4 / 28.5 | 31.9 / 33.4 | 5.01 / 4.96 | 11.2 / 12.6 | 4.35 / 5.34 |
| main, debug on (check every 30 presents) | 28.4 / 26.2 | 34.7 / 35.7 | 5.39 / 5.17 | 12.5 / 12.2 | 4.89 / 5.92 |
| this branch, debug on (final, 4x4 sampling) | 28.8 | 29.5 | 4.11 | 12.6 | 4.20 |
| this branch, debug on (first version, 2x2 sampling) | 28.2 / 27.6 / 28.7 | 35.1 / 34.7 / 31.9 | 5.39 / 5.47 / 4.93 | 12.3 / 11.9 / 12.5 | 6.55 / 6.06 / 3.02 |

The differences are inside the run-to-run noise, so the replay's own cost is measured directly instead: the
`PERF replay` line of the report (debug mode only) gives **15 us/frame** to record the blit + copy and **55-63
us/frame** for the metrics and rules when the frame retires (~190 us with 2x2 sampling, hence 4x4), i.e. ~0.07 ms of
GPU-worker time per frame (~1.5% of its ~4.6 ms). The GPU work is one 960x544 -> 480x272 linear blit and a 510 KB
image-to-buffer copy per present. Memory: 64 MB of host-visible system memory and a 510 KB device-local image while
debug mode is on, nothing while it is off. Debug off runs exactly the code of before plus one null check per present
(`_replay != null`, to free the ring once the detailed log is off). A capture adds ~64 MB of temporary managed copies and about 1 s of
background PNG writing (127 frames + 5 sheets, ~40 MB; the kz_replay auto capture zip was 45 MB in all); kz_skin with debug on gave no false anomaly over
the whole route (only the expected `black` on the loading screen).

### NaN/Inf scan cost

Killzone kz_skin route (4500 frames, paced, `--shader-cache` in `args=`, GTX 1650, 2026-10-23, branch
`feat/diag-nan`). Another emulator was running during these runs, so fps and GPU time swing as in the replay table;
each debug-on run also contains one automatic `nan` capture, whose 3.8-4 s trace (target readbacks on the GPU worker)
alone adds ~0.85 ms/frame to the GPU-worker average over the run.

| Mode | fps | process cpu ms/frame | GPU worker ms/frame | GPU ms/frame |
|---|---|---|---|---|
| debug off | 25.9 | 30.2 | 4.16 | 5.39 |
| debug on (replay ring + NaN scan, 1 auto capture) | 26.8 | 35.2 | 5.36 | 3.52 |
| debug on + `VITASHARP_DEBUG_NAN=draws` (1 auto capture, caches bypassed) | 26.6 | 46.0 | 5.90 | 3.85 |

Direct measurement (`PERF nan`): recording a scan costs **10-12 us** on the GPU worker (barrier, descriptor set,
dispatch; ~2 scans per frame in Killzone gameplay: the HDR scene and the luminance target), reading the results
back **22-24 us per retired frame** (debug mode) and **29-41 us** with the draws table (4096 entries checked per
submission). That is ~0.05 ms (debug) to ~0.1 ms (draws) of GPU-worker time per frame, 1-2% of its ~4.5 ms. The
GPU work is one full-resolution read of each float target per scene (960x544 F16x4 = 4 MB), not separable from
the noise above. Memory: 2 KB host-visible buffer per frame slot (66 KB in draws mode). Debug off: one static flag
test per scene end and one null test per retire. Draws mode costs mostly through the cache bypass (every shader
and pipeline translated/compiled in the session: ~1 s of GPU-thread compile time over the route, same as
`VITASHARP_DEBUG_TEX0`) and late depth testing of every instrumented fragment shader.
### Draw ring cost

Same route and machine (2026-10-23), branch `feat/diag-drawring` against main 0836830; other agents' emulators were
running, so the totals are noisy. One line per run.

| Build / mode | fps | process cpu ms/frame | GPU worker ms/frame | main thread ms/frame | steady alloc KB/frame |
|---|---|---|---|---|---|
| main, debug off | 26.5 | 31.5 | 4.73 | 11.76 | 478 |
| this branch, debug off | 28.3 | 31.6 | 4.84 | 11.94 | 495 |
| main, debug on | 28.4 | 31.7 | 4.78 | 12.90 | 503 |
| this branch, debug on | 27.3 / 28.8 | 29.4 / 31.5 | 4.48 / 4.91 | 10.55 / 12.45 | 462 / 493 |

(A first main debug-on run was disturbed at the end, 126 ms/frame of process cpu at f4459, and is left out.) Measured
directly (`PERF drawring`, every 8th draw timed with its textures): **34-36 us/frame** on the GPU worker for ~200
recorded draws per frame on average over the route (870K-980K draws), under 1% of its ~4.8 ms per frame; allocation
per frame unchanged. Debug off: one flag read and null check per present, a null check per draw and per bound
texture, two field writes per texture resolution. Memory: ~19 MB of managed arrays while debug mode is on. A capture
copies the ring (a few MB) when it is armed and writes drawring/ in the background in ~1.2 s; for a Killzone gameplay
capture drawring/ is ~26 MB of text (128 files of ~300 draws), which compresses well in the zip.

### Clip statistics cost

Detailed log off: one flag read per draw (the frame's `_clipOn`, set when its command buffer begins) and one per frame; no query pool exists and nothing is allocated (`PERF allocated` unchanged). On: one pipeline statistics query per draw (begin/end around its draw commands, like the replay's cost queries), a 8192-query pool and preallocated records per frame slot (~600 KB each, allocated once per slot), one non-waiting result read per retired frame, one dictionary entry per new scene target and one log line every 60 presents. Fragment shader invocation counting can cost GPU time on some drivers, which is why it only runs while a capture records.

## GPU dump

The F8 capture records the GPU work (commands plus the guest memory they read) as its `gpu.vsgd`; a dump alone goes
into `<DataRoot>/gpudumps/*.vsgd` with `--gpu-dump-at` or an `--input` script's `Ctrl+F8` step (developers; no key of
the window). `replay-gpu` replays it offline draw by draw. See `docs/notes/gpu-dump.md`.

## Implementation map

- `src/VitaSharp.Renderer.Vulkan/VulkanRenderer.Diagnostics.cs`: capture arming/completion, frame ring, describe/state,
  device lost, debug first-use lines.
- `src/VitaSharp.Renderer.Vulkan/VulkanRenderer.Replay.cs`: replay ring (per-present blit + copy, per-frame metrics at
  retire, snapshot + replay/ writer), `VITASHARP_DEBUG_INJECT`.
- `src/VitaSharp.Renderer.Vulkan/VulkanRenderer.NanCheck.cs`: NaN/Inf scan of float targets (compute shader at scene end,
  results at retire, per-target history, `nan` anomaly, nan.txt) and the `VITASHARP_DEBUG_NAN=draws` draw table;
  the instrumentation itself is `ShaderGenerator.EmitNanDrawCheck`.
- `src/VitaSharp.Renderer.Vulkan/VulkanRenderer.DrawRing.cs`: draw ring (records from Draw/BeginScene/BuildTextureSet,
  frame close at Present, snapshot at ArmCapture, drawring/ writer with index and diff); ResolveTexture sets
  `_texSrc`/`_texSrcAddr` for it.
- `src/VitaSharp.Core/Util/FrameAnomalyDetector.cs`: `FrameMetrics` (colour metrics) and the per-frame anomaly rules
  (pure logic, unit-tested in `tests/VitaSharp.Tests/FrameAnomalyDetectorTests.cs`).
- `VulkanRenderer.cs` Present: `_traceFrame`/`_traceDumpFrame`/`_traceDir` replace the launch-time `TraceDrawsFrame`
  checks; `--trace-draws=N` sets both frames to N (its old behaviour, including the cache bypass and the skipped present).
- `src/VitaSharp.Desktop/Diagnostics.cs`: `--diag-at` / script F10 / `--debug-mode` anomaly captures, info.txt, log copy, zip.
- `src/VitaSharp.Desktop/Watchdog.cs`: watchdog, periodic PERF and summaries, session log rotation (`LogFiles`).
- `src/VitaSharp.Core/Util/AudioDiagnostics.cs`: audio port/stream statistics, debug lines, summary, audio.txt; fed by `Hle/Modules/Audio.cs` (ports), Ngs, Audiodec, Atrac, AvPlayer (streams) and `Desktop/Host/OpenAlAudio.cs` (device description, underruns).
- `src/VitaSharp.Core/Util/DebugMode.cs`, `Log.cs` (dedupe, size cap, FilePath), `GuestThread.cs` (HLE ring/errors),
  `GpuQueue.Executing`.
