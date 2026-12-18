<!-- pair: psp-compat.pt-BR.md sha256=28de1ac987e20c5f5a78db0a2eafd8f289fd64baf71f53d314867baed324e961 -->
# PSP compatibility core (SceCompat, ScePspemu, Allegrex)

*Português: [psp-compat.pt-BR.md](psp-compat.pt-BR.md).*

Study and design note for running PSP and PSone titles through the Vita's own PSP emulator (`vs0:app/NPXS10028`,
ScePspemu) on top of the real compatibility core, as a real Vita does.
Product code so far: the Allegrex interpreter (below). Sources: the FW 3.74
`SceCompat` (bootimage), `NPXS10028/eboot.bin`, `pcbc.skprx` and `pcff.skprx` decompiled or dumped with the local RE
tools (`%LOCALAPPDATA%\VitaSharpTools\fw374`, study only, nothing copied), the compat layer source (GPL-3), the VitaMips
notes (Hykem) and the existing HLE (`src/VitaSharp.Core/Hle/Modules/Compat.cs`). psdevwiki pages refuse automated
fetches; read them by hand when a point below says "to confirm".

## How the Vita does it

The Vita SoC has a MIPS core compatible with the PSP's Allegrex. It runs PSP code natively: a small boot code
(`pcbc`) and a PSP 6.6x kernel (`pcff`, a flash0 image whose drivers are the `kermit_*` modules). Everything the PSP
would do through its own hardware (Memory Stick, flash, audio, the Media Engine codecs, Wi-Fi, USB, power, the OSK,
dialogs) the kermit drivers send as **requests** to the ARM side, where ScePspemu (user ARM code, already running in
LLE in VitaSharp) serves them with Vita APIs. `SceCompat` (kernel ARM) is the bridge: it owns the memory the MIPS core
sees, loads the firmware, starts and stops the core, and moves requests, answers and interrupts through a shared SRAM
and a mailbox. PSone titles take the same path (the PSP-side `pops` emulator, with display/audio help from ScePspemu);
PocketStation is emulated on the ARM side by ScePspemu.

Evidence that the compat core is MIPS (the 10/11 work-plan note said "an ARM core", which is wrong):

- The compat layer patches, after the core reports "booted", the word at user address `0x70602D70` (window + `0x602D70`,
  inside the area where `pcbc` is loaded) with `0x0E3F0000`, the MIPS encoding of `jal 0x88FC0000`.
- VitaMips places its own boot code at PSP `0x88600000` (window + `0x600000`, the `pcbc` slot) and starts it with
  `sceCompatStart`.
- ScePspemu has no GE or CPU emulation threads; its threads are the "Remote" servers (`ScePspemuRemoteMsfs`,
  `...Flashfs`, `...Me`, `...AudioOut...`, `...Net`, `...Usb`, `...Osk`, `...Dmacplus`) of the kermit requests.

## 1. What SceCompat 3.74 does

### Memory

| Item | Value | Notes |
|---|---|---|
| Window (`sceCompatAllocCdramWithHole`) | 64 MB, seen by the PSP at `0x88000000` | three blocks of 32/16/16 MB, each allocated cached, uncached and as kernel CDRAM; the middle one is unmapped (the "hole", PSP `0x8A000000`-`0x8B000000`); the last block must sit at base + `0x3000000` (else `0x80010078`). VitaSharp builds it the same way, through SceCompat's sysmem imports: the uncached and kernel views are mirror blocks (the same memory, mapped again in sysmem's alias window `0x50000000`-`0x60000000`), and the hole's pages abort on access (with no data abort handler, as any unmapped page, they read and write ordinary memory; so do the free parts of the alias window, never a host crash) |
| Allegrex address windows | `SceGrabForDriver_E9C25A28(i, paddr)` for i = 0..3, bit 0 of paddr set | 0: base, 1 and 2: base + `0x1000000`, 3: base + `0x3000000` (the compat layer rewrites window 2 to give the PSP the extra 16 MB of the hole) |
| Boot code `pcbc` | CDRAM + `0x600000` (PSP `0x88600000`), at most `0xA00000` | `os0:kd/pcbc.skprx`, `SceSblPcbcBin`, `0x5CE0` bytes |
| flash0 package `pcff` | CDRAM + `0x3000000` (PSP `0x8B000000`), at most `0x2000000` | `vs0:app/NPXS10028/pcff.skprx`, `SceSblPcffBin`, `0x920000` bytes: a table of {name, buffer, size} with PSP pointers, then the files |
| Random seed | CDRAM + `0x3FFF00` (PSP `0x883FFF00`), 4 bytes | from `SceSblSsMgrForDriver_4F9BFBE5` (random) when the window is allocated |
| Boot/suspend handshake word | CDRAM + `0x3D78000` (PSP `0x8BD78000`) | states 1 (core ready), 2 (ARM acknowledged), 3 (core running), 0 (idle) |
| Debug area | CDRAM + `0x3D80000`, `0x40000` | mapped for Deci2p at start (development units) |
| PSP scratchpad / VRAM views | PSP `0x8BD00000` / `0x8BE00000` | the compat layer's names for the top of window 3 |
| `SceCompatMailbox` | ARM physical `0xE5070000`, `0x1000` | doorbells: writing `0xFFFFFFFF` to `+0x80 + n*4` then `+n*4` signals line n to the core and acknowledges it |
| `SceCompatSharedSram` | ARM physical `0xE8100000`, `0x1000`; PSP `0xBFC00000` | the shared block below |
| `SceCompatLCDDMA` | ARM physical `0xE5071000`, `0x1000` | the LCD DMA that copies the PSP framebuffer (480x272, pitch `0x800` bytes) to the Vita framebuffer block (`0x88000` bytes) |
| "dat" block | `0x1038` bytes in SceCompat | filled at start by `SceNpDrmForDriver_D91C3BCE`; `0x1038` is the size of `act.dat` (the activation the PSP-side npdrm reads through `sceCompatDatRead`) |

Shared SRAM offsets (ARM view `+x` = PSP `0xBFC00000 + x`):

| Offset | Use |
|---|---|
| `0x100`, `0x104`, `0x108`, `0x170`..`0x188`, `0x10C`..`0x114` | 32-bit shared registers: `sceCompatWriteShared32(0x80..0x88)` writes `0x100/0x104/0x108/0x170/0x174/0x178/0x17C/0x180/0x184`; `sceCompatReadShared32(0..7, not 3)` reads `0x100/0x170/0x17C/-/0x10C/0x110/0x114/0x188` |
| `0x120`..`0x128`, `0x140` | `sceCompatWriteSharedCtrl`: the three controller words, then the first again at `0x140` (written last, the "new data" marker) |
| `0x800 + i*8` | command entries the core posts (IRQ `0x44+i`): word 0 high 16 bits = channel (< 16), word 1 = the request's PSP address |
| `0x804 + k*8` | the next entry, read again when a channel's queue overflowed |
| `0x840 + c*0x20` | answers (`sceCompatReturnValueEx(c < 3, value[2])`): value, the request's semaphore/response words, then doorbell `c + 7` |
| `0x8C0 + n*8` | virtual interrupts (`sceCompatInterrupt(n = 1..15)`): SceCompat waits up to 1 s for the slot to be 0, writes 1, rings doorbell `n + 0x10` |

### Interrupts and threads (`module_start`)

- IRQ `0x44`-`0x46` ("SceCompat0c".."2c"): the core posted a request. The handler reads the shared SRAM entry, puts
  the request address in the channel's ring (16 channels x 16 entries; full ring: overflow flag) and acknowledges the
  doorbell. Sixteen "SceCompatHandler%d"/"SceCompatVirtualHandler" semaphores wake the channel waiters.
- IRQ `0x47`-`0x49` ("SceCompat0r".."2r"): the core answered; they signal the semaphores `sceCompatWaitIntr(0..2)`
  waits on.
- IRQ `0x4A` ("SceCompatLcdc"): the LCD controller's vsync; `sceCompatLCDCSync` waits on it (through the display's
  scan line: lines `0x1E6`/`0x226`/`1000`/`0x28A` depending on the head).
- A suspend handler (`SceKernelSuspendForDriver_04C05D10`) and a process event handler (table {exit, kill, stop}:
  exit and kill stop the core). Its **stop** entry (0x81001a8c) acts on the owner's stop event of type `0x400`, the
  notice processmgr sends first when it suspends a process (before `0x200`/`0x800`/`0x1000`; processmgr 3.74
  0x810000f4). First the semaphores of `sceCompatSetSuspendSema`: the suspend one is signalled and, when that worked,
  the resume one waited for (ScePspemu's own suspend work runs in between). With the core running and a framebuffer
  block, the LCD DMA closes its frame (`+0xBC` = `0x1000000` until bit 24 reads 1, 5 s), stops (`+0` = 1 until `+8`
  reads 0), its status is cleared (`+0xBC` = `0x11100000` until it reads 0) and the display loses the framebuffer at
  the next vblank (`ksceDisplaySetFrameBuf(NULL, 1)`; an error leaves the core running); a core that has not passed
  the boot handshake is not suspended at all. Then it rings virtual interrupt 10 (power), waits up to 30 s for the
  handshake word to read 1, clears it and reads the core's resume token at shared SRAM `+0x1FC`. A token means the PSP kernel saved its
  state: the core is stopped (Grab released, clock 0, state 1) and the token kept for `sceCompatSuspendResume(1)`,
  which takes the core again, sends secure command `0x10006` with the token, runs the start path (activation and
  license) and the boot handshake 1-2-3. No token: the core keeps running. Every owner's notice ends by setting the
  display's colour space mode SceAVConfig gave (`ksceDisplaySetColorSpaceMode(0, mode)`). VitaSharp does all of it
  (`Compat.OnProcessEvent`, `ProcessEvents.StopNotice`; `CompatLcdDma.EndFrame` waits for a frame copy in flight, so
  the block keeps the last whole picture); the F8 capture's `compat_core.txt` has a `suspend:` line (notices, what the
  last one did, the token, the semaphores).

