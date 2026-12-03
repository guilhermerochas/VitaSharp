# CPU phase profile and budget alerts

*[Português](cpu-phases.pt-BR.md)*

Every guest thread keeps a profile of where its host time goes in the CPU dispatcher (`Cpu/PhaseProfile.cs`). It
exists to find slow emulator paths from the log or an F8 capture alone, without the phone and without temporary
instrumentation. Dead Space's audio stopped because a mixer round took longer than the consumer's 11 ms, and the causes
were slow paths hidden behind each other: VFP short-vector blocks run only by the interpreter (~2000 host cycles per
vector instruction), a 13 ms compile on the guest thread, the .NET JIT on first use, GC pauses counted in the guest
clock.

## What is counted

| Phase | What it is |
|---|---|
| `dispatch` | block lookup, dispatch-table republish, exit linking, the loop's bookkeeping (switching blocks) |
| `interp` | a block run by the interpreter |
| `interp-vector` | a block run by the interpreter in VFP short-vector mode |
| `vector-code` | a block's short-vector expansion run as compiled code |
| `native` | native code (chained blocks and interpreter callouts included, HLE calls from it excluded) |
| `il` | IL-compiled blocks |
| `verify` | differential verification and debugging hooks |
| `hle` | HLE calls (waits included, so not budgeted) |
| `throttle` | sleeping off CPU pacing (not budgeted) |

The profile counts while an F8 capture records or keeps its pre-roll (the detailed log, `Util/DebugMode.cs`), with
`--debug-mode`, and for the whole run with `VITASHARP_PHASE_PROF=1`; `VITASHARP_PHASE_PROF=0` keeps it off. It is
off otherwise: measured on x64, it costs 1.3% of a native-code loop and 26% of an interpreted loop of two-instruction
blocks. While on, every dispatcher turn counts its guest cycles and its phase (exact), and host time is sampled: one
turn in 31 is timed and scaled back. `VITASHARP_PHASE_PROF=1` times every turn (every slow single turn is seen); a
capture keeps the sampling, because timing every turn doubles the host time of interpreted code, which the guest
clock counts. A timed turn's dispatch time includes the clock reads themselves (tens of ns).

