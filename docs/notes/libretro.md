# VitaSharp as a libretro core

`src/VitaSharp.Libretro` builds VitaSharp as a shared library with the C functions of
[`libretro.h`](https://github.com/libretro/libretro-common/blob/master/include/libretro.h) (API version 1), for
RetroArch and the other libretro frontends. It is at its first slice: homebrew that draws its framebuffer with the CPU
runs; games that render with GXM load and run, but their picture needs the next slice.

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

In the frontend, load the `eboot.bin` of an application's folder. The emulated Vita's partitions are in
`<system directory>/VitaSharp/fs` (`vs0`, `os0`, `ux0`, ...): the firmware is installed there.

## How it works

| File | What |
|---|---|
| `RetroApi.cs` | the constants and structures of `libretro.h` in use |
| `RetroExports.cs` | the 25 exported functions: only C types in, C types out |
| `RetroCore.cs` | the frontend's callbacks and the loaded game; no exception leaves it |
| `GameSession.cs` | the `Emulator` of one game, and one frame of it |
| `SoftwareDisplay.cs`, `PictureQueue.cs` | `IGpuBackend` for CPU framebuffers, XRGB8888 pictures to the frontend's thread |
| `RetroPad.cs`, `RetroLog.cs` | the frontend's pad as `IInputBackend`, the log in the frontend's log |

### From the Runner's loop to retro_run

The desktop's `Runner` starts the guest's threads and then only watches them: the guest runs by itself, paced by
`GuestClock`, and the window shows whatever it presents. `retro_run` is the reverse: the frontend calls it once per frame
and it returns. PPSSPP and Dolphin, whose emulators also have threads of their own, keep those threads and make
`retro_run` the meeting point (PPSSPP `libretro.cpp`: `EmuThreadFunc` runs, `retro_run` takes one frame from it). Here:

1. `retro_input_poll`, then the pad's state is copied for the guest's threads;
2. a `sceKernelLoadExec` the guest asked for is performed (as the Runner's loop does);
3. the call waits for the guest's next vblank (`VBlank.WaitFor`), and returns at once when that vblank has passed;
4. the newest picture goes to `retro_video_refresh` (the last one again when the guest presented none: a 30 fps game);
5. when the game exited or crashed, `RETRO_ENVIRONMENT_SHUTDOWN`, once.

The guest's clock is still the host's, so the guest goes on while the frontend shows its menu, and fast-forward does not
speed it up. Slice 3 replaces that: each `retro_run` grants the guest one vblank period of `GuestClock`, and a guest that
used it up waits for the next call. `GuestClock.Freeze` and `Thaw` (the pause) already stop and continue that clock
without a jump; what is missing is an upper limit on it instead of a full stop.

### What is one per process

A frontend opens the library, loads a game, unloads it and may close the library and open it again, all in one process.

| State | Consequence |
|---|---|
| `GuestMemory` (the reserved 4 GB address space) | one per process, never released: a second game takes the same one (`GuestMemory.Instance`) |
| `Jit`, `GuestClock`, `EmulationPause`, `Scheduler.Cores`, `Display.FramesPresented`, `NetConfig.Current`, `PsnAccount.Current`, `Log` | statics: one game at a time. The API asks for no more (one core instance per library) |
| Fault handlers (`HostFaultAborts`, `NativeRuntime`, `HostVirtualMemory`: vectored handlers on Windows, signals elsewhere) | stay installed after the game; they pass on the faults that are not the guest's |
| The .NET runtime (garbage collector and finalizer threads) | a Native AOT library [cannot be unloaded](https://learn.microsoft.com/dotnet/core/deploying/native-aot/libraries): the core pins itself, so closing it leaves it mapped and opening it again finds the same runtime (`NativeModulePin.PinModuleOf`; on Linux `-z nodelete`) |

### Video

Now: `SoftwareDisplay` copies the framebuffer the guest set into an XRGB8888 picture (at most 960x544), and shows it
again when the CPU changes it without a flip (`DisplayScanout`). It renders no GXM scene.

Next: the Vulkan renderer without a window (as in `--headless`), whose presented frames come back to the CPU as they do
for the F8 capture (`VulkanRendererOptions.PresentTap`). Games then have their picture with no change to the renderer's
device code, at the price of one read-back per frame. After it, `RETRO_HW_CONTEXT_VULKAN`: the renderer uses the
frontend's `VkDevice` and hands its image over (`retro_hw_render_interface_vulkan.set_image`); `VkCore` has to accept an
instance, device and queue it did not create, and take the frontend's queue lock (`lock_queue`) around its submits.

### Sound

Not yet: without `Host.Audio` the guest's ports are paced by the clock and nothing is heard. `IAudioBackend` gets an
implementation that mixes the guest's ports at 48 kHz into a ring, and `retro_run` sends one frame's worth (800 or 801
stereo samples at 59.94 Hz) with `retro_audio_sample_batch`. `IAudioStream.Submit` blocks on a full ring, which is the
guest's audio pacing, so it goes together with slice 3.

### Input

Now: RetroPad port 0 (face buttons by position, D-pad, L and R, Select, Start) and both sticks. Missing: front and rear
touch from `RETRO_DEVICE_POINTER`, motion from the sensor interface, the PS button, and the system's text entry.

### Save states and saves

`retro_serialize_size` answers 0 and the other two false, which the API defines as "no save states".
`SaveStates.Save(Emulator, Stream)` already writes a whole state to memory. What is missing is the size the API wants
beforehand, which may not grow while the game runs: an upper bound (the memory the guest may allocate plus a margin, the
state's own length in front), and loading from a stream. Rewind and run-ahead serialize every frame and need the
incremental form (`SnapshotPages`).

The game's saves are in `<system directory>/VitaSharp/fs/ux0/user/00/savedata`. They belong in
`RETRO_ENVIRONMENT_GET_SAVE_DIRECTORY`; that takes a separate host folder for the save data partition path in
`FirmwareLayout`.

### F8 capture

The core has no way to start a capture yet (the frontend owns the keyboard). When it gets one, `context.txt` and
`report.txt` must name the front-end: `libretro`, the API version, and the frontend's own name and version when it says
them, so a report from RetroArch is not read as one from the desktop.

## Slices

1. Done: the API, the Native AOT library, CPU framebuffers, pad, log.
2. GXM games: the headless Vulkan renderer with its frames read back; the shader cache in the save directory; the native
   libraries the renderer needs (shaderc) next to the core.
3. One vblank of guest time per `retro_run` (menu pause, fast-forward), and sound with it.
4. Content: `.vpk` files, the save directory, core options, messages for a missing firmware or licence.
5. Save states.
6. Touch, motion, text entry.
7. `RETRO_HW_CONTEXT_VULKAN`.
8. Packages: the core and its `.info` file in the release builds, Android (`arm64`), the F8 capture.
