# Save states

Saving and loading the whole emulated machine: a game run directly (one process) or the Vita shell with the
applications it opened (several processes, saved together; see "Several processes").
Code: `src/VitaSharp.Core/SaveState`, the `*.Snapshot.cs` parts next to each class, the generator
`src/VitaSharp.Core.Generators/SnapshotGenerator.cs`. Module coverage: the inventory in `dev-snapshots.md`.

## Use

- **Desktop window:** F5 quick save, F7 quick load, F6 selects slot 1-9, Shift+F5 / Shift+F7 save / load that slot.
  The title bar shows the result. The launcher lists a game's states with their pictures; clicking one starts the
  game and loads it (`--load-state=PATH`, after 120 presented frames).
- **Android:** pause menu "Salvar estado" / "Carregar estado", slots 1-6 with picture and date.
- **Headless tests:** `--save-state=fN[,fN...]` (to `test_fN.vss`), `--load-state-at=fN[,...]` (the last state this
  run saved), `--load-state=PATH[@fN]`.
- Files: `<data>/savestates/<TITLEID>/quick.vss`, `slotN.vss`.

## File

`"VSSTATE\0"`, format version (2), uncompressed header (emulator version, `SnapshotSchema.Hash` = the version of
the hand-written layouts, title id/name, app version, time, guest seconds, PNG picture), then Brotli sections:
`layouts` (first, so a slot list checks it cheaply), `system`, `hle.functions`, `kernel.objects`, `hle:<Module>`,
`memory.blocks`, `mem:<address>` (a bitmap of the non-zero pages, then those pages). Since several processes are
saved: `processes` (each process's pid, application id, title id, suspended, on screen; the first process first),
`process<N>/system`, `process<N>/hle.functions` and `process<N>/hle:<Module>` for the other processes, and
`memory.spaces` (before `memory.blocks`: the pid of the process whose address space holds each block, 0 for CDRAM
and kernel memory); a block in another process's space than the first one's is `mem:<address>@<pid>`. A state of
one process has the sections of the builds before. `appmgr` (since 29/11/2026) holds what the kernel appmgr keeps for
the whole system: the shell's event queue (the 180 0x40-byte records `sceAppMgrReceiveShellEvent` drains), the launches
an application asked for that the shell had not answered (`PendingLaunch`: title, folder, flags, parameter and
callback on an application entry that has no process yet; the load makes that entry when the session does not have
it), the notification requests, the audio-out and input owners, the BGM proxy and whether the shell finished starting.
A state without it keeps the running system's; the load logs `Load state: appmgr: N shell events queued, M launches
waiting for the shell (...)`. `wlan` (since 19/12/2026) holds the Wi-Fi driver's two callback slots (process id and
callback of each one taken), so a program that waits for the driver's report of airplane mode still gets it after a load;
the Wi-Fi switch and airplane mode are the console's and are not saved. A state of a build before it has the slots in each
process's `hle:SystemServicesVsh` (`_wlanCallbackOwner`, `_wlanCallbackUid`) and they are read from there; without those
fields both slots are free. The slot of a process the state does not have is left free (`SaveStateWlanCallbackTests`).

### Several processes

Under the Vita shell every process has its own user address space (the shell and a game are both linked at
0x81000000), its threads, HLE function table and modules, around the one kernel the system shares (the kernel object
table, the kernel process, CDRAM and kernel memory). A save holds them all: every process's threads are held at
their safe points (a GPU scene open in any process waits), each private block is saved with the process whose space
holds it, and blocks that a process that ended left behind are not saved. A load needs the same processes running
(same pids, application ids and titles, each suspended or on screen as when saved: open the same applications in the
same session, then load); otherwise it is refused before anything stops, with the difference in the message. A save
while a process is still starting (from the system's request to create it until the module_start of its libraries
has returned and its main thread runs: `Emulator.Starting`) is deferred with the reason `save state deferred: <title>
(pid ..) is still starting`: that work lives on host threads a state cannot hold. The Gravar tudo start state tries
again (its note says when it was taken and why not before), the pre-roll logs `pre-roll save state skipped:` with the
reason and takes its next state (`SaveStateDeferredWhileStartingTests`). Covered
by `SaveStateMultiProcessTests` (a synthetic shell and application at the same addresses) and
`SaveStateBootAllProcessesTests` (the shell, an application and the kernel process with a plugin, with a pending
launch and queued shell events, booted without their programs; an application that ended before the save; a process
without its boot section; a state without the `appmgr` section).

Pids are kernel object uids (on the Vita the processmgr makes each process an object of sysmem's uid table; only the
kernel process has a fixed one, 0x10005). A new system gives its first process the same pid and application id
whether the session started with the shell or with a game, so a state's first process has the ids its boot gets. A
state whose first process had others (a system that made other objects before its first process; saves are taken
from the first process only) boots too: before anything is made, the first process takes the state's ids
(`Emulator.TakeStateIds`, log
`Boot from a save state: the first process takes the state's ids (pid .. -> ..)`), and a state whose first process
and process list disagree, or whose other process repeats the first one's ids, is refused with the ids
(`SaveStateFirstProcessIdsTests`).

### Kernel setup of another computer

The kernel process (pid 0x10005) and its modules (the user's kernel plugins, the firmware kernel modules shown to
them) are console state, not an option of the session a state is loaded into: a state saved with "Enable Kernel
Plugins" on (a phone capture) loads into the running game of a session started with it off, and the other way. Before
the memory goes back, the load makes the kernel process when the state has its record (kernel.objects) and the system
none, or ends the system's one when the state has none (`SaveStates.MatchKernelProcess`); after it, the state's kernel
modules this session lacks are rebuilt from the state's memory as a boot from the state does (`AddStateKernelModules`,
from the state's `boot` section; a state without it keeps the system's kernel). A kernel module loaded on both sides
with another set (two different plugin lists) is still refused with the module's name: the check made before anything
stops (`KernelSnapshot.ModuleDifference`) leaves out only the kernel modules of the side that has no kernel process.
Ending the session's kernel process also takes its kernel modules out of the object table and of every process's
module list. context.txt of a capture has the `state setup:` line (build, host system, the option and the kernel
process with its module count), and report.txt shows it in "Where" as `save state setup:`. Covered by
`SaveStateKernelSetupTests` and `SessionCaptureTests.Analyzer_reports_the_save_state_setup_of_the_recording`.

