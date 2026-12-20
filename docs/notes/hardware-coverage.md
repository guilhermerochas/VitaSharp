<!-- pair: hardware-coverage.pt-BR.md sha256=dcbc0ef0163faadc055bdd0c91209232fced7e7a1c590426bfae1eadc026d1b9 -->
# Hardware coverage (PS Vita SoC and console)

*Português: [hardware-coverage.pt-BR.md](hardware-coverage.pt-BR.md).*

An inventory of the hardware blocks of the PS Vita (CXD5315GG SoC on the PCH-1000, its chips and the PS TV
variant). For each block: what the FW 3.74 driver expects from the hardware, how VitaSharp serves it today, and what
is missing. This is a study note: there is no product code in it. Sources: the FW 3.74 modules decrypted and
decompiled with the local RE tools (`%LOCALAPPDATA%\VitaSharpTools\fw374`, study only, nothing copied), the HLE in
`src/VitaSharp.Core` (the header comment of each driver file, which records what the module does), the work plan,
`docs/notes/psp-compat.md`, `docs/notes/online-features.md`, `docs/hle/F-devices-media.md`, and these public pages:
psdevwiki ([Hardware](https://psdevwiki.com/vita/Hardware), [Pinout](https://psdevwiki.com/vita/Pinout); the site
refuses automated fetches, so points marked "to confirm" need a manual read), Rodrigo Copetti's
[PlayStation Vita architecture](https://www.copetti.org/writings/consoles/playstation-vita), the
[VVNZRunner](https://gamebrew.org/wiki/VVNZRunner_Vita) page and the
[VitaLoader Redux](https://github.com/CreepNT/VitaLoaderRedux) README.

## How VitaSharp meets the hardware

The firmware's kernel drivers talk to registers, buses and coprocessors. VitaSharp has no SoC behind them. A driver is
served in one of three ways:

- **HLE of the driver:** the `[Hle]` entries do what the module does, on emulated state (most of `os0:kd` and the boot
  image). Where a device exists, the state is backed by a host device (audio, webcam, gamepad, sockets).
- **Documented default (`[Hle(Default = true)]`):** the module's own checks, then the answer the module gives without
  the device (no cable, no card, no paired device, no secure processor). `hle-coverage` counts these apart.
- **Higher-level emulation:** the hardware's work is done one layer up (the GPU at the GXM command level, the codec
  engine at the decoder library level, the storage at the file level).

What sets the compatibility core (Allegrex) apart from the rest: it is a **coprocessor that runs its own code**, and
no higher layer can stand in for it, because the code running on it (the PSP kernel and the PSP games) is the content
itself. The survey below looked for other blocks of that kind. The coprocessors of the Vita that run their own
firmware are: the Allegrex (`pcbc`/`pcff`), Venezia (`os0:kd/vnzimg.skprx`), the VIP units (`os0:kd/vipimg.skprx`),
the secure processor (`os0:sm/*.self`), the Wi-Fi/Bluetooth chip (`os0:kd/wlanbt_robin_img_ax.skprx`), the syscon
and the motion sensor (their firmware is in the update package, not run by the ARM side). Only the Allegrex and
Venezia run code that does not come from Sony's firmware: PSP titles on the first, homebrew MeP code (VVNZRunner) on
the second.

## Summary

Classes: **(a)** missing hardware that blocks real functionality; **(b)** partial; **(c)** out of scope (a limit
recorded, not to be emulated); **ok** covered.

| Block | FW 3.74 driver | VitaSharp today | Class |
|---|---|---|---|
| ARM Cortex-A9 MPCore (4 cores, VFPv3, NEON) | the kernel itself | LLE: interpreter, IL and native JIT for A32/T16/T32/VFP/NEON (`Cpu/`), exception modes | ok |
| GPU SGX543MP4+ | `gpu_es4.skprx`, `SceGpuEs4`, `libgpu_es4`/`libgxm_es4` | GXM command streams drawn in Vulkan (`Gpu/`, `Gxm/`); `SceGpuEs4ForDriver` services as records, never locks up | ok (high level) |
| Secure processor (Toshiba MeP, "F00D") | `os0:sm/*.self`, `sm_comm`, `ss_mgr`, `SceSblFwLoader` | SELF/PFS decryption by the emulator's own code; secure commands refuse (`0x80020004`) or answer status 0 where no data is returned | (c) |
| PSP compatibility core (Allegrex) | `SceCompat`, `os0:kd/pcbc.skprx`, `vs0:app/NPXS10028/pcff.skprx` | the real ScePspemu runs up to `sceCompatInitEx`, which refuses: no core | **(a)** (work-plan item exists) |
| Venezia media processor (MeP + IVC2 cores) | `SceCodecEngineWrapper` loads `vnzimg.skprx`; `SceAvcodec`, `SceAudioin`, `SceNgs` use it | not emulated; the decoder libraries are HLE at user level (own ATRAC9, FFmpeg for AVC/MP3/AAC/MPEG-4/G.729); the wrapper's bookkeeping is HLE, its RPCs answer 0 | **(a)** for MeP code, **(b)** for codecs |
| VIP image units | `SceCodecEngineWrapper` ("SceVipDriverPu0/1") loads `vipimg.skprx` | not emulated; the camera and JPEG work is done by the HLE libraries | ok (high level); what it serves is to confirm |
| DMA controllers, DMAC5 crypto DMA | `dmacmgr.skprx`, `ss_mgr` (DMAC5) | copies in HLE; DMAC5 AES/DES/HMAC with a key in memory implemented; key slots filled by the secure processor refuse | ok; key slots (c) |
| Display: IFTU planes, DSI heads, OLED / LCD panel | `display.skprx`, `lowio` (IFTU, DSI), `oled.skprx`, `lcd.skprx` | SceDisplay HLE composes the planes; head 0 = OLED panel (DDB id 0); LCD answers "no panel" (PCH-1000) | ok (PCH-1000) |
| HDMI transmitter + CEC (PS TV) | `hdmi.skprx`, DSI head 1, `SceAVConfig` HDMI | handheld: "no transmitter, no monitor", AVConfig HDMI calls `0x803A0109` after the NULL check; PS TV model: a monitor that accepts every video/audio mode of the table, resolution, RGB range, output scaling (head 1 planes), master volume, auto dimming; the monitor information (`sceAVConfigHdmiGetMonitorInfo`) and the automatic resolution chosen by the monitor's mode bits (720p, else 480p), as in 3.74; CEC turns on and off and queues the one-touch play, with no device on the bus | ok; a real TV on the CEC bus (c) |
| Cameras (front/back), MIPI CSI-2, ISP | `SceCamera`, `lowio` (CSI) | host webcam / still picture / grey per camera (`Host/Camera.cs`, `CameraSetup.cs`); sensor registers kept; PS TV model: no cameras (`0x802E0010`, as `SceCameraDummy`) | ok |
| Front touch screen, rear touchpad | `SceTouch` | host mouse/touch for both panels | ok |
| Motion: accelerometer, gyroscope | `SceMotionDev`, `SceMotion` | host gyro/accelerometer (SDL controller, phone sensors); PS TV model: no sensor (every value 0, as `SceMotionDevDummy`) | ok |
| Motion: magnetometer | `SceMotionDev`, `SceMotion` | host field (phone magnetometer on Android, scripted `heading@` on the PC): NED matrix and stable field while the magnetometer is on | done (was **(b)**); the stored calibration as 3.74; the driver record ring |
| GPS / location | `SceGps` (driver from the modem), `liblocation`, `location_provider` | off by default ("this application not allowed"); a fixed position (PC) or the phone's location (Android) when the setting gives one | **(b)** |
| 3G modem (PCH-1100) | `SceBbmc`, USB modem | absent, as on the Wi-Fi model the unit is (`0x80330003`) | (c) (faithful to the model; the 3G service is gone) |
| Wi-Fi infrastructure | `SceWlanBt`, `SceNetPs`, `wlanbt_robin_img_ax.skprx` | host sockets (`--net=real`), offline profile otherwise | ok |
| Wi-Fi ad hoc | `SceNetPs` ad hoc, `pspnet_adhoc`, `sceNetAdhocctl*`, Matching | off by default; with `--adhoc-lan=on` PSP ad hoc groups, PDP and PTP between instances on the LAN | **(b)**, PDP and PTP done |
| Bluetooth | `SceBt`, `SceHid` | keyboard and mouse: the host's, as paired devices (`--bt-keyboard-mouse=on`); no headset, no controllers (`NoHardware.KernelServices.cs`) | **(b)** (headset; controllers under PS TV); keyboard/mouse done |
| USB device port (multi connector) | `SceUdcd`, `usbstor*`, `SceUsbMtp`, `usbpspcm`, `usbdev_serial` | cable disconnected (`0x10`); `VITASHARP_USB_HOST=mtp`: an emulated PC opens an MTP session | **(b)** (Content Manager, USB storage) |
| USB host ports (PS TV) | `SceUsbd`, `SceUsbMass`, `SceUsbAudio`, `SceUsbEtherRtl/Smsc`, `SceUsbServ` | nothing attached by default; the port takes a USB microphone (`SceUsbAudioIn`, `Host/UsbHostPort.cs`), only by a test: the host's microphone is not offered there. In the normal system 3.74 also takes a DualShock 3/4 by cable (here ports 1-4) and Ethernet adapters; USB storage is for safe mode only (`SceUsbMass`), and no driver takes a USB keyboard | ok; the network answers as a PS TV on Wi-Fi (section below) |
| Game card slot | `sdif` host 1, `gcauthmgr` | card dump served at the file level (`gro0:`/`grw0:`); authentication refuses | ok; authentication (c) |
| Memory card, internal eMMC | `msif.skprx`, `sdif` host 0, `sdstor.skprx` | partitions served at the file level; raw sector access logged per caller; image files can back the eMMC and the memory card (sectors and `sdstor0:` partitions); without them raw access fails (`0x803D0000`, `0x8032001A`) | **(b)** |
| Syscon, power, battery, RTC, buttons | `syscon.skprx`, `ScePower`, `rtc.skprx` | HLE with battery, AC, events, idle timers, power button, alarms | ok |
| Audio out, codec chip, headset jack | `SceAudio`, `SceCodec` (I2C 0x34), `SceHpremote` | host audio device; codec settings accepted; nothing in the jack | ok |
| Microphone | `SceAudioin`, `SceCodec` | host capture (OpenAL Soft on the desktop, `AudioRecord` on Android) resampled to the port's rate at the guest's grain pace; silent without a device | done (was **(b)**) |
| Controllers beyond the built-in pad, vibration, light bar | `SceCtrl`, `SceDs3`, `SceHid`, `SceBt` | only port 0 (the built-in pad); `sceCtrlSetActuator`/`SetLightBar` ignored (0; the console answers `0x80340021` to the light bar); PS TV model: ports 1-4 are the host's controllers, with vibration and the light bar's colour (`Host/ControllerLightBars.cs`, on controllers whose light SDL can set); `sceCtrlIsMultiControllerSupported` = 0 | **(b)**, part of the PS TV model |
| Interrupts, timers, GPIO, I2C, clock generator, pervasive registers | `intrmgr`, `systimer`, `lowio`, `SceClockgen` | HLE models; system timers raise interrupts in guest time; GPIO/I2C have no devices behind them | ok |
| Console model (PCH-1000 / PCH-1100 / PCH-2000 / VTE-1000 PS TV) | SceSblAIMgr, syscon hardware info, per-model `vs0` | PCH-1000 CEX or the PS TV model (`ConsoleModel`; sub code 0x201, board 0x70 in the hardware info); the F8 capture's `model:` line | ok; PCH-1100 and PCH-2000 are not models here (section below) |

## Device features and system software (survey of 2026-12-03)

The table above is the hardware. This one is what a person does with the console (the work plan directive "emulate
everything possible of the Vita", 10/11/2026): the compatibility cores, the system apps and the SDK groups the VitaSDK
plan had marked "not applicable" (PSM Mono, Piglet, ShaccCg: they are not ignored, all three run). Sources: this note,
`system-apps.md`, `online-features.md`, the work plan, and the code where a note was old (the Bluetooth row above was
stale: the keyboard and mouse are done). 23 features: **9 work**, **4 already had a work-plan item**, **10 had
none and now have their own item** in the section "Firmware e sistema" of the work plan, right after "Emular tudo o que
for possível do Vita". "Works" means the firmware's own app or library runs and shows what it should; what needs a
real server or a second device is said in the proof column. The 4 hardware blocks with items (ad hoc, Venezia, CELP
codecs, USB device port) stay in the hardware table above.

| Feature | State | Proof |
|---|---|---|
| PSP and PSone titles (Allegrex core) | has an item | work plan "Núcleo de compatibilidade PSP" (P0), "Kernel do PSP", "Jogos de PSP pelo emulador de PSP do próprio Vita"; `psp-compat.md` |
| PlayStation Mobile runtime and installer | has an item | work plan "PlayStation Mobile" (P1): runs two third-party PSM apps up to their own level; licence and the rest are open there; `docs/hle/H-psm.md` |
| PSM Mono (`libmono`, `libmono_bridge`) | works | LLE of the runtime's own modules; GravityNinja enters its level after the `generic_info` fix (work plan, PSM item and "Corrigido"); `PsmHleTests` |
| Piglet (GLES2 + EGL over GXM) | works | HLE `Hle/Modules/Piglet*.cs`; tests `PigletHleTests`, `PigletHotPathAllocationTests` |
| ShaccCg (`libshacccg`, the shader compiler) | works | not firmware: Sony's own module runs unchanged (LLE); `docs/hle/user-exports.md` (the 11 `sceShaccCg*` run from the module), the Piglet compiler tests in `docs/development.md` |
| PS4 Remote Play (NPXS10013 "PS4 Link") | new item | opens its chooser (Remote Play / Second Screen); `libSceTeleportClient` is argument-checking HLE only (`SystemFallback.TeleportSulphaPromoter.cs`) |
| PS3 Remote Play (NPXS10012) | new item | opens, draws the registration guide and number field (`system-apps.md`); no connection |
| PS TV model (VTE-1000) | has an item | work plan "Modelo PS TV (VTE-1000), o que falta"; section above |
| Near (NPXS10000, `libSceNearUtil`) | new item | app opens to the intro pages (fix/system-apps-7); games get a console without the Near server (`Hle/Modules/Near.Client.cs`, `NearHleTests`): it initializes, nobody was met; when NPXS10032's NearUtilService already runs, the firmware's client (sysmodule 0x2B) and that service answer them (`NearServiceTests`) |
| Party (NPXS10001, `SceNpParty`, voice) | new item | app opens to "Sign up for PSN"; `sceNpPartyGetState` = no party (`docs/hle/E2-np.md`) |
| Content Manager: memory card side (NPXS10026) | works | menu and "Manage Content on Memory Card" run from the firmware app (`system-apps.md`; work plan "Validar a fundo TODOS os apps do sistema", [x]) |
| Content Manager over USB (PC, PS3) | has an item | work plan "Porta USB de dispositivo conectada a um host emulado" |
| Content Manager over Wi-Fi (PC) | in progress | the firmware's `libmtp` does the search, the pairing and the connection; with `--net=real` it now gets what it asks of the console (the Wi-Fi state word, `wlan0` and its address) and its sockets reach a scripted PC on 127.0.0.1 (`ContentManagerWifiTests`); not yet confirmed with the firmware's app and a real PC. Its sockets open and send nothing unless a system application is on the display; with `--net-allow=` list the PC by IP address. The PSN account the app asks for next is there with `--psn=on`. The F8 capture tells the Wi-Fi state, whether there is an account, and the last operation and event. Missing: listing and copying confirmed with the firmware's `libmtp` (so far the scripted PC copies a photo, a song and a video both ways against the test's own console side). On Linux, port 999 needs `net.ipv4.ip_unprivileged_port_start` |
| Camera: front/back, photo and video (Photos app) | works | host webcam; photo saved to `ux0:picture/CAMERA` and video MP4 recorded, both open in Photos (work plan, "Corrigido" camera entry); `CameraUdcdHleTests` |
| AR cards (virtual AR environment) | works | PC done (`docs/ar-cards.md`, work plan "Cartas VR/AR no PC", waiting for the user's test); the Android half has its item "Cartas VR/AR no Android" |
| Videos app (NPXS10010) | new item | draws its menu (`system-apps.md`); the decoder calls of its player are covered by `VideodecSystemPlayerTests`; playback in the app not confirmed |
| Music app (NPXS10009) | new item | menu and empty library work; hand-copied files are not listed; no playback proof (`system-apps.md`) |
| Browser (NPXS10003, WebKit process NPXS10083) | works | starts its own web engine process, bookmarks and the "Cannot display the page" offline error (fix/system-apps-7); HTTPS with network is in "Corrigido, falta testar" (`sslca1`) |
| PlayStation Store (NPXS10002, `SceNpCommerce2`) | new item | app opens to NW-2288-0 (no network); the games' Commerce2 fails like a server that is down (`online-features.md`) |
| Friends (NPXS10006, `sceNpBasic` friends) | new item | app opens to "You must sign in"; in games the friend list is only the user (`online-features.md`) |
| Messages (NPXS10014, `SceNpMessage`) | new item | app opens to "Sign up for PSN"; games' messages fail like a server that is down (`online-features.md`) |
| Email (NPXS10072) | works | creates its database and shows Email Accounts / Add Email Account (fix/system-apps-3); a real account over the network was not checked |
| Calendar (NPXS10091, NPXS10092) | works | starts, shows NW-2288-0 without network, no lock-screen fall (fix/system-apps-6); with network not checked |

Not checked in this survey (no game, emulator or network was run): the apps' behaviour was taken from the notes and
the work plan, not run again; Videos and Music playback, Email and Calendar with a real network, the Browser's HTTPS page
and the module names behind Remote Play of the PS3 (its imports were not listed) are the open questions the new items
start from.

## The gaps, in detail

### (a) Allegrex compatibility core

Study, plan and phases in [psp-compat.md](psp-compat.md) and the work plan item "Núcleo de compatibilidade PSP".
Impact: every PSP and PSone title, PSP homebrew, PSP compat layer. The largest piece is the PSP GE.

### (a)/(b) Venezia media processor

- **What the firmware does:** `SceCodecEngineWrapper` (boot image) sets up the engine's memory windows, has
  `SceSblFwLoader` load `os0:kd/vnzimg.skprx` ("SceVeneziaImage") into them, starts the cores through the pervasive
  registers and waits for the engine to report state 8. The decoders (`SceAvcodec`: AVC, MPEG-4, MP3, AAC, ATRAC9,
  CELP, JPEG), the microphone path (`SceAudioin`) and `SceNgs` send RPCs to its firmware. The same module loads
  `os0:kd/vipimg.skprx` for its two VIP processing units ("SceVipDriverPu0/1"; what they serve is to confirm).
- **Today:** the libraries are HLE at user level; the wrapper keeps the per-process bookkeeping, the unmap memblocks
  and the transfer lists, and takes the RPCs (0) without running anything (`Hle/Modules/CodecEngine.Kernel.cs`).
- **(a) part:** code that sends its own MeP programs to Venezia has nothing to run on. The homebrew kernel plugin
  VVNZRunner does exactly that (an API to run Toshiba MeP code on up to 6 cores, 7 in the extended mode of
  `sceCodecEngineChangeNumWorkerCoresMax`), and homebrew built on it gets no result. By project rule the plugin runs
  unchanged (LLE), so the only path is emulating the engine. Unlike `pcbc`, `vnzimg.skprx` comes out of `self2elf`
  in plain form (measured entropy 4.4-5.5 bits/byte, readable strings): no key blocks it. The IVC2 coprocessor (the
  vector unit of each core) is documented nowhere public; VitaLoader Redux lists it as not implemented.
- **(b) part (codecs):** the CELP decoder takes the frames of its bit rate but outputs silence (no synthesis yet; no
  open MPEG-4 CELP implementation exists, the standard's tables come from the ISO/IEC 14496-5 reference software), and the CELP and G.729
  encoders produce zero frames; the split JPEG decoder is refused. Users: voice chat (`SceVoice`, Party), voice
  recording, games that record and play back the microphone.
  Every codec the guest asks for is named once in the log (`codec: <name> requested (supported)` or `... but MISSING in
  the emulator: <what it outputs>`) and in every F8 capture (`codec:` lines of `context.txt`, "Codecs" section of
  `report.txt`, missing first; `Media/CodecUsage.cs`).
- **Size:** MeP core interpreter [G]; IVC2 [G, unknown ISA]; running `vnzimg` to state 8 and serving RPCs [G]. CELP
  decoder from ISO/IEC 14496-3 [G].
- **First testable delivery:** a MeP-c5 core interpreter (the base ISA is documented by Toshiba's MeP manuals) on a
  guest thread, with a synthetic test program built in the test (our bytes: arithmetic, loads/stores, branches, a
  mailbox write the ARM side reads). For CELP: the frame-size table per bit-rate mode checked against the
  `SceAudiodec` contract, then decoded frames compared with values computed from the standard.

### (b) PS TV model (controllers, vibration, HDMI, USB host, Ethernet)

- **What the firmware does:** a PS TV (VTE-1000, "dolce") is told apart by the KBL identity (product sub code bit
  `0x200`, hardware info board kind `0x51`/`0x70`/`0x72`), which `ksceSblAimgrIsDolce` and the per-model `vs0` patches
  (target 2 of the firmware package) follow. On it `SceDs3` and `SceBt`/`SceHid`/`SceUsbd` serve up to four DS3/DS4
  controllers (ports 1-4, rumble through `sceCtrlSetActuator`, light bar), the HDMI transmitter and CEC are live,
  `SceCameraDummy`, `SceTouchDummy` and `SceMotionDevDummy` replace the handheld's devices, and the USB host ports and
  the USB Ethernet adapter work.
- **Today:** the model option (`--model=pstv`, `VITASHARP_MODEL`, Settings > Emulation > Model; `ConsoleModel`) makes
  the unit a PS TV: sub code bit 0x200 (IsDolce / IsGenuineDolce = 1), `sceCtrlIsMultiControllerSupported` = 1, ports
  1-4 = the host's controllers one by one, `sceCtrlSetActuator` to the controller's motors (SDL rumble), board kind
  0x70 in the hardware info (KBL, `ksceSysconGetHardwareInfo`, the bridge), and HDMI as a monitor that accepts every
  mode of the table (`ksceHdmiSetVideoMode`/`SetAudioMode` 0; SceAVConfig's resolution, RGB range, output scaling on
  head 1, master volume in `/CONFIG/SOUND/master_volume`, auto dimming as ScePower idle timer 1). The handheld's
  `sceAVConfigSetDisplayColorSpaceMode` sets the panel's colour space (it was answering the PS TV refusal). The F8
  capture's context names the model and what changes on it. The PS TV's own `vs0`
  files (target 2) are installed next to the common one, only those that differ (`vs0_pstv`, `ModelSystemFiles`); the
  PS TV model reads them over `vs0`, the handheld never does, and a firmware installed before that needs installing
  again (the `model:` line says it). Files only the handheld's archives add stay visible to the PS TV model. Missing:
  a check with a real package (the PS TV's shell and Settings), the PS TV devices
  (touch dummy: the mouse stays; the camera and motion ones are done), Android controllers.
- **Light bar:** as SceDs3, each process has a colour per port, shown while it is in front; without one a DualShock 4
  has the port's colour (blue, red, green, pink). `sceCtrlSetLightBar` reaches the host's DualShock 4 or DualSense
  through SDL; a reset, a pause or the end of the game gives back SDL's colour for that player, the same four hues.
  On Linux SDL needs access to the controller's hidraw device; without it the controller has no light here.
- **Network:** a PS TV also has Wi-Fi, so the model answers as one on Wi-Fi. On a cable the console's shell answers
  `sceNetCtlInetGetInfo` with device 1 (Wi-Fi is 0), the configuration name "Ethernet" and `0x80412109` for BSSID,
  SSID, security, RSSI and channel (codes 6 to 11).
- **Other models:** a PCH-1100 differs by its 3G modem, whose service is gone ("no modem" is what is left of it). A
  PCH-2000 differs by its LCD and its internal card, and its identity codes are not known from a real unit. Neither
  changes what a game does.
- **Impact:** local multiplayer with several controllers (titles that check `sceCtrlIsMultiControllerSupported` and
  read ports 1-4; which titles is to confirm), rumble on host gamepads, the PS TV's own system software and its
  settings (HDMI resolution, controllers, Ethernet).
- **Size:** [G] (model option, the PS TV `vs0` install, the controllers on host gamepads, rumble sink, HDMI as "a
  monitor that accepts every mode").
- **First testable delivery:** a console model option (one place, `ConsoleIdentity` from it, the variable in
  `EnvVars.cs`). Test: with the PS TV model `ksceSblAimgrIsDolce` = 1, the AVConfig HDMI calls stop answering
  `0x803A0109`, `sceCtrlIsMultiControllerSupported` = 1 and `sceCtrlGetControllerPortInfo` lists a scripted second
  host gamepad on port 1, and `sceCtrlSetActuator` on that port reaches a recording rumble sink; with the default
  model every answer stays as today.

### (b) Microphone

- **What the firmware does:** `SceAudioin` reads the codec chip's ADC through Venezia's audio path; ports of 16-bit
  mono at 16 or 48 kHz, one per process, adopted by AppMgr.
- **Today (done):** the port delivers the host's microphone (`Host/Microphone.cs`, `Host/MicrophoneFeed.cs`,
  `Hle/Modules/Audio.In.cs`; OpenAL Soft capture on the desktop, `AudioRecord` on Android), resampled to the port's
  rate, one grain per grain/rate seconds of guest time; muted, without a device or permission, or for a process the
  microphone is not adopted for, silence. Before: the samples were always zero
  ("virtual microphone (no host capture)").
- **Impact:** voice chat in online games and Party, Skype/Near voice, voice recording in apps, game mechanics that
  react to sound (titles to confirm).
- **Size:** [M]: a host capture interface next to the camera's (`Host/`), one implementation per system (WASAPI /
  PulseAudio or PipeWire / Core Audio / Android `AudioRecord`) and a "none" source.
- **First testable delivery:** the interface plus a scripted source in the test (a sine wave): `sceAudioInInput`
  returns those samples at the grain pace, the mute gives zeros, and no source gives zeros as today.

### (b) Wi-Fi ad hoc

- **What the firmware does (3.74):** `sceNetAdhocInit` opens a raw link-layer socket of EtherType 0x88C8
  ("SceNetPspAdhoc", `SceNetPs` type 9) and runs PDP and PTP in the library over it; a group is the IBSS whose SSID
  NID_F87F9518 makes (registry prefix, id type letter, the 9-byte ad hoc id, `_L_`, the group name); a game creates
  or joins it through the network check dialog's PSP ad hoc modes (CONN 5, CREATE 6, JOIN 7, with the group name);
  `sceNetAdhocctlGetEtherAddr`/`GetParameter` read the MAC, BSSID and channel from libnetctl. In an IBSS every
  station beacons, so the peer list is the stations heard.
- **Today:** off by default, as no peer around. With "Ad hoc over the local network" (`--adhoc-lan=on`; Android:
  Settings) the Wi-Fi is an ad hoc medium shared by instances (`Host/AdhocNetwork.cs`: UDP to an organisation-local
  multicast group, TTL 1, and to `--adhoc-peer=` addresses; port 30860, which the firewall must let in; no server;
  each instance gets its own MAC). The dialog's PSP modes create/join the group's IBSS (JOIN waits for its beacon up
  to the timeout, else canceled), `sceNetAdhocctlGetPeerList`/`GetPeerInfo`/`GetAddrByName`/`GetNameByAddr`/
  `GetParameter` follow the joined group, and PDP datagrams and PTP connections travel as frames of EtherType 0x88C8
  (a kind, the ports, then the data or the PTP header; the PSP's own on-air header is to confirm). PTP: SYN resent
  every rexmt_int until the timeout, the backlog, accept answering SYN-ACK, an in-order stream with the window of the
  peer's buffer, acknowledgements on arrival (flush) and on read (window), FIN with the stream's end; the poll reports
  the real events. Data not acknowledged stays in the send buffer and goes again from the oldest unacknowledged byte
  every rexmt_int (the receiver drops what comes out of order), up to rexmt_cnt tries without progress; then the
  connection drops (send, receive and flush give DISCONNECTED). The F8 capture's `context.txt` has an `adhoc:` line
  (medium, port, stations heard, group, frames, sockets, and per PTP connection the bytes not acknowledged, the
  frames resent and the tries; no address or nickname). Missing: Matching, the Vita's own ad hoc mode (`ADHOC_CONN`,
  `sceNetCtlAdhoc*` and P2P sockets), PSP titles in ScePspemu, community ad hoc servers.
- **Impact:** local multiplayer between two units (`docs/notes/online-features.md` lists Persona 4 Golden, Minecraft,
  Sakatsuku and Soul Sacrifice Delta among the users); later the PSP titles' ad hoc through ScePspemu's WLAN channel.
- **Size:** [G]. **First delivery (done):** two emulator instances in one test (`AdhocLanTests`) over UDP loopback:
  one creates a group through the dialog, the other hears its beacon and joins, both list each other and a PDP
  datagram goes both ways. **Second delivery (done):** PTP over the medium in the same test (connect before
  listen, accept, the stream both ways with a small window, flush, poll, statistics, close).

### (b) GPS / location

- **Today:** off by default, the application is "not allowed" (`Hle/Modules/Location.cs`); with the location
  setting (`--location=latitude,longitude`, Android "Localização do celular") the application is allowed and gets
  that position (`Host/Location.cs`); the location callbacks report it from the "SceLocationCallback" thread as 3.74
  (`Hle/Modules/Location.Callbacks.cs`: the first position, then every `distance` metres). `--location=system` on the
  PC reads the system's location client in a child process (`Desktop/SystemLocation.cs`: Windows PowerShell's
  GeoCoordinateWatcher, GeoClue 2's `where-am-i`, `CoreLocationCLI` on macOS). The firmware path: the shell's `liblocation_provider` asks the Skyhook WPS service (`https://api.skyhookwireless.com/wps2/location`) through SceHttp, and SceHttp answers it from the same source (`Hle/Modules/Http.Wps.cs`); the F8 `session.txt` line `location:` names the source and the last answer (fix or not, never the position). The Wi-Fi scan the provider makes first (through the shell's service object and libnetctl) finds, with a source, a stable synthetic list of networks (locally administered BSSIDs, made-up names; `Hle/Modules/NetCtl.WifiScan.cs`), and the `location:` line counts it. Missing: the heading callbacks (no compass in the service), `SceGps` of a 3G model.
- **Impact:** Near, Maps and the location features of apps and games.
- **Size:** [M]: a host location interface (Windows Geolocation, GeoClue, Core Location, Android `LocationManager`)
  and a fixed position option. **First testable delivery:** a scripted position; with the application allowed,
  `sceLocationGetLocation` returns it with the method and accuracy given; without a source the answer stays as today.

### (b) Magnetometer

- **Today:** the host motion sample carries the magnetic field (phone magnetometer, scripted `heading@`); with the
  magnetometer on and a stable field, `sceMotionGetState` gives STABLE (`Hle/Motion/MotionDevice.cs`). The NED matrix
  is the driver's world reference as driver_us 3.74 builds it (FUN_8100b380, on every field reading while the
  magnetometer is on, stable or not): rows north, east and down in the device's axes, down being the reported
  acceleration (the driver uses that same vector, unnegated); with the magnetometer off it is the constant identity.
  The fused quaternion takes only the gyroscope and gravity in 3.74 (the field never enters it).
  The calibration the shell's updater stores is kept as 3.74 (`sceMotionDevUpdateMagnCalibData` /
  `GetCurrentMagnCalibData`: 12 words and an update counter; the raw reads check their arguments as 3.74). The driver's
  record ring is there too (`MotionDevice.WriteDriverRecords`): `sceMotionDevRead` (one reader per process) and
  `ReadForMagnCalib` (reader 0x10005) copy the 0xF0-byte records the reader has not read (FUN_81004420), one host
  sample each, with the gyro (+0x20), accelerometer (+0x2C) and field (+0x32, while the magnetometer is on) words in
  the driver's axes and nominal calibration scales; the F8 context.txt has a `motion:` line. A PC controller has no
  magnetometer in SDL: on the PC the field comes from `--input=heading@`.
- **Impact:** compass heading (Maps, Near, AR titles that use the north), `magFieldStability` and the NED matrix.
- **Size:** [M]. **First testable delivery:** the host motion reading gets a magnetic field; a scripted field gives
  the heading and a stable `magFieldStability` in `sceMotionGetSensorState`/`GetState`.

### (b) Bluetooth keyboard and mouse

- **Today:** with the option (`--bt-keyboard-mouse=on`, Settings > Emulation; Android: Ajustes) the host keyboard and
  mouse are the paired devices: `sceHid{Keyboard,Mouse}Enumerate/Read/Peek` as FW 3.74 (`Hle/Modules/Hid.cs`,
  `Host/Hid.cs`), with the hint callbacks notified; SceBt lists them (`sceBtGetRegisteredInfo`) and queues their
  connections and disconnections as events 5 and 6 for `sceBtReadEvent` (`SystemServicesVsh.BluetoothEvents.cs`).
  The paired keyboard's media keys are its consumer-control device (3.74 keeps each application collection of a
  Bluetooth device as a device of its own): `sceHidConsumerControlEnumerate/Read` give reports of up to four consumer
  usages, the reserved ones dropped, as 3.74 (`HidConsumerControl`); the source is the keyboard's media keys: on
  Android by key code, on Windows and Linux (X11) by the scancode GLFW gives a key it has no token for (set 1 with the
  extended bit on Windows, the X keycode on Linux; `HidUsages.ConsumerFromScancode`); on macOS, where media keys are
  `NSSystemDefined` events the GLFW window never gets, a local `NSEvent` monitor installed through the Objective-C
  runtime (`Desktop/Host/MacMediaKeys.cs`; subtype 8, the key and its state in data1). The controller
  calls answer 0x803B0004, as 3.74. Missing: the shell's Bluetooth settings screen checked by hand.
- **Impact:** typing in the browser, the IME and apps that read a keyboard directly; mouse in the browser.
- **Size:** [M]. **First testable delivery:** the host keyboard offered as one paired keyboard (an option):
  `sceHidKeyboardEnumerate` returns one handle and `sceHidKeyboardRead` reports scripted key presses.

### (b) USB device port (Content Manager, USB storage)

- **Today:** the cable is unplugged by default. `VITASHARP_USB_HOST=mtp` plugs in an emulated PC for the system's
  MTP service: when libmtp starts its USB port the cable goes in (`sceUdcdGetDeviceState` cable `0x20`, the state
  wait and `sceMtpIfWaitConnect` return), and the host opens an MTP session through `sceMtpIfRecvCommand` /
  `sceMtpIfSendResponse` (GetDeviceInfo, then OpenSession). It does not talk to a real PC yet (no Content Manager
  Assistant commands, no file transfer). Games never see the cable. The F8 capture's `usb:` line gives the cable,
  the host and the MTP session (`MtpIfTests`).
- **Impact:** Content Manager with a PC or a PS3 (backup, transfer), USB storage mode, PSP-to-PS3 features.
- **Size:** [G] (an emulated host on the other end of the cable). **First testable delivery:** a "cable connected"
  event: `SceUdcd` moves to `0x20` and the state wait returns, and a scripted host completes one control request.

### (b) Memory card and eMMC as block devices

- **Today:** every partition is a host folder; raw sector access fails as a failed card command. Every raw sector
  access of the memory card and the eMMC is logged with its caller (`[sectors] ...`: the first of each caller and
  operation, all of them with `VITASHARP_TRACE_SECTORS=1`), and `VITASHARP_EMMC_IMAGE=<raw image>` backs the eMMC's
  sector commands with an image file (read and written; past its end 0x8032011F, the card's ADDRESS_OUT_OF_RANGE as
  sdif reports it). `VITASHARP_MEMCARD_IMAGE=<raw image>` does the same for the memory card (SceMsif's sector reads,
  writes and erases; the capacity reported is the image's; past its end 0x803D0000). Over both images the `sdstor`
  device `sdstor0:` serves the partitions of the SCE master block (sector 0: "Sony Computer Entertainment Inc.", 16
  entries of 17 bytes at 0x50) by sdstor's names, `<int|xmc|mcd>-<lp|pp>-<act|ina|ign>-<os|vsh|user|userext|...|entire>`,
  as files read, written and seeked with the normal I/O calls (`Host/SdstorDevices.cs`,
  `IoFileMgr.BlockDevices.cs`); a name without an image or partition is ENOENT. The F8 capture's `context.txt` lists
  each block device (image size, partitions; never its path). `VITASHARP_GAMECARD_IMAGE=<raw image>` puts an image in
  the game card slot (`sdstor0:gcd-...`/`ext-...`, sdif host 1, inserted): an image without the master block is an SD
  card in a slot adapter (host 1 an SD device, type 2, as sdif identifies a card that answers ACMD41; only `entire`), an
  image with it a game card's raw dump (an MMC device, its partitions by name); the F8 capture names the slot's image
  kind and size. A game card image (`.vci`/`.psv`, told by its header) in the slot is an inserted card: the device is
  the raw card behind the header (zeros past a trimmed `.psv`), its writes stay in memory, its keys stand for the
  CMD56 authentication (SceSblGcAuthMgr's cart secret, checked against a card-bound licence's +0xE0 as SceNpDrm does),
  and its gro0/grw0 are mounted as `gro0:`/`grw0:` (`Host/GameCardSlot.cs`). Missing: the real callers' list from users' logs, USB storage (no image), the SD sector commands on
  the slot's image (sdstor's own reads are served by the image).
- **Impact:** what the firmware does at the block level: formatting the memory card from Settings, the system update
  from Settings writing `os0`/`vs0`, homebrew that reads or writes raw partitions (the storage drivers of the scene).
- **Size:** [G]. **First testable delivery:** a log of every sector access per caller (to list the real users), then
  an image file as the backing of one `sdstor` device: a sector written is read back, out of range answers as the
  module does.

## Out of scope (c)

- The secure processor and per-console keys: VitaSharp does not emulate the secure processor nor derive keys. What
  needs it (DMAC5 key slots, game card authentication, licence activation, decrypting `pcbc`'s inner layer) answers
  as a retail unit without the token. This is a limit, recorded here and in `psp-compat.md`.
- The 3G modem: the emulated unit is the Wi-Fi model, and the 3G service no longer exists.
- Factory and development hardware (Deci4p, the UART console, the test hooks).

## Order suggested

1. Allegrex (existing item, phase 1).
2. Microphone (smallest change with the widest effect).
3. PS TV model (several controllers, rumble, HDMI, PS TV software).
4. Wi-Fi ad hoc.
5. GPS/location, magnetometer, Bluetooth keyboard.
6. Venezia MeP execution, CELP, block storage, USB device port.