Rare events are always timed, outside the phase sums: blocks decoded on the guest thread, blocks compiled on the guest
thread (a compile the thread waits for: its guest clock counts it as the thread's own time), and interpreter callouts
from native code (instructions the backend does not translate).

## Alerts

Every 256 K guest cycles a thread checks its budget. A `[phase-alert]` line in the log names the thread and the phase
when:

- the thread spent more than 70 ns of host time per guest cycle in the window (about 200 host cycles at 3 GHz;
  `VITASHARP_PHASE_BUDGET_NS` changes it). Native code runs at 1-5 ns per guest cycle, the interpreter at 10-40, an
  interpreted VFP vector instruction at ~600;
- a quarter or more of the window ran interpreted in hot blocks (1024+ executions without compiled code);
- a block compiled on the guest thread took more than 1 ms;
- a single timed turn took more than 2 ms (a .NET JIT compile or a GC pause on first use, an inline compile, a long
  run without a pacing check).

The first three alerts of each kind per thread are logged, then one in 64; all are counted.

## Where it shows

- **Log** (while the profile counts): `PERF phases <thread>: ...` in the periodic PERF summary (since the last report) and at the end of the run
  (over the run), for the six threads that ran the most guest cycles; `[phase-alert]` lines when they happen.
- **F8 capture**: `context.txt` holds a `cpu-phases:` line per thread at the start and at the stop of the recording;
  `report.txt` has a "CPU phases" section with what each thread did during the recording and the last
  `[phase-alert]` lines of `log.txt`. Desktop and Android alike: there is no key, menu or window for it.

Example (a vector-mode mixer before its blocks were compiled; synthetic numbers of the same shape):

```
PERF phases mixer: 0.30 M guest cycles in 180.0 ms of host time (600.0 ns/cycle); interp-vector 0.30 M cycles 100% 600.0 ns/cycle (longest 0.60 ms); hle 0.0 ms, pacing sleeps 0.0 ms; blocks decoded on the thread 0 (0.0 ms), compiled on the thread 0 (0.0 ms, longest 0.00 ms); interpreter callouts from native code 0; hot blocks interpreted 0 K cycles; alerts 1; timed turns 300
[phase-alert] thread 'mixer': 600 ns of host time per guest cycle over 300 K cycles (budget 70 ns, ~200 host cycles): interp-vector took 100% (600 ns/cycle over 300 K cycles)
```

## Budget tests

`tests/VitaSharp.Tests/CpuBudgetTests.cs` (category `Budget`, part of `Category!=Slow`) checks the paths a warm loop
must take with deterministic counts of the profile, never wall-clock time: a hot block runs as code (no interpreted
block in the loop body, no interpreter callouts), nothing is compiled on the guest thread, block switches stay in
native code (dispatcher turns only at the pacing checks), a VFP vector-mode loop interprets nothing once warm. Short
wait timeouts are covered by `PreciseTimeoutTests`.

## What the hot blocks cost in the phone's backend

The PC runs the x64 backend, so its times say nothing about the ARM64 code. This command compiles the hot blocks of an
F8 capture with the ARM64 backend, on any host (Windows, Linux, macOS), and counts the instructions each one takes:

```
dotnet run -c Release --project tools/VitaSharp.PerfTools -- arm64-blocks <capture folder or zip> [--top 30]
```

One row per block, the most expensive first (executions × ARM64 instructions): the instructions per execution and per
guest cycle, and their kind: `guestmem` (guest loads and stores), `state` (guest registers and flags kept in memory,
spills), `bookkeeping` (the cycle budget, the dirty-page marks), `branch`, `vfp/neon`, `other`. `callouts` are calls to
the interpreter or to HLE, whose own cost is not in the count. The capture is only read.

- **Why instructions and not ns:** on an x64 host the tests' ARM64 sandbox is an emulator (Unicorn), so its times measure
  the emulator. The instruction count is the same on every host; what it leaves out is the phone's caches and pipeline.
  Times come only from an ARM64 host: the `native` phase (ns per guest cycle) of a capture recorded on the phone.
- **What is counted:** the path from the block's entry to its linked exit, with every guard passing and conditional
  guest instructions executed (a wait for another core's exclusive store is not). `Arm64BlockCostAgreesWithTheExecutedInstructions` compares it with the instructions the
  sandbox executes. Each block is compiled alone; the phone can join up to four into one (superblocks), which saves some.
- **Which blocks are hot:** `hot_blocks.tsv` of the capture (`Cpu/HotBlockSamples.cs`): while it records, each thread
  counts 32 consecutive blocks after one pacing check in four. The code comes from `state_start.vss`. A capture made
  before this file existed only says which blocks HLE calls returned to (`hle_calls.tsv`): the table has those, says so,
  and does not show the hot loops.

## Reproducing the phone's timing on the PC (the phone profile)

The phone runs ahead-of-time compiled .NET (no JIT at run time) on slower cores, with waits that never spin, the Mali
GPU and a 4 MB GC gen0 budget. The desktop's phone profile turns all of that on at once:

```
build/phone-profile.sh  --data <empty folder> -- run <game or .vpk> [run options]   # Linux, macOS (Git Bash too)
build/phone-profile.ps1 -Data <empty folder> run <game or .vpk> [run options]       # Windows
```

The script publishes the Native AOT desktop build once into a fixed folder (`<temp>/vitasharp-phone-profile`;
`--publish` / `-Publish` again after a code change; the AOT requirements are in `VitaSharp.Desktop.csproj`: MSVC build
tools on Windows, clang + zlib on Linux, the Xcode command-line tools on macOS), makes a new data folder
case-sensitive as Android's (Windows: `fsutil file setCaseSensitiveInfo`, on an empty folder, no administrator rights
needed; Linux always is; macOS only on a case-sensitive volume), runs with `VITASHARP_PHASE_PROF=1` and prints the
`Phone profile:`, fps, `PERF phases` and `[phase-alert]` lines of the log.

`--phone-profile` (or `VITASHARP_PHONE_PROFILE=1`) on any `VitaSharp.Desktop` command (`Core/Util/PhoneProfile.cs`):

| Option | Phone profile | Android |
|---|---|---|
| waits | `HostTuning.AvoidBusyWaits` (sleep, never spin), ending on time like the phone's nanosleep: only the host timer's measured lateness before a deadline is spun (`HostTuning.PhoneTimerAccuracy`; Windows' timer fires ~0.5 ms late, Linux's tens of microseconds; `VITASHARP_PHONE_PRECISE_WAITS=0` = sleep only) | the same, without any spin (Linux's nanosleep is accurate to tens of microseconds) |
| GPU | `VITASHARP_GPU_PROFILE=mali` (no BCn: ASTC transcoding, tile-based quirks, Mali limits) | the real Mali-G57 |
| guest clock | `VITASHARP_CPU_MHZ=333` | 333 MHz |
| core speed | opt-in `VITASHARP_PHONE_CORE_SLOWDOWN=k` (k > 1, at most 20): each stretch of guest code takes k times its host time on its core, the thread spinning (k-1) times it (`Cpu/CpuCore.SlowCore.cs`; HLE work and waits are not stretched); unset = host speed. Measured 27/11: a desktop core runs a frame's guest code ~7x faster than the phone's A76, so `7` is the starting point | the A76's speed |
| host cores | two (`VITASHARP_PHONE_AFFINITY`, default CPUs n-4 and n-2; `0` = not pinned) | two fast cores + six slow ones |
| GC | `DOTNET_GCgen0size=0x400000` (the process starts itself again when it is missing: the GC reads it at start) | the same, built into the library |
| runtime | Native AOT when run from the script (the log says "runtime with JIT" otherwise) | Native AOT |

A value already in the environment wins over the profile's. The log has one `Phone profile:` line with what the
process really got (cores, gen0, runtime, whether the data folder is case-sensitive), and an F8 capture's notes have
the same as `phone-profile:` (`off` without it).

What it does not reproduce: the ARM64 backend's code (the PC runs the x64 backend; its cost is in the section above), the phone's slower cores beyond the
factor above (it stretches guest code only; the host work of HLE calls and the GPU threads run at the PC's speed; the
phone's six slow cores, where the helper threads go, do not exist either) and the phone's thermal clocks. Linux's timer accuracy is imitated (the waits row), not its cost: the
spin before a deadline takes host CPU the phone does not spend. A game's own folder linked into a test data folder
keeps the case sensitivity of the folder it points to.