### States of other builds

Each `[GenerateSnapshot]` type writes every field in its own length-prefixed block and its `SaveExtra` data in one
more block; `layouts` records, for each type the state holds, its field names in that order with the shape of their
data (primitive kinds, enums by underlying type, nested states by type, no names) and a signature of its
`SaveExtra`/`LoadExtra` (the snapshot reader/writer calls they make, in their control flow: renamed locals, braces and
comments do not change it). A load maps the saved fields to this build's by name, as PPSSPP's versioned `DoState`
sections keep old states loading:

- a field this build no longer has is skipped; a renamed field declares its old names with `[SnapshotAlias("old")]`;
- a field this build added takes the value the older build behaved as, declared on the field with
  `[SnapshotMissing(value)]` (`[SnapshotMissing]`: empty/zero). **Every field added to a saved type needs it**: without
  it, states of older builds are refused with the module's name, never loaded with a guess;
- a field whose data changed shape, or hooks that read or write differently, refuse the state with the module's name;
- a module the saving build did not have keeps its initial state when the game has not used it in this session.

The check runs before anything stops (`SaveStates.CheckSections`), so a refused state leaves the game running. The
format version or `SnapshotSchema.ManualVersion` (raise it whenever a hand-written layout changes: kernel objects,
memory, the container, the HLE function table) still refuse every state of another value. Format 1 (positional,
before 13/11/2026) is refused. Tests: `SaveStateLayoutTests`.

