# Native CPU backends (x86-64 and ARM64)

Branch `feat/native-jit` (from main ff80a08). Not merged, not pushed.

## Status

| Phase | State |
|---|---|
| 1. Pluggable backends (`IBlockCompiler`, chain, `--cpu=`, `VITASHARP_CPU`, launcher setting) | done, commit b3fe8bb |
| 2a. Native x64 backend: integer core, fastmem, linking, indirect-exit table | done, commit 0874fa7 |
| 2b. VFP inline (transfers + scalar arithmetic), tier-up to IL, exact mid-block exits | done, commit d36cd84 |
| 2b'. Dispatch-table race fix, in-game verify mode (VITASHARP_NATIVE_VERIFY), fault reporter, merge of main b1f371a | done, commit 4332e9d |
| Merge of main cf72b18 (quarter-cycle CycleCost, pacing, alloc pooling, Linux/macOS) | done, commit d6cc00d |
| 2c. LDREX/STREX (word) inline | done, commit 56e752a |
| 2d. NEON subset inline (three-same bitwise/int add-sub/f32 add-sub-mul-mla-mls, VDUP scalar, VMOV/VMVN/VORR/VBIC imm, VLD1/VST1 multiple) | done, commits 7e2a31f, 3320ff1 |
| 2e. NEON broad inline, LDREXD/STREXD, VCVTB/VCVTT (branch perf/neon-jit) | done, commits c36e70c, f587c79, a3740e2 (+ docs) |
| ARM64 backend (branch feat/arm64-jit): emitter, runtime, W^X + icache on ARM64 hosts, Unicorn/qemu tests | done, see "feat/arm64-jit" below |
| Media instructions, VLD2-4/VST2-4, VSHL.reg.64, VMULL, VCLS, VQMOVN inline on both backends; cheaper compilation (branch perf/jit-complete) | done, see "perf/jit-complete" below |
| ARM64 code quality: pinned block counters, compare + branch fusion, STP/LDP state flushes, SIMD register cache, lazy FPCR (branch perf/arm64-jit) | done in the sandbox, falta medir no aparelho; see "perf/arm64-jit" below |

## Profiling generated code: unwind data and perf map (perf/unwind1, 2026-11-30)

A CPU profiler that samples inside the code arena has to walk from the generated block up to the managed code that
entered it; without unwind data the walk stops (or reads garbage) at the block and the samples show up with no caller.

**How it works.** Every generated block runs inside the frame the entry trampoline builds (8 pushes + `sub rsp, 552`)
and never moves rsp itself (callouts are `call`s into managed code, which unwinds its own frame). So one function
entry from the trampoline to the end of the arena, carrying the trampoline's prologue, describes every instruction
there, now and for every block placed later: nothing is done per block (the model of Dynarmic's
`exception_handler_windows.cpp`; Ryujinx's `JitUnwindWindows.cs` builds UNWIND_INFO per function from a callback
because its functions have their own frames, which ours do not).

- **Windows x64 (on by default):** `X64Unwind` writes the UNWIND_INFO (version 1, `UWOP_ALLOC_LARGE` + 8
  `UWOP_PUSH_NONVOL`, `SizeOfProlog` = the trampoline's prologue) into the arena and `ExecutableMemory.RegisterX64Unwind`
  registers one RUNTIME_FUNCTION [trampoline, arena end) with `RtlAddGrowableFunctionTable`, the call CoreCLR uses for
  its own JIT code (a growable table is read in place by the kernel's stack walker, so ETW stacks work; a
  `RtlInstallFunctionTableCallback` table needs a user-mode callback that ETW cannot call). The fault filter placed
  before the trampoline stays outside the range (a leaf). `VITASHARP_NATIVE_UNWIND=0` turns it off (A/B).
  Covered: ETW/PerfView/WPR/Visual Studio CPU stacks, debuggers, WER dumps, exception dispatch, the crash log's
  call chain (`RtlVirtualUnwind`). `RtlCaptureStackBackTrace` is not: it stops at the first frame of the runtime's JIT
  code, arena or not.
- **Linux, macOS (opt-in):** `VITASHARP_PERF_MAP=1` writes `/tmp/perf-<pid>.map` (perf's `jit-interface.txt` format,
  one `address size vita_<guest pc>_arm|thumb` line per block and `vita_trampoline`), so perf names the samples in
  the arena instead of `[unknown]`. The .NET runtime writes the same file with `DOTNET_PerfMapEnabled` (truncating it
  at start-up, never appending): our lines then go to `/tmp/perf-<pid>-vitasharp.map`; append it to the runtime's
  before `perf report` (perf reads the map when it reports). The map names frames but does not unwind them: rbp is a
  guest register in generated code, so `--call-graph fp` loses the frames above a block, and `--call-graph dwarf` needs
  CFI for the arena (a jitdump with `JIT_CODE_UNWINDING_INFO` records for `perf inject --jit`, or `__register_frame`
  for gdb/libgcc: not done). macOS has no perf map consumer (Instruments does not read it; samples in the arena show
  as addresses), and the arena is MAP_JIT memory with no unwind registration API besides `__register_frame` for libgcc
  (Xcode's tools use frame pointers).
- **Android/ARM64:** unchanged (`VITASHARP_NATIVE_MAP` + simpleperf, above). Windows on ARM64 would need its own
  `.pdata`/`.xdata` (ARM64 unwind codes for the ARM64 trampoline): not done.

**Cost.** One registration per arena at start-up; placing a block does nothing more (0 bytes allocated over 1,000
placements, `X64UnwindTests.EveryBlockPlacedAfterTheRegistrationIsCoveredWithoutWorkOrAllocation`). The perf map writes
one formatted line per block into a reused buffer (0 bytes per line), only when enabled.

**Test.** `X64UnwindTests.AStackWalkInsideGeneratedCodeReachesTheTrampolinesCaller`: a generated block calls back into
C#, which walks the stack from its own registers (`RtlCaptureContext`, then `RtlLookupFunctionEntry`/`RtlVirtualUnwind`
through `NativeCrashLog.WalkCallChain`); the walk passes the block (return address in the arena) and continues with
exactly the frames the caller had before entering the trampoline. Without the registration the arena frame is read
as a leaf and the walk goes astray (the test fails).

**Making a profile (Windows).** PerfView (`PerfView collect -ThreadTime` or the GUI's CPU Stacks, admin for kernel
ETW) or WPR (`wpr -start CPU`, `wpr -stop out.etl`, open in WPA). Samples in generated code show as `?!?` frames in an
unnamed module, now with the managed caller (`NativeRuntime.Run` ... `CpuCore` ...) above them. To name the blocks,
also run with `VITASHARP_NATIVE_MAP=<file>` and match the addresses. `dotnet-trace` samples only managed frames (its
CPU stacks skip native code) and is unchanged.

**Making a profile (Linux).** `VITASHARP_PERF_MAP=1 DOTNET_PerfMapEnabled=1 perf record -g -p <pid> -- sleep 20`, then
`cat /tmp/perf-<pid>-vitasharp.map >> /tmp/perf-<pid>.map` and `perf report`. Without `DOTNET_PerfMapEnabled` the
managed frames are unnamed and the arena map is `/tmp/perf-<pid>.map` itself. The maps are flushed once a second and
at process exit (`NativeCodeMap.FlushAll`), so a short run keeps its last blocks.

**Crash records (F8).** The Windows crash log (`Util/NativeCrashLog.cs`, a vectored handler that names the arena
offset and guest block of a fault) also writes `FATAL native exception call chain (innermost first): ...`, walked
from the crashing thread's CONTEXT with `RtlLookupFunctionEntry`/`RtlVirtualUnwind` on a copy (the walk a debugger
does; at most 48 frames, a frame without unwind data is a leaf). Each frame is `module+0x..`, the generated code and
guest block in the arena, or the address (managed code). Through the arena it reaches the trampoline's managed caller
(`NativeRuntime`/`CpuCore`), which the line could not show before the table. It is written last, after the recent log
lines, because it reads the crashing thread's stack. Tests: the walk above,
`X64UnwindTests.TheCrashLogCallChainLineNamesEveryFrame` and, end to end in a crashing process,
`NativeCrashLogTests.AnAccessViolationInGeneratedCodeNamesTheGuestBlockAndTheGuestPc` (the line starts at the faulting
instruction of the block). WER dumps and a debugger attached to a
crashed process also show the full stack through the arena.

## Data aborts (feat/exc2, 2026-11-21)

Guest accesses to pages no block maps raise a data abort (Cpu/DataAborts.cs) once a kernel module registered a data
abort handler in the system (`BlockCache.DataAbortGuards`; arming drops the translated code). Without one the code is
unchanged. With one, the frontend (`IrBuilder.Guard`) emits before the first and the last access of each instruction
`PageMapped` (the byte of the page mapping table, `GuestMemory.MappedTableOffset` below guest 0) and a `BranchIf` over
an exit that stores the guest state of the instruction's start (the cache snapshot of `MarkInstruction`), R15/SvcPc,
AbortAddr/AbortStatus and `ExitReason.DataAbort`. Both emitters lower `PageMapped` in three instructions
(x64: mov/shr/movzx from r15; ARM64: lsr/sub/ldrb from the guest base). The interpreter and the IL backend check in
`Mem.*` and throw a preallocated exception; callouts turn it into the same exit.

Cost with a handler (`DataAbortGuardCostTable`, `CpuDataAbortGuardBenchmarks`): ARM64 host instructions per iteration
+12% (arm sum), +11% (arm max), +20% (thumb bytecopy), +42% (thumb memcpy, LDM/STM), +40% (neon mla), +9.5..17% (vfp),
0% without memory; x64 BenchmarkDotNet loop of 2 accesses / 6 instructions 14.7 -> 17.9 us (+22%). Dead Space
(a kernel plugin arms them; headless 60 s, Windows x64): same fps (60, vsync-bound), its busiest guest thread 1.58 -> 1.98 ms
per frame in generated code (+25%), process CPU 9.3 -> 9.6 ms per frame (+3%). The zero-cost
design (host fault + host-pc -> guest recipe table) is a work-plan item.

### Host faults instead of guards (feat/excp1, Windows x64)

With a data abort handler registered, native x64 code on Windows carries no guard: the host's memory protection finds
the aborting accesses (`Cpu/Native/HostFaultAborts.cs`), as fastmem does in Dolphin (unchecked accesses, a host fault
looked up by host pc in a table of access sites), Ryujinx (a host fault handler in front of the runtime's, chained to
it) and FEX/Box64 (per-block metadata from the host pc to the guest state).

- Memory (`GuestMemory.ArmHostFaults`, from `BlockCache.ArmDataAborts`): every page of the space no block maps is made
  inaccessible. Private pages are decommitted; the shared regions (kernel, CDRAM) are views of one section that a view
  cannot decommit, so their unmapped committed pages become `PAGE_NOACCESS` in each armed space's views, and so do the
  pages of every shared block freed later (a block mapped again gets read/write back first).
