# VitaSharp as a libretro core

`src/VitaSharp.Libretro` builds VitaSharp as a shared library with the C functions of
[`libretro.h`](https://github.com/libretro/libretro-common/blob/master/include/libretro.h) (API version 1), for
RetroArch and the other libretro frontends. It shows what games draw with GXM and with the CPU, plays their sound, and
saves and loads states (what is missing: Slices).

## Build

The core is a Native AOT library, built on the operating system it is for (the same tools as the Native AOT packages:
Windows the MSVC build tools, Linux clang and zlib1g-dev, macOS the Xcode command-line tools):

```
dotnet publish src/VitaSharp.Libretro -c Release -r <win-x64|linux-x64|linux-arm64|osx-x64|osx-arm64> -p:VitaSharpAot=true -o <folder>
```

On Windows `vswhere.exe` has to be on the PATH (it is in `C:\Program Files (x86)\Microsoft Visual Studio\Installer`), or the
linker step fails. The result is `vitasharp_libretro.dll`, `.so` or `.dylib`. The plain build of the solution makes a managed library
instead, which `tests/VitaSharp.Tests/LibretroCoreTests.cs` drives through the exported functions' pointers with the
callbacks of a fake frontend.

SQLite can be inside the core: `build/build-sqlite.ps1` (Windows) or `build/build-sqlite.sh` (Linux and macOS), once before the
publish, makes the static library that `build/Sqlite.targets` links (it needs the same build tools, and internet for the source
from sqlite.org). On Windows it adds about 1.5 MB. `e_sqlite3` is then neither used nor published. `build/publish --libretro`, which
makes the Releases page's core, does that step itself; when it fails, the core is built with `e_sqlite3` next to it, as without
the step. When the SQLite package is updated, `SqliteBuildTests` says what to change in the scripts.

shaderc can be inside too: run `build/build-shaderc.ps1` once before the publish. It needs git, Python 3, the MSVC build tools
with their CMake, and takes about 10 minutes with two parallel compiles; 210 MB stay in `third_party/shaderc`.
It adds about 4.6 MB, and `shaderc_shared.dll` is no longer used; without that step, and on Linux and macOS, it is
needed next to the core. The sources are the ones of the shaderc in the Silk.NET package, at the commits in
`build/shaderc-sources.txt`. The core finds its functions by name in its own library, so `build/Shaderc.targets` exports each one
that the code calls; `ShadercBuildTests` fails when that list, or the package's version, no longer matches. `build/build-shaderc.sh`
is the same build for Linux and macOS, not used by the core yet.

FFmpeg can be inside too, on every system: run `build/build-ffmpeg.sh` (Linux and macOS: make, a C compiler and, on x64, nasm) or
`build/build-ffmpeg.ps1` (Windows: MSVC and MSYS2 with make, nasm and diffutils) once before the publish. It has every decoder,
demuxer and parser of FFmpeg's own (`build/ffmpeg-options.txt`), but not those that need another library, such as PNG's and
Flash Screen Video's (zlib). `build/FFmpegInside.targets` links the libraries and exports `FFmpegInside.Functions`, which the tests
compare with the code. GitHub's build does the step by itself. Without it, or when the core does not link with the libraries,
`build/publish` makes the core with the folder `ffmpeg`, and the package's `FFmpeg-<system>.txt` says which of the two it is.

A folder named in `VITASHARP_FFMPEG` comes first, then the FFmpeg inside, then the folder. Without all the functions, or with another
version of avcodec, the folder's libraries are used for everything: two FFmpegs are never mixed. The H.264 encoder (camera videos) is
the exception, as it stays outside: it takes all its functions from the folder's FFmpeg, and shares no picture with the one inside.

At its start the core logs each library's version and where it came from: `libretro: library: SQLite 3.50.4, from inside the core`
("next to the core", "the system", or "missing"). The capture's `session.txt` has the same lines, and those of FFmpeg and OpenAL,
which are only loaded by the games that use them ("not asked for yet").

## The installer

`src/VitaSharp.LibretroSetup` unpacks games into a folder the person chooses, which a frontend cannot do: a window
([guide](../libretro-install.md)) and a command line (`--help`). The core is copied by hand.

```
dotnet publish src/VitaSharp.LibretroSetup -c Release -r <rid> --self-contained -p:PublishSingleFile=true -o <folder>
```

`build/publish.sh --libretro` and `build/publish.ps1 -Libretro` publish both for the system they run on, and `build/libretro-zip`
packs the systems there are into the `vitasharp-libretro.zip` of the Releases page. The CI does it on each system's own runner.
`build/check-libretro-zip` has the list of files the zip may and must have; change it with `build/publish`. When shaderc goes inside
the Linux or macOS core, its `libshaderc_shared` is no longer required there.

The games are there as on the memory card: `ux0/app/<title ID>/eboot.bin`, with `ux0/patch`, `ux0/addcont` and `ux0/license` beside it. The core
opens that `eboot.bin` with the licence, update and add-ons of the same card (`FirmwareLayout.CardRootOf`). The firmware and the saves stay
where the core has them. Each `.pkg` is always asked for its licence, as most have the same name. A package is only deleted when
the person asked for it and the installed `eboot.bin` is there; `libretro-setup.log`, in the games folder, has what failed.

| File | What |
|---|---|
| `Core/RetroArch/RetroArchFolders.cs` | RetroArch's folders from `retroarch.cfg` |
| `Core/RetroArch/RetroArchSearch.cs` | where a RetroArch is looked for: the folder chosen last, a running one, the usual places, shortcuts |
| `Core/RetroArch/RetroArchGames.cs`, `RetroArchPictures.cs` | the games of a data folder in the list, with their thumbnails |
| `Core/RetroArch/RetroArchListKeeper.cs`, `Desktop/RetroArchLists.cs` | the launcher keeps the list up to date |
| `Core/RetroArch/RetroArchPlaylist.cs` | the playlist "Sony - PlayStation Vita"; what the person has in it stays |
| `Core/RetroArch/RetroArchDatabase.cs` | a game's name in RetroArch's own database (`.rdb`), by title ID |
| `LibretroSetup/GameInstaller.cs` | the games (`PkgInstaller`, `VpkInstaller`), their licences, and deleting the original |
| `SetupWindow.cs`, `Program.cs` | the window (the launcher's `Kit` and licence question), the command line |

A game enters the playlist only when its files are complete. Its thumbnails are its own `icon0.png` and `pic0.png`: RetroArch's
collection had box art of 9 PS Vita games on 04/12/2026, and RetroArch downloads one by itself only when the file is missing.

The desktop launcher updates the list in the background each time it reads its library (it opened, a game was installed,
removed or closed), and `install` does at its end. It only changes a RetroArch that has the core and whose `data-root.txt`
names the data folder in use. A game that is gone leaves the list with the thumbnails VitaSharp made
(`retroarch-pictures.txt` has their hashes), and a list that is right is not written. RetroArch does not write its lists when
it closes, but a change made in an open one writes everything it had read before (`playlist.c`): the next update puts the
games back. The last result is in `retroarch-list.txt` in the data folder and in the F8 capture ("retroarch list:").
`VITASHARP_RETROARCH=<folder>` is the only place looked at ("none": no RetroArch).

## Install and use

1. `vitasharp_libretro` (`.dll`, `.so`, `.dylib`) goes into the frontend's cores folder. A core without shaderc and SQLite
   inside (Build, above) needs the ones of its publish folder next to it
   (`shaderc_shared.dll`, `e_sqlite3.dll`; `libshaderc_shared` and `libe_sqlite3`, `.so` or `.dylib`):
   the core looks for them there (`RETRO_ENVIRONMENT_GET_LIBRETRO_PATH`). SQLite is
   only needed without the firmware's own SceSqliteVsh. The folder `ffmpeg` goes there too, for the games' movies: without
   it some games stay on a black screen at their first one. `vitasharp_libretro.info` goes into RetroArch's `info` folder.
   The core's own shaderc, inside or next to it, comes first, also when the frontend or the PATH has another one.
2. A Vulkan driver is needed for the games' picture. Without one the core logs it and only CPU framebuffers are shown.
3. The content to load is a game's `.vpk`, `.zip` or `.pkg` (see Content), or the `eboot.bin` of an installed game's folder
   (`.../ux0/app/<title ID>/eboot.bin`).

The data folder (the Vita's partitions with the firmware, games, licences, updates and saves, in `fs`) is
`<system directory>/VitaSharp`. To use an installed VitaSharp's folder instead, with nothing copied, write its full path as
the only line of `<system directory>/VitaSharp/data-root.txt` (the desktop's file for the same choice:
`Core/Storage/DataFolder.cs`; no variables such as `%APPDATA%`). The games then save into that folder too, so do not run
the same game in the desktop app at the same time. A folder that is missing or cannot be written is logged and the core's
own is used. The shader cache always stays in `<system directory>/VitaSharp/shadercache`.

## How it works

| File | What |
|---|---|
| `RetroApi.cs` | the constants and structures of `libretro.h` in use |
| `RetroExports.cs` | the 25 exported functions: only C types in, C types out |
| `RetroCore.cs` | the frontend's callbacks and the loaded game; no exception leaves it |
| `GameSession.cs` | the `Emulator` of one game, and one frame of it |
| `FramePace.cs` | guest time: one vblank period per `retro_run` |
| `SoundOutput.cs` | `IAudioBackend`: the guest's ports mixed into each frame's samples |
| `RetroCore.States.cs`, `GameSession.States.cs` | the frontend's "Save State" and "Load State" |
| `CoreLibraries.cs` | finds SQLite's and shaderc's native code, inside the core or next to it; logs where the libraries came from |
| `SoftwareDisplay.cs` | `IGpuBackend` for CPU framebuffers, when there is no Vulkan device |
| `GameOpening.cs`, `PackageLicense.cs`, `GameList.cs`, `RetroMessage.cs` | installs what a game needs, its licence, the frontend's list, messages (Content, below) |
| `PictureQueue.cs` | XRGB8888 pictures from the GPU worker to the frontend's thread |
| `vitasharp_libretro.info` | what RetroArch shows about the core |
| `CoreDevices.cs`, `CoreOptions.cs`, `RetroTouch.cs`, `RetroMotion.cs`, `RetroRumble.cs`, `RetroMicrophone.cs`, `RetroKeyboard.cs` | the other devices (Devices, below) |
| `RetroPad.cs`, `RetroPorts.cs`, `RetroLog.cs` | the frontend's pads as `IInputBackend`, its controller ports, the log in the frontend's log |

### From the Runner's loop to retro_run

The desktop's `Runner` starts the guest's threads and then only watches them: the guest runs by itself, paced by
`GuestClock`, and the window shows whatever it presents. `retro_run` is the reverse: the frontend calls it once per frame
and it returns. PPSSPP and Dolphin, whose emulators also have threads of their own, keep those threads and make
`retro_run` the meeting point (PPSSPP `libretro.cpp`: `EmuThreadFunc` runs, `retro_run` takes one frame from it). Here:

1. the call waits until the guest has lived the vblank period the last call gave it, and takes that period's sound;
2. a `sceKernelLoadExec` the guest asked for is performed (as the Runner's loop does);
3. `retro_input_poll`, then the pad's state is copied for the guest's threads: read at the last moment before the guest's
   next period (as LRPS2 does), not before the wait of step 1;
4. the guest is given the next period;
5. when the guest flipped in the period that ended and its picture is not finished yet, the call waits for it, at most
   5 ms (`PictureWait.cs`, as LRPS2's `retro_run` waits for its frame). The GPU worker finishes it a few ms after the
   period's end; without the wait it went out one call (16.7 ms) later. One that does not come in time goes out with a later
   call, as before; after two late ones in a row the call does not wait for a second. No wait while paused, nor after a
   state is saved or loaded for the pictures before it; the game's end ends a wait. The guest already lives its next
   period meanwhile: its 60 vblanks a second do not change, and the wait holds no lock but the picture queue's;
6. the sound goes to `retro_audio_sample_batch` and the newest picture to `retro_video_refresh` (the last one again when the
   guest presented none: a 30 fps game);
7. when the game exited or crashed, `RETRO_ENVIRONMENT_SHUTDOWN`, once.

The guest lives a period while the frontend shows the picture of the one before. A call that waited for its own period would
take the whole 16.7 ms and leave the frontend no time before its display's next refresh.

### Content

As with a PS1 core, a person puts files in folders and opens a game. When something has to be installed, `retro_load_game`
returns at once, a thread installs, and each `retro_run` shows a black frame and the progress
(`RETRO_ENVIRONMENT_SET_MESSAGE_EXT`) until the game starts. PPSSPP boots in the same way.

| File | What the core does |
|---|---|
| `.vpk`, `.zip` | installs it with `VpkInstaller` the first time. Later it opens at once; a newer file is installed over |
| `.pkg` | the same with `PkgInstaller` and the person's licence next to it: `work.bin`, or a `.rif`, `.bin` or text file (zRIF) with the name of the package or its content ID. A licence of another game is not taken. Updates and add-ons are installed, then their game opens |
| `PSVUPDAT.PUP` in the system folder, or in `VitaSharp` there | installed when there is no firmware |
| `PSP2UPDAT.PUP`, the same folders | Sony's font package, installed when the fonts are missing |

`<system directory>/VitaSharp/installed-packages.txt` has the file each game came from (`InstalledPackages.cs`). It is written
before an installation starts, so an interrupted one is done again. A game that is installed but not in the file (another
program installed it) opens as it is. A failure stays on the screen for 10 seconds of frames before
`RETRO_ENVIRONMENT_SHUTDOWN`. RetroArch then shows its menu (read, not run), or closes when "Load Dummy on Core Shutdown" is off.

Before each game starts, `GameList` updates "Sony - PlayStation Vita" with `RetroArchGames`, in the folder the frontend gives
(`RETRO_ENVIRONMENT_GET_PLAYLIST_DIRECTORY`; no answer, nothing written). No call gives the thumbnails' folder: it comes from
`retroarch.cfg` when that is next to the lists or the cores, else it is `thumbnails` next to the lists, if there. A game is
listed by its package while that file exists, which is the path RetroArch's own scan would give it.

The other packages in the opened game's folder are listed too, not installed, with the name and icon inside them
(`PackagedGame.cs`; the icon of a `.pkg` from the store needs its licence next to it). `listed-packages.txt`, beside
`installed-packages.txt`, has what each file is, so a file is read once (200 new ones per game start), and which ones the core
put in the list: only those leave it when the file is gone.

Started without a game (`GameSearch.cs`), the core makes the same list from the installed games and the packages in the
frontend's content folder (`RETRO_ENVIRONMENT_GET_FILE_BROWSER_START_DIRECTORY`) and the folders directly in it, says how many
games there are and ends after 4 seconds of frames. Read in RetroArch's master on 04/12/2026, not run: after Load Core, the
main menu has "Start Core"; a game is loaded as before. The core is not in the "Contentless Cores" menu, which has only
single-purpose cores by default. The Qt desktop menu and `retroarch -L <core>` start such a core at once. RetroArch has no
content folder until the person sets one; the core then lists the installed games and says which setting it is.

#### RetroArch's scan

Read in RetroArch's master on 04/12/2026 (`tasks/task_database.c`, `core_info.c`), not run. "Scan Directory" takes the files
with an extension of any installed core, and looks each one up in the databases. A database is only used for the extensions
of the cores whose `.info` names it in `database`; that line was missing in ours. A `.pkg` or `.vpk` is looked up by the CRC
of the whole file, so a file in the database "Sony - PlayStation Vita" is listed with its name and any other file (homebrew,
most dumps) is not. "Manual Scan" lists every file with the core's extensions. Neither gives a picture: the core adds it when a
game of the same folder is opened.

#### The frontend's core downloader

Beetle PSX is installed from the menu (Online Updater > Core Downloader). Read on 04/12/2026; nothing was sent to libretro.
What that takes for this core:

1. Its `.info` file in [libretro-super](https://github.com/libretro/libretro-super) (`dist/info`), and a `.gitlab-ci.yml` in
   the repository's root, with libretro mirroring the repository to its GitLab (`git.libretro.com`), which builds each push
   ([how to add a core](https://docs.libretro.com/development/cores/developing-cores/)).
2. Jobs that can build Native AOT. libretro's templates run `make` or CMake in images without the .NET SDK (Linux: Ubuntu
   16.04 with gcc 9, older than .NET 10 supports). A job may name another image: Vita3K's core, which is built there, uses
   Ubuntu 24.04 for Linux and cross-builds Windows on Linux with clang-cl. .NET has no supported build of a Windows library
   on Linux, so Windows needs a runner with MSVC 2022, which libretro would have to agree to, or an unofficial cross linker.
3. One file. The jobs' artifact is `<name>_libretro.dll` or `.so` alone, and the downloader brings nothing else. SQLite can be
   inside the core, and on Windows shaderc too; on Linux it is not yet. FFmpeg can be inside on every system; only the recording of camera videos needs the folder (130 MB).
4. Android: a Native AOT `.so` for `linux-bionic-arm64`, which was not tried for this project.

The decision to ask for it is open.

### Time

`GuestClock.RunUntil` gives the clock a limit: it follows the host up to it and stands there, so the time the frontend spends
elsewhere never reaches the guest. N calls are N vblanks. Within a period the clock runs at `GuestClock.Speed`:

- normally 1.01, so that a 60 Hz display does not outrun the Vita's 59.94 Hz;
- what `RETRO_ENVIRONMENT_GET_THROTTLE_STATE` says in fast-forward (4 when the frontend sets no limit), slow motion and on a
  slower display. A game the host cannot run that fast shows fewer of its frames.

After 250 ms without a call (the frontend's menu) the guest's threads are stopped too (`EmulationPause`), so the menu costs no
CPU. A scene the GPU holds until the display leaves its buffer waits for as long as the menu is open: its time limit counts only
the time the game lives (`HoldTime`). So does the limit of a draw held for its scene's end. Loading a game and `sceKernelLoadExec` run without a limit, because they wait for the modules' start functions; the limit
starts right before the program's main thread (`Emulator.MainThreadStarting`), so none of its time or sound is lost.

While a game is open the core asks Windows for the 1 ms timer, with the desktop's `HostTimerResolution`, and gives it back when
the game closes or does not open: without it a wait of 1 ms takes up to 15.6 ms. The log line `PERF timer:` has the resolution
asked for and the one the system gives. Nothing is asked on Linux and macOS. The Windows 11 setting that keeps the request
while the window is hidden belongs to the frontend's process, so it goes back to what it was (`TimerOptOut`).

### Save states

`retro_serialize` and `retro_unserialize` use the desktop's states (`SaveStates`, [save-states.md](save-states.md)) through
memory. The frontend's buffer has the state's length (8 bytes), the state and zeros. `retro_serialize_size` is always
256 MB: the API lets it never grow while a game runs, and RetroArch takes no variable size. A state that does not fit is
refused; RetroArch compresses its files, so the zeros cost no disk.

The call comes between two `retro_run`, when the guest's clock stands at its limit, and a game that uses the GXM display
queue then nearly always has a thread inside a callback that waits for the next vblank: no safe point. Giving a period and
trying again does not help, because the next callback waits for the next vblank. So the wait for the safe point itself
lifts the limit while it sleeps (`GuestClock.SleepPastLimit`; by the time the sleep really takes, not the 1 ms asked for), with the threads held, and `FramePace.CatchUp` goes
on from there. A load moves the limit to the saved time with the clock (`GuestClock.RestoreMicroseconds`).

`savestate_features = "basic"` in the `.info` file makes RetroArch refuse rewind, run-ahead and netplay: each state stops
the game longer than a frame lasts. Not supported either: a load before the game's main thread runs, and a state from
another executable of the game (after a `sceKernelLoadExec`). The log has the reason of every refusal, the state's size
against the room offered, and the time.

### What is one per process

A frontend opens the library, loads a game, unloads it and may close the library and open it again, all in one process.

| State | Consequence |
|---|---|
| `GuestMemory` (the reserved 4 GB address space) | one per process, never released: a second game takes the same one (`GuestMemory.Instance`) |
| `Jit`, `GuestClock`, `EmulationPause`, `Scheduler.Cores`, `Display.FramesPresented`, `NetConfig.Current`, `PsnAccount.Current`, `Log` | statics: one game at a time. The API asks for no more (one core instance per library) |
| `GuestClock`'s time left out for late threads, and the ceiling of 300 ms for it | starts over when a game ends (`GuestClock.EndGameLag`); the ceiling takes 10 s to refill, and a game's threads are late at its start |
| `IoTiming`'s device timeline (the guest time the storage is busy until) | idle when a game ends (`IoTiming.GameEnded`, in `Emulator.Dispose`): reads the closed game had queued would delay the next game's first one |
| Fault handlers (`HostFaultAborts`, `NativeRuntime`, `HostVirtualMemory`: vectored handlers on Windows, signals elsewhere) | stay installed after the game; they pass on the faults that are not the guest's |
| The .NET runtime (garbage collector and finalizer threads) | a Native AOT library [cannot be unloaded](https://learn.microsoft.com/dotnet/core/deploying/native-aot/libraries): the core pins itself, so closing it leaves it mapped and opening it again finds the same runtime (`NativeModulePin.PinModuleOf`; on Linux `-z nodelete`) |

### Video

The Vulkan renderer runs without a window (as in `--headless`) and gives every presented frame back
(`VulkanRendererOptions.PictureOutput`, `VulkanRenderer.FrameOutput.cs`): the GPU converts the surface to B8G8R8A8, which is
XRGB8888 in memory, and copies it into cached host memory; the picture reaches the frontend when its command buffer retires,
so the GPU worker never waits for it. The F8 capture's `PresentTap` was not enough: it is scaled down to 480x272. The size is
the guest framebuffer's (at most 960x544; what is past it is cut off) times the internal resolution.

The core option `vitasharp_internal_resolution` (1x to 4x, the desktop's) says it; `VITASHARP_RES_SCALE` does not count in the core.
`RetroCore.Video.cs` tells the frontend:

- the largest size (`max_width`, `max_height`) is the factor's the game was opened with. A larger factor later needs
  `SET_SYSTEM_AV_INFO`, which may start the frontend's drivers anew; any other change is `SET_GEOMETRY`. Beetle PSX
  (`libretro.c`, `send_av_info`) and Dolphin (`DolphinLibretro/Main.cpp`) do the same. A frontend that refuses gets the larger
  picture when the game is opened again.
- the renderer is replaced between two scenes while the game runs, as with the desktop's F1 (`GameSession.FollowResolution`). A state
  has no internal resolution.
- an image the frontend has goes as NULL where `GET_CAN_DUPE` says yes, but for one in 61: a video driver that starts anew (full screen)
  has lost it. Dialogs and the mouse's pointer are drawn over a copy, which is always sent.

Without a Vulkan device `SoftwareDisplay` copies the framebuffer the guest set into the same pictures, and shows it again
when the CPU changes it without a flip (`DisplayScanout`). It renders no GXM scene.

Next: `RETRO_HW_CONTEXT_VULKAN`: the renderer uses the
frontend's `VkDevice` and hands its image over (`retro_hw_render_interface_vulkan.set_image`); `VkCore` has to accept an
instance, device and queue it did not create, and take the frontend's queue lock (`lock_queue`) around its submits.

### Sound

Every grain a port outputs has its place on one 48 kHz line of guest time, and `sceAudioOutOutput` returns when the guest's
clock says the grain before it has played, as on the console. Each `retro_run` mixes and sends the stretch of the line its
period covers: 800 or 801 stereo samples, silence included. So the ports are paced by the guest's clock and never by the
frontend's buffer. A grain is heard one frame after the console would play it; a guest thread that the host runs later than
that leaves a silence between two grains, but no sample is lost or repeated.

### Input

RetroPad port 0 (face buttons by position, D-pad, L and R, Select, Start) and both sticks.

With the core option "Console" in `pstv` the console is a PS TV, as with the desktop's "Modelo": the frontend's ports 1 to 4 are
the game's ports 1 to 4, with L2, R2, L3, R3 and vibration, and the game's port 0 has all of them together. The default is the handheld,
which has only the first controller.

- libretro does not say whether a controller is there. RetroArch plugs a RetroPad in every port (its newest code can also
  wait for the first press), so a controller is the console's from its first button on (`RetroPorts.cs`), as a real one
  is turned on with a button. The first is always there.
- It goes when the frontend sets the port's device to "None". One that is only switched off stays on the console, at rest.
- Ports do not move: with the second controller out, the third is still on port 3 (`IMultiControllerInput.IsConnected`).
- An open dialog is answered with any of them, and the game gets none meanwhile.
- L2 and R2 come with how far they are (`RETRO_DEVICE_INDEX_ANALOG_BUTTON`; all the way on a pad that does not say). The game
  does not get R2 while it has the fingers on the rear panel, nor either while the pad moves the AR cards' Vita.

In full screen RetroArch hides the system's pointer (`win32_show_cursor`), so `PointerCursor.cs` draws one over the picture, at the place
a click touches, while the mouse moves and for two seconds after. Windows says whether the system shows its own (`GetCursorInfo`); on
Linux and macOS a window can have both, and a core option turns the core's off. RetroArch 1.15 answers (0, 0) for a pointer outside the
picture, which is also its middle, and does not say that it is outside: `RetroInput.cs` takes a jump there as outside, so a drag with the
right button that leaves the picture does not touch the middle.

RetroArch's `dinput` driver gives no `RETRO_DEVICE_MOUSE` at all to a player whose mouse index is not 0 (a `retroarch.cfg` can have 1 for
player 1). On Windows the core then asks the system for the right and the middle button (`HostPointer.cs`). The wheel of the AR cards and
the paired mouse still need the index 0.

### The core's log

RetroArch writes no log file unless the player turns it on, so the core keeps its own: `<system directory>/VitaSharp/vitasharp.log`
(`CoreLogFile.cs`), at most 8 MB, or 10 MB with warnings. Sessions follow each other; one that starts in a file over 1 MB renames it to
`vitasharp-previous.log`. Personal folder and user names are taken out. The first three presses of each button, as the frontend gives them, are the lines
`libretro: input:`, and the first ten touches have their place in the game, the frontend's pointer, and the system's pointer and the
window's size (Windows); keys of the keyboard have no name there.

Every 600 calls of `retro_run` (ten seconds at 60 Hz) `SpeedLog.cs` writes `libretro: speed:`: the game's frames per second; per frame, the
GPU thread's work and waits (the work split by kind of command, with the time outside commands and the worker's own CPU: `GPU worker in commands ...`) and the game's wait for GPU and display; the time from a button's change to the game's read of it, and from a
finished picture to the frontend's call that takes it, with how many of the calls' waits for a picture (`PictureWait`) got it in
time and how many ran out; and the calls per second with the time each part of a call takes, `frontend` being
the time between two calls. A `PERF window` line follows, with the GPU time, the GPU worker's time by kind of command and its CPU, the machine's load and, on NVIDIA, the GPU's clocks. Every
sixth time the log also gets the periodic report of the desktop (`SessionReport.PeriodicLines`: threads, GC, GPU).

The file is open for the whole session and flushed every 500 ms (warnings and errors at once). Windows keeps a file's size and date in
its folder's listing until the handle is closed, so Explorer shows the end of the previous session while RetroArch runs (seen on
05/12/2026: the listing said 22:53 of the day before while the file had lines of the running game); the lines themselves are current.

### The capture ("Gravar tudo")

The desktop's F8 capture (`SessionCapture`, docs/notes/session-capture.md), with the same files: `CoreCapture.cs` gives it the hooks
the desktop's `SessionCaptureControl` gives (notes, threads, GPU dump header, the core's log flushed, the shader check) and the
renderer's `PresentTap`; `platform: libretro` in `session.txt`. It goes to `<data folder>/captures`. The frontend owns the keys, and
the core option `vitasharp_capture` works as F8: on starts a recording, off stops and saves it, and one that reaches its limit
(60 s) stops and the core turns the option off (`RETRO_ENVIRONMENT_SET_VARIABLE`; a frontend without it keeps it on until the
player turns it off). RetroArch's F8 is its screenshot, so the key is **F12** (`RETRO_ENVIRONMENT_SET_KEYBOARD_CALLBACK`; F10 and
F12 are the only function keys without a default hotkey in `config.def.keybinds.h`, and F10 is Windows' key for a window's menu):
it toggles the same way and the option follows. F12 goes to nothing else (the paired keyboard, the dialogs). A choice kept on from
a game closed while recording is turned off at the next game's start. `vitasharp_capture_preroll` arms
the desktop's 10 s pre-roll (or `VITASHARP_CAPTURE_PREROLL`). What the capture says (recording, saving, where it was saved) goes to
the frontend's screen (`RETRO_ENVIRONMENT_SET_MESSAGE_EXT`) from the frontend's thread. Closing the game saves a running recording
first, without the analysis (`report.txt`), as the desktop does when its window closes. Tests: `LibretroDevicesTests.Capture.cs`,
`CoreCaptureParityTests.cs`.

### Devices

`CoreDevices.cs` gives the game's `HostServices` what the desktop gives them, from the frontend where it has the device and
from the PC where it has not. `LibretroDevicesTests` fails when the desktop sets a service the core does not, except the
pending ones it lists.

| Service | State | From |
|---|---|---|
| Touch, front and rear | works | `RETRO_DEVICE_POINTER`, several fingers. Rear panel: RetroPad R2 held, or the right mouse button (as the desktop) |
| Touch with the controller's touchpad | works | DualShock 4 and DualSense, read by the core itself (The controller's touchpad, below); core option `vitasharp_touchpad`, on by default |
| Motion | works | sensor interface, turned on when the game first reads motion, or for the AR cards. Without sensors: the keypad and the middle mouse button (Tilting, below) |
| Vibration (PS TV) | works | rumble interface |
| Light bar (PS TV) | pending | libretro has no interface for the colour of a controller's light (its LED interface only turns numbered lights on and off): the core would write to the controller itself. `sceCtrlSetLightBar` answers the program as on the console |
| Cameras, AR cards | works | the PC's webcam (`VitaSharp.HostDevices`, shared with the desktop), opened by the game. The AR cards have the desktop's controls and panel (AR cards, below) |
| Microphone | works | microphone interface, on while the game's port is open. Where the frontend gives none: the computer's, if the core option says `computer` (below) |
| Text typed in a game (SceIme) | works | keys over the bottom of the game's picture (Dialogs, below): pad, pointer or keyboard |
| Location, ad hoc, paired keyboard and mouse | works | core options, off by default as on the desktop |
| The mouse as a stick | works | the core option `vitasharp_mouse_stick` (off, right, left), with the desktop's `MouseStick` and its default feel |
| Message dialog, text dialog | works | a panel over the game's picture (Dialogs, below), answered with the pad, the pointer or the keyboard |
| Sound | works | mixed in the core (Sound, above) |

The choices are in the frontend's core options (`CoreOptions.cs`), in English, or in Portuguese when the frontend's language is
(`RETRO_ENVIRONMENT_GET_LANGUAGE`). `CoreOptionsMenu.cs` uses the newest call the frontend has: `SET_CORE_OPTIONS_V2_INTL`,
`SET_CORE_OPTIONS_V2`, `SET_CORE_OPTIONS_INTL`, `SET_CORE_OPTIONS`, and `SET_VARIABLES`, which is English only and has no
descriptions. The keys, values and defaults are the same in all of them and never change: the frontend saves them. The texts are in `Texts.resx`
and `Texts.pt-BR.resx`.

The core's log has one line, `libretro: devices:`, with the source of each
service, and one when a microphone or the sensors open or do not; never a device's name.

The computer's microphone (`OpenAlMicrophone`, shared with the desktop) is a choice of the player and not the default:
RetroArch answers "no microphone" (`runloop.c`, `RETRO_ENVIRONMENT_GET_MICROPHONE_INTERFACE`) also when the player turned it off
in its settings, and the core cannot tell the two apart. The core does not carry OpenAL: it takes `soft_oal.dll` (`libopenal`)
next to it, or the system's. Without one the microphone is silent and the log says why.

A Native AOT build finds webcams through Media Foundation on Windows, as the desktop's does (no DirectShow). After the menu
no key is held (`CoreDevices.Update`): the frontend does not tell the core what was released in it. A frontend
that lies idle in its menu keeps an open microphone or camera open until the game closes it.

#### The controller's touchpad

libretro has no touchpad, so the core reads the one of a DualShock 4 or DualSense itself, with the desktop's rule
(`InputMapper.AddTouchpad`): a finger touches the screen at the same place, L2 held moves it to the rear panel and R2 to both, and the
one that is used so is not a button of the game, nor the AR cards', meanwhile. L2 and R2 are the first player's, as the frontend gives them.

- `HidTouchpads` (`VitaSharp.HostDevices`) reads the controllers' HID input reports (`TouchpadReport`). It is not SDL, as on the
  desktop: the core stays one file, RetroArch can have an SDL of its own in the same process, and SDL writes to the controllers it
  opens. Nothing is sent to a controller here, and each is opened for reading, shared with the frontend.
- The places of the fingers in each report are the Linux driver's (`drivers/hid/hid-playstation.c`), the size of the touchpad is SDL's
  (1920x920 and 1920x1070; the driver has 942 and 1080 lines), so a finger is where the desktop app puts it. The checksum of the
  full Bluetooth reports is not checked.
- No library to install: `cfgmgr32` and `kernel32` on Windows, `/sys/class/hidraw` and `/dev/hidraw*` on Linux (they need a udev rule,
  docs/libretro-install.md), IOKit on macOS.
- A thread looks for controllers every two seconds and each one has a thread that waits for its reports. `retro_run` only copies the
  last fingers. A controller that comes back is found again.
- Over Bluetooth a controller sends short reports without the touchpad until a program asks for the full ones. Linux' driver does.
  On Windows the core does not: the controller then stays in that mode, and DirectInput, which RetroArch uses for it, cannot read it.
- A program that gives the controller to games as another one can hide it or keep it for itself: the log says that there is none, or
  that it cannot be opened.
- An open dialog has the fingers first, as with the pointer.
- The lines `libretro: touchpad:` of the log say which controller was found or why there is no touchpad, and have the first ten
  touches with their panel and whether a dialog took them. The capture's report has the same as it is at that moment.

#### Tilting

`CoreMotion.cs` gives a game the desktop's virtual motion (`VirtualMotion`) where the frontend has no motion sensors. As on the
desktop, a controller's sensors win for as long as they are there, and until a key or the mouse is used the Vita is at rest.

- Keypad: 8 and 5 tilt forward and back, 4 and 6 left and right, 7 and 9 twist, 2 centres what the mouse turned. The desktop's
  letters for the same are left out: T, Y, F, H and R are RetroArch hotkeys, and the keypad's numbers are not
  (`config.def.keybinds.h`). A keyboard without a keypad has the mouse.
- Mouse: the middle button held, unless the mouse is a stick.

#### The mouse as a stick

The mouse's movement also goes to the stick, so the pointer still touches with the left button, which the desktop, with its
cursor captured, does not do. RetroArch keeps counting the movement at the edge of the screen (`winraw_input.c`); F11 keeps the
cursor inside its window. While a dialog is open the stick is at rest: the mouse presses the dialog's buttons. The pointer of full
screen (Input, above) is drawn only then.

### Dialogs

`SystemDialogs.cs` shows the system's messages (buttons, lists, progress, the save data dialog's) and its text entry. The game
runs on behind them and polls the answer as on the console, so `retro_run` never waits for the player: the frontend's menu, a
pause and closing the game work with one open. Meanwhile the game gets no buttons, touches or keys, and the button that
answered reaches it only when it is pressed again. The panel is drawn when the dialog changes and copied over each picture;
while one is open the picture is always 960x544.

- The enter button (Cross or Circle) is the game's choice, or the Vita's setting.
- Text: keys on the screen for the pad, a finger or the mouse. Square deletes, Triangle is the space, L and R move the caret,
  Select changes the keys, Start confirms. A real keyboard types directly; in RetroArch, Game Focus (Scroll Lock) keeps its
  hotkeys from taking the letters. Japanese, Chinese and Korean are typed only with a real keyboard.
- The keyboard a game opens on its own screen (SceIme, `GameKeyboard.cs`) has the same keys without the text, which the game
  shows itself, in the 960x247 at the bottom that the game is told. Start is Enter and Circle closes; the game decides when the
  keyboard goes. Touches above the keys are the game's. A message over it is answered first.
- The letters come from the Vita's own fonts (`sa0:data/font/pvf`), or from Inter, which is inside the core.
- The desktop's panels are drawn with Skia, a native library the core does not carry, so the drawing is not shared; the text
  being edited (`TextEntry`) and the requests are.
- A state is not saved while a dialog is open; loading one closes the dialog. The keyboard of a game (SceIme) is in the state.
- The log has `libretro: dialog:` with the kind of dialog and the answer; a typed text is in no log.

### AR cards

`ArControls.cs`, only while the option is on. The Vita has none of these buttons, so the game keeps all of its own.

- Keys: the desktop's default ones (T/G/F/H or the keypad tilt, R/Y twist, Page Up and Page Down, B centres, Shift walks). Some
  are RetroArch hotkeys unless Game Focus is on; the keypad's are not.
- Pad: R3 gives the right stick to the virtual Vita and back to the game; meanwhile L2 walks and R2 goes closer and farther.
- L3 or Tab opens and closes the desktop's panel on the right of the picture (`ArBox.cs`), pressed with the pad, a finger or the
  mouse. While it is open the game gets no buttons, only the touches beside it. The log has `libretro: dialog:` when it opens and
  closes.
- Mouse: the middle button held turns the Vita (Shift: walks), the wheel goes closer and farther, and M holds the card under the
  pointer. A paired mouse of the game still gets its buttons and wheel.
- The frontend's gyroscope turns the Vita, where it has one.

### Saves

The games' save data is in `<save directory>/VitaSharp/savedata/<title ID>` (`RETRO_ENVIRONMENT_GET_SAVE_DIRECTORY`,
`SaveFolder.cs`). The guest still sees `ux0:user/00/savedata` (`Core/Io/SaveDataFolders.cs`, used by `Vfs`). Only save data is
there; PSP saves and what a game writes elsewhere on the memory card stay in `<system directory>/VitaSharp/fs`.

- A save only the old folder has (`<system directory>/VitaSharp/fs/ux0/user/00/savedata`) is copied when its game opens, and
  stays there. The copy gets the title's name when it is complete. If it fails, the game uses the old save, and the next start
  tries again. When both folders have a save, the frontend's is used. To start a game over by deleting files, delete both.
- With `data-root.txt` the saves stay in the shared data folder.
- They also stay in the old folder when the frontend has no save directory, when it cannot be written, or when it is inside
  an installed game ("write saves to content directory" with an `eboot.bin`), which a new installation would replace.
- RetroArch's "sort saves by core name" does not move them: a save directory already called `VitaSharp` is used as it is.

The log says which folder it is, in the line `libretro: save data:`, without the user's name.

## Slices

1. Done: the API, the Native AOT library, CPU framebuffers, pad, log.
2. Done: GXM games, with the headless Vulkan renderer and its frames read back; the data folder of an installed VitaSharp;
   the `.info` file. Checked on Windows with the Native AOT library in a minimal frontend (a commercial game's picture,
   shaderc loaded from next to the core, a second load in the same process). Not yet in RetroArch itself.
3. Done: one vblank of guest time per `retro_run` (menu pause, fast-forward), sound, and `e_sqlite3` found next to the core.
   Checked as a Native AOT library in a minimal frontend on Windows (a commercial game: its movies, sound, touch and the
   pause). Not yet in RetroArch itself.
4. Done: packages, firmware, licences, the list, messages (Content) and the save directory (Saves). Not checked in RetroArch.
5. Done: save and load from the frontend's menu. Not checked in RetroArch, nor with a commercial game in the core.
6. Done: touch, motion, vibration, cameras, microphone, typed text, location, ad hoc, keyboard and mouse. Not checked in
   RetroArch, nor the webcam in the Native AOT library.
   - 6b. Done: message and text dialogs (Dialogs, above). Not checked in RetroArch. The keyboard games open themselves
     (SceIme) has them too.
   - 6c. Done: the AR cards' controls and panel (AR cards, above). Not checked in RetroArch.
   - 6d. Done: the computer's microphone where the frontend gives none (Devices, above). Not checked in RetroArch, nor in the
     Native AOT library.
   - 6e. Done: tilting with the keypad and the mouse, and the mouse as a stick (Devices, above). Not checked in RetroArch.
   - 6f. Done: the mouse's pointer in full screen and the core's log (Input, above), after the first test in RetroArch itself
     (1.15 on Windows), where a click without a visible pointer missed the buttons.
7. `RETRO_HW_CONTEXT_VULKAN`.
8. Packages: the installer with the core, shaderc and the `.info` file in the release builds, Android (`arm64`). The capture is in ("The capture", above).