## Safe point

1. Every guest thread is *held*: it parks at its next block boundary at call depth 0 while the emulation and the guest
   clock still run, so threads inside guest callbacks finish them and module service threads (the GXM display queue,
   whose callback waits for vblanks) go idle. The thread with a GPU scene open runs on until the scene ends.
2. The emulation is paused (clock frozen), the GPU queue drained, and every thread checked:
   - parked at depth 0: saved as is;
   - blocked in an HLE wait at depth 0 (`Wait.Until`, `Scheduler.Block`): saved as "about to issue the call" (PC =
     the SVC, registers as at the call); on load the call is issued again and blocks again, with its timeout
     restarted. A reissued condition wait does not release its mutex again (another thread may own it by
     now): it waits for the signal and then takes back the lock count it had released, which is saved;
   - anything else (a nested callback, host work, a condition wait taking its mutex back, a frame in the GXM display
     queue): "not at a safe point", the save resumes for a moment and retries (3 s at most).
3. The whole state is copied to memory (~0.1-0.2 s with the game stopped), the game resumes, the file is compressed
   and written in the background. A per-thread HLE sequence number checks that no thread woke while it was taken.
   Each kernel object is written under its lock. A thread never sleeps off its lead on real time holding the lock of the
   object it blocks on (`Scheduler.Release(thread, sync)`): the clock stands still here, so it would keep it for ever. A
   host wait inside a lock of its own (the GPU's signals, a movie, the location callbacks) uses `Scheduler.Block(sync)`
   for the same reason: the GPU worker, the F8 thread list or a load may need that lock while everything stands. An
   object that stays locked for another reason is named in the log with the threads waiting on it, and the save retries
   until its time is over (`SaveStateLockedObjectTests`).

The log line of a save (and so the F8 capture's log) splits the stop: `N ms with the game stopped: A ms until the safe
point, B of them with the GPU waiting for the display, and C ms copying`. With the GXM display queue A is a few vblanks: the
queue's entries are shown, each at its vblank, and the GPU holds the next scene until the display left its buffer
(`Gxm.WaitForDisplayRelease`); the order of rendering and showing stays. Under a front-end that gives the guest's time
(libretro) those vblanks only come while the save lets the clock pass its limit, which it does for as long as each of its
sleeps really takes (`GuestClock.SleepPastLimit`): counted as the 1 ms asked for, a vblank took 270 ms on a host whose
`Sleep(1)` lasts 15.6 ms, and the GPU gave up waiting for the display after 250 ms. Tests:
`LibretroCoreTests.ASaveWaitsForTheDisplayToReleaseAHeldScene`, `GuestClockRestoreTests.TheClockGoesOnForAsLongAsASaveSleeps`.

## Load

The file is decompressed while the game still runs. Then the threads are held, the service threads idle, the
emulation paused, every guest thread stopped, and: GPU backend replaced (its caches rebuild from guest memory, as
after a LoadExec; render targets the game reads back before drawing are black for a frame; the new renderer keeps the
window's Vulkan instance, device, surface and swapchain, `VulkanRendererOptions.KeepDevice`, on by default for every
front-end: recreating them per load crashed NVIDIA and lost the device on Mali at the second recreation), translated code dropped,
memory blocks and contents restored, HLE function table, kernel objects (new threads with their saved registers;
module service threads kept and given their saved UIDs, matched by name in the same process; one the state has and
this session does not run yet is taken back by its owner from the saved record once the modules' states are loaded,
and one this session made after the save is let go and stops, `IServiceThreadOwner`: the kernel's global work queue
worker, the interrupt thread, the GXM display queue (with its queue), the SceNpMatching2 callback thread, the
SceNpCommon callout threads (by the thread UID in the context's first word) and the thread manager's process workers
(by their saved process), and the calls the running session queued for them are dropped), modules (with which export
entries are in the library database: what kernel modules registered or released after loading), guest clock (exactly the saved time), then the
threads start. The loaded modules must be the saved ones at the same addresses: a game that loads modules late
refuses a state from a different point with a message (restart the game and load again). The modules are compared before anything stops (`KernelSnapshot.ModuleDifference`): the message lists every module of the state not loaded the same way here and every module loaded here that the state does not have, and the log line `Load state refused:` adds the build, format and schema that saved it. The firmware's own kernel modules (`FirmwareKernelModules`, shown when the first other kernel module loads, since 14/11/2026) are no difference when the state has none of them (a build before them, or a moment before they were shown): the load takes them out of the kernel's module list and symbol table and the next kernel module shows them again, as at the saved moment. The module manager's preloads a game gets from the firmware (libSceFt2, libshellsvc and the firmware modules they need, marked `LoadedModule.LoaderPreload`, since 14/11/2026) are no difference either when the state does not have them (a build before them): that process never had them, so the load unloads them before the state's memory comes back (`KernelSnapshot.UnloadAbsentPreloads`, log line `Load state: ... preloaded by this build's module manager, is not in the state`); a module the program loaded itself still refuses the state. A load that fails after that cannot go back to the running session (restart the game). The last load's module check (refused with the reason, or loaded and which preloads it unloaded, with the state's and the session's modules) is `Emulator.StateModuleCheck`, in the F8 capture's context.txt (`state load modules:`) and report.txt (`last save state load:`). Which state the session comes from (slot, build and moment that saved it, never the path) is `Emulator.StateOrigin`, the line `session from save state:` of context.txt, report.txt and info.txt ("none" when no state was loaded). A state saved before 2026-12-03 22:54 UTC (7de661f50) also gets a warning there and in the log: its U4U4U4U4 surfaces may be in the old component order. The date decides because a build's version is only its commit; a state an older build saved later is not recognised. The same warning, with the date `StateOrigin.FiveBitOrderFixedUtc`, covers the U5U6U5 and U1U5U5U5 surfaces of the orders other than RGB and ARGB (59d658b57).

A state saved after a LoadExec (Jak 1 or God of War 1 started from their collection's menu) loads in a new session:
the executable it was saved in is its first module record (`SaveStates.ProgramOf`, read from the sections before the
memory). `--load-state` (the launcher's state list, `rerun` of a Gravar tudo capture) boots that executable directly
(`--self` still wins); F7 or a slot load while another executable of the game runs performs the LoadExec first and
loads once the new program presented 120 frames. The modules are matched by file and segment address, not by UID,
and take the saved UIDs (a direct boot numbers the kernel objects differently from the session that did the LoadExec).
The LoadExec's arguments are not passed again: the saved memory and registers replace whatever the boot set up.
Android does not do the LoadExec step yet (its load from the pause menu refuses such a state with the module message).

## Host resources

Recreated on load: audio ports, AT9/MP3/AAC and H.264 decoders (empty; movies restart on the key frame before the
saved position, a few pictures of drift), MP4 demuxers and AvPlayer media (reopened and seeked), open files
(reopened at their offset), camera captures, system fonts. Dropped: network sockets (the game sees a disconnect).
Saved data, trophies and
registry values the game wrote are the user's (on disk) and are not rolled back.

### The PSP compat core (pspemu)

While SceCompat runs the PSP compat core, the state holds the whole PSP side in SceCompat's section
(`Compat.Snapshot.cs`): SceCompat's own state, the shared SRAM, the mailbox, the core's bus banks, the PSP hardware
(clock, interrupt controller, system control, timers, system time, both DMA controllers with their transfers, DDR,
the scan-out channel, the display controller) with the GE (command registers, matrices, the list in progress with
its stall address and call stack, the CLUT, the carried texture coordinates and normal), the LCD DMA, the Allegrex
(general registers, HI/LO, PC and pending branch, COP0, LL bit, halt, FPU, VFPU with its prefixes) and its runner
(the core's time and interrupt line). The core's thread (`SceCompatCore`) parks between two slices
(`GuestThread.ParksAtSafePoints`): a save holds it there like a guest thread, and a pause stops the core there too.
Before the save, what the GE's rasterizer holds on the GPU goes to memory; after a load its copies are dropped. A
load into a session without a running core gives the saved core thread its body again; a running core the state
does not have stops. Covered by `CompatSaveStateTests` (a synthetic MIPS boot with timer interrupts and a stalled GE
list, saved in the middle and loaded into another emulator, ends as a run never saved).

With the reimplemented PSP kernel (`CompatKernel.Snapshot.cs`) the core's part of the state is the Allegrex and then all the
kernel keeps about the title: threads with their registers and waits, callbacks, objects, interrupts and timers, modules and
the system call table (stubs keep the codes of the build that saved), open files, the picture, the controller, the sound
channels and the display lists. A new mutable field goes into its type's `Transfer`; `CompatKernelReloadTests` compares every
field of the two kernels and names one that is missing. A request ScePspemu still has holds the save back. A state that does
not load stops the title, and `compat_core.txt` says why (`failure: save state not loaded: ...`).

## Tested (desktop, 04/11/2026)

Save, load ~10 s later, play on (headless runs with the scenario inputs). "Pass" = saved, loaded, no crash, the
picture continues from the saved point, frame rate as before the load.

| Game | Family | Result |
|---|---|---|
| Knightin'+ | Construct 2, no video | pass (save select, then the dungeon entered after the load) |
| Uncharted: Golden Abyss | gameplay, NGS, fibers | pass (title and gameplay) |
| F1 2011 | movies, NGS, race | pass (race; intro movie reopened by Mp4) |
| Persona 4 Golden | movies | pass (title) |
| LittleBigPlanet, Devious Dungeon | NGS audio | pass |
| Killzone: Mercenary | AT9, touch gestures | pass (after SystemGesture state) |
| Invizimals | camera / motion | pass (menu) |
| The Deer God, Stardew Valley | Unity | pass |
| Sonic Mania, Blast 'Em Bunnies, Jak and Daxter Collection | misc., AvPlayer (LLE) | pass |
| Tearaway | deferred contexts | pass (06/11/2026: loaded twice in a row in debug mode, Gravar tudo pre-roll states around the loads, moves with the stick after them; no device loss in 3 headless loads) |
| Minecraft, Gravity Rush | NP matching / voice ports, touch / motion, PVF game fonts | pass |
| Jak and Daxter Collection, God of War Collection | LoadExec after a load | pass (06/11/2026: state in the collection menu, loaded, then Jak 1 to PRESS START / God of War 1 to its menu at 30 fps) |
| Jak and Daxter Collection, God of War Collection, Uncharted | state saved after a LoadExec, loaded in a new session | pass (06/11/2026: Jak 1 / God of War 1 gameplay and Uncharted's title (its eboot.bin LoadExecs uncharted.self) with `--load-state` (boots the saved executable) and from the collection's menu (LoadExec first, as F7), 20 / 30 / 60 fps as when saved; rerun of a Gravar tudo capture of Jak 1: 98% of the frames as recorded) |

Modules in use at the save (16/11/2026): Final Fantasy X HD's launcher (Sas) and PCSG00845 (Atrac, its music)
save and load with the sound going on from the saved point. Audioenc/Videoenc/Mp4Recorder, G729, Location,
NetAdhocMatching/Rudp, TriggerUtil and Ime are covered by `SaveStateModulesInUseTests` only (no installed game reaches
them in a short run). The Vita shell with its applications saves and loads since 16/11/2026 (see "Several
processes"); not yet confirmed in a real shell session.