### Exports (SceCompat, every entry checks the caller is a system program: `0x80010058`)

| Export | What it does |
|---|---|
| `sceCompatAllocCdramWithHole(out[2])` | allocates the window above (once: `0x80010078`), records the owner thread (other callers: `0x8002F001`) |
| `sceCompatCache(op 1/2/3, addr, size)` | invalidate / clean / clean+invalidate on the window, 64-byte lines |
| `sceCompatInitEx(bootParam)` | clears the request rings; releases the Grab windows and maps them again; `SceSblFwLoader` loads `pcff` to CDRAM + `0x3000000` and `pcbc` to CDRAM + `0x600000` (decrypted by the secure processor), writes back the cache; writes the random seed; sets the compat clock (`ScePowerForDriver_FFC84E69(0x14D)`, 333 MHz); `SceGrabForDriver_072B8D93(bootParam)` takes the core; secure command `0x10006` (below) |
| `sceCompatStart()` | maps Deci2p; fills the "dat" block (activation; its error is returned unless the unit is a DEX); checks the rif set by `sceCompatSetRif` (`SceNpDrmForDriver_DACB71F4`, on a kernel stack), invalid and not a DEX: `0x8001000D`; `SceGrabForDriver_379130B2` releases the core from reset; programs the LCD DMA when a framebuffer block exists; state 2 (running). On failure the stop path runs |
| `sceCompatWaitSpecialRequest(1)` | boot handshake: polls the word at `0x8BD78000` until 1 (5 s, else `0x80028005`); secure command `0x30006`; unmasks the doorbells `0x40`-`0x5F` except `0x41` and `0x4E`; writes 2 and waits for 3 (5 s), then 0. `2`/`3`: suspend/resume handshakes (30 s) |
| `sceCompatWaitAndGetRequest(channel < 16, kind < 3)` | waits on the channel's semaphore, pops its ring; returns the request address (>> 1; the low 26 bits locate the 0x80-byte request in the window, invalidated before returning); empty: `0x80010016` |
| `sceCompatReturnValueEx(c < 3, value[2])` | writes the answer (shared SRAM `0x840 + c*0x20`) and rings doorbell `c + 7`; core not started: `0x80027205` |
| `sceCompatInterrupt(1..15)` | virtual interrupt to the core (slot `0x8C0`, doorbell `n + 0x10`); no core: `0x80010086` |
| `sceCompatWaitIntr(0..2)` | waits for an answer interrupt (IRQ `0x47`-`0x49`) |
| `sceCompatRead/WriteShared32`, `sceCompatWriteSharedCtrl` | the shared registers above |
| `sceCompatStop`, `sceCompatUninit`, `sceCompatGetStatus` | stop (5 s lock, `SceGrabForDriver_F13C63DD`, clock 0, state 1); release the framebuffer; state 0/1/2 |
| `sceCompatSuspendResume(1)` | resume a suspended core: Grab, clock, secure command `0x10006` with the saved token, start, handshake 1-2-3; nothing to resume: `0x8001008D` |
| `sceCompatFrameBufferInit`, `sceCompatSetDisplayConfig`, `sceCompatLCDCSync`, `sceCompatGetPrimaryHead`, `sceCompatAvailableColorSpaceSetting` | the display: the framebuffer block, `ksceDisplaySetFrameBuf` 480x272 pitch 512 (wide: `0x100000`), the PSP vsync |
| `sceCompatDatRead`, `sceCompatSetRif`, `sceCompatIdStorageLookup`, `sceCompatGetDevInf`, `sceCompatGetCurrentSecureTick`, `sceCompatGet/SetUpdateState`, `sceCompatGetPeripheralState`, `sceCompatGetPspSystemSoftwareVersion` (`0x295`), `sceCompatGetTitleList`, `sceCompatSetSuspendSema`, `sceCompatCheckPocketStation`, `sceCompatIsPocketStationTitle` | services that do not need the core (already followed by `Compat.cs`) |

### Secure processor (`os0:sm/compat_sm.self`)

SceCompat loads `compat_sm` for each command (`SceSblSmCommForKernel_7863A0CC`, with a `0x90`-byte parameter from
the module), sends one command and stops it again:

- `0x10006` (argument: 0 at InitEx, the resume token at resume): called right after the core is taken. Name unknown
  (to confirm on psdevwiki); by position it prepares the protected compat memory for the boot.
- `0x30006`: the compat layer calls the function `sceCompatSecSetSSRAMAcl`: it sets the access control of the shared SRAM
  once the core reports "ready" (handshake state 1), before the ARM side answers.

Neither returns data to SceCompat beyond a status word; in VitaSharp both become "status 0" in the SM service
emulation, with no cryptography.

### Protocol with ScePspemu