- Code (`IrBuilder.FaultExits`): an instruction with accesses gets a `FaultMark` before its first access and, after it,
  its data abort exit (the dirty slots of the instruction's start, R15/SvcPc, `ExitReason.DataAbort`) as a region
  behind a `BranchIf` that is always taken (`FaultExitBranch`). Every pass sees an ordinary region; placed after the
  instruction, the exit keeps the values it stores live across all of the instruction's accesses. The x64 emitter lays
  the region out after the block and reports `[mark, end of instruction) -> exit` (`X64Emitter.FaultSites`, offsets
  from either encoder); the main path has no added instruction.
- Fault: a vectored handler in front of the lazy commit handlers (put back in front when a new space installs its own)
  filters RIPs in the code arena natively and calls the managed `HostFaultAborts.OnFault`: a RIP in a registered range
  and a guest page that is unmapped in the mapping table give `AbortAddr`/`AbortStatus` (WnR from the exception
  record) in the state (rbx) and RIP = the exit. A fault on a mapped or let-through page goes on to the lazy commit
  handler, as before.
- Host code (HLE, GPU worker) touching such a page still works: the lazy commit handler (now emitted with Iced) first
  tries `VirtualProtect` read/write (a protected view page), then commits (a decommitted page).

The interpreter, the IL backend, callouts, the ARM64 backend and the other hosts keep the guards.
`VITASHARP_DATA_ABORT_FAULTS=0` keeps them on Windows x64 too. Cost with a handler (`CpuDataAbortGuardBenchmarks`, in process, cores
0x0F, the cleanest of two runs each): native loop 11.97 us without a handler, 11.87 us with one through host faults
(0%), against 11.38 -> 15.48 us (median) with the guards on the same build.

### Host faults on Linux and Android (ARM64, x86-64)

The same design on Linux/Android ARM64 and Linux x86-64 hosts with 4 KB pages: on by default on ARM64 since 27/11
and on Linux x86-64 since 01/12 (the data abort matrix, the excpmgr and exception ledger tests pass through the
SIGSEGV handler on a Linux x86-64 host; `VITASHARP_DATA_ABORT_FAULTS=0` keeps the guards);
16 KB host pages (Apple silicon, some Android kernels) and macOS keep the guards. Why the default changed (perf/dsperf1):
Dead Space's mixer thread (an Android port; a kernel plugin registers a handler at boot) spends 66-91% of its CPU in generated
code at 7.0-9.0 ns per guest cycle with the guards (six phone runs, ColdGuards included) and 5.1 ns with host faults
(one run, the game played the same), the guards' byte load and `cbz` per access on a load/store-heavy loop. Dynarmic
(yuzu, Vita3K) and Box64 likewise run unchecked accesses and take the rare invalid one through SIGSEGV. The F8
context's `data aborts:` line says which way a run found them.

- Memory: the guest window is mapped read/write everywhere on POSIX, so arming `mprotect`s every unmapped page
  `PROT_NONE` (private pages are also decommitted, then protected), freed blocks are protected again, a mapped block
  is read/write again (a fresh mapping for private pages, `mprotect` for the shared views), and a let-through page is
  made read/write in its space.
- ARM64 emitter: the fault mark writes the SIMD register cache back (at any access of the instruction the register
  file in the state is what the instructions before it left; what the instruction itself loaded is UNKNOWN for an
  aborted instruction), the exits are laid out after the block with no cached SIMD register, unknown host flags and the
  FPCR state of the mark, and blocks with fault exits do not group dirty-page marks (a fault can stop an instruction
  between two of its stores).
- Handler (`HostFaultSignals`): machine code installed with the kernel's `rt_sigaction` in front of the runtime's
  (CoreCLR or Mono) and chained to it, like Ryujinx's generated signal handler. It reads a data block the managed side
  keeps current (code arena, guest windows, the fault site array). A fault in a guest window at a site pc on an unmapped
  page stores the fault (ARM64: WnR from the ESR record of the signal frame; x86-64: bit 1 of the page fault error
  code) in the state (x19 / rbx) and resumes at the exit; any other fault in a guest window `mprotect`s the host page
  read/write and resumes (as without handlers); anything else goes to the previous handler (or the default action).
  Linux arm64 frame: si_addr at 16, uc_mcontext at 176 (x0-x30 from 184, pc at 440, records from 464); Linux x86-64:
  gregs from 40 (rbx 11, rip 16, err 19). The ARM64 code uses x0-x17 only (x18 is Android's shadow call stack).
- Tests: `NativeArm64HostFaultDataAbortsMatchTheInterpreter` (the sandbox protects the test pages and runs the
  handler's logic, `HostFaultAborts.Classify`, at the precise faulting pc kept by a code hook),
  `TheArm64SignalHandlerEntersTheExitOfAFaultSite` (the ARM64 handler itself in the sandbox on hand-made frames: site
  hit with and without WnR, chaining outside the windows) and `TheX64SignalHandlerEntersTheExitOfAFaultSite` (the
  x86-64 handler through a System V thunk on Windows). Only a device / Linux host runs the install, the chaining to the
  real runtime handler, the `mprotect` path and the default action. Tests: `NativeJitTests.DataAbortMatrix` (the same 23
forms with guards and with host faults, the fault counter, a freed shared page in both modes and a host read of it).
## Translated code kept between sessions (2026-12-14, `VITASHARP_JIT_CODE_STORE`, on by default on the phone, ARM64 only)

The code cache (`.vsjc`) only says which blocks ran, so every session translated them again. `CodeStore` keeps their code:
one `.vsjn` file per module image and load address, in `<internal>/cache/codestore` (Android) or `<data>/codestore`
(desktop), never in shared storage, because the process runs what is in it.

- **Relocations**: every host address in ARM64 code is a 64-bit literal. `Arm64Assembler.LdrLit` takes what the address is
  (`RelocationKind`) and `KeepRelocations` records where it is. An address that nobody named makes the block not kept.
  Host addresses do not share literals with guest constants of the same value. Off, the code is byte by byte the old one.
- **What is checked**: the hash of the header, of the index and of each record; format version; the build (the assembly's
  module version id: no number to change by hand); the processor; the options that change the code; the module image and its
  addresses; per block, the fingerprint of its instructions and of the following blocks the translation read, against the
  memory, after registering them as dependencies. Any difference: the block is translated.
- **Not kept**: blocks that did not run, short-vector expansions, blocks with a tier-up counter, code outside the modules and
  code regions, and blocks whose translation saw an invalidation.
- **Writing**: records go to a temporary file on pool threads. A module has several files, read from the newest to the
  oldest: the code cache's timer (every 2 minutes, with 256 new blocks or 5% more) writes all the new blocks, in the order
  they first ran, in files of at most 8 MB one after the other, and does not touch the others (a phone ends the app without
  the process's end). Unloading a module adds one on the guest's thread, with all that is new, and waits for one file of a
  save at most. The end of the process writes the rest and, with 8 files or more than 192 MB, joins them in one. Each is
  written to a temporary name and then renamed. Limits: 192 MB per module (the blocks that ran first stay); for the
  folder, 1024 MB on the phone and 256 MB elsewhere (`VITASHARP_JIT_CODE_STORE_MB`; the files used longest ago go first).
  Past 256 MB the folder grows only while the storage keeps 2 GB free (`CodeStore.FolderLimit`).
- **Refused files**: one of another build, processor or format is deleted when its module is loaded (it can never be used
  again and counted against the limit); one of other options or a damaged one goes when the module has a new file.
- **Reading**: a block is read when it is prepared. When a module is loaded its files are read once from begin to end in the
  background, so that those reads find them in the system's file cache: up to the files' size, memory that the system takes
  back when it is short of it. The process keeps only the index (32 bytes per block).
- **Log and F8**: "code store:" in the CPU backend report (installed, translated and why, ms, MB, read ahead,
  and the folder's files and MB of the limit; each refused file has a line with its KB and days since its last use) and the key in "PERF measure
  keys".

## The blocks of a save state translated during its load (2026-12-17, `VITASHARP_STATE_WARMUP`, off by default)

After a load FIFA 13 on a phone asked the JIT workers for ~70 thousand blocks in 10 s, each ready ~2.6 s late (p50), at 26 to
45 fps instead of 50, in every load. All of them were in the code cache's record, with ~315 thousand others of other scenes.

- **List** (`StateBlockList`, `.vsjs` in the code cache's folder): what the game ran in the 30 played seconds after the load,
  in that order, then what the list before had and this session ran earlier, then what did not run this time, up to half
  of the rest. Named by two hashes (title, state); it has module image hashes and offsets only. A state without a list takes
  the newest one of its game. 16 per game. The state's own file does not change.
- **Load** (`StateWarmup`): while the file is read the game still runs and the JIT workers' number of threads translate,
  behind its requests. They stop before the memory is replaced. After `BlockCache.Revalidate`, with the game stopped, every
  core translates, for 800 ms at most. Nothing goes on after that: the rest is dropped and translated when the game asks for
  it. A background rest found no free moment while the game's requests waited, and a low-priority thread that loses its core
  in the middle of a block keeps the game waiting for that block.
- **End** (`StateWarmup.Stop`): waits 250 ms at most for the blocks being translated. A thread not done by then ends by itself
  after its block; `BlockCache.Get` checks a block decoded across a memory change again, as for the JIT workers.
- **Placement** (`Block.FromState`): in the hot code at once, outside `Jit.AheadBudget`. The last 32 MB of the arena stay for
  the game's requests. The first run only publishes the block.
- **A load refused, or undone after a failure**: the translation ends before the game from before is put back, and nothing is
  recorded for that state.
- **No list, a damaged one, another build or another version of the game**: the load is as before. States that a front-end
  keeps in memory (rewinding) neither read nor write lists.
- **Log and F8**: "PERF load state": blocks in the list, translated before and after the game stopped and in how long, the
  ones dropped and the blocks the game asked for in the 10 s after; and, with the key at 0 too, the longest gap between frames
  and the frames over 50 ms in the 15 s after (`StateLoadFrames`), which decide whether the key is worth it.

## perf/jit1st (2026-11-28): code outside the modules and short-vector expansions in the code cache

Dead Space's mixer (an Android port: so_loader copies the game library's text into a `memblock:rx_block` and calls it)
ran its first job almost entirely interpreted in every session: 42.3k cycles, 31-39k interpreted, 15.5k of them in the
VFP vector interpreter. The code cache only knew modules (and the HLE routines' region), the static analysis never
reached the heap, and short-vector expansions were never recorded. The references compile at the first execution
(Dynarmic, ARMeilleure, Dolphin, PPSSPP); here a block that runs once interpreted is translated next by the frontier
(`TranslateNext`), but only inside a record.

- **Code regions from executable memory** (`CodeCache.CheckCovered` -> `HeapRegionFound`): the first run of a block
  outside every record looks up the guest memory block it is in, once per block (`_examined`). A block up to 64 MB
  (`MaxHeapRegionBytes`) that overlaps no module becomes a code region: its bytes are hashed on a thread-pool thread
  (`CodeRegionPlaced`, the same identity as a module image), its record is read, and a precompilation run starts even
  with nothing recorded (`keepWithoutSeeds`), so the frontier takes what the game reaches there from the first session;
  the blocks that ran before it was found are given to the frontier too. Translations stay ordinary blocks: cache
  maintenance, a module load/unload or a save state whose code differs drops them. Other bytes, another hash, no hits.
  `VITASHARP_CODECACHE_HEAP=0` turns it off (A/B).
- **Short-vector expansions in the records**: a compiled expansion (`Block.VectorVariant`, JitState 2) is recorded with
  its FPSCR mode. In the file: bit 7 of the segment byte, LEN/STRIDE (FPSCR bits 16-21) in bits 1-6 of the flags byte.
  Older builds see segment 128+ and skip them, so the format version, part of the configuration key, stays: no cache
  goes cold. The next session translates them first on one thread at the JIT workers' priority
  (`CodeCache.PrecompileVectors` -> `CpuCore.PrecompileVector`, installed by CAS on the scalar block). Another mode
  builds its own expansion as before.
- `CpuCore.VectorCompileExecutions` 2 -> 1: an expansion is queued for the background compile at its first run.
- F8/GAPTRACE: `interpreted-why=[below-threshold, outside-code-cache, queued, vector-pending]`, per GAPTRACE line and
  in the thread descriptions (`CpuCore.InterpColdCycles`, `InterpOutsideCycles`, `InterpQueuedCycles`, `Block.OutsideCodeCache`).
  The session-end precompilation line counts the code regions and the precompiled expansions.

Measured (PC, `--phone-profile`, 0x50, 28 s, GAPTRACE on the mixer threads): the 1st vector job of the worker in 3 warm
sessions had interpreted 0 / 295 / 0 and vector-compiled 10,420, against 8,069 interpreted (7,774 vector) plus 23-31k
in the next stretch in the base and with `VITASHARP_CODECACHE_HEAP=0` (6/6). The rx_block region (4,236 KB) recorded
16,706 blocks; 4 expansions were precompiled. Boot to the 1st frame: the 1st session +11 s (24.8 vs 13.7, the frontier
translating the region on 2 host cores); warm 13.7-18.3 vs base 12.7-13.5, measured while another bench loaded the
machine. Repeat on a quiet machine and on the phone before merging. The pthread's generated code was 1.90-2.54 ms/frame
vs 1.55-2.02 (base), also noisy.
Blocks that ran only interpreted (fix/dscache, 2026-12-03): the records took only compiled blocks (JitState 2). A block
that runs a few times per job never reaches `Jit.MinExecutions` and, outside the modules (no frontier there since the
heap regions lost theirs), nothing translated it, so it was never recorded and ran interpreted in every session (Dead
Space's mixer workers). Now the interpreter's first run stamps `Block.FirstRan` (the same sequence as `FirstUse`) and
`Collect` records every block that ran, compiled or not (not the invalidated ones nor those no backend takes), in the
order of first run. The references keep everything they translated (Ryujinx PPTC translates at the first call and
stores every function; Box64's dynacache stores the dynablocks per mapped file and offset). The region's key was not
the problem: so_loader places the relocated text at the same address in every session (the same hash in 6 sessions).
GAPTRACE: `compiled=`, `blocks-from-code-cache=`, `other-ahead=` (`CpuCore.CachedBlocksActivated`, `AheadBlocksActivated`).
Test: `CodeThatRanOnlyInterpretedInACodeRegionIsPrecompiledNextSession`.
Tests: `CodeInMemoryTheGuestFillsIsRecordedByItsBytesAndPrecompiledNextSession`, `InterpretedCyclesSayWhetherTheCodeWasOutsideTheCodeCache`
(CodeCacheTests), `RecordedShortVectorExpansionsRunCompiledAtTheirFirstExecutionInTheNextSession` (every LEN/STRIDE mode
against the vector interpreter, plus another mode at its first run), `ShortVectorEntriesKeepTheirModeInTheCacheFile`.

## perf/precompgc (2026-12-11): allocation budget of the background precompilation

Once the game runs, the background threads of the code precompilation (`CodePrecompiler.BackgroundBudget`) take work
only while a token bucket of managed-heap bytes per second has room (at most one second of it, refilled with time):
`VITASHARP_PRECOMPILE_GAMEPLAY` = KB per second, `full` or `0` = no limit (as before); unset = 256 KB/s on Android and
with the desktop's `--phone-profile`, no limit on a desktop. The boot step (waited for) is not limited. Why: on a phone
FIFA 13 translated its code cache for 25-60 s of gameplay at ~1.4 KB per block (156 of 189 KB per frame), and every
young GC paused the game ~90 ms; a lower thread priority (`VITASHARP_PRECOMPILE_IDLE=1`, removed 01/01/2027) only made it last longer.
What the game reaches before its translation the JIT compiles when it gets hot (Ryujinx's PTC: translate the cache
at load, afterwards only on demand). A save-state load dropped every translation (`SaveStates.LoadCore`), so the
code the game reached next was translated again; it now keeps the unchanged ones by default (below). Log/F8: `PERF precompile: ...
(N B allocated per block), M blocks left; ...; allocation budget X KB/s while the game runs, T threads waiting for it`.
Tests: `PrecompileGameplayBudgetTests`.

**perf/precompgc2 (2026-12-11): on demand during gameplay.** Measured on the phone (FIFA 13, 30 s windows), the budget
of 256 KB/s worked only because it nearly stopped the translation (366 blocks in a minute, 507K left, 20 threads
waiting for it; the bytes per block included each new thread's warm-up, 174 KB against 648 B in steady state on the
PC): `full` 9-19 frames of 100 ms or more and 2.1-3.0 s of GC per minute, the budget 3-5 and 1.1-1.6 s, no
precompilation at all 2 and 0.6-0.9 s. So the phone's default is now `VITASHARP_PRECOMPILE_GAMEPLAY=demand`
(`CodePrecompiler.GameplayPolicy.Demand`), Ryujinx's PTC model: the boot step translates the code cache while the game
loads; once it runs, one background thread translates only the blocks the game reached first (interpreted) and the
blocks right after what it runs (their static exits), and the rest of the queue is left to the JIT. `full`/`0` = as
before (the desktop's default); a number = the budget, which now counts steady bytes (a thread's warm-up apart) and is
waited for by the one thread holding the single slot. Log/F8: `PERF precompile: N blocks translated in the background
so far (B B allocated per block in steady state, W KB thread warm-up), M blocks left; ...; policy demand: ...` (or
`policy budget: ...`, `policy full: ...`). Tests: `PrecompileGameplayPolicyTests`.

**One run per block, and asleep at the limit (2026-12-14, on on the phone; the switch `VITASHARP_IDLE_SAVINGS` was removed on 2027-01-01).** Each module loaded after the boot has its own run, and every
run used to get every block the game reached (FIFA 13 on a phone: 76.7 thousand blocks, 312 thousand queue items in
10 s). A block now goes only to the run of its module, or to the first run when it is outside every module. When the code
translated ahead reaches `Jit.AheadBudget` (64 MB on Android, 128 MB elsewhere) with no guess left to evict, the
background threads sleep until code is given back (`Jit.EvictAhead`), with the queue kept; before, they emptied it
without translating (8.1 s of CPU in 10 s). Log: `JIT precompile: stopped, code translated ahead X of Y MB ...`, once per
session; `PERF precompile` ends with the blocks queued, the MB and the limit, the threads asleep and the blocks left to
the JIT. Tests: `PrecompileOwnerAndLimitTests`.

**The game's block before any guess (2026-12-14, on on the phone; the switch `VITASHARP_JIT_GAME_FIRST` was removed on 2027-01-01).** A covered block the game runs a second time with no code
(`CodeCache.OnCoveredDemand`, phones) goes straight to the JIT workers (`Jit.Request`), not to the background's queue:
there it waited behind up to 1.2 million items, and at `Jit.AheadBudget` it was dropped (FIFA 13 on a phone: 180-320 ms
of each second outside translated code in the first minute). The order of everything else is the same. With the code
arena full, a request takes the place of guesses that never ran; the translation ahead leaves the arena's last 32 MB to
the game (`Jit.ArenaKeptForRequests`). The code of an ended process no longer counts in `Jit.AheadBytes`
(`BlockCache.Clear`, `ForgetAhead`). Log/F8: `PERF jit requests` (delay p50, p95 and worst from the request to the code,
refused) and, in `PERF cycles`, `outside translated code N ms in the span (dispatch, interpreter)`. Tests:
`PrecompileGameRequestTests`.

**Only the list after code of the list (2026-12-17, `VITASHARP_PRECOMPILE_LISTED_ONLY=1`, off by default).** On demand the
background translates every way out of a block the game reached. FIFA 13 on a phone, 163 s: 104 of 175 thousand blocks
translated ahead never ran, at least three quarters of them such guesses. With the key, after a block the code cache's list
has (an earlier session ran it) only blocks of the list are translated; after a block outside the list, and in a module
without one, everything as before. A block left out is translated when the game reaches it. Log/F8: the `PERF ahead` lines
(`AheadCounts`), for all modules and for the ones with the most blocks: blocks translated / ran / given up, ms and MB, by
origin (`start, in the list`, `start, no list`, `next, in the list`, `next, past the list`, `next, new code`,
`reached first`). Without the key `next, past the list` is what the rule would leave out and how much of it ran; with
it, `left out N, M of them ran later`. Tests: `PrecompileListedOnlyTests`.

**perf/fifajit1 (2026-12-11): covered blocks that ran before a load go to the demand too.** Only a block's first
interpreted run sent it to the demand work (`CpuCore` `ExecCount == 1` -> `CodeCache.OnFirstRun`). After a save-state
load that keeps the translations, the kept blocks with no code ran before the load: no first run is left, and the
ARM64 threshold (64 runs and 2000 instructions: ~330 runs of a 6-instruction block) left FIFA 13's main thread with
~540 exits a frame to blocks without code (~7 us each: 2.85 ms a frame with the demand policy, 6.1 ms without)
minutes after the load. Now a block a record of the code cache covers, still with no code, goes to the demand once per
load (`Block.DemandAsked`, cleared by `BlockCache.Revalidate`) at its second interpreted
run (on a phone; off elsewhere); code outside every record keeps the JIT's threshold. Dynarmic,
Box64, FEX and ARMeilleure translate at the first run; Ryujinx's PPTC translates the recorded profile at boot. Log/F8:
the PERF cycles line of each thread ends with `interpreted-why per frame: below-threshold X K cycles,
outside-code-cache Y K, queued Z K, sent-to-demand N blocks`; the F8 thread description adds `sent-to-demand=N`.
Tests: `PrecompileGameplayPolicyTests` (`CoveredBlockThatRanBeforeTheLoadGetsCodeWithinThreeRuns` and the neighbours).

## perf/jitmem1 (2026-11-28): one host pointer for accesses through one base register (`abase`)

Every guest access with an immediate offset was an `add w, wBase, #off` (the 32-bit guest address, with wrap) and an
`ldr/str [x20, w, uxtw]`: two host instructions per access, and in the matrix block of Dead Space's busiest thread 30
of its 120 instructions were its 16 loads. Dynarmic's A32 backend and ARMeilleure do the same (an add per address,
then the fastmem access); only their A64 guests fold the offset into the host addressing mode, because a 64-bit guest
address cannot wrap.

`abase` (`A64Opt.BaseOffset`, `Arm64Emitter.FoldAddressOffsets`, ARM64 only): in straight-line code (a group ends at a
label, a branch or an exit; the out-of-line data abort exits and guard exits do not end it), two or more accesses whose
addresses are one base temp plus constants of 0..4095, where each `Add` is used only as access addresses and every
access can encode its offset, share one host pointer: the first `Add` becomes `HostAddress` (`add xP, x20, wBase,
uxtw`), the others go away, and each access is one `ldr/str [xP, #off]` (`ldur/stur` for an unaligned offset below 256;
an unaligned offset above that keeps its add). The pointer is an ordinary temp of the register allocator, spilled with
all 64 bits. A store keeps the guest base as an operand, so its dirty mark (grouped or not, `PlanMarks`) is computed
from the base plus its offset. A lone access keeps its add (no gain, and a store's mark would need one more add).
Negative offsets are never folded: below guest address 0 are the dirty and mapping tables.

Semantics (exact): the host address is base + offset without the 32-bit wrap, so an access whose base + offset crosses
4 GiB lands in the reservation's 64 KiB slack above the top page. That slack is now a second view of the space's first
64 KiB (`GuestMemory.LowAliasBytes`: one shared memory per space, mapped at guest address 0 and at 4 GiB; 64 KiB is the
Windows allocation granularity and a multiple of 4 and 16 KB host pages), so the access reads and writes guest address
0, 1, ... exactly as the wrap does, with no check per access. This also made exact what was already inexact before: a
word at 0xFFFFFFFE, a doubleword at 0xFFFFFFFC or a 16-byte NEON access at 0xFFFFFFF8 (host accessors, the interpreter
and both JIT backends) used to read and write slack of their own. With host fault data aborts the alias pages are
protected together with guest pages 0-15 (`ArmHostFaults`, `TolerateFault`), and the fault handlers (the Windows filter,
the Linux/Android ARM64 and x86-64 signal handlers, `HostFaultAborts.Classify`) take faults in the slack as faults on the
wrapped guest address. A reused space clears its low view. A space without views (one shared address space) has plain
slack: `GuestMemory.TopWraps` is false and `abase` stays off.

`Arm64CodeQualityTable`, all on, host instructions per iteration (static words), before (`all -abase`) -> after:
vfp mat4 vec4 120.2 (156) -> 101.2 (140), -16%; thumb memcpy (LDMIA/STMIA) 52.2 (84) -> 47.2 (80), -10%; arm struct
(new row: 3 loads and 2 stores of struct fields) 46.2 (76) -> 42.2 (72), -9%; thumb push pop (new row) 56.2 (88) ->
51.2 (84), -9%; arm sum, cmp loop, max, bytecopy, neon mla, 2 callouts, vfp dot, vfp single unchanged (one access per
base, or post-indexed). Next steps (not done): LDP/STP for adjacent accesses of a group (LDM/STM, PUSH/POP, LDRD), and
x64 (desktop): code unchanged; the pass runs only in the ARM64 emitter (x64 accesses are `[r15 + rax]` after a 32-bit add,
and could take the offset as a displacement the same way). Tests: `Arm64BaseOffsetMatchesInterpreter` (random blocks of
LDR/STR/B/H/SB/SH, LDRD/STRD, LDM/STM IA/DB, VLDR/VSTR S/D through r0, r8 and sp, both signs, unaligned, write-back,
conditional, bases moved between accesses, bases in the top and bottom pages so that addresses cross 4 GiB both ways;
abase x group marks against the interpreter: registers, memory, the edge pages and dirty marks),
`AccessesPastTheTopWrapToAddressZero` (host accessors, interpreter and ARM64 code at the top: fails without the view),
`Arm64CodeQualityTable` asserts that
`abase` shortens the four blocks above. Device A/B: `VITASHARP_NATIVE_A64_NOOPT=abase`.

## perf/jitvfp1 (2026-11-28): VLDR/VSTR S straight to the SIMD register cache (`sdirect`)

Dead Space's busiest thread spends ~10% of its generated-code time in one block: a 4x4 matrix times a vec4 in scalar
single precision (16 VLDR S, 4 VMUL, 12 VMLA, 4 VSTR S; "vfp mat4 vec4" in `Arm64CodeQualityTable`). Its ARM64 code ran
171 host instructions per iteration, and 36 of them were `str s` writing the SIMD register cache back to the register
file: `TryPair` (`pair`) stored every dirty cache entry whenever either op of a candidate pair was a LoadState/StoreState,
and the IR of every VLDR S (Load32 + StoreState) and VSTR S (LoadState + Store32) is such a candidate, so each one wrote
back the whole cache (the pair was never formed: Load32 and Store32 are not state ops). Each VLDR S also went through a
general register (`ldr w` + `fmov s, w`) and each VSTR S back out (`fmov w, s` + `str w`).

`sdirect` (`A64Opt.SingleDirect`, with `scache`):
- VLDR Sd (a Load32 whose temp only feeds the StoreState of the S register right after it) is one `ldr s, [x20, w, uxtw]`
  into a cache register; VSTR Sd (a LoadState of an S register cached at lane 0 whose temp only feeds the Store32 right
  after it) is one `str s, [x20, w, uxtw]`, with the store's dirty mark as planned. A lane above 0 or an uncached word
  takes the old path.
- A state pair touching the register file is never formed (those words go through the cache), and a pair of other state
  words leaves the cache alone: the write-back happens only where it is needed (branches, labels, calls, exits,
  evictions), as Dynarmic's A32 register allocator and ARMeilleure do for ExtReg/V registers.

`Arm64CodeQualityTable`, all on, host instructions per iteration (static words), before (`all -sdirect`) -> after:
vfp mat4 vec4 171.2 (208) -> 120.2 (156), -30%; vfp single 52.2 (88) -> 50.2 (84); vfp dot 42.2 (76) -> 41.2 (76);
integer and NEON blocks unchanged. What is left on the matrix block: 30 for the 16 loads (an `add` of the offset and the
load: a 32-bit guest address cannot fold the offset into the host addressing mode), 28 for the FP work (VMLA is not fused:
`fmul` + `fadd`), 9 `str s` writing back the dirty S registers before the loop's conditional exit, 6 for the flags
(CSETs + STPs), 6 for the dirty-page mark (3 with `count` on the device), 4 for the FPSCR entry check, ~15 exit and
accounting. Next steps (not done): drop the write-back of S registers a known successor overwrites first (`succ` for
register-file words, with the write-back moved onto each exit path), and skip the FPSCR entry check on links from blocks
that checked it and have no VMSR or call.

x64 (desktop): unchanged. The x64 backend has no SIMD register cache for VFP (VLDR S is `mov eax, [r15 + addr]` +
`mov [rbx + off], eax`, every FP op loads and stores the register file), so neither the cost nor the fix applies there.
Tests: `Arm64SingleCacheMatchesInterpreter` runs single cache x write-back x `sdirect` (6 combinations, some VLDR/VSTR S
conditional) against the interpreter; `Arm64CodeQualityTable` asserts that `sdirect` shortens the matrix block. Device
A/B: `VITASHARP_NATIVE_A64_NOOPT=sdirect`.

## perf/fifa3 (2026-11-27): return stack for guest calls and returns (`rsb`)

Branch `perf/fifa3` (from perf/fifa2b 00b1f436). Not merged, not pushed. x64 output unchanged (ARM64 emitter only; the
frontend's call/return hints are ignored by the x64 emitter).

**What the ARM64 JIT already did, against the references.** Direct block linking: yes (patch sites rewritten into a B,
like Dynarmic's patched `b` and Box64's `jmp` to the linked block). Indirect exits: a two-way packed dispatch table
looked up inline, one BR per exit site (Dynarmic's fast dispatch hint, Box64's jump table). Superblocks across
conditional branches (`chain`) and cold exits/guards after the block (`stub`, `guard`). Missing: anything for returns.
Every guest return (BX LR, POP {pc}) was a table lookup (~12 instructions) and an indirect BR, which the core predicts
by site, so it mispredicts whenever the function has more than one caller; the mispredict lands on the first word of
the return target, which is where FIFA 13's samples pile up (word 0: 14% main, 22% render thread). On the main thread
only ~150 entries/frame reach the dispatcher (p1 run, PERF cycles line), so the dispatcher is not the cost.

**The change (`VITASHARP_NATIVE_A64_NOOPT=rsb` turns it off).** The approach of Dynarmic's A32 RSB (`PushRSB` on BL,
`PopRSBHint` on returns, an 8-entry ring of {location, host code}) combined with Box64's CALLRET (host BL for the guest
call, host RET for the return, so the core's return address stack predicts it):
- The frontend marks the exit of BL/BLX imm with its return key (`IrInst.Imm5` = return address | Thumb) and returns
  (BX LR, POP {..., pc}, LDM/LDM.W sp with pc, LDR pc, [sp], #4) with 1 (`ArmFrontend.CallReturnKey`, `IsReturn`).
- A call exit, after its accounting and window checks, pushes {key, host address of its landing} on
  `CpuState.Rsb` (8 entries, `RsbTop`), then its patch site, linked as a **BL** (`Arm64Emitter.SiteWord`, site kind in
  the low bits of the link slot's second word), and right after it the landing: a second patch site with its own link
  slot, a B to the block at the return address. Unlinked, both sites branch two words ahead to their slot paths.
- A return exit, after its window checks, pops the top entry; when the key equals the target's it does `ldr x30` +
  `ret`, otherwise the table lookup runs as before. The landing does no accounting: the return already charged it.
- The trampoline empties the stack at every entry into native code, so a host address never outlives the native run
  that pushed it (code is only freed by a cache clear, with no thread in native code). A stale or overwritten entry is
  harmless: the landing only continues at the return address, which the key check guarantees.
- Cost: a call exit +10 words, a return +10 instructions before the table (a miss pays them on top of the lookup).
- F8/report: the "CPU backend report" line now has the number of compiled blocks, guest instructions and bytes per block,
  and the compiled calls/returns using the stack.

Tests: `Arm64ReturnStackReturnsWithoutTheDispatcher` (two calls to a leaf, nothing in the dispatch table: the linked
program runs in 1 entry into native code with `rsb`, 3 without; registers, cycles and blocks equal to the interpreter),
`Arm64ReturnStackMatchesInterpreter` (Thumb recursion 12 deep with POP {pc}, deeper than the stack; a callee that changes
LR; conditional BL taken and not taken; ARM -> Thumb BLX; on and off).

**Measured on the phone (27/11, FIFA 13 practice arena from a save state, one A/B pair, 3 windows of 30 s each).**
fps 41.0/40.9/41.3 (on) vs 41.3/40.6/41.3 (`NOOPT=rsb`): no fps change, the scene is GPU-bound (PERF gpu: 24.07 ms of
GPU time per presented frame; 2.5 renderings per scene, 15,087 mid-scene breaks for depth textures). Generated code on
the main thread 11.3-11.4 vs 12.0-12.4 ms/frame (-7%), RenderThread unchanged; 50,230 call exits and 20,133 returns
compiled with the stack. The main thread's other ~11 ms of "native time" is sceKernelDelayThread (the game's own
sleep), not work: its CPU time is 9.5 ms/frame.

**Device plan.** FIFA 13 gameplay (match), A/B `VITASHARP_NATIVE_A64_NOOPT=rsb` alternating 3x: ms/frame of main and
RenderThread, word-0 share of the simpleperf samples (`pos.py`), branch-miss counter (`simpleperf stat -e
branch-misses,instructions` on the two threads). Killzone (validation title) to gameplay with the same A/B.

## perf/android-jit-13 (2026-11-13): worker time, dispatcher returns, single precision in the SIMD cache

Branch `perf/android-jit-13` (from main 5d2597ec). Not merged, not pushed. x64 output unchanged.

**The workers' "native time" was mostly waiting.** The PERF cycles line's "host time in native code" is wall time,
and it included HLE calls made from native code (SVC callouts, `NativeRuntime.HleCall`) with their blocking waits.
The all-threads simpleperf of 09/11 (`kz_all.data`, cpu-clock per tid, ~12 fps) shows the real cost: each Havok worker
uses 6.5% of a core (~5 ms/frame, ~3.3 ms of it in generated code) against 32-41 ms/frame of "native time". Each
JobSched thread uses 26-29% (~23 ms/frame: generated code ~12, VitaSharp.Core ~5, Mono + libc ~4). Timed entries now
measure their HLE callouts apart (`CpuCore.NativeHleTicks`, `CpuCore.CurrentCore` replaces `CurrentSvcHandler`), and the
line reads "host time in native code X (generated code Y, HLE calls from it Z, waits included)". Worker targets are
measured as CPU per thread (simpleperf), not as native time.

**Why native code returns to the dispatcher** (`CpuCore.NativeReturns`, "returns/frame" on the same line): Svc (left to
the dispatcher), OtherExit, TierUp (also the FPSCR-mode return), Window (pacing), LinkBreak, StaticLinked (empty link
slot, target compiled: linked now), StaticNoCode (target not compiled yet), IndirectTableMiss (target compiled, not in
the dispatch table), IndirectNoCode. This gives the cause of the game thread's ~900 returns per frame. Test:
`NativeReturnReasonTests` (every entry has exactly one reason; on a loop through linked and indirect exits only the window,
the exit to a cold block and at most one miss per indirect target come back).

**`guard` (A64Opt.ColdGuards, 27/11).** With a data abort handler registered (a kernel module such as the one FIFA 13
loads), every guest access gets a guard: the page's mapping-table byte, and an abort exit when it is zero. The exit was
inline, a dozen instructions behind a branch taken at every access, so a guarded block was about twice its size
(simpleperf of FIFA 13's main thread: 90% of the samples in generated code spread over 6,100 blocks, a 3,888-byte Thumb
block among the hottest). The exits now go after the block: the access costs the byte load and a `cbz` not taken (four
stores: 34 words to the last store instead of 106, `Arm64GuardExitsAreLaidOutAfterTheBlock`). The data abort matrix
tests run the new layout. Device A/B: `VITASHARP_NATIVE_A64_NOOPT=guard`.

**`scache` (A64Opt.SingleCache).** Before, single-precision VFP went through the register file in memory at every
operation. The result was `str s`, the containing D entry was invalidated, the next op reloaded it, odd S registers
were never cached, and VMOV Sn/Rt and VLDR/VSTR S flushed every dirty cache entry. Now:
- S registers get their own 4-byte cache entries (lane 0 of v18-v31). Odd S registers of a cached D/Q register are read
  with one `mov s, v.s[k]` (DUP). Single results are cached like double ones (write-back with `vlazy`).
- StoreState into the register file (VMOV Sn, Rt; VLDR Sn) becomes `fmov s, w` into a cached entry. LoadState from it
  (VMOV Rt, Sn; VSTR Sn) reads the cache register (`fmov w, s` / `umov w, v.s[k]`). Neither flushes the cache any more.
- VLDR Dd loads straight from guest memory into a cache register (`ldr d, [x20, w, uxtw]`), and VSTR Dd stores from
  the cache register when Dd is cached. Before, both went through x0 and the register file, and flushed the cache.
  VLD1/VST1 of whole registers are LoadD/StoreD in the ARM64 frontend, and the lane and interleaved forms are register
  file words, so NEON structure loads and stores use the cache too.

This is the reference approach: Dynarmic's A32 register allocator keeps ExtReg (S/D) values in host vector registers
and writes them back at block end, and ARMeilleure maps A32 S/D registers onto V registers with lane insert/extract.
`Arm64CodeQualityTable`, all on vs all minus `scache`: "vfp single" (2 VLDR S, VMUL/VMLA/VADD/VMUL on odd and even S)
56.0 -> 52.0 host instructions per iteration, 92 -> 88 static words; "vfp dot" 43.0 -> 42.0, 80 -> 76. Inside long blocks
the saving per op is a store plus a reload (and no store-to-load forwarding stall on the narrow store and wide reload).
Tests: `Arm64SingleCacheMatchesInterpreter` (500 random blocks of mostly single-precision VFP over S0-S15, VMOV S/R both
ways, VLDR/VSTR S and D, NEON on the same D registers, FPSCR in and out of the Vita mode; `scache` x `vlazy` on/off
against the interpreter: 0 differences in 2,000 runs), `Arm64SimdCacheMatchesInterpreter`, two new encodings in
`Arm64AssemblerTests` (checked with the NDK's clang + llvm-objdump). Device A/B: `VITASHARP_NATIVE_A64_NOOPT=scache`.

**Undone links are a save-state load, not ongoing invalidation.** In the KZ run (kz_jitnaot A_0) all 6,746 undone
links appear between two report lines, then the count stays flat; UC shows the same pattern (15,937 at once). The cause is
`SaveStates` dropping the whole translation cache (`Code.Clear()`). Guest code is otherwise dropped only by cache
maintenance (ICIMVAU/ICIALLU), module load/unload and HLE stubs. Gameplay has no invalidation churn.

**Keeping the JIT across a state load** (the default since perf/precompgc2; `VITASHARP_LOAD_KEEP_CODE=0` drops
everything, as before; FIFA 13 on the phone: 123K blocks kept in 332 ms, GC 1,240 -> 906 ms per minute, 37.1 -> 39.2
fps). What is kept is what translating the state's code again gives: a translation is a function of the decoded
instructions (the frontend reads no other guest memory; `SaveStateKeepCodeTests`). `BlockCache.Revalidate`
runs after the state's memory and this build's HLE routines are in place. It decodes every cached block's start
again and keeps the block when the instructions are identical and every range its translation depends on (`_deps`:
superblock continuations, successors whose dead state it used) is an unchanged block. The rest is retired as an
instruction-cache invalidation would retire it (links and dispatch entries undone). A failed load still clears
everything. The references clear their whole cache on a state load: Dolphin clears the JIT when PowerPC state is
read, and PCSX2 resets the recompilers. Keeping unchanged code is the same range-exact invalidation they apply at run
time (Dolphin's per-range `InvalidateICache`, PCSX2's per-page protection), applied once at load by content
comparison. Tests: `CodeRevalidateTests` (unchanged blocks are the same objects after a load with the same code;
changed ARM and Thumb-32 code and a dependent block are dropped; a compiled x64 loop keeps its entry and runs again,
and after a load with another loop body the new code runs, not the old translation).

## Grouped page marks with data aborts through host faults (2026-12-16, `VITASHARP_JIT_FAULTMARKS=1`, off by default, ARM64 only)

**Why.** Stores through one base register share one dirty-page mark (`A64Opt.GroupMarks`), except in a title that registered a
data abort handler: a host fault can leave the block between two stores, so every store marked its own page.

**The change** (`Arm64Emitter.PlanMarks`, `GroupWithFaultExits`). In those blocks a group of three stores or more marks the pages
of its lowest and highest address after its last store: the pages the stores mark one by one, also for
`DirtyPages.MarkedNow`, which does not count the page after a marked one. The fault exit of an instruction inside the group
marks the stores made by then: those of the instructions before it (known at translation) and, for an STM or VSTM, its own first
one when the fault's address is past it (they go up in memory, so the others are in that page or in the faulting one).

**What stays the same.** Marks come after the data, so a sweep by another thread between a store and its mark finds the mark the
next time. Calls, exits, barriers and exclusives still end a group: a thread leaves the code, a state is saved and rewritten
code is announced only with every mark made. Without the key the code does not change (`Arm64DefaultCodeIsUnchanged`); the
key is part of the kept code's key (`CodeStore.OptionsText`).

Log and F8: the key is in `PERF measure keys` and in the `ARM64 code` modes; the hot block table of a capture
(`vitasharp-perf arm64-blocks`) says whether the capture ran with host-fault aborts and has the marks and stores of each block.

Tests: `NativeJitTests.Arm64FaultMarks.cs`. Not measured on a device yet.

## perf/jitvfp64 (2026-12-13): doubleword VFP accesses

On on Android only (until 2026-12-14 with a key, `VITASHARP_JIT_VFP64`), ARM64 only (read in `NativeArm64Compiler.Lower`); without it the code does not change
(`Arm64DefaultCodeIsUnchanged`).

**Why.** Each D register of VLDM/VSTM/VLDR/VSTR was two 32-bit accesses through general registers and two S entries of the
SIMD register cache, which the NEON op after it stored and loaded back as a Q register.

**The change.** The frontend emits `LoadD`/`StoreD`, as VLD1/VST1 already do (`ldr d`/`str d` between guest memory and the
cache).

**What stays the same.** Word alignment is enough (a D access at 4 mod 8 is an ordinary unaligned access in normal
memory). A D register crossing into an unmapped page aborts at that page's start: where guards replace host faults, the
last guard of the instruction is the one of its second word (`IrBuilder.LoadWordPair`). The dirty mark covers the page after
the marked one. After an abort in the middle of the instruction, what its own loads left in D registers and its stores in
memory is UNKNOWN in the ARM ARM and the instruction runs again. `VITASHARP_NATIVE_VERIFY=1` does not log `StoreD`: it
skips blocks with VSTM/VSTR of D registers while it is on.

Tests: `Arm64VfpDoublesUseOneAccessEach`, `Arm64WideVfpMatchesInterpreter`, `Arm64WideVfpDataAbortsMatchTheInterpreter`.
Not measured on a device yet.

## perf/bigjit-nflags (2026-12-13): guest flags in the host's NZCV

On on Android only, with the static registers below (until 2026-12-14 with the keys `VITASHARP_JIT_NFLAGS` and
`VITASHARP_JIT_SRA`); without it the code is the one described below, word by word
(`Arm64DefaultCodeIsUnchanged` hashes 1522 blocks against the code of 69f0b92d6). Pinned counters only.

**Why.** A guest compare at the end of a block cost a `cset` per flag and two `stp`, and the next block loaded the words
back, only because the cycle budget (`adds x28` + `b.ge`) and other compares of the emitter overwrite NZCV.

**The change.** NZCV holds the guest's N Z C V at every block entry and every way out (linked exit, shared tails,
epilogue). The trampoline loads them from the state last and the epilogue stores them first, so the dispatcher, the HLE,
save states, thread switches and the native verifier find them in `CpuState`. The budget is `add x28` + `tbz x28, #63`
(TBZ reaches 32 KB: a block of more than 8191 words is lowered again with a `tbnz` over a `b`), and the dispatch table and return
stack compare with `eor` + `cbz`/`cbnz`. Inside a block each flag's places are tracked (`FlagPlaces`): NZCV, a copy in
x25 (made with one `mrs` only before an instruction that overwrites flags still needed), the state (after a handler that
uses them), or a known 0 or 1; a flag temp becomes a register only when it is needed as a value. Two paths that meet
after a region that sets flags both bring them in x25. An instruction that can host-fault saves them first if it writes
NZCV itself, and the fault exit takes them from there. An exit does not bring flags its target overwrites first.
Deferred regions (`A64Opt.DeferRegions`) store the guest flags before their branch, as they do the static registers:
there the store is free, after the region it needs a register per flag (seed 3301, 600 blocks: 43 longer -> 5 with this
key alone, 50 -> 0 with the static registers too). A setter that keeps a flag (TST, TEQ, MOVS) before an exit that
brings all four costs up to four instructions to put the kept ones back into NZCV.

**Instructions that write NZCV and are not guest flags** (`Arm64Emitter.ClobbersHostFlags`): carry-ins of ADC/SBC, TST,
CmpEq, Select, register shifts, 64-bit adds, STREX, 16-bit VCVT to fixed point, VCMP and every handler call. The tests
check the words emitted for every other IR instruction (`AuditHostFlags`): a new lowering with a compare must be listed.

Device's mode (budget only), host instructions per iteration, default -> nflags | sra -> both: arm sum 31.1 -> 25.7 |
26.4 -> 21.0, arm cmp 26.1 -> 20.7 | 23.4 -> 18.0, arm max 34.2 -> 25.8 | 30.5 -> 22.1, thumb memcpy 44.1 -> 38.7 |
39.4 -> 34.0, vfp mat4 98.1 -> 92.7 | 93.4 -> 88.0, arm 2 callouts 54.1 -> 49.6 | 64.4 -> 59.9
(`Arm64NativeFlagsCostTable`). Not measured on a device yet.

**References.** FEX keeps the x86 flags in NZCV between blocks; Box64's NATIVEFLAGS does it inside a block.

## perf/bigjit-sra (2026-12-11): guest registers in host registers

On on Android only; elsewhere every block is the code described below. Only with pinned counters
(the device's mode).

**Why.** The code-quality table (`Arm64CodeQualityTable`) showed that a linked loop spends most of its host instructions
loading guest registers from the state at block entry and storing them at exit (`GetReg`/`SetReg` lowered to
`ldr`/`str` through x19): the "arm sum" loop took ~32 host instructions per iteration for 3 guest instructions.

**The change.** R0-R7 live in x5-x12 and R12-R14 (IP, SP, LR) in x13-x15 for the whole time the thread is in
generated code; R8-R11 stay in the state and are loaded and stored per block as without the key. With all fifteen
fixed (first version) one temp register was left with block counts and the spills made the loops longer than without
the key (arm sum 38.6 against 33.2 host instructions per iteration), so the eleven registers hot code uses most are
fixed and the temps keep x21-x25 and x27. The trampoline loads them after the memory base, the epilogue stores them
first, and the handler call (`CallHandler`, the only `blr` in blocks: interpreter, HLE, FP and vector slow paths)
stores the changed ones before the call and loads what is needed after (Callouts below),
so every reader of `CpuState.R` (callouts, the dispatcher, save states, thread switches, the debugger, interrupts, the
native verifier) sees them in the state. Linked blocks neither store nor load them. Host faults: the fault handler
only changes the pc to the block's fault stub, which ends in the epilogue (store), so the abort sees the registers of
the faulting instruction. Exclusives (`LDREX`/`STREX` handler calls) store and reload R0-R3. A host fault inside
one finds x5-x8 used as scratch, so its abort exit loads R0-R3 back from the state first. Under the key the
allocator has no caller-saved temps (x9-x15 are guest registers) and keeps x21-x25 (and x27 without block counts); a
`GetReg` value lives in the guest's register when nothing writes that register before its last use (no temp), and a
result whose first use is `SetReg(Rn)` is computed straight into Rn's register: ALU ops, ADDS/SUBS/ADCS/SBCS (one
instruction that reads its operands first) and loads (a load stopped by a host fault writes nothing). In blocks with
fault exits or guards no guest memory access may lie between such a result and its `SetReg`, since the exit stores the
registers its instruction started with. Scratch registers move to x0-x4/x16/x17.

Device's mode (budget only), host instructions per iteration without -> with the key: arm sum 31.1 -> 26.4, arm cmp
26.1 -> 23.4, arm max 34.2 -> 31.5, thumb memcpy 44.1 -> 39.4, thumb push pop 48.1 -> 38.4, arm struct 39.1 -> 34.4,
vfp mat4 98.1 -> 93.4. A loop with two callouts gets longer (54.1 -> 76.4, ~11 host instructions per handler call:
the eleven fixed registers are stored before and loaded after every `blr`).

Callouts (2026-12-13). x5-x15 are caller-saved, so any C# call destroys them. `Arm64Emitter` keeps two masks of the
fixed registers while it lowers straight-line code: `_newerThanState` (written since they were last stored; all of them
at a block's entry and at a label, where what the code before left in them is not known) and `_onlyInState` (a call
destroyed the host register and nothing has needed it since). A callout stores the first set and leaves all eleven in
the second; a register is loaded when a `GetReg` reads it (with the other half of its pair, the same one instruction),
not at all when it is written first, and all that are left are loaded before a label, branch, exit, guard, fault mark
or exclusive, so code that can leave the block always finds every register in its host register. That holds for every
handler: after one that writes guest registers the state is the truth and the loads read it. The abort exit of a
callout loads all eleven from the state before the abort path, whose epilogue stores them. A handler path that merges
with inline code (an FP op without `fpentry`) still loads everything at once. Per iteration of a loop (registers stored
+ loaded, `Arm64StaticRegsCalloutKeepsOnlyWhatIsNeeded`): one callout 11 + 11 as before; two with an add between them
22 + 22 -> 11 + 13 (83.5 -> 73.5 host instructions); two with two constants set between them 22 + 22 -> 11 + 9 (80.5 ->
67.5); one SIMD callout and two MRS 33 + 33 -> 12 + 15 (163 -> 142, 120 without the key).
The floor is one store and one load of all eleven per run of callouts (12 instructions): the registers the block does
not touch still hold guest values that the call destroys, so "arm 2 callouts" stays at 64.4 host instructions per
iteration in the device's mode (54.1 without the key). Going below needs guest registers in callee-saved host
registers, or one call for a whole run. Deferred regions (`A64Opt.DeferRegions`) store the fixed registers before
their branch (a move) instead of on both paths, which made 162 of 1200 fuzzed blocks longer with the key (now 34
shorter, 7 longer). `Arm64BlockCost` compiles with the key like the device. Device's mode with the key: arm 2 callouts
77.4 -> 64.4 (54.1 without the key: one store and one reload per run remain), arm max 31.5 -> 30.5; the rest unchanged.

**References.** Box64 and FEX map guest registers to fixed host registers in the same way (static register
allocation): state traffic only at the boundaries to the emulator. They map all of them because AArch64 has room for
x86's 16 GPRs next to their own pinned registers; here four pinned registers (state, memory base, budget, dirty table
or counters) and seven scratch registers leave too few temps for all fifteen ARM registers. Dynarmic's A32 backend allocates per block and
loads/stores at block edges (as VitaSharp's default path does); its register cache is local to a block.


## perf/android-jit (2026-11-09): hot-code size on the phone

Branch `perf/android-jit` (from main 9f21653). Not merged, not pushed. x64 output unchanged (ARM64 compiler only).

**Why.** simpleperf of Killzone's game thread on the Redmi (device lab, staircase scene, mono-aot-llvm APK of
06/11, `VITASHARP_NATIVE_MAP`): generated code 54% of the thread's samples, VitaSharp.Core 22%, Mono/libc/stubs outside
the arena ~20%. `simpleperf stat`: IPC 0.49, 60 L1I refills and 10 iTLB refills per 1,000 instructions, 17 branch
mispredictions per 1,000. The samples are flat: 50% of the JIT samples fall in 932 blocks (600 KB of code over 579
pages), 80% in 3,585 blocks (1.7 MB over 1,613 pages), far beyond the A76's 64 KB L1I. Code size is the lever, not
instruction latency. Hot code by category: dirty-page marks ~19% (6 instructions after every guest store), state
loads/stores ~25% (D registers of VFP code included), exits/accounting ~10%. Analysis scripts: simpleperf's
`simpleperf_report_lib` (NDK) for raw sample addresses, the native map for block attribution, capstone to classify.

| `VITASHARP_NATIVE_A64_NOOPT` name | Change |
|---|---|
| `succ` | Static exits skip storing registers/flags their target block overwrites before reading (`StateLiveness`: the target decoded from the process's space, its IR scanned; the target's range becomes a dependency of the block, `Block.Deps`). Blocks with a core callout keep every store. Patched exits store R15 only on their dispatcher paths (`StateLiveness.ColdPc`), the tier-up and FPSCR exits store the block's own pc. Off with the verifier or probes. |
| `count` | Blocks keep only the cycle budget (x28): no block/instruction counters (`VITASHARP_NATIVE_COUNTERS=1` keeps them for the PERF line). x26 holds the dirty-page table base, x27 is a temp; dirty marks become `lsr; ldrb [x26, x16]; cbz` with the set out of line (3 inline instructions instead of 6). |
| `group` | Stores through one base at constant offsets spanning < 4 KB in straight-line code share one mark after the last (the sweep treats a marked page's next page as written). |
| `fence` | A DMB right after another with no memory access between is dropped. |
| `fpentry` | Blocks with scalar VFP check FPSCR[25:16] once at entry (VMSR ends a block); FpOps then have no handler path, are not call sites, and take operands from the SIMD register cache (D registers and even S registers; double results cached). Another mode: the block returns before running (`TierUpRequest = 2`) and the dispatcher interprets it once. |
| `stub` (extended) | The unlinked path of a patched exit is out of line too: one B word behind the site. |
| `vlazy` | The SIMD register cache is write-back: VecOp and inline FpOp results stay dirty in v18-v31 until a branch, label, call, exit, eviction, partial rewrite or another access to the register file in memory (`str d` was 4.6% of the game thread's hot JIT code). |
| `assoc` | With `packed`: the indirect-exit table is two-way set associative (most recent block in the first way), so colliding hot targets stop sending each other through the dispatcher (the game thread returned to it ~1,000 times per frame through table misses). |
| `chain` | Superblocks: a block ending in a conditional direct branch (B<c>, B<c>.W, CBZ/CBNZ) is translated with the already-executed blocks of its not-taken path (up to 4 blocks / 128 instructions); taken paths exit, each exit charges the cycles up to it (IR exit Imm4), the continued blocks are dependencies. |

**Measured on the phone** (device lab, 50f7ddf dev APK: `succ`, `count`, `group`, `fence`; Killzone staircase, 3
alternating pairs against `VITASHARP_NATIVE_A64_NOOPT=succ,count,group,fence`, 30 s windows): game thread 24.2 vs
26.6 ms/frame (median, -9%); host time in generated code on the game thread 14.8-15.9 vs 16.4-18.8 ms/frame, JobSched
32-42 vs 34-51; `simpleperf stat` on the game thread: 49 vs 52 L1I refills per 1,000 instructions, and the same work
in fewer instructions. Display unchanged (12 fps median in both): that day's main was bound by the GPU worker's fence
wait, not the game thread. `fpentry`, `packed` and the out-of-line unlinked exits (f6eacd7) came after this run.

**Measured on NativeAOT** (b760002 = everything above + perf/android-gpu ebfe72c, device lab, Killzone slot-1 route,
order A B D D B A; A = all on, B = `NOOPT=chain,vlazy,assoc`, D = `NOOPT=succ,count,group,fence,fpentry,packed,chain,vlazy,assoc`):
game thread 15.9/16.0 (A), 18.3/17.1 (B), 20.4/18.4 (D) ms per frame; host time in generated code on the game thread
21.4/21.9, 21.2/20.6, 24.6/23.3 ms; native entries per frame 1,800/1,789, 2,297/2,184, 2,163/2,010. JobSched and Havok
(A55) within the noise in this series (29-38 ms each). Display: GPU-bound (~43 ms, 51 ms in the first two runs) with
bimodal frames (2-3 vs 6-8 vblanks, the transfer phase); A had more slow frames than D in this series, so fps needs a
D A D A confirmation.

Tests (Unicorn sandbox, fast suite): `Arm64DeadSuccessorStoresMatchInterpreter` (random blocks + random successors run
native then interpreted vs both interpreted; 2,110 stores dropped, 0 differences), `Arm64SuperblocksMatchInterpreter`
(ARM and Thumb, state and charged cycles), `Arm64GroupedDirtyMarksCoverStores`
(every written page marked or after a marked page; 384/400 blocks shorter), `Arm64BudgetOnlyCounters`.

## perf/a64-regalloc (2026-10-31): guest state across regions, exit stubs

Branch `perf/a64-regalloc` (from main b8d2331). Not merged, not pushed; x64 output
unchanged (the frontend option is off for it). Two more `VITASHARP_NATIVE_A64_NOOPT` names:

| Name | Change |
|---|---|
| `cond` | Conditional instructions that fall through (not the block's last, not a branch) keep the dirty cached guest state across their region (`ArmFrontend.DeferRegions` -> `IrBuilder.BeginCond(defer)`): slots the region leaves alone stay dirty on both paths, so flags a later instruction supersedes are never materialised (CSETs + STPs gone); slots the region writes get their old value stored before the branch (inserted when the region closes); a flush inside the region (core callout) hoists the pending stores there, exactly as before. |
| `stub` | Exits end in tails shared by the block: one `str LastExitSlot; ldr; br epilogue` per block (plus `mov x16, xzr` for indirect exits, aborts, tier-up); a patched exit keeps only accounting, checks, the patch site and `ldr x16, =slot; b slotpath` in line, its window/link-break return goes after the block's code; the abort path is omitted when the block makes no handler call. No new instruction forms (B, CBZ X, ORR X already tested). |

The sandbox now builds the device's patch-site layout (`PatchLinks`); tests link through the slots, so the unlinked
site is executed (`B +1`, then the slot path): with `stub` that path has one more B, which is the +1.0 below. On the
device a linked exit runs the patched B and never reaches it, so linked execution is unchanged by `stub`.

`Arm64CodeQualityTable`, all on, host instructions per iteration (per guest instruction) and static words, before
(main b8d2331 + the sandbox patch layout) -> after:

| Block (guest) | before | `cond` + `stub` | words before -> after |
|---|---|---|---|
| ARM sum (4) | 32.9 (8.2) | 33.9 (8.5) | 62 -> 54 |
| ARM add, cmp, blt (3) | 27.9 (9.3) | 28.9 (9.6) | 60 -> 52 |
| ARM max, movgt region (5) | 40.0 (8.0) | 37.0 (7.4) (`cond` -4.0) | 72 -> 60 |
| Thumb ldmia/stmia (4) | 62.9 (15.7) | 63.9 (16.0) | 104 -> 96 |
| Thumb ldrb/strb (5) | 38.9 (7.8) | 39.9 (8.0) | 72 -> 64 |
| NEON vmla (7) | 58.9 (8.4) | 59.9 (8.6) | 96 -> 88 |
| Two VQSHL callouts (4) | 53.9 (13.5) | 54.9 (13.7) | 94 -> 90 |
| VFP dot (6) | 50.9 (8.5) | 51.9 (8.7) | 114 -> 110 |

Code size -4% to -17% on these blocks (each exit -4 words, the abort path -5 when unused, +3..7 shared per block).
`Arm64DeferredRegionsMatchInterpreter` (600 random blocks of 4-28 ARM instructions: conditional data processing with
and without S, conditional LDR/STR, conditional MRS/MSR APSR core callouts, VQSHL SIMD callouts, conditional branches;
`cond` on and off against the interpreter): 0 differences, 52 blocks shorter, 13 longer (fewer STP pairs when the
deferred stores are not adjacent).

Not done: a fixed guest -> host register mapping across linked blocks. AArch64 has 10 callee-saved GPRs; x19/x20 hold
state/memory base and x26-x28 the pinned counters, so at most 5 guest registers could be pinned, and only by giving up
every callee-saved temp (temps live across callouts would then spill). Within a block the IR builder already keeps
guest registers in temps (loads at first use, stores only at exits, callouts and, before `cond`, conditional regions).
What a mapping would save per linked block is the entry loads and register stores (about 6 of ~29 host instructions on
ARM sum); the flags need CSET + STP regardless (the accounting ADDS clobbers NZCV). Measure `cond`/`stub` on the phone
first.

**Measured on the phone (27/11, FIFA 13 gameplay, simpleperf 20 s + `VITASHARP_NATIVE_MAP`).** Of the generated-code
samples, accesses to the guest state (x19) are 30% on the game's main thread and 37% on its render thread, but most of
them sit on the first word of a block: 14% (main) and 22% (render) of all generated-code samples fall on word 0, which
is the entry stall of the branch into the block (instruction fetch: L1I/iTLB, sampled with skid on the block's first
instruction, usually a state load), not the load itself. State accesses inside blocks are spread out (SP 4%, r0 2%, LR
1%, flags 1.5%). A fixed mapping of the five registers the callee-saved budget allows would remove part of those ~15%,
not the entry stalls; code size and layout (fewer, denser blocks on the hot path) are the bigger lever, as on Killzone.

Design for a fixed mapping, if it is done (Box64/FEX map x86 GPRs statically to host registers; Dynarmic's A32 keeps
the state in memory and allocates per block, as here):
- Pin the guest registers with the most accesses (SP, LR, r0-r2 in the profiles) in x21-x25 for the whole run of native
  code: the trampoline loads them from `CpuState` on entry and the epilogue stores them back, so the dispatcher, HLE
  calls, the interpreter and the callouts keep reading the state in memory (store before every callout and HLE call,
  reload after; data abort and fault exits store them with the rest of the instruction's state).
- `GetReg`/`SetReg` of a pinned register become register moves (the IR keeps its slots; the emitter maps the slot to its
  host register), static exits store nothing for them, linked blocks need no entry loads.
- Cost: x21-x25 stop being temps that survive callouts (temps live across a callout spill), so blocks with callouts
  (NEON/VFP handler paths) get slower; measure with a `NOOPT` switch on the phone before keeping it.
- Equivalence: the `Arm64*MatchInterpreter` matrices in the sandbox and under qemu, plus a test that runs a chain of
  linked blocks with a callout and an HLE call in the middle and compares the state with the interpreter.

### Device plan
1. `VITASHARP_NATIVE_VERIFY=1` session, `--speed=0.25`, Knightin'+ and Devious Dungeon to gameplay: 0 mismatches
   expected (the verifier covers both: `cond` changes the IR inside a block, `stub` the exit paths it runs through).
2. fps A/B, Devious Dungeon town: default vs `VITASHARP_NATIVE_A64_NOOPT=cond,stub`, then each name alone; note the
   PERF line's code bytes (stub) and busiest-thread ms/frame.
3. On a difference or crash: bisect with `=cond` / `=stub`.

## perf/arm64-jit (2026-10-30): ARM64 code quality

Branch `perf/arm64-jit` (from main 4dbe06c, main 241ad19 merged). Not merged, not
pushed. Work-plan item "Ajuste do JIT nativo ARM64" (Android, "Velocidade nativa no celular"). Everything here is counted
in the Unicorn sandbox; **falta medir no aparelho** (Redmi Note 14, Helio G99: 2x Cortex-A76 + 6x A55). The x64 backend
is untouched (no x64 file changed; the IR and frontend are unchanged).

### What changed (each one a commit and a switch)
`VITASHARP_NATIVE_A64_NOOPT=all` or a comma list of the names below turns optimisations off (`Arm64Emitter.A64Opt`,
read once at startup; `Arm64Emitter.Opts` in tests).

| Name | Change |
|---|---|
| `pin` | Block accounting in pinned registers: x26 = NBlocks, x27 = NInstr, x28 = CycleAcc - CheckWindow, loaded by the trampoline and stored back by the epilogue (`Runtime.PinnedCounters` carries the trampoline's mode, so blocks and trampoline always agree). An exit is `add x26; add x27; adds x28, #cycles; b.ge ret` instead of three memory read-modify-writes plus a load and compare of the window. The link slot address is loaded first (it is also the return path's LastExitSlot), the link target right after the accounting. Callee-saved temps drop from 8 to 5 (x21-x25). Linked static exit: 18 -> 10 instructions, 10 -> 3 memory accesses. |
| `backedge` | Static exits to a guest address above their block's start skip the LinkBreak load + CBNZ: every cycle of linked blocks has an exit to an address at or below its block's start, which keeps the check (forward chains end by themselves). Indirect exits keep it. |
| `fuse` | CondBranch tests the host NZCV when every flag its condition reads is a temp of the AddC/SubC/TestNZ whose ADDS/SUBS/ADCS/SBCS/TST last set them and only flag-neutral ops (state moves, plain ALU, loads/stores) were lowered since: one B.cond on the inverse condition (ARM32 and ARM64 condition codes coincide). HI/LS/GT/LE 5 -> 1 instruction, GE/LT 2 -> 1, the rest 1 -> 1 without the CSET dependency. The flag temps are still stored (live out). |
| `pair` | Two consecutive 32-bit state stores/loads of adjacent fields as STP/LDP: the flushes are runs of R0..R15 then N Z C V (which follow R15), so the four flag stores become two STPs and R15 pairs with N. |
| `vcache` | Guest D/Q registers stay in v18-v31 between VecOps of a straight-line region, write-through (results still stored, the register file always current): only reloads disappear. Entries die when their bytes are written another way (StoreState of an S register, LDP/STP pairs, LoadD), at labels and callouts; FpOp keeps them and reloads them on its handler path (which clobbers v16-v31). Accumulating ops rewrite the cached destination in place. |
| `fpcr` | After a callout FPCR stays in the host mode until an op that needs the guest mode (FpOp, VecOp, labels, branches, exits): a run of callouts pays one MSR pair instead of one per call. FpOp's handler path still restores at once. |
| `fpcheck` | VFP fast-path FPSCR check `ubfx w16, w16, #16, #10; cmp w16, #0x300` (4 instructions instead of 6: the old mask is not a logical immediate). Bit 19, reserved on the Vita, is included: when set the op takes the handler, which is always exact. |
| `lit` | Stored constants that need MOVZ + MOVK (every R15 value of Vita code, constant addresses) come from the literal pool with one LDR W. |
| `dirty` | The dirty-page mark after a guest store (DirtyPages is on by default) shifts the address temp's own register instead of copying it to x0 first. |

### Instructions executed per loop iteration (`Arm64CodeQualityTable`)
Loop blocks linked to themselves through their link slot, 40 iterations, host instructions counted by a Unicorn code
hook over the code arena (trampoline/epilogue amortised: the ".7"), divided by the iterations; each switch alone and all
together, every run compared with the interpreter.

| Block (guest instructions) | none | pin | backedge | fuse | pair | vcache | fpcr | fpcheck | dirty | lit | all | per guest instruction none -> all | static words none -> all |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| ARM sum: ldr post-index, add, subs, bne (4) | 42.7 | 35.0 | 42.7 | 42.7 | 39.7 | 42.7 | 42.7 | 42.7 | 42.7 | 42.7 | 31.9 | 10.7 -> 8.0 | 86 -> 58 |
| ARM add, cmp, blt (3) | 38.7 | 31.0 | 38.7 | 37.7 | 36.7 | 38.7 | 38.7 | 38.7 | 38.7 | 37.7 | 26.9 | 12.9 -> 9.0 | 82 -> 56 |
| ARM max: ldr, cmp, movgt, subs, bne (5) | 55.8 | 48.1 | 55.8 | 51.8 | 51.8 | 55.8 | 55.8 | 55.8 | 55.8 | 54.8 | 39.0 | 11.2 -> 7.8 | 102 -> 68 |
| Thumb ldmia/stmia 4 regs, subs, bne (4) | 79.7 | 72.0 | 79.7 | 79.7 | 74.7 | 79.7 | 79.7 | 79.7 | 75.7 | 78.7 | 61.9 | 19.9 -> 15.5 | 134 -> 100 |
| Thumb ldrb/strb, adds, cmp, blt (5) | 50.7 | 43.0 | 50.7 | 49.7 | 48.7 | 50.7 | 50.7 | 50.7 | 49.7 | 49.7 | 37.9 | 10.1 -> 7.6 | 98 -> 68 |
| NEON vld1, vmul, vmla, vadd .f32 q, vst1, subs, bne (7) | 75.7 | 68.0 | 75.7 | 75.7 | 72.7 | 71.7 | 75.7 | 75.7 | 73.7 | 74.7 | 57.9 | 10.8 -> 8.3 | 126 -> 92 |
| Two VQSHL callouts, subs, bne (4) | 66.7 | 59.0 | 66.7 | 66.7 | 64.7 | 66.7 | 62.7 | 66.7 | 66.7 | 66.7 | 52.9 | 16.7 -> 13.2 (MSR FPCR 4 -> 2) | 122 -> 90 |
| VFP vldr, vmul, vadd, add, subs, bne (6) | 64.7 | 57.0 | 64.7 | 64.7 | 62.7 | 64.7 | 64.7 | 60.7 | 64.7 | 63.7 | 49.9 | 10.8 -> 8.3 | 140 -> 110 |

About -25% host instructions on these blocks; the memory accesses drop more (pin: 7 per exit; vcache: one load per reused
SIMD operand). `backedge` does not show on self-loops (their exit is a back edge); it saves 2 instructions and a load on
every forward linked exit. What is left per conditional block exit: the four CSETs + two STPs of the live-out flags, the R15
stores (the frontend stores the fall-through R15 before the conditional region and the taken path stores it again) and
the link-slot double load.

### Verification
- Encodings: every new instruction form (pinned-counter ADDS/ADD/SUB/LDR/STR, STP/LDP W, UBFX/CMP, LDR W literal, vector
  MOV/LDR/STR/arithmetic on v18-v31) is in `Arm64AssemblerTests`, checked against GNU as 2.40 (binutils-aarch64-linux-gnu
  unpacked in WSL with `apt-get download` + `dpkg -x`, ~3 MB, no root).
- The sandbox now clobbers the caller-saved registers (x1-x17, v0-v7, v16-v31, upper halves of v8-v15) after every
  callout, like a real AAPCS64 callee: before, code that wrongly kept a value in them across a handler call passed in
  Unicorn (found while writing the SIMD cache: the reload after FpOp's handler path was untested).
- New tests (fast suite): `Arm64FusedConditionsMatchInterpreter` (9 flag setters x 14 conditions at the flag edges, fused
  and not), `Arm64VfpModeCheckEdges` (each FPSCR bit 15-31 flipped), `Arm64SimdCacheMatchesInterpreter` (blocks of 6-16
  instructions over D0-D7: NEON, VFP in and out of the Vita mode, VMOV core/S, VLDR/VSTR, conditional VFP, MRS/MSR and
  VQSHL callouts; cache and lazy FPCR in all four combinations), `Arm64LinkBreakOnBackEdges`, `Arm64CodeQualityTable`
  (every switch position against the interpreter). Mutations caught: no SIMD-cache invalidation on S stores, no reload
  after the FpOp handler, no guest-FPCR restore before vector ops.
- The existing ARM64 tests (random blocks incl. spill stress, VFP, every NEON class, exclusives, links/dispatch table)
  run with all optimisations on.
- `VITASHARP_NATIVE_VERIFY=1` covers everything inside a block (fusion, pairs, SIMD cache, lazy FPCR, literals) and the
  pinned counters (the verifier runs blocks through the trampoline with CheckWindow 0); it does not chain, so `backedge`
  is covered only by the test above and game runs.

### Device plan (serial, when the phone is free)
1. `VITASHARP_NATIVE_VERIFY=1` session (`config/env.txt`), `--speed=0.25`, Knightin'+ and Devious Dungeon to gameplay:
   expect 0 mismatches in blocks with NEON/VFP ops (shared-counter mismatches of multi-threaded games are known noise).
2. fps / CPU A/B on the same scene: default build vs `VITASHARP_NATIVE_A64_NOOPT=all` (Knightin'+, Devious Dungeon, F1
   2011), PERF lines (busiest guest thread ms/frame, host time in native code).
3. If anything differs or crashes: bisect with `VITASHARP_NATIVE_A64_NOOPT=pin`, `=fuse`, ... one name at a time.

### On the device (branch perf/android-phone, 31/10/2026, Redmi Note 14)
- `VITASHARP_NATIVE_VERIFY=1`: Knightin'+ 25.2 M block runs, Devious Dungeon 19.8 M, **0 mismatches** (0 in NEON/VFP
  blocks). No bisection needed.
- Where the time went (simpleperf with `<profileable android:shell="true">`, `--app`, the unstripped AOT images of a
  `-p:_AndroidAotStripLibraries=false` build; `VITASHARP_NATIVE_MAP=file` maps the anonymous code arena to guest blocks):
  Devious Dungeon's Unity main thread was 61% generated code, 18% `VitaSharp.Core` (the HLE round trip: 5,100
  lwmutex/TLS calls per frame), 7.6% Mono's GC transition, 4.8% `clock_gettime`; IPC 0.65 with 33 M L1i and 21 M dTLB
  misses per second (no transparent huge pages on Android). Samples spread over thousands of blocks (no hot loop).
- Changes, each measured on the phone (Devious Dungeon town, fps): HLE calls handled inside `CpuCore.Run` (27-30 -> 35),
  no GC transition on Mono (`SuppressGCTransition`, -> 37), resume through the dispatch table after an HLE call and
  republish of evicted table entries (-> 45), linked exits patched into direct `B` (`patch`, 64K -> 256K table entries),
  SVC callouts (`VITASHARP_NATIVE_HLE_CALLOUT`, native entries 6,400 -> 1,500 per frame, -> 50-51), and the
  `mono-aot-llvm` runtime (-> 52). The desktop runs the same guest work (2.6 M cycles, 380 K blocks per frame) at 60.
- Still to do: the remaining gap is the generated code itself (per-block state loads/stores and flag materialisation,
  i-cache footprint: 9 MB of code for 188 K guest instructions); cross-block register allocation and smaller exit
  stubs are the next steps.

## perf/jit-complete (2026-10-29)

Branch `perf/jit-complete` (from main 9ffaa48). Not merged, not pushed.

### Coverage added (both backends: the work is in the shared frontend or has an ARM64 twin)
- Media instructions in plain IR (`Native/ArmFrontend.Media.cs`, no new IR ops, so x64 and ARM64 lower them alike), ARM
  and Thumb: SMULxy/SMLAxy/SMULWy/SMLAWy/SMLALxy, SMUAD/SMUSD/SMLAD/SMLSD/SMLALD/SMLSLD, SMMUL/SMMLA/SMMLS (+R),
  S/Q/SH/U/UQ/UH ADD16/ASX/SAX/SUB16/ADD8/SUB8 with GE, SEL, QADD/QSUB/QDADD/QDSUB, SSAT/USAT(16), PKH, USAD8/USADA8,
  UMAAL (Thumb), SXTB16/UXTB16 (+A), ARM-state SDIV/UDIV. Q is ORed into `CpuState.Q`, GE stored to `CpuState.GE`;
  operands the handlers read as the raw R15 use the cached R15 (same value). Only PC destinations stay callouts.
- VLD2-4/VST2-4 multiple structures in plain IR (loads build each destination word from its elements; stores go element
  by element in the handler's order). Single lane and all lanes were already inline.
- VSHL (register) 64-bit lanes: x64 in GPRs (two lanes), ARM64 SSHL/USHL d (ARM64 also gets 8/16-bit lanes; x64 keeps
  those as callouts, no variable 8/16-bit SSE shifts).
- New VecKinds: `MullI` (VMULL.S/U8/16/32, VMULL.P8, VMLAL, VMLSL), `Cls` (VCLS), `Qmovn` (VQMOVN.S/U, VQMOVUN; x64 uses
  packs for 16/32-bit sources and GPRs for 64-bit ones; ARM64 SQXTN/UQXTN/SQXTUN). `Arm64Assembler.V3Diff`; every new
  ARM64 encoding checked against GNU as 2.40 (`Arm64AssemblerTests`).

### Callouts executed per run, before -> after
| Scenario | before (main 9ffaa48) | after |
|---|---|---|
| mania_boot | 122.8M (T32_Mul.SMLABB 120.9M, VLD4/VLD2 multiple 1.06M, T32_Parallel/T32_Misc 0.74M) | 5K (LDREXB/STREXB) |
| dd_boot | 2.85M (T32_Parallel 2.56M, VLD4/VST2/VLD2 multiple 0.29M) | 0 |
| kz_skin | 0.20M (VSHL.reg.U64 0.14M, VMULL.U 0.05M) | 6K (VMLA.F32 tininess slow paths) |
| uc_walk | 0.35M (VSHL.reg.U64 0.35M) | 0 |

### Compile cost
`BackendStats` now carries per-phase times (`CompilePhases`: frontend, passes, register allocation, lowering, encoding,
install), printed in the backend summary. Changes: the x64 fast encoder (`X64Emitter.Encode.cs`: each instruction encoded
once with a reused Iced `Encoder`, label branches short/near by layout iteration, fallback to Iced's BlockEncoder for
anything unexpected; `FastEncoderMatchesIced` compares both on 1500 blocks), per-thread reuse of the IR block/builder,
liveness and linear-scan buffers, no closures in the frontend switch, `AggressiveOptimization` on the hot compile
methods (tier-0 code dominated the first thousands of blocks).

Benchmark (`CompileCostBenchmark`, Slow; corpus of 17,730 real blocks recorded with `VITASHARP_NATIVE_CORPUS` in Sonic
Mania, Devious Dungeon and Killzone, replayed with `VITASHARP_BENCH_CORPUS`; idle thread, 7 rounds):

| | x64 before | x64 after | ARM64 before | ARM64 after |
|---|---|---|---|---|
| steady (median of rounds) | 19.4 us/block | 9.8-10.3 us/block | 6.0 us/block | 4.2 us/block |
| cold (first round, tier-0 compiler code) | 74 us/block | 35 us/block | 12.4 us/block | 10.8 us/block |
| allocated per block | 22.8 KB | 1.6 KB | 12.6 KB | 2.0 KB |

x64 steady split after: frontend 0.7, passes 0.2, allocation 1.2, lowering 2.7, encoding 4.3 us (Iced's encoder itself is
the largest remaining part). In-game (wall time on the JIT workers, contended with the emulation threads):
mania_boot 151 -> 96 us/block, dd_boot 93 -> 45, kz_skin 119 -> 61, uc_walk 122-144 -> 49-100 (the old ~188 us figure was also wall time).

### Measured and rejected: NEON register pinning, compare + branch fusion
Data: `VITASHARP_NATIVE_COUNTERS=1` (x64 blocks count executed VFP/NEON ops and conditional branches; PERF cycles lines),
the PERF cycles lines' new "host time in native code", and `NeonRegisterFileBenchmark` (128-op blocks: a dependent
VADD chain through q0 against eight independent chains).
- Uncharted main thread: 140K VFP/NEON ops and 243K conditional branches per frame, 4.4 ms/frame in native code; each
  worker 70K ops, 1.1 ms. Killzone main: 98K ops, 151K branches, 4.2 ms.
- A dependent chain costs 1.54 ns/op (VADD.I32) against 0.32 ns for independent ops: keeping the register in an XMM
  register could save at most ~1.2 ns per *dependent* op (store-forwarding latency); float ops (3.8 ns dependent) are
  dominated by the explicit flush/default-NaN fix-ups, which pinning does not remove. Upper bound for Uncharted's main
  thread: 140K x 1.2 ns = 0.17 ms/frame (4% of its native time, ~1% of process CPU), less in reality since most ops are
  not chained through one register. Compare + branch fusion would remove a `test`/`cmp` of materialised flags per
  conditional exit (the flags still have to be stored, they are live-out): about 0.1 ms/frame for 243K branches.
- Both games are paced/vsync-bound (UC 30/60, KZ 30 fps), so neither change can move fps; CPU savings would be ~1%.
  Not implemented. Cheaper per-block exit accounting (three memory read-modify-writes per block, 200-350K blocks per
  frame on the busiest threads) would be the bigger lever if generated-code time ever matters.

### Verification
- New fuzz: `NativeMediaQuick`/`Arm64MediaQuick` (fast) and `NativeMediaMatchesInterpreter`/`Arm64MediaMatchesInterpreter`
  (Slow: 40,000 x64 and 15,000 ARM64 blocks per state) with operands at the saturation/overflow edges, Q and GE compared,
  and every block required to compile without callouts; NEON class `ThreeDiff` (VMULL/VMLAL/VMLSL/P8) in the x64 and
  ARM64 NEON fuzz (quick and Slow), Thumb LoadStore on ARM64, `NewNeonFormsAreInline`. ARM64 code runs in Unicorn's
  AArch64 model (`Arm64Sandbox`). A mutation (wrong overflow shift in SMLAD) was caught at once.
- Slow variants for the new ops, run alone once at the end (1.8 h, 50 tests): x64 and ARM64 media (40,000 / 15,000 blocks per state), every NEON class on x64 and ARM64 (2,000-6,000 blocks each, ThreeDiff included), native NEON vs Unicorn, the random-block differentials on both backends: 0 native/interpreter differences. One interpreter-vs-Unicorn difference: VTRN.32 with d == m (UNPREDICTABLE; QEMU swaps, the handler duplicates), reached because the new NEON class shifted the random sequence; VTRN/VUZP/VZIP with d == m are now filtered like the other UNPREDICTABLE forms (`CpuFuzzTests.IsUnpredictable`), and the test passes.
- Fast suite (`Category!=Slow`): 987/987 in 5 min, build with 0 warnings.

### Performance (default 333 MHz, one emulator at a time, affinity 4 cores, BelowNormal, other agents active)
| Scenario | fps (whole run) before / after | steady fps | p99 frame interval ms | process CPU ms/frame | busiest guest thread ms/frame |
|---|---|---|---|---|---|
| mania_boot | 37.3 / 44.0 | 55.0 / 55.2 | 93.7 / 28.2 | 11.3 / 10.2 | main 5.28 / 5.11, pthread 2.33 / 1.87 |
| dd_boot | 49.8 / 50.4 | 60.0 / 60.0 | 17.3 / 17.2 | 14.0 / 12.9 | Unity main 5.55 / 5.00 |
| kz_skin | 27.8 / 28.7 | 30.0 / 30.0 | 91.2 / 35.0 | 30.9 / 30.3 | killzone_vita 11.94 / 11.73 |
| uc_walk (back to back) | 35.0 / 35.3 | 36.5 / 36.6 | 35.3 / 33.7 | 17.4 / 17.0 | ProjectUncharted 5.64 / 5.39 |

PERF cycles (guest code M cycles/frame) are unchanged, as expected: the cycle model charges the same instructions, only the
host cost changes. The Sonic Mania menu dip (frames ~1100-1600: 36-52 fps, average 39.1 before / 38.8 after) is not
caused by the CPU backend: 121M SMLABB callouts went inline and the menu frame rate did not move (the work plan item
stays). The first uc_walk "after" run in the batch measured 31.1 fps / main 5.67 ms with other agents loading the
machine; the back-to-back rerun above is the comparison.

## perf/neon-jit (2026-10-22)

Branch `perf/neon-jit` (worktree a local worktree), merged with main 23efe56. Not merged into main, not
pushed.

### What is inline now
- `Native/ArmFrontend.Neon.cs` + `Native/X64Emitter.Neon.cs` (one `IrOp.VecOp` per instruction on the register
  file, SSE2-SSE4.1; AVX2 only for VSHL.reg.32, FMA for VFMA/VFMS, F16C for f16 conversions; every kind is checked
  with `X64Emitter.SupportsVec`, so older hosts fall back to callouts):
  - three-same: bitwise, VADD/VSUB, VMUL/VMLA/VMLS int, VCEQ/VTST/VCGT/VCGE, VMAX/VMIN, VABD/VABA, VHADD/VRHADD/VHSUB,
    VQADD/VQSUB (QC), VPADD/VPMAX/VPMIN, VQDMULH/VQRDMULH.16 (QC), VSHL.reg.32, and the f32 forms VADD/VSUB/VMUL/VMLA/
    VMLS/VFMA/VFMS/VABD/VPADD/VCEQ/VCGE/VCGT/VACGE/VACGT/VMAX/VMIN/VPMAX/VPMIN/VRECPS/VRSQRTS;
  - by scalar: VMUL/VMLA/VMLS .I16/.I32/.F32;
  - shifts: VSHR/VSRA/VRSHR/VRSRA, VSHL/VSLI/VSRI (all sizes incl. 64), VSHRN/VRSHRN, VQ(R)SHRN/VQ(R)SHRUN from 16/32-bit
    lanes (QC), VSHLL/VMOVL;
  - two-register misc: VREV16/32/64, VCNT, VCLZ, VMVN, VPADDL/VPADAL, compares with zero (int and f32), VABS/VNEG,
    VSWP/VTRN/VUZP/VZIP, VMOVN, VSHLL (max shift), VCVT f16<->f32, VRECPE/VRSQRTE (f32 and u32: lookup tables generated
    from the handlers' own estimate functions, so the ARM ARM tables are reproduced bit for bit), VCVT int<->f32;
  - VEXT, VTBL/VTBX (pshufb per 16-byte chunk), VLD1/VST1 single lane and all lanes (plain IR).
- Float semantics are the handlers': MXCSR = DAZ only during runs of vector ops (`CpuState.MxcsrNeon`), explicit result
  flush/default NaN, compares on flushed inputs. ARM detects FZ tininess BEFORE rounding: a product (or fused result)
  that rounds up to +/-2^-126 must flush to zero. The handlers now do that (`Neon.MulFz/FmaFz`, found by the Unicorn
  test: VFMA gave 0x80800000, QEMU 0x80000000) and the native lowering checks the rounded lanes and sends the rare
  match to the handler (`VecFlags.SlowPath`: a call site for register allocation).
  The VFP VMLA/VMLS/VNMLA/VNMLS product in the interpreter follows the same rule (`Vfp.ProductF`; the x64 and ARM64
  code already did): found under qemu-user 10, whose AArch64 FMUL flushes before rounding like the hardware
  (`VfpProductFlushTests`).
- LDREXD/STREXD (ARM and Thumb): `IrOp.LdrEx/StrEx` with Imm = 1, one 64-bit read / `lock cmpxchg qword` with the same
  generation protocol as `Arm.StoreExclusive64`. Fixed in the interpreter at the same time: ARM-state LDREXD wrote the
  high word to R0 (Rt2 was taken from bits 3:0 instead of Rt + 1).
- VCVTB/VCVTT (VFP half <-> single) on the FpOp fast path with F16C (handler fallback outside the Vita FPSCR mode).
- `CalloutClasses` splits executed callouts by encoding class (NEON A/B/U/size, load/store type, exclusive size, VFP
  opc2, T32 multiply form); the CPU backend report ends with "by class: ...".
- `CpuState.Pad2` keeps D 16-byte aligned; `ExTmpHi` is the STREXD scratch.

### Still callouts (by executed count in the runs below)
T32_Mul (SMUL/SMLA<x><y>, SMULW, SMMUL... about 120M in Sonic Mania), T32_Parallel (2.6M in Devious Dungeon),
VSHL.reg.U64 (0.5M in Killzone), VLD2/VLD4/VST2 multiple (under 1M anywhere: `IrOp.VecLdSt` is declared but not
lowered), VMULL/ThreeDiff, VCLS, VQSHL/VRSHL register forms, VQMOVN, VCVT fixed point, LDREXB/H.
(Since perf/jit-complete everything in this list is inline except VQSHL/VRSHL register forms, the other ThreeDiff forms,
VCVT fixed point and LDREXB/H.)

### Callout ranking before -> after (executed callouts per run)
| Scenario | before (main b93da80) | after | top remaining |
|---|---|---|---|
| kz_skin | 145.3M (VTRN 25M, VLD1 all-lanes 17M, VRECPS 10M, VPADD 8M, VMLA.F32 scalar 7M...) | 0.21M | VSHL.reg.U64 |
| kzl_walk3 | 465.2M | 0.59M | VSHL.reg.U64 |
| uc_walk | 486.1M (VMLA.F32 scalar 85M, VTRN 76M, VPADD.F32 47M, VCGE.F32 37M, VEXT 36M, LDREXD 17M, STREXD 11M, VCVTB/T 9M...) | 0.34M | VSHL.reg.U64 |
| mania_boot | 124.5M | 122.2M | T32_Mul (not NEON) |
| dd_boot | 14.1M | 2.9M | T32_Parallel |
| f1_trees_lod | 19.2M | 0 | - |
| rbs_boot | 20.8M | 0 | - |

### Performance
One emulator at a time, private shader caches, branch then main back to back. Other agents shared the machine, so
single-digit differences are noise.

| Scenario | fps after / before | process CPU ms/frame after / before | busiest guest thread ms/frame after / before |
|---|---|---|---|
| kz_skin | 28.7, 28.1, 27.1 / 28.9, 28.9 | 36.5 / 30.9, 30.4 | killzone_vita 11.8, 12.4, 14.8 / 12.5, 12.5 |
| kzl_walk3 (10,500 frames, no deaths) | 26.6 / 27.7 | 66.0 / 65.0 | killzone_vita 27.5 / 26.2 |
| uc_walk | 34.7 / 35.1 | 15.7 / 20.3 (-23%) | ProjectUncharted 4.69 / 7.20 (-35%); workers 1.15 / 2.43 |
| mania_boot | 43.0 / 44.1 | 11.2 / 10.6 | main 5.72 / 5.33 |
| dd_boot | 51.4 / 51.9 | 10.7 / 11.1 | Unity main 4.40 / 4.42 |
| f1_trees_lod | 38.2 / 38.6 | 15.0 / 14.7 | main 7.24 / 7.24 |
| rbs_boot | 29.4 / 29.6 | 80.1 / 79.2 | JQ workers 33.3 / 33.1 |

Killzone's main thread does not get faster although its NEON callouts are gone: its frame is dominated by HLE and
waiting (PERF cycles: guest code 1.9 M cycles/frame against 4.9 M/frame charged for HLE), and main already tiered its
NEON-heavy blocks up to IL. Uncharted's main and worker threads drop by a third. Resistance's two JQ_wrkr threads at
33 ms/frame are the heaviest guest threads in the batch and do not depend on NEON.
One of five Killzone runs of the branch build froze at frame 1275 with GPU commands pending (submitted 120,173,
completed 119,794; the guest main thread idle, not spinning). Not reproduced in four later runs; whether it comes
from the renderer (MSAA, new in main b93da80) or from the CPU is not established.

### Verification
- Tests: per-class NEON native vs interpreter with special values (lane extremes, denormals, NaN, infinities,
  products that round up to the smallest normal), quick versions in the fast suite (`NativeNeonQuick`) and long ones
  under Category=Slow (`NativeNeonMatchesInterpreter`, 2,000-6,000 blocks per class); native vs Unicorn (Slow, 8,000
  blocks, 0 differences after the tininess fix); LDREXD/STREXD monitor scenarios (ARM/Thumb); VCVTB/VCVTT with
  half-range edge values (Vita mode and other FPSCR modes). Fast suite 353/353 after the b93da80 merge (4 min); full
  suite incl. Slow 385/385 after merging main 23efe56 (1 h 27 min). The fuzz tests now reset the JIT code arena when
  they end (`ArenaScope`): before that, the full suite filled the 256 MiB arena and failed with "JIT code arena full".
  Post-merge smoke (main 23efe56): kz_skin 26.4 fps, 0.19M callouts, all GPU commands completed; uc_walk 34.8 fps,
  main 5.22 ms/frame.
- VITASHARP_NATIVE_VERIFY=1 (needs `--speed=0.25` so the slower guest still reaches gameplay):
  - Killzone kzl_walk3, 7,000 frames into gameplay: 3.80 billion block runs verified, 0 mismatches in blocks with
    NEON/VFP arithmetic. 3 NEON/VFP-block reports were plain copies (VLDM/VSTM/VDUP/VLDR/VSTR) of float data other job
    threads were writing at the time; the other 8,050 reports are integer/exclusive blocks reading shared counters and
    flags (LDREX/LDREXD of job-queue indices advanced by another core between the two runs).
  - Uncharted uc_walk: 9.49 billion block runs, 0 NEON/VFP mismatches (12,816 integer spin-wait/flag reads). The
    verify run stalled at frame 1932 (main thread spinning on a flag); main b93da80 with verify stalls even earlier
    (frame 121): the store undo of verify mode can erase a store another thread made in between, so long verify runs
    of multi-threaded games are not expected to finish. Normal runs are unaffected.
  - Verify now reports NEON/VFP-block mismatches separately ("N mismatches (M in blocks with NEON/VFP ops)").

### Next steps
1. Killzone main thread (about 27 ms/frame in kzl_walk3): profile host time (local work folder cpurep on a nettrace); HLE,
   waits and spins dominate, not guest NEON.
2. T32_Mul halfword/word multiplies (SMULxy/SMLAxy with Q, SMULWy/SMLAWy, SMMUL/SMMLA) inline: about 120M callouts in
   Sonic Mania; T32_Parallel (SADD16/UADD8/...) for Devious Dungeon.
3. VLD2-4/VST2-4 (`IrOp.VecLdSt` with pshufb de/interleave), VSHL.reg.64, VMULL, VCLS: all below 1M per run.
4. Keeping Q/D registers in XMM across ops/blocks: not attempted. With the callouts gone, per-op load/store of the
   register file is the remaining NEON overhead, but no game here is NEON-bound any more; measure before doing it.
5. Investigate the one-off Killzone GPU stall if it shows up again (submitted > completed GPU commands).

## Design

```
Block (Decoder/BlockBuilder, shared)          CpuCore.Run (shared dispatcher, pacing ledger, HLE exits)
   |                                                |  b.NativeEntry -> NativeRuntime.Run (trampoline)
   v                                                |  b.Compiled    -> IL delegate
Jit chain: native > il > interp                     |  else          -> Interpret (+ tiering counters)
   |  (IBlockCompiler.Compile -> CompiledBlock?, null = next backend at its own threshold)
   v
NativeX64Compiler
   ArmFrontend  : DecodedInst -> IR (exact interpreter semantics, callouts for the rest)
   IrBuilder    : guest-state cache (R0-R15, NZCV, Thumb in temps; flushed at regions/callouts/exits)
   IrPasses     : DeadCode (lazy flags: superseded flag computations vanish), Validate (tests)
   X64Emitter   : linear-scan allocation + lowering with Iced; trampoline
   NativeRuntime: W^X arena, callout bridge, link slots, dispatch table, tier-up/retire
```

### Backend chain (phase 1)
- `IBlockCompiler { Name, IsSupported, HotInstructions, Compile(Block) -> CompiledBlock?, Stats }`.
- `Jit` holds the chain (`--cpu=native` = native > il > interp, `il` = il > interp, `interp` = none), the background
  compile workers and the install step. Each block carries `Tier` (next backend) and `HotAt` (that backend's
  threshold), so the hot loop is a field compare. Thresholds: native 2,000 executed instructions, IL 400,000.
- Default: best supported backend (native on x64 without watchpoints, else IL; interpreter under Native AOT if IL
  is unavailable).

### IR (backend neutral)
- 32-bit SSA temps; constants are temps flagged constant (folded in the builder, immediates in the emitter).
- Forward-only control flow: `CondBranch`/`BranchIf` to a later `Label` (conditional instructions, CBZ), every path
  ends in `ExitStatic` (known PC/Thumb: linkable) or `ExitDynamic` (indirect).
- Guest state ops (`GetReg/SetReg/GetFlag/SetFlag/LoadState/StoreState`), ALU incl. ARM flag ops (`AddC`/`SubC`
  with NZCV outputs as ARM AddWithCarry, `TestNZ`, `ShiftReg` with ARM register-shift semantics), 64-bit products and
  adds, ARM-semantics division, memory ops on guest addresses, `Callout`, `FpOp` (VFP scalar on the register file).
- The builder keeps guest registers/flags in temps and only stores them at flush points (before conditional
  regions, callouts that touch core state, exits). Region rules (validated in tests): temps defined inside a region
  are not used after it; after the label the cache keeps only values valid on both paths.

### x64 emitter
- Fixed registers: rbx = `CpuState*`, r15 = guest memory base, rsp = trampoline frame (32-byte shadow + 64 spill
  slots); rax/rcx/rdx scratch. Temps: r8-r11 (+rsi/rdi on System V) and rbp/r12-r14 (+rsi/rdi on Windows).
- Linear scan over the linear IR; temps live across a callout go to callee-saved registers or spill slots; spill
  slots are free for a whole live range (victims are spilled retroactively from their definition).
- Values are kept zero-extended to 64 bits, so `[r15 + reg]` is the guest access (fastmem: GuestMemory is one
  4 GiB+64 KiB host reservation with a lazy-commit vectored handler). Address arithmetic is a 32-bit `lea`, so it
  wraps modulo 2^32 exactly like the interpreter.
- Windows x64 (rcx/rdx/r8/r9 + shadow space) and System V (rdi/rsi/rdx/rcx) for the trampoline and callouts.
- Flags: x64 flags map to ARM (N=SF, Z=ZF, V=OF, C=CF for add, !CF for subtract; adc/sbb with the carry loaded by
  bt/cmp). Only flag temps still live after dead-code elimination get a setcc.

### Unsupported instructions: callouts (the chosen option)
Every block compiles. An instruction without an inline translation calls its interpreter handler through an
`[UnmanagedCallersOnly]` bridge (state flushed first, cache invalidated after; SIMD-only handlers keep the core
register cache). This keeps semantics identical by construction and lets coverage grow op by op. A callout only
aborts the block if the handler throws (the exception is rethrown by the dispatcher); an exit a handler raises
mid-block (e.g. UDF from an undefined VFP encoding) lets the block finish like the interpreter, and the exits of
blocks containing callouts do not chain while `Exit` is set. Blocks dominated by NEON callouts get an execution
budget and are recompiled by the IL backend when it runs out (tier-up; native code retired and unlinked).

### Shared infrastructure, unchanged semantics
- Cycle accounting: each exit adds the block's `Cycles` to `CpuState.CycleAcc` and counts blocks/instructions;
  chained execution returns to the dispatcher when `CycleAcc` reaches the pacing window (same check point as the
  interpreter loop), when `LinkBreak` is set (InterruptRequested/StopRequested setters) or when `Exit` is set.
  Dispatcher counters (BlocksExecuted, InstructionsExecuted, BlockCycles) are bit-identical to the interpreter
  (asserted in tests).
- HLE/SVC: SVC is inline (Exit/SvcImm/SvcPc/R15), never chained.
- Probes: the dispatcher sets the window to 0, so native code returns after every block. BlockHook (lockstep)
  disables native execution. Watchpoints (`VITASHARP_WATCH`) make the native backend unsupported (IL takes over).
- Invalidation (`BlockCache.Invalidate/Clear`): retired blocks are marked `Invalidated`, their incoming link slots
  cleared and their dispatch-table entry removed. The per-core fast lookup now also skips invalidated blocks.
- Exclusive monitor: LDREX/STREX word are inline with the interpreter generation-counter protocol (the generation
  table is pinned so generated code addresses it); other sizes are callouts; CLREX inline.

### Linking
- Static exits own an 8-byte link slot in data memory: the exit jumps through it when non-zero, else returns and
  the dispatcher fills it once the target has native code. Linking/unlinking never writes code pages.
- Indirect exits look the target up in a 64K-entry direct-mapped table `{key = pc | thumb, code}`: the stub reads
  key, code, key (publish writes key-invalid, code, key), so a concurrent republish of the slot cannot pair a
  stale code pointer with a new key. (An earlier code-then-key order had exactly that race: Killzone crashes.)

### Executable memory (W^X)
- Windows: one SEC_RESERVE section mapped twice (RW view for writing, RX view for executing), committed in 1 MiB
  steps; Linux: memfd mapped twice; macOS: MAP_JIT with `pthread_jit_write_protect_np` per thread (Apple silicon)
  and `sys_icache_invalidate`; RWX mmap only as a last resort. Flipping protections in place was rejected: pages are
  shared by blocks other threads may be executing.
- Code is called through `delegate* unmanaged<CpuState*, nint, void>` (trampoline), no Reflection.Emit: the
  backend is Native AOT compatible. Iced (MIT, pure C#) encodes x64.

### VFP fast paths
`FpOp` runs natively only in the Vita's FPSCR mode (DN=1, FZ=1, round to nearest, LEN/STRIDE 0), checked at run
time: SSE under FTZ+DAZ, NaN -> default NaN, VNMUL negates after the
substitution. Results equal to +/- the smallest normal (ARM detects tininess before rounding, x86 after),
x86 "indefinite" conversion results and every other FPSCR mode run the interpreter handler. VFMA (VFPv4) is a
callout. VCVT fixed point (perf/il-1): x * 2^frac in double (exact), cvttsd2si, saturated with cmov; fixed -> float as
cvtsi2sd * 2^-frac (exact) and one rounding to single (VITASHARP_NATIVE_VCVT_FIXED=0: callout).
MXCSR (perf/mxcsr1, like Dynarmic `SwitchMxcsrOnEntry`/`OnExit` and Ryujinx `EnterArmFpMode` per dispatch): the
trampoline loads the guest VFP mode (`CpuState.MxcsrGuest`: FTZ+DAZ, round to nearest) once, every block runs and chains
in it, the epilogue restores `MxcsrHost`; every call to host code from a block (callouts, VFP/NEON slow paths:
`X64Emitter.CallHost`) swaps to the host mode and back; NEON runs switch to `MxcsrNeon` and back to the guest mode; the
Windows fault filter gives the managed fault handler the CLR default (0x1F80). No `ldmxcsr` per VFP op (was 2). The
MXCSR never depends on FPSCR: other modes take the handler path, which runs in the host mode.
Tests: `NativeJitTests.Mxcsr.cs` (interpreter equivalence per FPSCR mode, VMSR between blocks, callouts between VFP ops,
denormal arithmetic in handlers and in managed code after the run).
VMSR to the FPSCR (both backends, `ArmFrontend.VfpVmsr`): a write that keeps FPSCR[25:16] (LEN, STRIDE, RMode, FZ, DN)
is a plain store of the value masked to the implemented bits; a mode change (and a conditional VMSR, Rt = PC) calls the
handler as before (rounding notice, `ExitReason.FpMode`). The block still ends after the VMSR, so the next block's entry
check sees the new mode, and the host FPCR/MXCSR never depends on the FPSCR. `VITASHARP_JIT_VMSR_INLINE=0`: always the
handler. The periodic report's `PERF callouts` line gives the callouts per frame by op. Tests: `NativeJitTests.Vmsr.cs`.

## Instruction coverage (inline in native code)
- ARM: data processing (imm, imm-shift, reg-shift; all 16 opcodes; S; PC destinations), MOVW/MOVT, MUL/MLA/MLS/
  UMULL/UMLAL/SMULL/SMLAL/UMAAL (+S), CLZ, REV/REV16/REVSH/RBIT, SXTB/SXTH/UXTB/UXTH (+accumulate), SBFX/UBFX/BFI/
  BFC, B/BL/BLX(imm)/BX/BLX(reg), SVC, LDR/STR/LDRB/STRB (imm/reg, all addressing modes), LDRH/STRH/LDRSB/LDRSH/
  LDRD/STRD, LDM/STM (all modes, PC in list), CLREX, DMB/DSB/ISB, MRC/MCR (TPIDRURO/TPIDRURW, CP15 barriers).
- Thumb-16: everything except BKPT/UDF/YIELD-type hints (callouts).
- Thumb-32: data processing (modified imm, shifted reg, plain imm: ADDW/SUBW/MOVW/MOVT/BFX/BFI), register
  shifts, extends, REV/RBIT/CLZ, MUL/MLA/MLS, SMULL/UMULL/SMLAL/UMLAL, SDIV/UDIV, B/B<c>/BL/BLX, TBB/TBH,
  LDM/STM/PUSH/POP, LDRD/STRD, all single loads/stores, MRC/MCR, barriers, CLREX, IT blocks.
- VFP: VLDR/VSTR/VLDM/VSTM/VPUSH/VPOP, VMOV (all core<->S/D/scalar forms, immediate, register), VDUP (core),
  VMRS/VMSR, VABS/VNEG, VADD/VSUB/VMUL/VNMUL/VDIV/VMLA/VMLS/VNMLA/VNMLS/VSQRT/VCMP(E)/VCVT (f32<->f64, int<->float)
  with the fast-path rules above.
- Exclusives: LDREX/STREX word and LDREXD/STREXD (ARM, Thumb-2) with the interpreter's generation-counter monitor;
  CLREX.
- VFP also VCVTB/VCVTT (F16C) and VCVT fixed point.
- NEON: see "perf/neon-jit" above (nearly all three-same, by-scalar, shift, misc, VEXT, VTBL forms), VDUP (scalar),
  VMOV/VMVN/VORR/VBIC (immediate), VLD1/VST1 (multiple 1-4 registers, single lane, all lanes).
- Media (perf/jit-complete, ARM and Thumb): halfword, dual and most-significant-word multiplies (SMULxy/SMLAxy/SMULWy/
  SMLAWy/SMLALxy, SMUAD/SMUSD/SMLAD/SMLSD/SMLALD/SMLSLD, SMMUL/SMMLA/SMMLS with and without R), parallel add/subtract
  (S/Q/SH/U/UQ/UH ADD16/ASX/SAX/SUB16/ADD8/SUB8) with GE, SEL, QADD/QSUB/QDADD/QDSUB, SSAT/USAT/SSAT16/USAT16, PKH,
  USAD8/USADA8, UMAAL, SXTB16/UXTB16 (+accumulate), SDIV/UDIV in ARM state.
- Callouts: the NEON forms listed under "Still callouts", byte/halfword exclusives, SWP, MRS/MSR, VFMA, BKPT/UDF/YIELD/WFE/WFI, UNPREDICTABLE odd forms (e.g. PC destinations that do not end a block).

## Verification
- Unit tests: `NativeJitTests` (20 tests: random multi-instruction blocks native vs interpreter incl. a
  2-register spill stress, VFP with special operands, IL+native vs interpreter, native vs Unicorn, dispatcher end to
  end with identical counters, tier-up, invalidation under a live cache, exclusive monitor scenarios and a 4-thread
  atomic-increment stress). Full suite on the final commit (incl. main cf72b18): 290/290 passed (39 min).
- In-game: `VITASHARP_NATIVE_VERIFY=1` on Killzone to frame 3800: 272M native block executions verified against the
  interpreter, 0 mismatches.
- Bug found by game runs, not by the per-block tests: dispatch-table read race (fixed in 4332e9d). Lesson: block-level
  differential tests cannot see cross-thread races in the chaining machinery; run games several times and bisect
  with VITASHARP_NATIVE_NOLINK.
- Game runs and performance: see "Performance" below (latest batch).

## Performance (final batch, commit 3320ff1 + main cf72b18, Windows x64, 8 logical CPUs)
Each game ran once with `--cpu=native` and once with `--cpu=il`, back to back, one emulator at a time, private shader
cache. Other agents were using the machine at the same time, so treat single-digit differences as noise; CPU times
are process/thread CPU time per presented frame from the PERF lines.

| Game (scenario) | fps native / IL | process CPU ms/frame native / IL | busiest guest thread ms/frame native / IL |
|---|---|---|---|
| Devious Dungeon (dd_boot, 60 s) | 51.6 / 43.5 | 11.6 / 20.3 (-43%) | Unity main 4.74 / 11.70 (-59%) |
| Sonic Mania (mania_boot) | 47.4 / 44.5 | 9.6 / 15.5 (-38%) | main 4.85 / 7.42 (-35%); pthread 1.99 / 4.28 (-54%) |
| Uncharted (uc_walk) | 34.6 / 34.0 | 23.1 / 34.0 (-32%) | main 7.23 / 13.02 (-44%); workers 2.8 / 4.0 (-30%) |
| Killzone (kzl_walk3, 10,500 frames) | 24.2 / 22.4 | 80.4 / 101.3 (-21%) | main 30.4 / 33.9 (-10%); job threads 8.2-9.1 / 10.4-11.6 (-21%) |
| F1 2011 (f1_trees_lod) | 38.3 / 35.9 | 17.1 / 31.0 (-45%) | main 7.90 / 20.63 (-62%) |
| God of War (gow_play) | 59.1 / 59.1 (vsync) | 2.2 / 2.3 | main 0.26 / 0.46 (-43%) |

fps is mostly capped (vsync/pacing at 30/60) or GPU-bound, so the gain shows as CPU time. Killzone's long walk: no
deaths/limbo (no black frames after gameplay starts; player alive at frame 10,500, see
`%USERPROFILE%\VitaSharp\.vitadata\tests\nj_b3_kzl_walk3_native\sheet_35.png`), 0 crashes.
Remaining Killzone/Uncharted cost is NEON callouts (~470-480M executed per run: three-same forms outside the inline
subset, two-register misc, scalar-by-element, VEXT, shifts) — next step 1.

Earlier batch (before LDREX/STREX and NEON inline): Killzone's long walk ran at 5.4 fps natively (180M exclusive
callouts in lock loops plus NEON callouts); IL 24.6. That regression is what the exclusive/NEON work fixed.

## Debugging knobs
- `--cpu=native|il|interp`, `VITASHARP_CPU`, launcher Settings > CPU.
- `VITASHARP_NATIVE_DUMP=1`: IR + disassembly of every compiled block (stderr).
- `VITASHARP_NATIVE_VERIFY=1`: in-game differential mode (native vs interpreter per block execution, store log + undo;
  mismatches logged as NATIVE VERIFY MISMATCH with IR/disassembly). Halves CPU speed.
- Native faults inside generated code are reported (stderr and vitasharp-native-fault.txt in %TEMP%) with registers,
  the guest block, IR and disassembly.
- `VITASHARP_NATIVE_NOINLINE=all|Op,Op,...`: force interpreter callouts for those ops (bisection).
- `VITASHARP_NATIVE_NOLINK=1`: no exit linking / dispatch table.
- `VITASHARP_NATIVE_TIERUP=0`: no IL tier-up.
- `VITASHARP_NATIVE_A64_NOOPT=all|pin,backedge,fuse,pair,vcache,fpcr,fpcheck,dirty,lit`: ARM64 backend optimisations off
  (bisection on a device, see "perf/arm64-jit").
- The static registers, the guest flags in NZCV and the 64-bit VFP accesses have no key: on on Android, off elsewhere
  (`Arm64Emitter.OnByDefault`); the tests set `StaticRegs`, `NativeFlags` and `WideVfp`.
- `VITASHARP_NATIVE_VALIDATE=1`: validate IR of every block.
- `VITASHARP_NATIVE_COUNTERS=1`: x64 blocks count executed VFP/NEON ops and conditional branches (PERF cycles lines).
- `VITASHARP_NATIVE_CORPUS=file`: append every compiled block (for `CompileCostBenchmark`, read via `VITASHARP_BENCH_CORPUS`).
- Tests: `NativeJitTests` (`VITASHARP_FUZZ_ITER=N` shortens the fuzz, `VITASHARP_TEST_TRACE=file` logs blocks,
  `VITASHARP_HUNT=T|A:words` + `VITASHARP_HUNT_NATIVE=1` searches states for a native/interpreter mismatch).

## Next steps
1. T32 multiplies/parallel ops, VLD2-4, register pinning, CMP+branch fusion and compile cost: done or measured and
   rejected in perf/jit-complete (see there). With NEON inline, tier-up to IL no longer triggers in the tested games and
   can likely go.
2. Cheaper per-block exit accounting (CycleAcc/NBlocks/NInstr are three memory read-modify-writes per block).
3. Fold `[base + imm]` into the addressing mode when the frontend can prove no 32-bit wrap.
4. Windows unwind info for the arena (RtlAddGrowableFunctionTable) so profilers/debuggers walk through JIT frames.

## feat/arm64-jit (2026-10-29) — native ARM64 backend

Branch `feat/arm64-jit` (from main 7610224, main 7f26c85 merged). Not merged
into main, not pushed. The foundation for the Android port; also Apple silicon macOS, Linux ARM64, Windows on ARM.

### Structure
- `Native/Arm64Assembler.cs`: hand-written AArch64 encoder (integer, load/store incl. `[x, w, uxtw]`, exclusives and
  acquire/release, branches with labels, system registers, scalar FP, Advanced SIMD three-same / two-reg misc /
  permute / shift by immediate / EXT / TBL / DUP / INS / MOVI), literal pool after the code (64- and 128-bit),
  position independent. No new dependency (Iced stays x64 only).
- `Native/Arm64Emitter.cs` + `Arm64Emitter.Neon.cs` lower the same IR as `X64Emitter`. `Backends/NativeArm64Compiler.cs`
  is the same pipeline as `NativeX64Compiler` (frontend with the ARM64 SIMD coverage, dead code, tier-up budget,
  arena, crash-report registration). Both backends are named `native`; `Jit.Select` takes the first one the host
  supports, so `--cpu=native`, `VITASHARP_CPU=native`, the launcher setting and the automatic default pick ARM64 when
  `RuntimeInformation.ProcessArchitecture == Arm64`.
- Shared changes (x64 behaviour unchanged): the linear-scan allocator moved verbatim to `Native/LinearScan.cs`;
  `ArmFrontend` takes the target's `SupportsVec` and whether it needs the FZ tininess slow paths (x64 yes, ARM64 no);
  `NativeRuntime` builds the ARM64 trampoline and `Arm64Stubs` on ARM64 hosts (the x64 fault filter stays x64 only).

### Emitter
- x19 = `CpuState*`, x20 = guest base; fastmem is `ldr/str w, [x20, wN, uxtw]` (every W write zero-extends, so any temp
  indexes guest memory directly and address arithmetic wraps mod 2^32). Temps: x9-x15 (caller-saved), x21-x28
  (callee-saved, survive callouts); scratch x0-x8, x16, x17; x18 is never touched (Apple/Windows platform register).
  Frame: host FPCR, guest FPCR, 64 spill slots.
- Flags: ADDS/SUBS/ADCS/SBCS on W registers give exactly ARM32 AddWithCarry NZCV (C after subtraction is NOT borrow on
  both); a carry-in temp becomes `cmp wC, #1`; flag temps are CSETs. Register-controlled shifts use 64-bit
  LSLV/LSRV/ASRV with CSEL clamps for amounts 32-255. Compound conditions (HI/LS/GE/LT/GT/LE) compare the full flag
  values like `Arm.CondPassed` (found by the fuzz: an UNPREDICTABLE LDRD writing R[16], which is N, leaves N outside
  0/1). UDIV/SDIV already have ARM's semantics (x/0 = 0, INT_MIN/-1 = INT_MIN).
- Exits: static exits through the 8-byte link slots, indirect exits through the dispatch table with
  `ldar key; ldar code; ldr key` (ARM64 reorders loads; the publisher's Volatile.Write is a release). The epilogue,
  link slots, tables and the callout bridge are literal-pool addresses (`ldr x16, =addr; br/blr x16`), so nothing
  depends on branch range inside the 256 MiB arena.
- Callouts: AAPCS64 (x0 = state, w1 = op, w2 = word, w3 = pc), FPCR set to the host value around the call.
- FPCR: the trampoline saves the host FPCR and sets the guest mode (FZ, DN, round to nearest: the Vita's FPSCR and the
  Advanced SIMD standard mode) for all generated code; the epilogue restores it. AArch64 flushes with tininess
  detected before rounding like ARMv7, so there are no min-normal slow paths, no explicit result flushing and no
  default-NaN fix-ups (x64 needs all three).
- VFP (`FpOp`): fast path when FPSCR is in the Vita mode (same check as x64), else the handler. Add/Sub/Mul/NMul/Div,
  VMLA/VMLS/VNMLA/VNMLS (product rounded first: FMUL then FADD/FSUB), VSQRT, VCMP(E) (FCMP's NZCV are VCMP's, copied
  into FPSCR[31:28]), f32<->f64, int<->float (FCVTZS/FCVTZU saturate and map NaN to 0 like ARMv7; the R forms use
  FCVTNS/FCVTNU), VCVTB/VCVTT (FCVT h<->s, AHP=0, FZ16=0), VCVT fixed point (fixed-point FCVTZS/FCVTZU/SCVTF/UCVTF with #fbits; a 16-bit size clamps the 32-bit result).
- LDREX/STREX(D): the interpreter's generation-counter protocol, as on x64: LDAR of the granule counter (YIELD spin
  while odd), then the read; STREX = LDAXR/STLXR CAS of the counter snap -> snap+1, LDAXR/STLXR CAS of the value
  against the LDREX value, STLR release of snap+2 / snap. ARMv8.0 only (no LSE). An unaligned address (an alignment
  fault on hardware) takes a plain compare and store instead of faulting the host.
- NEON: one ASIMD instruction per IR kind for nearly everything (AArch32 and AArch64 share the lane pseudocode);
  64-bit lanes of D registers use the scalar encodings; QC comes from FPSR.QC (cleared before, ORed into FPSCR
  after). Explicit exceptions: VMLA/VMLS.F32 and the by-scalar float MLA/MLS are not fused (FMUL then FADD/FSUB);
  VRECPS/VRSQRTS are AArch32's non-fused step functions (FMUL, FSUB from 2 or 3, x0.5, infinity x zero lanes forced
  to 2.0 / 1.5 with a mask); VTBL/VTBX force indices >= 8 * len to 0xFF so the 16-byte table registers cannot read
  past the guest table (table D registers wrap mod 32 like the handlers); VSHL (register) shifts m by n.
- Dirty-page marks, the verify-mode store log and tier-up counters use the x64 layouts.

### Executable memory and faults on ARM64 hosts
- Windows on ARM: the dual-mapped section, `FlushInstructionCache` after every write. Guest-memory lazy commit: the
  vectored exception handler was hand-assembled x64; it now has a generated AArch64 twin
  (`Arm64Emitter.EmitLazyCommitHandler`, installed by `HostVirtualMemory` on Windows ARM64).
- Linux ARM64: memfd dual mapping; `__clear_cache` has no libc export, so `ExecutableMemory` generates the
  DC CVAU / DSB / IC IVAU / DSB / ISB loop (line sizes from CTR_EL0) into a page of its own, made executable with
  mprotect.
- Android: memfd (API 30+) or ASharedMemory (libandroid, API 26+) dual mapping, the same flush helper; RWX only as the
  last resort.
- macOS ARM64: MAP_JIT + `pthread_jit_write_protect_np` around writes + `sys_icache_invalidate` (unchanged).

### Coverage versus x64
Everything the x64 backend inlines is inline on ARM64 too (the frontend and IR are shared): the integer core, flags,
fastmem loads/stores, LDM/STM, linking, the indirect-exit table, SVC/exits, CLREX/barriers, MRC/MCR, LDREX/STREX and
LDREXD/STREXD, VFP transfers and scalar fast paths, VCVTB/VCVTT, and every `VecKind` (ARM64's `SupportsVec` is true for
all kinds; on x64 the FMA/F16C/AVX2 kinds depend on the host: `Cpu/Native/HostCpuFeatures.cs`, from CPUID/XGETBV in
Native AOT builds, whose `IsSupported` only knows the compile-time target x86-64-v2 and answered false for
AVX2/FMA/LZCNT on a CPU with them; the `CPU backend` line ends with `x64 ISA: ... (cpuid|runtime; .NET code ...)`,
`VITASHARP_HOST_ISA=runtime` keeps the runtime's answer for an A/B). The callouts are the same on both (see "Still
callouts" above: VQSHL/VRSHL register, the remaining ThreeDiff forms, VCVT fixed point, byte/halfword exclusives, SWP,
MRS/MSR, ...), except VSHL (register) on 8/16-bit lanes, inline only on ARM64 (x86 has no variable 8/16-bit shifts).

### Verification (this machine is x64 Windows; no ARM64 hardware)
- Encodings: `Arm64AssemblerTests`, 302 instructions against GNU as (aarch64-linux-gnu-as 2.40 from Debian's
  binutils-aarch64-linux-gnu, installed in WSL without root via `apt-get download` + `dpkg -x`), plus a DecodeBitMasks
  round trip of every 32-bit logical immediate.
- Unicorn (`Arm64Sandbox`, fast suite): the generated code, trampoline, epilogue, links and dispatch table included,
  runs in Unicorn's AArch64 model against the real process memory: guest space and code arena mapped with
  `uc_mem_map_ptr` at their host addresses, other host pages (CpuState, link slots, generation table) mapped on
  demand after VirtualQuery; callouts reach a stub whose hook calls the real callout bridge, so the handlers run
  natively on the same state. `NativeJitTests.Arm64.cs`: smoke blocks; random blocks vs the interpreter (ARM and
  Thumb, incl. 2-register spill stress); VFP with special operands in and out of the Vita FPSCR mode; every NEON
  class with special values (QC included); the exclusive-monitor scenarios (word and doubleword, incl. the
  unaligned path); chaining through link slots and the dispatch table with dispatcher-identical counters; the cache
  flush helper; the Windows-on-ARM lazy-commit handler (VirtualAlloc stubbed). Slow variants run 30,000 blocks per
  mode. Result: no differences (the only failure found, the full-value condition compare, is fixed).
- A real AArch64 process: the same test methods plus the dispatcher tests (`CpuCore.Run` selecting the ARM64
  backend, background compilation, linking, invalidation, IL tier-up, a 4-thread LDREX/STREX increment) in a
  linux-arm64 self-contained build run under qemu-aarch64 7.2 user mode in WSL (Debian arm64 libc/libstdc++/ICU
  unpacked into a sysroot): code arena "dual-mapped W^X" (memfd), generated cache flush, real AAPCS64 callouts into
  managed handlers. Largest run: 15,000 random integer blocks (ARM, Thumb, spill stress), 9,836 VFP blocks, 5,400
  NEON blocks (600 per class), the smoke/exclusive/linking tests and the four dispatcher tests: all identical to the
  interpreter (2 min under qemu). Recipe: publish a scratch console that compiles the test sources (assembly name
  VitaSharp.Tests for internals access) with `-r linux-arm64 --self-contained`, run it with `qemu-aarch64-static -L
  <sysroot>` and `DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1`.
- On ARM64 hosts the ARM64 tests run natively instead of in the sandbox (`IArm64Runner`). Caveat found there:
  Unicorn 2.1's AArch64 TCG backend emits an UNDEFINED `neg v.1d` for a 64-bit-lane VNEG, which kills the process, so
  the tests' NEON encoding vetting (`SimdDefined`, Unicorn ARM32) only uses preloaded verdicts on ARM64 hosts (none by
  default: random blocks get no NEON slots there; the qemu run preloaded verdicts computed on x64).
- x64 unchanged: fast suite (`Category!=Slow`) 843/843 after merging main 7f26c85, 0 build warnings; kz_skin on the
  branch build: all 4500 frames, gameplay reached, native x64 backend 100.0% inline (static), 0 native faults.

### Still missing before a real Android device
1. Real hardware (an Android phone, a Raspberry Pi 4/5, Apple silicon): everything so far ran in Unicorn or qemu-user.
   Only hardware shows cross-core ordering under real contention in the link/dispatch/exclusive paths (qemu-user is
   not a weak-memory model), I/D cache behaviour of the dual mapping, and performance.
2. The Android host: the front end exists (`src/VitaSharp.Android`, not run yet) and runs on Mono with its JIT, so the
   IL backend stays available next to this one (Native AOT, not used, would have no IL backend;
   [docs/android/README.md](../android/README.md), "Runtime and CPU backends"); confirm on a device that SELinux allows
   executing the memfd/ashmem RX view (what ART does); 16 KiB-page devices (the arena is page-agnostic on POSIX,
   GuestMemory protections assume 4 KiB).
3. macOS ARM64: untested; hardened builds need `com.apple.security.cs.allow-jit`.
4. Fault reporting inside generated code (the x64 vectored filter with disassembly) has no ARM64 equivalent, and
   `VITASHARP_NATIVE_DUMP` prints ARM64 code as hex words (no bundled disassembler).
5. Performance: done in the sandbox on branch perf/arm64-jit (pinned counters, fusion, SIMD cache, lazy FPCR, see
   above); falta medir no aparelho.


## F8 JIT block profile (2027-01-01, `VITASHARP_JIT_BLOCK_PROFILE=1` or `=N`, off by default)

The data the tier 2 decision needs (compiling hot functions with registers across blocks): where the bytes of the hot
ARM64 code go, per thread. With the key, an F8 capture writes `jit_blocks.txt` (the same lines go to the log with the
prefix `[jit-blocks]` and into `report.txt`): for each thread the N most run blocks (20 with `=1`), each as

    0x81234560 T guest=6 executions=412 native=398 dispatcher=3 chained=395 bytes=464 body=180 state=116 marks=48 exits=104 literals=16 run-bytes=152 run-body=64 run-state=40 run-marks=12 run-exits=36

- `executions`: the capture's burst sampling (`HotBlockSamples`, `hot_blocks.tsv`: after every 4th pacing check the
  dispatcher runs 32 blocks one per turn), proportional to how often the block runs.
- `native` / `dispatcher` / `chained`: of the sampled turns that ran the block's native code, those that returned for
  a reason of their own (SVC/HLE exit, tier-up, FPSCR mode, unlinked or missed exit as `CountNativeReturn` sees it) and
  those that stopped only at the pacing stop the burst asks for (`CheckWindow` 0), where the exit goes on in native code
  (linked branch or dispatch table). `executions - native`: runs in the interpreter or IL.
- `bytes` = `body + state + marks + exits + literals`: the whole block as this build's ARM64 backend emits it (re-emitted
  at the stop with the device runtime of `Arm64BlockCost`, on any host; on the phone it is the phone's code), by the
  kind of each instruction word: `state` = loads/stores through x19 (guest registers and flags kept in the state) and sp
  (spills); `marks` = dirty-page table (x26) and cycle budget (x28); `exits` = the out-of-line part after `HotBytes`
  (exit paths, shared tails, aborts), link sites, unconditional branches, calls and returns; `literals` = the literal
  pool; `body` = the rest (guest memory, integer, VFP/NEON, conditional branches).
- `run-*`: the ARM64 bytes one run of the block executes (the hot path of `Arm64BlockCost`: guards pass, linked exit),
  by the same parts (`run-exits` counts every branch of the path).
- Thread line: sampled blocks and executions, then over the listed blocks the share of executed bytes that are state,
  marks, exits/branches and state+exits, the share of emitted bytes that are state and exits, and the native runs that
  returned to the dispatcher.

Cost: off, the capture's sampling runs as before (`HotBlockSamples.ProfileBytes` = 0, no counter arrays, one branch per
native entry during a burst); on, two `int[8192]` per thread (64 KB) and the re-emission of N blocks per thread at the
stop. The guest sees nothing of it: registers and guest cycles are the same with and without the key
(`JitBlockProfileTests`). The emitted code does not change (only `Arm64Emitter.CodeBytes`, a read of the assembler's
count, was added).

References: Dynarmic (yuzu) counts block entries for its block profiling and exposes the emitted code per block;
FEX-Emu's JIT stats (`FEXCore` stats per block: guest and host instruction counts, exits); Box64's
`BOX64_DYNAREC_LOG=1/2` prints each dynarec block with its guest instructions and the native bytes it became.