ScePspemu creates one thread per kermit channel and loops `sceCompatWaitAndGetRequest(mode)` →
convert the address → serve → `sceCompatReturnValueEx`. A request is 0x80 bytes: `cmd`, the PSP semaphore id,
the PSP address of the 64-bit response (the answer brings these two words back), then 14 64-bit arguments. Channels (the compat layer's `KermitModes`): 3 msfs
(Memory Stick), 4 flashfs, 5 audio out, 6 ME (the Media Engine codecs run on the ARM side), 7 lowio, 8 PocketStation
/ USB PSPCM, 9 peripheral, 10 WLAN, 11 audio in, 12 USB, 13 utility, 14-15 extra (the compat layer uses 15). Virtual
interrupts to the core (`sceCompatInterrupt`): 1-3 audio, 4-6 ME DMA, 7-8 WLAN, 9 impose, 10 power, 12 USB GPS,
13 USB PSPCM. Controller: ScePspemu writes the pad each frame with `sceCompatWriteSharedCtrl`. Display: the PSP draws
into its VRAM, the LCD DMA copies the framebuffer to `ScePspemuFrameBuffer` and ScePspemu shows it with
`sceDisplaySetFrameBufForCompat`/`sceCompatSetDisplayConfig`. Audio: `kermit_audio` posts PCM on channel 5 and
ScePspemu plays it with `sceAudioOut`.

The file server (channel 3, slot 0; NPXS10028 3.74, `ms0:`). Paths come without the
device, pointers as the core sees them, the answer is a 64-bit value (an error is negative):

| Command | Arguments | Command | Arguments |
|---|---|---|---|
| `0xC5D` change status | path, status, fields | `0xC67` open | path, flags, mode |
| `0xC5E` read | file, buffer, size | `0xC68` rename | old path, new path (only its last name counts) |
| `0xC5F` open directory | path | `0xC69` get status | path, status (`0x58` bytes) |
| `0xC61` remove directory | path | `0xC6A` write | file, buffer, size |
| `0xC62` seek | file, 64-bit offset, from where | `0xC6B` close | file |
| `0xC64` close directory | directory | `0xC6C` remove | path |
| `0xC65` read directory | directory, entry (`0x160` bytes) | `0xC60`, `0xC6F` | device control (path), file control (file): then command, input, its size, output, its size |
| `0xC66` make directory | path, mode | `0xC63`, `0xC6E`, `0xC6D` | start, end, change directory (answers -1) |

It knows one device command, `0x02425818` (free space, a 0x14-byte answer), and one file command, `0x02415050` (the names a
directory gives; 32 at once): any other stops ScePspemu for good, so the kernel never sends one. The server of the PSP
firmware's files (channel 4, slot 0) has the same commands without those two; its paths keep the device
(`flash0:/kd/x.prx`, a directory with `/` at the end) and nothing can be changed.

### Boot order seen in VitaSharp

The real ScePspemu already runs up to `sceCompatInitEx(1)` (log: `SceCompat: InitEx(1): the PSP compat core is not
emulated`): it chose 444 MHz, created its threads, started GXM, took the window, cleaned the two halves
(`sceCompatCache`), registered the suspend semaphores and the framebuffer. After InitEx it calls `sceCompatStart`,
then `sceCompatWaitSpecialRequest(1)`, and starts its request threads.

## 2. What the Allegrex side needs

- **CPU:** the Allegrex ISA: MIPS32 integer core of the R4000 family without 64-bit instructions, plus the Allegrex
  additions (`clz/clo`, `min/max`, `madd/msub(u)`, `ext/ins`, `seb/seh`, `wsbh/wsbw`, `bitrev`, `movz/movn`, `rotr`,
  `halt`, `mfic/mtic`), the single-precision FPU (COP1), COP0 (status, cause, EPC, exceptions, interrupts, cache
  instructions) and the **VFPU** (COP2: 128 registers as 4x4 matrices, prefixes, the transcendental and conversion
  instructions; bit-exact results matter for games). Little endian, 32-bit physical addressing through fixed segments
  (`0x0`/`0x4`/`0x8`/`0xA` mirrors), no TLB.
- **Media Engine:** not needed. The kermit firmware sends ME work (`kermit_me_wrapper`) to ScePspemu on the ARM side.
- **GE (graphics):** compat hardware of the SoC, programmed by the PSP's own `ge.prx`; see "The GE" below. VitaSharp
  needs a GE implementation (display lists, vertex decode, rasterisation to Vulkan, VRAM at window + `0x3E00000`).
  This is the biggest piece.
- **Other PSP-side hardware the kermit kernel touches:** interrupt controller, system timer, DMA controller
  (`dmacman`), the mailbox and shared SRAM above, the LCD controller, cache control; and the KIRK crypto service
  (memlmd decrypts every `~PSP` module of flash0 and of the games). The exact register set must be traced from the
  boot (an "unknown MMIO" log in phase 3 below) rather than guessed.
- **What runs on it:** `pcbc` (the boot code at `0x88600000`), which starts the PSP kernel from the `pcff` package at
  `0x8B000000` (`loadcore`, `sysmem`, the `kermit_*` drivers, `init`, then VSH or the game through `loadexec`). With
  the compat layer, its own patches (running as third-party code, unchanged) swap in the 6.61 flash0 that its installer
  extracted from `661.PBP` (on the PSP side, with `libpsardumper`) into `ux0:app/PSPEMUCFW/flash0`, and add
  `systemctrl`/`inferno`/`popcorn`.

### The Allegrex interpreter in VitaSharp

`src/VitaSharp.Core/Compat/Allegrex` (`AllegrexCore` on an `IAllegrexBus` that receives PSP physical addresses,
`address & 0x1FFFFFFF`): the whole integer ISA with the Allegrex additions, delay slots and branch-likely, the
exceptions through EBase (`0xBFC00200` while Status.BEV is set), COP0 (Status, Cause, EPC, ErrorEPC, EBase, BadVAddr,
Count, the syscall code, the CPU id, the cfc0/ctc0 control registers), interrupt lines Cause.IP0..IP7 (the PSP's
interrupt controller is IP2) taken with Status.IE or `mtic`, halt, syscall/break offered to the host first. The
results MIPS32 leaves unpredictable follow PPSSPP's hardware-checked notes (pspautotests): division by zero,
`0x80000000 / -1`, the partial decode of rotr/rotrv and of the seb/seh/wsbh/wsbw/bitrev group, `ins` with msb < pos,
the reset state. Tests: `tests/VitaSharp.Tests/Allegrex*Tests.cs`.

The FPU (COP1) computes every result exactly in software for the four FCR31 rounding modes, so it does not depend on
the host's FPU mode, with the five IEEE causes, flags and enables (an enabled one takes ExcCode 15), the PSP's
`0x7FC00000` for generated NaNs and its flush-to-zero rule (FS flushes results, tininess before rounding, never
inputs). The VFPU (COP2) is complete: the S/C/R/M/E register views, the prefixes with each instruction's own reach,
every opcode, its arithmetic (round to nearest, denormals as zeros, payload-free NaNs `0x7F800001`), the exact dot
product, and `vrcp`/`vrsq`/`vsqrt`/`vsin`/`vcos`/`vasin`/`vexp2`/`vlog2` through the hardware's interpolator tables
([third_party/ppsspp](../../third_party/ppsspp/README.md)); they and the random generator match outputs recorded on a
PSP (pspautotests `cpu/vfpu/exact`, `cpu/vfpu/vrnd`) bit for bit. COP0 Count reaching Compare raises Cause.IP7.

Three points have no hardware test we know of; VitaSharp follows the MIPS32 architecture, which the Allegrex
implements:

- `add`, `addi` and `sub` raise the overflow exception (PPSSPP and Jpcsp treat them as `addu`/`subu`).
- `di`/`ei` (`mfmc0`) work as in MIPS32 release 2: rt = Status, then Status.IE = the instruction's sc bit.
- An interrupt can be taken with a delay slot next: EPC = the branch, Cause.BD set (PPSSPP only checks outside a slot).

### The PSP-side hardware in VitaSharp

`src/VitaSharp.Core/Compat/Psp` (`PspHardware`, one `IPspMmioDevice` per register block, on `PspBus` for every
address that is not RAM, the shared SRAM or the mailbox; tests: `tests/VitaSharp.Tests/Psp*Tests.cs`, synthetic MIPS
programs on the interpreter). On the Vita the PSP side keeps the Tachyon's core blocks the PSP kernel itself drives;
what the kermit drivers replace (Memory Stick, flash, audio, ME, Wi-Fi, USB, power) goes to the ARM as requests and
has no PSP-side block here. Which of the blocks below the compat core really has is fixed by the boot trace.

| Block (PSP address) | What it does | Sources |
|---|---|---|
| Interrupt controller (`0xBC300000`, `0x00`-`0x2C`) | 64 lines (numbers from Jpcsp's `IntrManager`) in three groups of {masked pending, raw pending, enable}: `0x00`/`0x04`/`0x08` lines 0-31; `0x10`/`0x14`/`0x18` lines 32-63 without 38, 39, 46, 47 (bits 6, 7, 14, 15 read 0); `0x20`/`0x24`/`0x28` those four in bits 0-3. Devices hold their line until acknowledged on the device; latched sources (vblank 30, ME codec 31) are acknowledged by writing their bit to `0x00`. Output: IP2. The mailbox doorbells (`0x40`-`0x5F`, see above) also hold IP2 until their interrupt number is known | uOFW `interruptman/start.S`, Jpcsp `MMIOHandlerInterruptMan` |
| Hardware timers (`0xBC500000`, 4 x `0x10`, views at `+0x100`) | status: cycle (bits 0-21), interrupt enable (22), counting (23), bit 31 the overflow reset with the start; periods completed since the last read in bits 24-31, the status read is the acknowledge; `+4` what is left of the period; `+8`/`+C` the prescaler on 48 MHz; interrupts 15-18 | uOFW `systimer.c`, Jpcsp `MMIOHandlerTimer` |
| System time (`0xBC600000`) | the 1 MHz count (`+0`), the alarm (`+4`): interrupt 19 when the count reaches it, held until the next alarm write | Jpcsp `MMIOHandlerSystemTime` |
| DMA controllers (`0xBC900000` channels 0-7, interrupt 22; `0xBCA00000` 8-15, interrupt 23) | the ARM PL080 register file: interrupt status/clear (`0x00`-`0x18`), enabled channels, configuration (`0x30` bit 0), channels at `0x100 + n*0x20` {source, destination, list item, control, configuration}; memory-to-memory items and lists run at once, the terminal count interrupt per item (control bit 31) passes the channel's mask (configuration bit 15); peripheral flow waits (no PSP-side peripheral yet) | ARM DDI 0196 (PL080 TRM), uOFW `dmacman.c` (`0xC001` = Enable/IE/ITC), Jpcsp `DmacProcessor`/`DmacThread` |
| System control (`0xBC100000`, `0x104` bytes) | reset, bus clock, clock and IO enable bits, clock selections, RAM size and chip version (`0x40`), PLL (`0x68`, bit 7), USB/MS state (`0x80`, nothing connected), fuse id (`0x90`-`0x98`); the 0→1 edge of the SC reset bit asks for a CPU reset. Chip version and fuses of the compat core: unknown, 0 | Jpcsp `MMIOHandlerSystemControl` |
| GE (`0xBD400000`, EDRAM controller `0xBD500000`) | the `GeEngine` of the GE section below behind both regions (`PspGeDevice`), its line on interrupt 25; reset: the GE's reset bit and no interrupt accepted. Only when the bus is also the GE's memory (`PspBus` gives it contiguous views of RAM, VRAM and scratchpad) | uofw `hardware.h` |
| CPU/bus clock ratios (`0xBC200000`) | two 9/9-bit ratios, stored | Jpcsp `MMIOHandlerCpuBusFrequency` |
| DDR controller (`0xBD000000`) | the flush the kermit driver waits on before ringing the ARM: `+4` = buffers completes at once (reads 0), `+0` reads the last completed (inferred from the compat layer's `sceKermitWait`) | Jpcsp `MMIOHandlerDdr`, the compat layer `cef/binary/main.c` |
| Display controller (`0xBE740000`) | the scan timing: 9 MHz pixel clock, 525 pixels x 286 lines (59.94 Hz), the vertical blank from line 272 on the latched interrupt 30; `+4` the line (a write restarts the timing), `+8` the blanks; running from the reset | Jpcsp `MMIOHandlerDisplayController`/`MMIOHandlerLcdc`, PSP IPL SDK `display.c` |
| DMACplus scan-out channel (`0xBC800100`) | the picture the LCD reads: address, pixel format (565/5551/4444/8888), width, stride, scan-out enable | PSP IPL SDK `dmacplus.c` |
| KIRK (`0xBDE00000`, interrupt 24) | the crypto engine memlmd and the DRM modules drive: signature "KIRK", version "0010", command `+0x10`, source/destination `+0x2C`/`+0x30`, start `+0x0C` (1 = phase 1), status `+0x1C` (bit 0 done), result `+0x14`, `+0x28` = 1 acknowledges the interrupt. Commands 1 (private header: the AES and CMAC keys wrapped by the kirk1 key, both AES-CMACs checked, AES-128-CBC IV 0), 4/7 (AES-CBC IV 0 with the key seed's key), 10, 11 (SHA-1), 14 (random, deterministic from the reset), 15; the fuse/user key variants, DNAS and the ECDSA group answer "invalid operation". A command completes at once on the core's time. Keys: see "KIRK" below | Jpcsp `MMIOHandlerKirk`, libkirk `kirk_engine.h` (command set and result codes), RFC 4493 |

Time: the blocks run on the core's own time (`CompatCoreRunner.CoreTimeNs`: cycles at the compat clock plus the
time halted), never the host clock; the runner moves them after every slice and wakes a halted core at their next
event (the COP0 Count/Compare timer, IP7, is the interpreter's own).

### KIRK

Decision (29/11/2026): KIRK is hardware of the compat core (the pcff kernel carries the PSP's own `memlmd`/`semaphore`,
which program `0xBDE00000` directly; no kermit channel or `compat_sm` command carries KIRK work, and the compat layer's
PSP-side `libpsardumper` decrypts `661.PBP` through the same engine), so VitaSharp emulates the engine
(`src/VitaSharp.Compat/Psp/PspKirk.cs`, own C#; the published PSP keys are public information, no code copied).
The keys are **not in the repository**: like a console's hardware secrets they come from a text file the user
provides, `keys/kirk.txt` in the data folder (or `VITASHARP_KIRK_KEYS`), with lines `kirk1 = <32 hex>` and
`kirk7.XX = <32 hex>` (key seed `XX`). Without the file the engine runs (SHA-1, random, the registers), and a command
that needs a missing key answers `KIRK_NOT_ENABLED` (1) with one log line naming the key. Not modelled yet: the fuse
and user key variants (5/6/8/9, they need the console's fuse-derived key), DNAS (2/3) and the ECDSA group (12, 13,
16-18 and command 1's ECDSA form).

### What the boot trace still has to fix

- **The doorbells' PSP interrupt number.** Every `kermit*.prx` in pcff is `~PSP`-encrypted (143 `~PSP` files in
  the package; the keys that open them sit in the encrypted `pcbc`), so the PSP side cannot be read before the core
  boots it. What is known from the PSP-side kermit as reverse-engineered by `vita_kermit` (DaveeFTW): a request
  pulses bit `4 + proc` of `0xBC300050` (proc 0 general, 1 audio, 2 ME) and a "work" request first sets bit `pin` of
  `0xBC300038`, then pulses bit `pin` of `0xBC300050`; the answer wakes a semaphore from an interrupt handler.
  VitaSharp keeps the doorbells on IP2 beside the controller (any line pending for the core holds it) and
  `0xBC300038` as a plain word of the controller's block until the trace gives the number.
- **Chip version and fuses.** Read by `pcbc`/`memlmd` (encrypted); 0 until the trace or a dump from a console.

### The GE (graphics engine)

How FW 3.74 serves it (sources: the strings and imports of `NPXS10028/eboot.bin` and the `SceCompat` decompilation,
study only; uofw's `include/common/hardware.h` for the PSP's GE registers; the compat layer's `the compat layer's compat header`):

- **Nobody on the ARM side runs display lists.** ScePspemu has no GE thread and no GE request server: its "Remote"
  servers are audio out/in, ME (codecs, Atrac, Sas2), Msfs, Flashfs, Net, Usb, Osk, Peripheral, Pocs, Pspcm, AVC
  input and Dmacplus. The pcff carries the PSP's own `ge.prx`/`ge_2.prx`, which program the GE registers at
  `0xBD400000` directly (no kermit driver for the GE), so the display lists are executed by GE hardware in the SoC's
  compat block, as on a PSP.
- **Registers** (uofw): `0xBD400000` reset, `+0x008` the EDRAM size (in KB, low 16 bits), `+0x100` EXEC (bit 0 runs
  the list and reads 1 while it runs; bit 1 the branch condition; bits 8/9 the CALL depth), `+0x108` the list address,
  `+0x10C` the stall address (0: none; the GE waits while the list address equals it), `+0x110`/`+0x114` the CALL
  return addresses, `+0x118`/`+0x11C` the vertex/index addresses, `+0x120`..`+0x128` the origin and its two saved
  copies, `+0x200` the geometry clock, `+0x304` the interrupt status (1 SIGNAL, 2 END, 4 FINISH, 8 error), `+0x308` the
  accepted interrupts, `+0x30C`/`+0x310` their set/acknowledge, `+0x400` the EDRAM size in use, `+0x800 + cmd * 4` the
  last value of each command, `+0xC00`.. the bone, world, view, projection and texgen matrices; the EDRAM controller at
  `0xBD500000`. `ge.prx` waits for EXEC bit 0 to clear after SIGNAL+END and FINISH+END, then reads the two words before
  the list address to know which command stopped it.
- **Memory it draws into:** the PSP's VRAM (physical `0x04000000`, 2 MB), which on the Vita is the top of window 3:
  window + `0x3E00000` (PSP `0x8BE00000`, the compat layer's `SCE_PSPEMU_VRAM`); the scratchpad is window + `0x3D00000`.
- **Where the image goes:** the PSP's display driver points the LCD controller at a framebuffer in VRAM; the
  `SceCompatLCDDMA` (ARM `0xE5071000`, programmed by `sceCompatStart`: 480x272, destination pitch `0x800`, the
  `0x88000`-byte framebuffer block of `sceCompatFrameBufferInit`) copies it into `ScePspemuFrameBuffer`, and ScePspemu
  shows that block with `sceCompatSetDisplayConfig` / `sceDisplaySetFrameBufForCompat`. ScePspemu uses GXM only for
  its own drawing (dialogs, PocketStation, scaling), not for the PSP's.

In VitaSharp the GE is ours: `src/VitaSharp.Core/Compat/Ge` executes the lists (the register block above, the
commands' state, vertex decode) and hands each primitive batch to a rasterizer; the Vulkan one renders into the PSP
framebuffer in PSP memory and writes the pixels back, apart from the GXM renderer.

### The image path to the Vita screen

- **PSP side:** the PSP's display driver draws (or the GE renders) into the VRAM and sets the scan-out channel at
  `0xBC800100`; the display controller raises the vertical blank (interrupt 30) every 16.68 ms of the core's time.
- **ARM side:** `sceCompatStart` programs `SceCompatLCDDMA` (`0xE5071000`) with the destination only (`+0x34` 480,
  `+0x3C` 272, `+0x4C` the framebuffer block's address, `+0x50` the pitch `0x800`, `+0x94` 2, `+0x98` 1, `+0xC0`
  `0x1000000`, `+4` 1 to start); the suspend path ends the frame (`+0xBC`) and stops it (`+0` 1, `+8` back to 0). Its
  frame interrupt is IRQ `0x4A`. VitaSharp's `CompatLcdDma` copies the scan-out picture into the block at every PSP
  blank and converts it to A8B8G8R8; that the source is the scan-out channel is inferred (SceCompat never programs a
  source), to confirm with the boot trace.
- **On screen:** ScePspemu shows the block with `sceCompatSetDisplayConfig` (`ksceDisplaySetFrameBuf`, 480x272 pitch
  512). `sceDisplaySetFrameBufForCompat(x, y, width, height, pParam, opt)` (syscall `0x45BCB941`: x, y, width and a
  block {height, pParam, opt, sizes}; checks in `Display.Compat.cs`) is **not a second plane**: display.skprx 3.74
  (`FUN_810023b8`, study only) programs the head's **plane 0** IFTU unit (the one `sceDisplaySetFrameBuf` uses) with
  the framebuffer scaled into the rectangle (x, y, width, height), and writes the process's plane 0 record, the record
  `ksceDisplaySetFrameBufInternal` writes (and whose rectangle it clears). So the last of the two calls is on screen,
  `sceDisplayGetFrameBuf` reads it back, null leaves plane 0 without a framebuffer, the rest of the screen is black,
  bit 20 of the SceDisplayFrameBuf's flags is the IFTU's bilinear filter (not a plane number), and with `opt` the IFTU
  converts into the `opt` buffer instead of the screen: opt's width x height A8B8G8R8 pixels at opt's pitch, the
  picture scaled into the rectangle and every other pixel 0, the call waiting for the unit (`IftuMemoryConversion`,
  run in GPU order). A null framebuffer (here or in `sceDisplaySetFrameBuf`) gives the plane's unit an input without
  a framebuffer: a black screen with the shell's overlay over it; `sceDisplaySetFrameBuf(null, IMMEDIATE)` is refused
  (`0x80290006`) once the plane has had a framebuffer (the record keeps its pitch), and a sync above 1 always is. Format `0x50000000`
  is 16-bit A1B5G5R5 (IFTU format 4, the partner of A8B8G8R8's `0x10`). `ksceDisplaySetMergeConf(head, merge, alpha)`
  only acts on **plane 1** (IFTU unit `2h+1`, the shell's overlay): `SceIftuForDriver_AF19FD85` and `_357EAE24` accept
  units 1 and 3 only, so its `alpha(2h, 0)` call fails (`0x803F0700`) and does nothing; boot sets merge 4 and alpha
  `0xFF` on head 1 only. The presenter shows the placed plane 0 (`PresentCommand.Placement`,
  `VulkanRenderer.CompatPlane.cs`; not part of GPU dumps) with the shell's overlay over it, as plane 1 is merged over
  plane 0.

### Allegrex speed: the block cache and the planned IL tier

The PSP core runs at 333 MHz, so the interpreter has to sustain hundreds of millions of instructions per second
for games to run at their native rate. Measure with `build/bench.sh --filter '*AllegrexBenchmarks*'`
(tests/VitaSharp.Benchmarks/AllegrexBenchmarks.cs: integer, FPU, VFPU and call/memory loops, the time per
instruction).

**Block cache (done).** `AllegrexCore.Blocks.cs` decodes straight-line runs once (to a branch and its delay slot, a
system instruction or a page end) into an array of small records: an operation code with the register numbers and the
extended immediate already extracted. A jump table runs the common integer instructions inline (ALU, beq/bne, j/jal,
jr/jalr, lw/sw); everything else goes through the full decoder. The inline instructions skip the per-instruction PC
and Count bookkeeping, which is brought up to date before any other instruction, before an exception and at the end of
a run, so whatever can observe it sees the values of the one-at-a-time core. A block remembers the block it last
continued to, and a branch whose delay slot is plain goes straight into it without a lookup. Interrupts are checked
between runs; whatever can make one pending ends the run (RaiseInterrupt/ClearInterrupt, COP0 and interrupt-control
instructions, eret, exceptions, halt, Stop, a store a device answers with an interrupt), and a run stops at the
instruction where Count reaches Compare, so events keep the per-instruction order. Blocks are keyed by physical
address in 4 KB pages; the core's own stores drop the written page's blocks, the cache instruction drops a page
(I-cache hit operations) or everything (index operations), the DMA controllers report what they write
(`PspDmac.CodeWritten`), and other writers outside the core call `AllegrexCore.InvalidateCode` on the core's thread.
That is stricter than the PSP, whose I-cache does not see stores at all. `sync` stays a no-op: it orders memory
accesses and does not touch the I-cache.

**FPU and VFPU in the block (done).** COP1, lwc1/swc1 and opcodes 0x18/0x19 go straight to their handler, past the
decoder's switches, with only the exception PC set. add.s/sub.s/mul.s decode fully and take a short path when both
operands are normal or zero, the rounding mode is nearest and the result is normal or zero (the result and the
inexact cause as `Arithmetic` gives them); vadd/vsub/vmul/vdot decode their lanes once and take a short path while the
S, T and D prefixes are at rest. Anything else takes the full handler (`AllegrexCore.FastPaths.cs`).

**IL tier (done).** `AllegrexCore.Il.cs`, the same pattern as the ARM CPU's `Backends/IlJitCompiler.cs`:

1. Hotness: a block counts its instructions at each entry; past `AllegrexCore.IlHotInstructions` (200 000 by default)
   its region is compiled once, on the core's thread.
2. Regions: the hot block and up to 15 decoded blocks its branches reach (taken and fall-through targets, jumps) go
   into one `DynamicMethod`. A branch, or a jr, to a block of the region is a jump inside it, so a loop stays in
   compiled code; each block is entered only when the instruction budget holds all of it.
3. Code: the general and FPU registers and FCR31 it touches live in locals (FPU registers as floats, bit-cast at the
   boundaries), loaded at entry and written back at every exit; the VFPU registers stay in the core's bank. It compiles the plain ALU instructions, lw/sw,
   add.s/sub.s/mul.s inline (the host's float operation, with the inexact cause and the range checked beside it; the
   region is entered only in round-to-nearest with no FPU exception enabled), vadd/vsub/vmul as one SIMD operation on
   the bank (`AllegrexCore.VfpuBank.cs`: a column vector is one 16-byte load, any other lane order is gathered; a lane
   whose result is a NaN or a nonzero value at or below FLT_MIN sends the instruction to the lane-by-lane rules, so the
   result stays bit for bit the interpreter's; as PPSSPP's IRCompVFPU turns a whole-vector op into one Vec4 op and its
   x64 backend into one SSE instruction) and vdot through a scalar `Dot4` on the bank (the region is entered only with
   the prefixes at rest), and the closing branch:
   beq/bne/j/jal/jr/jalr and, from the encoding, blez/bgtz, bltz/bgez/bltzal/bgezal and every branch-likely form (not
   taken: the delay slot is annulled and not counted). The hottest general instructions are also compiled straight to
   IL, as PPSSPP's IRCompALU/IRCompLoadStore do: lb/lbu/lh/lhu and sb/sh outside a delay slot, mult/multu (HI and LO
   in the core), mfhi/mflo/mthi/mtlo, seb/seh, ext/ins. The other instructions that touch only the general registers,
   HI/LO and memory and neither branch nor end a block (mult/div, madd/msub, mfhi/mflo, variable shifts, rotations,
   clz/clo, min/max, add/sub/addi, traps, wsbh/bitrev, byte and halfword stores in a delay slot, unaligned loads and
   stores, ll/sc) are handed to the interpreter one at a time from inside the compiled code (`InterpretInline`: the written
   register locals go to the core first and every local is loaded again after), as Dolphin's
   `Jit64::FallBackToInterpreter` and PPSSPP's IR fallback do, instead of leaving the whole block uncompiled; a lw/sw
   in a delay slot goes the same way.
4. Exactness: a misaligned lw/sw/lh/lhu/sh leaves before the instruction, so the interpreter raises the address error at the
   exact PC; a store that ends the run, or an FPU exception (from the full handler a non-fast case falls to), leaves
   after it. An instruction the interpreter runs from compiled code raises its own exceptions with its PC and, in a
   delay slot, Cause.BD and the branch's PC, and compiled code then leaves.
5. Invalidation: every member block lists the region's head; dropping any member drops the region.
6. Native AOT (Android) has no Reflection.Emit: `IlTierSupported` is false there, blocks never ask to be compiled, and
   the block cache is the fast path (measured on a PC with a Native AOT build: about 1.6 ns per integer instruction,
   10 ns per add.s/mul.s, 19 ns per vadd.q/vmul.q before the block cache's vadd/vsub/vmul took the same SIMD code).
7. Tests: `AllegrexIlTierTests` runs every other Allegrex test again with the tier forced on and one-instruction
   blocks, so even a test that runs a single instruction runs it compiled.
8. The F8 capture's `compat_core.txt` line `il tier:` gives the share of instructions in compiled code, the first
   blockers of hot blocks left uncompiled and the instructions compiled code still hands to the interpreter (count
   and the most frequent kinds): the next instructions worth compiling. It also counts the vadd/vsub/vmul the SIMD
   check sent lane by lane and the regions entered with a VFPU prefix set (the interpreter takes their first
   instruction: compiling the prefixes is the next VFPU step when that count is high).

### Open boot

Our own boot of the PSP kernel for users without a `pcbc.bin` (work-plan item "`pcbc` aberto", slices a-g; the user's
`pcbc.bin` keeps priority when present). On a Vita the decrypted `pcbc` is the PSP 6.6x "reboot" code at `0x88600000`
(Jpcsp `reboot.java`: reboot base = kernel start + `0x600000`): it reads files from the pcff table by name
(the compat layer `payloadex`: `sceKernelBootLoadFile(BootFile{name, buffer, size})`), checks `pspbtcnf.bin`, loads sysmem and
loadcore and jumps to their bootstart; the `~PSP` header is the PSP's PRX header (psdevwiki "PRX", uOFW, Jpcsp). These
are used as the contract only; nothing is copied.

- **Slice a (done): the pcff reader** (`Compat/Psp/PcffPackage.cs`). After SceSblFwLoader loads pcff, InitEx reads the
  table at PSP `0x8B000000` (12-byte entries {name, data, size}, PSP pointers, ended by the first name that is not a
  pointer into the package) and each `~PSP` header (attribute `+0x04`, decrypted size `+0x28`, file size `+0x2C`,
  tag `+0xD0`; the name at `+0x0A` is zeroed in the pcff). Nothing is decrypted. Known tags (FW 3.74's pcff):
  `0x4C94A1F0` kernel (every boot-config module and `pspbtcnf.bin` itself), `0x457B9AF0` user/vsh libraries,
  `0x457B90F0` `hvauth_r.prx` (the only public one).
- **F8 (`compat_core.txt`)**: `pcff: N modules in M files (size), tags {0x4C94A1F0 kernel xN, ...}`; one
  `pcff problem: entry i "name" <kind>: <detail>` line per file with a problem (`truncated`: name or data past the
  loaded package; `bad-header`: `~PSP` shorter than `0x150`, file size not the table's, decrypted size 0;
  `unknown-tag`); `pcff: not read: <why>` without a table or when the loader failed; and
  `boot: open stage=pcff module=<name|-> tag=<0x...|-> result=<ok|not-loaded|no-table|truncated|bad-header|unknown-tag>`.
  The log has the same stage as `SceCompat: open boot: stage=pcff ...` plus the tag summary.
- **Slice c (done): the boot config and the boot mode** (`Compat/Psp/PspBootConfig.cs`). `PspBootConfig.Parse`
  takes the decrypted `/kd/pspbtcnf.bin` (slice b will feed it): a `0x40`-byte header (signature `0x0F803001`, devkit
  `+0x04`, mode table `+0x10`/count `+0x14`, module table `+0x20`/count `+0x24`, name table `+0x30`..`+0x34`), `0x20`-byte
  modes {u16 entries scanned, u16 first entry, run level, second word} and `0x20`-byte module entries {path offset,
  u16 run level mask at `+0x08`, load mode `+0x0A`, signature check `+0x0B`, hash `+0x10`} (public layout: pspsdk/procfw
  `pspbtcnf.h`, the compat layer `BtcnfHeader`; run level bits VSH `0x01`, GAME `0x02`, UPDATER `0x04`, POPS `0x08`, APP
  `0x20`, UMDEMU `0x40`, MLNAPP `0x80`, the "VGUPAEM" letters of the btcnf text form). `Select(apitype)` maps the
  apitype ScePspemu writes at PSP `0x89FF0000` to its run level (pspsdk `pspinit.h` names: `0x123`/`0x124` UMD
  emulation from the memory stick = a PSP game / an EBOOT.PBP → UMDEMU, `0x144` the memory stick PSone → POPS, plus
  disc, updater, VSH and MLN apps), takes the mode whose run level word is that bit (that the mode word holds the bit
  is our reading of the public layout until the first decrypted boot config confirms it) and returns the entries of
  its range with that bit, in table order. InitEx and Start read the apitype and choose the mode; while the file is
  still `~PSP` (no key) the stage says so.
- **F8 (`compat_core.txt`)**: `boot: open stage=btcnf module=</kd/pspbtcnf.bin|-> tag=<0x...|-> result=<ok|no-pcff|
  not-found|encrypted-no-key|bad-magic|truncated|unterminated-path|unknown-apitype|no-mode> (<detail>)` (ok adds
  `mode= runlevel= apitype= modules=`) and, with a mode, `btcnf: mode <n> (0x<apitype>): N modules [first six, +k]`.
  On a Vita today: `result=encrypted-no-key` with tag `0x4C94A1F0`. The log has the same lines as
  `SceCompat: open boot (InitEx|Start): ...`.
- **Slice b (done): the kernel modules' decryption** (`Compat/Psp/PspModuleDecrypter.cs`). On a console the `~PSP`
  modules of the pcff are decrypted on the PSP side (the pcbc's loader, then memlmd) by the KIRK engine: the tag key
  spread over nine blocks (the first byte of block i is i) is decrypted with the kirk7 key of the tag's seed
  (command 7); the `0x150`-byte header is reordered, its `0x5C..0xBC` part decrypted with the same seed carries the
  header's SHA-1 (command 11 over `0x14C` bytes) and, mixed with the scrambled tag key, the KIRK command 1 header's
  wrapped keys and CMACs; command 1 then checks both CMACs and decrypts the data (the 6.xx scheme for 16-byte tag
  keys, as PPSSPP's PrxDecrypter documents it; own C#). VitaSharp runs the same steps on the host with the user's
  keys: the tag key of `keys/pspemu.txt` and the KIRK keys of `keys/kirk.txt` (`kirk1` and the tag's `kirk7.XX`; the
  seed is the one of the user's kirk7 keys that passes the header's SHA-1, the check memlmd itself makes). InitEx
  decrypts `/kd/pspbtcnf.bin` this way and parses it (slice c). Not done: the 0x90-byte tag keys of the older scheme
  (`unsupported-key`), the ECDSA-signed variant.
- **F8 (`compat_core.txt`)**: `psp kernel decrypt: /kd/pspbtcnf.bin ok (kirk7 seed 0xNN, 0xN bytes)`, or
  `... failed: <too-short|not-module|bad-size|unsupported-key|no-kirk1|no-kirk7-key|header-check-failed|kirk-failed>
  (<why>)`, or `not run (no user key of tag 0x4C94A1F0)`; never a key byte. With the key and a failed decryption the
  btcnf line says `result=encrypted-key-present (... the decryption failed: <why>)`; decrypted, the btcnf line is
  `result=ok` with the tag.

### Reimplemented kernel

The titles run on the Allegrex with a kernel of ours in C# (`src/VitaSharp.Compat.Kernel`, namespace
`VitaSharp.Core.Compat.Kernel`): no kernel code on the Allegrex, nothing of the firmware's 6.61 kernel and no keys. It is
the "Reimplementation" source of the option below and replaces the open boot code of the previous section. Contracts
from the open PSPSDK (headers, error codes) and PPSSPP's `Core/HLE` and `Core/ELF`, studied for behaviour only.

- **Modules** (`CompatElfFile`, `CompatModuleLoader`): an unencrypted ELF or PRX; a PRX goes to the lowest free address of
  the user partition (`0x08800000..0x0A000000`, the first `0x4000` bytes are the console's usersystemlib) and its
  relocations (types 16, 32, 26, HI16, LO16) are applied. `~PSP`/`~SCE` answer `0x80020148`.
- **Program files** (`CompatProgramFile`, `CompatPackedRelocations`): the module itself or an `EBOOT.PBP` (its `DATA.PSP`
  part); packed relocations (type B, program header `0x700000A1`). A cut file or a bad relocation answers `0x8002012D`
  and takes no memory.
- **Variables** (`CompatVariableImport`): the address of another module's variable goes into the user's code and data,
  whichever of the two loads first. Without an exporter the places keep what the file has.
- **Title's modules** (`ModuleLibrary`, `CompatKernel.Modules`): load (path or buffer), start, stop, unload, self unload
  and the questions about modules. `module_start`/`module_stop` run on their own thread, made with the module's thread
  parameters; their result decides what becomes of the module. A file comes by path or from an open
  file (`sceKernelLoadModuleByID`: the rest of it). Text and data sizes come from the segments, not the sections.
- **Synchronization** (`CompatKernel.Synchronization`, one way to wait, time out, cancel and delete for every object):
  semaphores, event flags, mutexes (a thread that ends gives its own back), light mutexes (state in the title's work area),
  message boxes (the messages stay in the title's memory), fixed and variable pools, message pipes.
- **Message pipes** (`MessagePipeLibrary`): bytes in the order they were sent, through a buffer in the user partition or,
  with size 0, straight from sender to receiver. A "full" receive takes what is there and waits for the rest, which it keeps
  when its wait ends early; a "full" send goes into the buffer whole or waits, and nobody goes past a sender that waits. As
  pspautotests' `threads/msgpipe` recorded. Ours where nothing was recorded: a `Try` call that fails moves no byte.
- **Imports and exports** (`CompatLinker`): by library and NID (the first four bytes of the name's SHA-1). An import stub
  becomes a jump to the function another module exports, else `jr $ra; syscall code`, the code being the function's
  place in the table. A library that comes with a later module patches the stubs that waited for it.
- **System calls**: the Allegrex's trap handler finds the function of the code and runs its C# handler (`ThreadLibrary`,
  `MemoryLibrary`, `SystemLibrary`): arguments in `$a0..$a3`, `$t0..$t3`, result in `$v0`. Without a handler: the console's
  `0x8002013A`, one log line with the module, the library and the NID, and a line in the F8.
- **Threads** (`CompatKernel.Threads`): the ready thread of the lowest priority number runs until it waits, ends or a
  better one is ready. Time is the core's (instructions at its clock plus the time skipped with every thread waiting),
  never the host's. A thread's registers are taken between two instructions, never inside a branch.
- **Memory**: blocks of 256 bytes in the user partition; thread stacks from its top.
- **Callbacks** (`CompatKernel.Callbacks`): a callback notified while its thread is in a "CB" wait runs on that thread when
  no better one wants the core: the kernel puts its arguments (notifications, the last argument, the callback's own) on the
  thread's context with a return address that is a system call, and the wait goes on after it, at the end of the queue,
  with what the callback did counted and its time part of the timeout. A callback that waits with callbacks lets others
  run, one level deep; a result that is not 0 deletes the callback.
- **Interrupts** (`CompatKernel.Interrupts`, `.Timers`): the kernel keeps the PSP-side hardware (`PspHardware`) at its own
  time, reads its interrupt controller between two instructions and runs the title's handlers one after the other: the
  vertical blank's sub-interrupts, alarms and virtual timers. A handler is a context of its own on the interrupt stack (the
  top of the usersystemlib's memory) that no thread outranks; a wait in it answers `0x80020064`. With interrupts or the
  dispatch suspended nothing takes the core and a wait answers `0x800201A7`.
- **Halt**: with every thread waiting, time jumps to the next event that can end a wait (a timeout, a timer, a vertical
  blank somebody wants). Under `CompatCoreRunner` (`CompatKernelCore`) the core halts until it instead. No such event: idle.
- **Display** (`CompatKernel.Display`, `DisplayLibrary`): the vertical blank waits and the framebuffer, which goes to the
  hardware's scan-out channel at the vertical blank, so `CompatLcdDma` copies it into ScePspemu's block at the next one. As
  pspautotests' `display/setframebuf` recorded: a new stride or format counts as shown at once, the address from the blank on. The blank
  takes 13 lines for the title, the vsync the last 3 of them (`display/isstate`).
- **Controller** (`CompatKernel.Controller`, `ControllerLibrary`): `sceCtrl`. ScePspemu's main thread writes the pad after
  each Vita vertical blank with `sceCompatWriteSharedCtrl`: the low half of the Vita pad's time stamp, the buttons (the same bits on both
  consoles) and the sticks (left x, left y, right x, right y, a byte each), then the time again as the mark. The kernel
  takes a sample at each vertical blank, after the title's handlers, or at the title's cycle (5555 to 20000 us), and keeps
  64. A read gives the ones not read yet or waits for the next; a peek never waits. A half-written pad is not taken. The
  calls that name a port (`...Positive2`, `...Negative2`) give port 0 both sticks; no driver adds a controller to the others
  (`0x80000004`). Rapid fire changes the samples as they are taken (contracts of both from uOFW's `ctrl`, studied only).
- **Display lists** (`CompatKernel.Graphics`, `GraphicsLibrary`): `sceGe_user` on the emulated GE's registers. The GE stops
  at every SIGNAL and FINISH with interrupt 25, which takes the kernel 10 us later (the GE's own work takes no time): it runs
  the title's function, then the GE goes on with the list, or the next one starts. Up to 64 lists; waits, the stall address,
  break/continue, software jumps and calls, the pause and synchronizing signals, the GE's state in the title's memory
  (`CompatGraphicsContext`, our own layout but for EXEC and the addresses; restoring it runs its LOADCLUT again). As
  pspautotests' `gpu/ge` and `gpu/signals` recorded. A list of more than 4 million commands goes on later, after the time they
  take (2 CPU cycles each, PPSSPP), so the title's threads run meanwhile; one that only jumps back waits for the title to change it and costs nothing. A stopped list and a software call keep the GE's two
  plain calls (uOFW's `ge.c`). The texture and CLUT address signals (`0x20`-`0x30`, `0x38`) leave the commands that set the
  address in the list, in the signal's place.
  A title says its kit with `sceKernelSetCompiledSdkVersion*`: older ones get other answers.
- **Sound** (`CompatKernel.Sound`, `AudioLibrary`): `sceAudio`'s output. Eight channels (stereo or mono, a volume per side)
  are mixed into blocks of 64 frames at 44100 Hz; one more channel (`Output2`, `SRC`) has its own rate and goes whole, with
  its volume. ScePspemu's audio server plays both: channel 5, slot 1, command `0x3DF` (block address) and `0x3E4` (address,
  frames, volume with `0x8000` as 1, rate); its virtual interrupts 1 and 2 ask for the next one, so a call that waits goes at
  the pace of the Vita's output. Its first interrupt comes at once: a title is one block or buffer further ahead than on a
  PSP. Without ScePspemu the kernel's time is the clock. Answers as pspautotests' `audio/sceaudio`, `output2` and `blocking`
  recorded.
- **ScePspemu** (`CompatKernel.Host`): stays the firmware's. `sceCompatInitEx` makes the kernel over the window,
  `sceCompatStart` gives it to `CompatCoreRunner` in place of the bare core, and the kernel does what the Allegrex side does
  towards the ARM side: the handshake word, the requests through the shared SRAM and the answers' doorbells (files and
  sound today; ME and power with their slices). A thread whose call needs a request waits while the others run. After the
  handshake the kernel reads the program ScePspemu named at PSP `0x89FF0008` and starts it. With "PSP kernel" set to
  "Reimplementation", and on Automatic without a valid file of yours.
- **Files** (`FileLibrary`, `CompatKernel.Files`): `IoFileMgrForUser` open, close, read, write, seek, remove, rename,
  directories, status and the current directory, on `ms0:`/`fatms0:`, and `flash0:` from the installed firmware. What the kernel checks itself answers as pspautotests'
  `io/file` recorded on a PSP; the rest is ScePspemu's answer.

Slices (40 minutes each, each with synthetic modules):

1. Done: module load, relocation, linking, system calls, threads (create, start, exit, delete, delay, sleep, wake-up,
   wait for the end), memory blocks, standard output, exit (`CompatKernelTests`). ScePspemu's title came with slice 5.
2. Done: program files: the `EBOOT.PBP` container, packed relocations (type B), variable imports, the module's thread
   parameters, `ModuleMgrForUser` (`CompatKernelTests.Modules`).
3. Done: semaphores, event flags, mutexes, light mutexes, message boxes, message pipes, pools and callbacks
   (`CompatKernelTests.Synchronization`, `.Pools`, `.Pipes`, `.Callbacks`).
4. Done: interrupts, vertical blank, alarms, virtual timers, system time, the core's halt, the kernel under
   `CompatCoreRunner` (`CompatKernelTests.Interrupts`). Also done (4b): its save
   state (`CompatKernelReloadTests`: every test of the kernel again, saved and loaded into a new kernel at each step). Left:
   a save waits while ScePspemu has a request of the title's; after that the state is refused with the request's name.
5. Done: ScePspemu: handshake, requests and answers, the title it names, files (`IoFileMgrForUser`) and
   `sceKernelLoadModuleByID` (`CompatKernelTests.Files`). Also done (5b): the asynchronous calls and `sceIoChstat`
   (`CompatKernelTests.AsyncFiles`): a file that uses them has a kernel thread, so an operation starts and ends at that
   thread's priority, as on a PSP. Also done (5c): `sceIoDevctl`, `sceIoIoctl`, `flash0:` and the standard files
   (`CompatKernelTests.Devices`): the kernel answers for the memory stick itself (it is in, assigned, can be written, the
   callbacks), and only the free space and the name filter ask ScePspemu. Left (5d): moving a file by its whole path
   (`0x02415830`), a current directory for each thread; encrypted files (`0x0410xxxx`) come with slice 10.
6. Done: the title's picture on the Vita's screen and the controller (`CompatKernelTests.Controller`,
   `PspKernelSourceTests.Screen`): a homebrew that draws with the CPU shows its picture and takes input. Also done (6b):
   `sceDisplayGetFramePerSec`, `sceDisplayIsVsync`, the rapid fire and the two-stick calls of `sceCtrl`.
7. Done: display lists on the emulated GE (`CompatKernelTests.Graphics`, `PspKernelSourceTests.ATitleDrawsWithTheGe`): a
   homebrew draws a rectangle and a triangle and shows them. Also done (7b): long lists, the texture and CLUT address
   signals, the CLUT in a saved state and the plain calls across a break (`CompatKernelTests.GraphicsLists`). Left (7c): the
   time the GE's work takes (the open sources only estimate it), and the depth of a list's own software-call stack.
8. Done: sound (`CompatKernelTests.Sound`, `PspKernelSourceTests.ATitlesToneReachesTheSoundOutput`): a homebrew's tone
   reaches the Vita's sound output. Left (8b): the microphone, `sceAudioOneshotOutput` and `sceVaudio`.
9. Utilities, savedata, power, clock.
10. Games: encrypted modules with the user's own keys (`PspModuleDecrypter`), then the libraries each game asks for, from
    the F8's list.

**F8 (`compat_core.txt`)**, only with this kernel in use: `compat kernel: reimplemented (C#), state <Stopped|Running|Idle|
Exited|Failed>, modules <name at address>, functions with a handler N, without N`, and one line per imported function
nothing answers: `compat kernel: no handler: <library> NID 0x... (module <name>), calls N`. Then one line per module
(`module <name>: file <Module|Pbp>, <status>, size, relocations, start, stop`), one per synchronization object
(`object <id> <type> <name>: owner <thread|none>, waiting <threads|none>`; a message pipe also says `holds N of N bytes`
and how many more each waiting thread sends or receives; a `file operation` says
`<call> of file N <None|Queued|Running|Done>`), one per notified callback still to run
(`pending callback <id> <name>: thread <name>, notified N, argument 0x...`), what each thread waited for when the title
went idle (`idle threads:`), the last file refused and why (`last file refused:`), and each variable without an exporter
(`no exporter: variable <library> NID 0x... (module <name>), places N`). ScePspemu: `ScePspemu: handshake <Ready|Running>,
title <path>, requests N, answers N, last error <call and code|none>`, one line per request without an answer (`pending
request <call> <path>: thread <name>, since T us of T us`) and per open file (`open file <id>: <path>, flags 0x...`) and per device
or file command nothing answers (`control refused: <device> 0x<command>, input N bytes, output N bytes: 0x<error>`), with
the title's own paths. The picture and the pad: `framebuffer 0x..., format F, stride N, next 0x..., format F, stride N` and
`controller: <never read|buttons 0x..., sticks x,y x,y, sampled at T us of T us>` (the last one the title read). The sound:
`sound: mixer <running|stopped>, blocks N since T us of T us`, one line per channel in use (`sound channel N:
<reserved|released>, <stereo|mono>, N frames, volume 0x... 0x..., left N, waiting <thread|none>`) and `sound channel SRC:
stereo, N frames at N Hz, buffers N, waiting <thread|none>`. The GE:
`GE <running|stalled|stopped> at 0x..., queue <ids|none>` (`, signal 0x.. pending` or `, end pending` while the kernel did not
take the stop) and one line per list whose id is still its own (`display list <id>: <Queued|Running|Paused|Completed>, at
0x..., stall 0x..., functions <set|none>`, then `until sceGeContinue` for a stopped list and `N calls deep`). The interrupts: `interrupts <enabled|suspended>,
running <handler|none>, pending <handlers|none>`, `last vblank: number N, at T us of T us`, one line per registered handler
(`interrupt <n>/<sub>: handler 0x..., enabled, calls N`) and per alarm or timer (`due T us`).

### PSP kernel (emulator option)

An emulator option (the Vita has none), **Settings > Advanced > PSP kernel**
(`--psp-kernel=auto|firmware|reimplementation`, default `VITASHARP_PSP_KERNEL`, else `auto`), picks where the PSP
kernel the compat core boots comes from (`Compat/Psp/PspKernelSource.cs`):

| Setting | Uses |
|---|---|
| Automatic (default) | your console's firmware when a valid file of yours is there, else the reimplementation |
| Console firmware | only your file; without it (or with an invalid one) the core is not taken, the settings page and the F8 say why, nothing falls back silently |
| Reimplementation | VitaSharp's own kernel in C# (the reimplemented kernel above, in progress: unencrypted programs run on it, with the picture they draw by the CPU or the GE, sound and the controller); your files are ignored |

Your files go in the `keys` folder of the data folder (next to `fs`, the same folder as `keys/kirk.txt`; on Windows
`%APPDATA%\VitaSharp\keys`). VitaSharp ships neither and never writes them to a capture:

- `keys/pcbc.bin`: the decrypted boot code (PSP `0x88600000`, the `0x5CE0` bytes SceCompat loads at its window +
  `0x600000`). `os0:kd/pcbc.bin` (where earlier versions read it) is still taken, after `keys/pcbc.bin`. Checked
  before use: not empty, at most `0xA00000` bytes, whole 32-bit words, not a SELF/ELF/`~PSP` container, not
  ciphertext (over 7.5 bits per byte: the skprx's inner layer, not the dump).
- `keys/pspemu.txt`: the key of tag `0x4C94A1F0` (the PSP kernel modules in the pcff), one line
  `tag.4C94A1F0 = <32 or 288 hex digits>`; `#` starts a comment. Decrypting with it also needs `keys/kirk.txt`
  (`kirk1` and the tag's `kirk7.XX`, see "KIRK"); the F8 line `psp kernel decrypt:` says ok or what is missing.

**How to get them from your own Vita.** Both come only from the console you own; VitaSharp does not search for,
derive or ship any key. On a Vita running the homebrew environment, use a public kernel memory dump tool of the scene
(any plugin or homebrew that copies kernel memory to the memory card) to copy, after the PSP emulator has started a
PSP title (after `sceCompatInitEx`), the `0x5CE0` bytes at the PSP emulator's window + `0x600000` (the SceCompat
window, PSP `0x88600000`) into `pcbc.bin`. Copy the file to the PC with a file manager's USB or FTP mode and put it in
`keys/`. A key you took from that image of your own console goes in `keys/pspemu.txt` as above.

**F8 (`compat_core.txt`) and the log:** `psp kernel: source=<firmware|reimplementation|none>
(setting=<auto|firmware|reimplementation>) reason=<...>`; the reason names the file (`keys/pcbc.bin`,
`os0:kd/pcbc.bin`, `keys/pspemu.txt`, never a host path) with its size and the first 4 bytes of its SHA-256, or what
is missing or invalid (`missing`, `empty`, `too-large`, `not-word-aligned`, `container`, `encrypted`, `no-tag-key`,
`bad-key`). Before InitEx: `source=none ... reason=InitEx has not run`. The log has the same line as
`SceCompat: psp kernel: ...` (an error when the firmware is asked for and missing). The next line says how far the boot
went, in the log after each step too: `psp boot: kernel <source>, InitEx <ok|0xNNNNNNNN|not called>, Start <...>,
handshake <...>` (`Start 0x8001000D`: the title's license did not pass).

### What needs keys and what does not

| Item | Who decrypts on a Vita | VitaSharp |
|---|---|---|
| `pcff.skprx` SELF layer | the secure processor (SceSblFwLoader) | the existing SELF decryption (`self2elf`) already yields the plain package (names and PSP pointers readable): no new key |
| `pcbc.skprx` inner layer | the secure processor (SceSblFwLoader / `compat_sm`) | after `self2elf` the `0x5CE0` bytes are still encrypted (7.99 bits/byte). Keys the project does not have and will not search for or derive (lead decision, 11/11/2026). Only path: a `pcbc.bin` dumped by the user from their own console (CDRAM + `0x600000` after InitEx), never in the repository |
| `compat_sm` commands `0x10006`/`0x30006` | the secure processor | no data to decrypt: emulated as status 0 |
| `~PSP` modules inside flash0 and the games' EBOOT/PRX | the PSP kernel (memlmd) through KIRK | KIRK is emulated as compat hardware (`PspKirk`); its keys come from the user's `keys/kirk.txt`, never from the repository (see "KIRK"; no key is written in this note) |
| `661.PBP` (the compat layer) | the PSP side (PSAR through KIRK) | follows from KIRK |
| rif / act.dat / NPDRM | Vita NpDrm (HLE) + PSP npdrm (KIRK) | existing HLE on the Vita side; PSP side follows from KIRK |

## 3. References

| Reference | What to study | License | Reuse |
|---|---|---|---|
| PPSSPP | Allegrex interpreter and IR JIT, VFPU (prefixes, exact math tables), GE (display lists, vertex decoder, Vulkan backend), KIRK (`ext/libkirk`) | GPL-2.0-or-later | compatible with VitaSharp's GPL-3; by project rule we study and write our own C#; opcode tables and VFPU constants may be ported with attribution if the lead decides |
| Jpcsp | the only open LLE of PSP hardware: pre-IPL/IPL boot, real kernel modules, interrupt controller, timers, DMAC, KIRK as hardware | GPL-3.0 | as above; the best reference for phase 3 |
| the PSP compat layer (third-party, GPL-3) | kermit request/interrupt layout, flash0 package, window/Grab layout, ScePspemu internals | GPL-3.0 | study; it runs unchanged in VitaSharp as third-party code |
| VitaMips (Hykem) | custom boot code at `0x88600000` started with `sceCompatStart`, KIRK emulated in software | check | design of the synthetic test boot code |
| psdevwiki (SceCompat, compat_sm, Kermit, ScePspemu pages) and vita-headers | names of the secure commands, Grab, mailbox | wiki / MIT | facts only |
| pspautotests | CPU/VFPU/GE behaviour tests | check | ideas for our own synthetic tests (no PSP binaries in the suite) |

## 4. Plan

Phases (sizes as in the work plan: `[M]` hours, `[G]` a day or more):

1. **Minimal testable delivery [G, ~2-3 days].** An Allegrex integer interpreter (no FPU/VFPU) on its own guest
   thread; the PSP address view of the SceCompat window (the four Grab windows, the hole); the shared SRAM, the
   mailbox doorbells and the IRQ `0x44`-`0x4A` path in SceCompat, written as the module does; `sceCompatInitEx` loads
   the boot code from the SceSblFwLoader HLE (a test fixture in tests); `sceCompatStart` runs it. Test: a synthetic
   MIPS boot code built in the test (our own bytes, no firmware) that sets the handshake word to 1, waits for 2,
   writes 3, posts a request on channel 3, waits for the answer, and handles a virtual interrupt. Asserts:
   `sceCompatWaitSpecialRequest(1)` = 0, `sceCompatWaitAndGetRequest(3, 0)` returns the request, the core sees the
   `sceCompatReturnValueEx` value and the `sceCompatWriteSharedCtrl` words, `sceCompatInterrupt(9)` reaches its
   handler, `sceCompatStop` stops it. Fails today (InitEx answers `0x80027205`).
2. **Complete Allegrex [G, 1-2 weeks].** FPU, VFPU, COP0 exceptions/interrupts, cache instructions, cycle counting
   for the compat clock; ISA tests per instruction group, VFPU checked against values computed by hand from the
   documented semantics.
3. **PSP-side hardware [G, 2-4 weeks, GE dominates].** Boot `pcbc` (user's `pcbc.bin`) + `pcff` with an "unknown
   MMIO" log; implement what it touches: interrupt controller, timer, DMAC, LCD DMA to the ScePspemu framebuffer,
   KIRK (after the lead's key decision), GE to Vulkan. Target: the core reaches handshake state 1 and the real
   ScePspemu serves its first msfs/flashfs requests.
4. **ScePspemu end to end [G, ~1 week].** Follow the logs: the HLE gaps ScePspemu hits (audio, ME codecs, msfs,
   power, display), a PSP homebrew, then a PSP game and a PSone game; suspend/resume (`0x10006` with token, states
   2/3) and save states of the core.
5. **The compat layer 6.61 [M-G].** The compat layer's own hooks and its flash0 (no code for the compat layer in VitaSharp); its
   `sceCompatSecSetSSRAMAcl` patch must find the decrypted `pcbc` at `0x88602D70`.
6. **Performance [G].** Allegrex JIT (PPSSPP IR JIT, Dolphin and the existing ARM JIT as references), GE batching;
   measured in gameplay.

Risks and blockers:

- **`pcbc` inner encryption** blocks phase 3 onwards with the real boot code until the user provides `pcbc.bin`.
  Phases 1-2 do not need it.
- **KIRK keys:** without the user's `keys/kirk.txt` no `~PSP` module loads (phase 3).
- **GE hardware** on the Vita is undocumented; the PSP GE (PPSSPP/Jpcsp) is the model, with the risk that the compat
  hardware differs.
- **Unknown compat registers** (Grab, mailbox banks, LCD DMA bits): inferred from SceCompat only; the boot trace
  fixes them.
- **Cost:** emulation inside emulation; the interpreter will be slow until phase 6.
