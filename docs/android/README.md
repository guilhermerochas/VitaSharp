# Android app

`src/VitaSharp.Android` is a .NET MAUI Android app (MauiReactor screens, a native game activity with a Vulkan
SurfaceView) that builds into an installable APK. It has run on the **x86_64 Android emulator** (30/10/2026, results in
[Emulator run](#emulator-run-30102026)): every screen, two games to their menus on the native x64 JIT, the surface,
pause/resume, AAudio and the on-screen controls. It has also run on a **phone** (Redmi Note 14, Mali-G57, 30/10/2026:
[Phone run](#phone-run-redmi-note-14-mali-g57-30102026)): the native ARM64 JIT, the Mali driver, AAudio, MediaCodec
movies and six games. Adreno (and libadrenotools) and real controllers are still unverified (the checklist at the end).
On-screen text follows the app's language setting (English or Brazilian Portuguese), like the desktop launcher.

## Current state (14/11/2026)

The user-facing summary is the [user guide's Android section](../user-guide.md#android); the dated runs below keep the
history.

- **Runtime**: the Release APK uses `VitaSharpAndroidRuntime=nativeaot` by default (see
  [Runtime and AOT choice](#runtime-and-aot-choice-vitasharpandroidruntime)), with the native ARM64 JIT for guest code.
- **Requirements**: arm64, Android 8.0+ (API 26, `SupportedOSPlatformVersion`), a Vulkan 1.1+ driver.
- **Measured** on the Redmi Note 14 (Helio G99, Mali-G57): Killzone: Mercenary about 22-25 fps in the campaign,
  Uncharted: Golden Abyss 30 fps in the Prologue, F1 2011 30 fps in the race (all three native 30). Other games have
  not been measured on the phone yet.
- **Install**: download `VitaSharp-<version>-android-arm64.apk` from the Releases page (versions and the automatic
  `build-<commit>` prereleases), or the artifact `VitaSharp-android-arm64-packages` of a CI run; otherwise build it
  as in [Building](#building). The Releases and CI APKs are signed with the repository's fixed key
  ([Signing](#signing)), so each installs over the last; a build signed with another key needs an uninstall, which
  deletes the app-specific data folder (games, saves, settings; `.vitasharp` stays, see [Storage](#storage)): copy
  `fs/ux0/user/00/savedata` out first.
- **Known limitations**: Killzone: Mercenary's movies can play slowly for a while before they catch up; Minecraft loses
  performance as a session goes on (under investigation); Adreno phones and custom drivers are barely tested.

## Building

Needs the .NET MAUI Android workload (`dotnet workload install maui-android`), the Android SDK (platform 36,
build-tools) and a JDK 17. The desktop build does not: the app is outside `VitaSharp.sln`, which only gained the
platform-neutral `VitaSharp.Mobile.Core` (plain `net10.0`).

### Requirements

| | Windows | Linux | macOS |
|---|---|---|---|
| SDK | .NET 10 SDK + `dotnet workload install maui-android` | the same | the same |
| Android SDK (platform 36, build-tools) | Android Studio or `sdkmanager`; default `%LOCALAPPDATA%\Android\Sdk` | default `~/Android/Sdk` | default `~/Library/Android/sdk` |
| JDK 17 | `winget install Microsoft.OpenJDK.17` | `sudo apt install openjdk-17-jdk` (Fedora: `java-17-openjdk-devel`) | `brew install openjdk@17` |
| NDK (only for the libadrenotools build below) | `sdkmanager "ndk;30.0.16248370"` | the same | the same |
| Phone | arm64, Android 8.0+ (API 26), Vulkan 1.1+ | the same | the same |

### Build

Windows (PowerShell):

```powershell
dotnet build src/VitaSharp.Android -c Release -m:2
```

Linux and macOS:

```sh
dotnet build src/VitaSharp.Android -c Release -m:2
```

```
# or the whole Android side: dotnet build VitaSharp.Android.sln -c Release -m:2
# without ANDROID_HOME in the environment: add -p:AndroidSdkDirectory=<sdk>
#   (Windows %LOCALAPPDATA%\Android\Sdk, Linux ~/Android/Sdk, macOS ~/Library/Android/sdk)
# one ABI only (faster): -r android-arm64 (phones) or -r android-x64 (the emulator)
```

### Install

Every system (`adb` comes with the Android SDK's platform-tools):

```sh
adb install -r src/VitaSharp.Android/bin/Release/net10.0-android/io.github.vitasharp-Signed.apk
```

Or open the APK on the phone. Each CI run also publishes the APK as the artifact
`VitaSharp-android-arm64-packages`, and the Releases page carries it as `VitaSharp-<version>-android-arm64.apk`.
Android updates an installed app only with an APK signed by the same key: a build signed with another key does
not install over it, and uninstalling first deletes the whole data folder ([Storage](#storage): firmware, fonts,
games, saves and every cache), so the next start is a cold first run. Every build a phone gets must therefore use one
fixed keystore.

### Signing

`build/build-android-apk.sh` / `.ps1` sign with the keystore in `ANDROID_KEYSTORE` when it is set
(`ANDROID_KEYSTORE_PASS`, default `android`; `ANDROID_KEY_ALIAS`, default `androiddebugkey`; `ANDROID_KEY_PASS`,
default the store's password; the passwords reach MSBuild as `env:` references, not on the command line), else with
the .NET debug keystore of the machine (made on the fly when missing: Windows
`%LOCALAPPDATA%\Xamarin\Mono for Android\debug.keystore`, Linux/macOS `~/.local/share/Xamarin/Mono for Android/debug.keystore`).
The CI job `android-arm64` signs with the repository secrets `ANDROID_KEYSTORE_BASE64` (the keystore file in base64),
`ANDROID_KEYSTORE_PASS` and `ANDROID_KEY_ALIAS`; without them (a fork) it warns and signs with a new debug key each
run, and that APK cannot update an installed build. The job summary prints the signer's SHA-256. To give the CI the
key a PC already builds with (so local and CI builds update each other):

```sh
# Linux/macOS (macOS: base64 -i FILE); Windows PowerShell: [Convert]::ToBase64String([IO.File]::ReadAllBytes($path))
base64 -w0 "<keystore>" | gh secret set ANDROID_KEYSTORE_BASE64
gh secret set ANDROID_KEYSTORE_PASS --body android
gh secret set ANDROID_KEY_ALIAS --body androiddebugkey
```

The keystore itself is never committed. Switching an installed app to the fixed key needs one last uninstall: copy
the data folder out first (`adb pull /sdcard/Android/data/io.github.vitasharp/files`) and push it back after.

### Native libraries

The app carries no shader compiler: the shader translator writes the SPIR-V of every shader itself, so the build needs no native
library for shaders (the shaderc library the app carried until December 2026, and its scripts, are gone).

Custom GPU drivers need libadrenotools: `build/build-android-adrenotools.ps1` (or `.sh`) fetches its sources at a
pinned commit (git, once) into `third_party/android-adrenotools/src` and builds `libadrenotools.so` and its four hook
libraries for arm64-v8a with ndk-build (no CMake needed, 2 jobs, under a minute) into
`third_party/android-adrenotools/libs/arm64-v8a/` (not committed); the app packages them when they exist, else the
system Vulkan driver is always used (optional by design: the build only warns, `VITASHARP002`, and just "Driver da GPU"
is unavailable). Details: [mobile GPU notes](../notes/mobile-gpu.md#custom-drivers-android).

### Output and build times

Output: `src/VitaSharp.Android/bin/Release/net10.0-android/io.github.vitasharp-Signed.apk` (debug-keystore signed,
arm64-v8a + x86_64). Size on 30/10/2026 (historical: the app carried libshaderc then, which is gone): 43,713,556 bytes (41.7 MiB) with libshaderc (38,974,327 without); with the
MediaCodec/AAudio backends, libadrenotools and `extractNativeLibs` (native libraries stored compressed), without
libshaderc: 39,253,246 (+278,919; libadrenotools and hooks are about 142 KB of it compressed); with both libshaderc
builds and libadrenotools: 44,136,042. A Release rebuild of both ABIs takes about 3 minutes with `-m:2`. Since the
full AOT default (30/10/2026, [Runtime and AOT choice](#runtime-and-aot-choice-vitasharpandroidruntime)): 66,860,650
bytes and about 5 minutes; since the LLVM default (31/10/2026): about 17 minutes for `-r android-arm64` (82 MB APK);
`-p:VitaSharpAndroidRuntime=mono-aot` builds in 5, `mono-jit` gives the old build.
**CI and the one-command build.** `build/build-android-apk.sh` (or `.ps1`) builds what the CI publishes: libadrenotools
for arm64-v8a when `third_party` has not got it, then `dotnet publish -c Release -r android-arm64
-p:VitaSharpAndroidRuntime=nativeaot` into `artifacts/android/publish` (`OUT` / `-Out` changes the folder), copies
the signed APK to `artifacts/android/packages/VitaSharp-<version>-android-arm64.apk` (`VERSION` / `-Version`, default
`dev`) and checks it: `build/AndroidApkCheck` fails without `lib/arm64-v8a/libVitaSharp.Android.so` (the Native AOT
app), `libadrenotools.so` and its four hooks, or with a Mono/CoreCLR runtime library or another
ABI inside (`AndroidApkContentsTests`; an APK that has a shaderc library inside fails too), and `build/check-dev-gating` fails with developer tooling inside. `--check
<apk>` / `-Check <apk>` only checks. Requirements: the .NET 10 SDK with `maui-android`, a JDK 17, the Android SDK
(`platforms;android-36`, `build-tools;36.0.0`) and the NDK r30 (`ndk;30.0.16248370`; `ANDROID_NDK_HOME` or
`ANDROID_NDK_ROOT` picks it, else the newest under the SDK), git. The CI job **Publish Android APK (android-arm64, Native
AOT)** (`.github/workflows/ci.yml`, ubuntu-latest, every push and pull request) runs it and uploads the artifact
**VitaSharp-android-arm64-packages** (release.yml publishes its APK on the Releases page);
it caches NuGet, the NDK and the compiled native libraries (about 15-20
minutes warm, 25-35 cold). The APK is signed with the repository's fixed keystore ([Signing](#signing)); a fork
without the secrets signs with a debug keystore made on the fly, a new key each run, so replacing one of those with
another needs an uninstall first. Only arm64 for now (no x86_64 artifact).

`-r android-arm64` (phones) or `-r android-x64` (the emulator) builds and AOT-compiles one ABI (the csproj narrows
`RuntimeIdentifiers` to it; before 09/11/2026 the other ABI was still LLVM-compiled, doubling the time), into `bin/Release/net10.0-android/<rid>/`
(about 2 minutes, for iterating).

| Project | Target | In `VitaSharp.sln` | What |
|---|---|---|---|
| `src/VitaSharp.Mobile.Core` | `net10.0` | yes | models behind the screens, on-screen pad, gamepad mapping, logcat formatting (unit-tested: `AndroidAppTests`) |
| `src/VitaSharp.Android` | `net10.0-android` (minSdk 26) | no (`VitaSharp.Android.sln`) | the MAUI app, game activity, Android backends |

## Code

- `Pages/` (MauiReactor components, no XAML) and `Ui/` (theme, the shared building blocks of the mockups:
  header, cards, rows, chips, progress bars, pickers). Fonts: Sora and Inter (SIL OFL 1.1, `Resources/Fonts`).
- `Platforms/Android/Game/`: `GameActivity` (the in-game screen), `EmulationSession` (the Android counterpart of the
  desktop `Runner`), `AndroidVulkanSurface` (`IPresentationSurface`), `OnScreenControlsView`, `GamePerformance`
  (thread placement, ADPF, display rate: [below](#cpu-cores-and-adpf)).
- `Platforms/Android/Services/`: `LogcatSink`, `Saf` (Storage Access Framework picker); `Services/AppServices.cs`:
  data folder, settings, controller profiles, Keystore.
- `Audio/AndroidAudioBackend.cs` (AAudio, AudioTrack), `Media/MediaCodecVideoDecoder.cs`,
  `Media/AndroidMediaPlayer.cs`, `Gpu/AdrenoToolsDriverLoader.cs`: the audio, video and GPU driver backends
  ([below](#audio-video-and-gpu-drivers); compiled into the app, not run yet). Their platform-neutral halves are in
  `VitaSharp.Mobile.Core` (`Audio/BufferedPcmStream.cs`, `Media/MediaCodecSupport.cs`,
  `Storage/GameProcessMarker.cs`; unit-tested: `AndroidMediaDriverTests`).
- `src/VitaSharp.Mobile.Core`: `Library/` (game scan, trophy progress and list), `Settings/` (global and per-game
  settings, CPU/clock/GPU choices, PSN/network, `RuntimeReport`, `EnvironmentFile`), `Firmware/FirmwareSetup.cs`,
  `Gpu/GpuDriverScreen.cs` (Driver/Informações da GPU models), `Input/` (`OnScreenPad`, `AndroidGamepads`,
  `AndroidKeyboard`, `AndroidInput`), `Logging/` (`LogcatFormat`, `SessionLog`), `Performance/` (`CpuTopology`, `ThreadPlacementPlanner`,
  `FrameRateEstimator`, `FrameWorkMeter`; unit-tested: `AndroidPerformanceTests`, `ThreadPlacementTests`), `Storage/DataLayout.cs`.
- Icon: the adaptive launcher icon (`Platforms/Android/Resources/mipmap-*`) generated from `docs/assets/logo.svg` by
  `build/make-icons.ps1`.

## Runtime and CPU backends

- **Release builds are Native AOT** (since 09/11/2026, `VitaSharpAndroidRuntime=nativeaot`,
  [below](#runtime-and-aot-choice-vitasharpandroidruntime)): ILC compiles the whole app into
  `lib/arm64-v8a/libVitaSharp.Android.so` with CoreCLR's GC and no JIT, so there is no dynamic code and no **IL
  backend**: the chain is native > interpreter. Debug builds and the other values run on Mono or CoreCLR as below.
- **Mono** (the MAUI default, `mono-*` values). The APK carries `libmonosgen-2.0.so` with its JIT and,
  in Release, AOT images of **every method of every assembly** (`libaot-*.so`, `VitaSharpAndroidRuntime=mono-aot`,
  [below](#runtime-and-aot-choice-vitasharpandroidruntime)). The AOT mode is Mono's `Normal` one: the JIT stays and
  compiles what the AOT images do not cover (the `[UnsafeAccessor]` stubs of the HLE bindings, some generic
  instantiations, every DynamicMethod). So `RuntimeFeature.IsDynamicCodeSupported` and `IsDynamicCodeCompiled` stay
  true: the **IL backend** (DynamicMethod/Reflection.Emit) is available, as on the desktop. `UseInterpreter` is off;
  the app does not use Mono's AOT-only modes or Native AOT, which remove the JIT: `AndroidAotMode=Full` and Native AOT
  have no Reflection.Emit at all (no IL backend, and Full cannot run the UnsafeAccessor stubs either), `Hybrid` runs
  DynamicMethods in Mono's interpreter (the IL backend would work, interpreted); the native backend and the guest
  interpreter work under all of them.
- **Native ARM64 JIT**: it does not depend on Reflection.Emit (generated code is called through
  `delegate* unmanaged`, callouts are `[UnmanagedCallersOnly]`), so it works under Mono as under CoreCLR or Native
  AOT. Its code arena is the Android dual mapping of `ExecutableMemory` (memfd on API 30+, ASharedMemory on 26-29;
  RWX only as the last resort). On the x86_64 Android emulator the **native x64 backend** is the default instead.
- Default chain on a phone: native > il > interpreter (`Jit.All`); `RuntimeReport` writes runtime, dynamic-code
  flags, each backend's availability and the selected chain to the log at startup; Desempenho shows the same.
- Trimming: `TrimMode=partial` with `VitaSharp.Core` and `VitaSharp.Renderer.Vulkan` rooted (the HLE tables and
  Silk.NET are not trim-annotated). JSON uses source-generated contexts.
- **GC gen0 budget** (Native AOT): the build embeds the GC's `GCgen0size` = `0x400000` (4 MB) in the library (ILC
  `--runtimeopt`) by default; `-p:VitaSharpGcGen0Size=<n>` overrides it, `-p:VitaSharpGcGen0Size=0` (or empty) turns it
  off and leaves the choice to the runtime. It is a build property, not an `env.txt` key: the GC starts before any of
  the app's code. Killzone gameplay on the Redmi Note 14 (25/11/2026) ran ~19 gen0 GCs/s with ~190 KB allocated per GC
  and 12% of the time in GC pauses, the pattern of the 256 KB floor the GC uses when it cannot read the CPU's cache
  size (the desktop picks ~4 MB). Measured on the phone with the 4 MB budget (Killzone slot 1, gameplay): GC pause
  5.5-10.9% -> 2.3-2.5%, fps 19.5-24.3 -> 27-28.7 (median 30). The `PERF allocated` line ends with the GC pause per
  collection and the young generation before the last GC, so a log shows which budget ran.
- **GC variants** (Native AOT, for A/B measures): `-p:VitaSharpGcVariant=server` or `=clrgc` (the APK scripts:
  `GC_VARIANT=server|clrgc`); without it the build keeps the runtime's workstation GC. A build property for the same
  reason as the gen0 budget. Why: Native AOT's write barrier marks a card for every reference store into the GC's
  ephemeral range, and the .NET 10 regions GC makes that range the whole heap after every GC, so a young GC scans the
  cards of every store since the previous one (FIFA 13 on the phone, 01/01/2027: 7-18 ms of cards and 10-25 ms after
  the marking per young GC, 20-46 ms frame hitches).
  - `server`: Server GC, 2 heaps affinitized to the two big cores (`GCHeapAffinitizeMask=0xC0`, cpu6-7: the Cortex-A76
    pair of the Redmi Note 14), `GCDynamicAdaptationMode=0`: the card scan is split between two GC threads.
  - `clrgc`: the segments GC of dotnet/runtime as a standalone library, `libclrgc.so` (the runtime's `clrgc` target;
    `clrgcexp` is its regions GC): the ephemeral range is gen0+gen1, so stores into gen2/LOH objects dirty no card.
    ILC links the standalone GC loader (`IlcStandaloneGCSupport`); Native AOT 10.0 takes the GC's name only from the
    environment (`DOTNET_GCName`, not from runtime options), so the build adds `GcVariants/clrgc.env` as an
    `AndroidEnvironment` file, which .NET for Android sets with `Os.setenv` before it loads the app's library; the
    runtime loads the GC from the app's native library folder (`lib/arm64-v8a/libclrgc.so`, checked by
    `build/AndroidApkCheck --gc-variant clrgc`; a default APK that carries it fails the check).
    **Requirement:** the library is not committed and is not in any .NET pack for Android: `build/build-android-clrgc.sh`
    (Linux/macOS) or `build/build-android-clrgc.ps1` (Windows, runs the script in WSL) builds it into
    `third_party/android-clrgc/libs/arm64-v8a/` from dotnet/runtime at the tag of the Native AOT pack the app links
    (`v10.0.9`; the GC checks the interface version at load). Needs git, python3, cmake 3.20+, ninja or make and a Linux
    or macOS Android NDK r27+ (`ANDROID_NDK_ROOT`); the runtime's CMake turns the standalone GC off for Android hosts
    (`src/coreclr/CMakeLists.txt`), and the script lifts only that condition before building the `clrgc` target. Without
    the library `-p:VitaSharpGcVariant=clrgc` stops with VITASHARP003.
  The log's start has `GC effective:` (which GC runs, server or workstation and its heaps, regions or segments, the write
  barrier's card marking), read from the runtime, so a measured log tells which variant ran.
- **Who runs a collection**: the app uses the workstation GC (concurrent on), where a young collection runs on the
  thread whose allocation triggered it, at that thread's priority, while every managed thread waits (Microsoft,
  "Workstation vs. server garbage collection"). The busiest allocators during a load are the code precompilation
  threads, which run at the lowest priority on the slow cores; `PERF allocators` names them ("JIT precompile"), so a
  capture shows how much of the GC pressure is theirs. Their per-block allocations were cut (28/11/2026, Dead Space
  boot on the PC, phone profile, 90 s, 2 runs each: their bytes 233-240 -> 62-65 MB, collections they triggered 38-39 ->
  7, all collections 67-76 -> 45-50, GC pause 371-408 -> 211-253 ms; the longest young pause did not drop). The server GC
  (`DOTNET_gcServer=1`, dedicated GC threads) was measured on the PC in the same boot and not taken: fewer
  collections (17) but 17-58 ms each, longer single pauses than the workstation GC's 3-10 ms.
- **GC phases trace** (any platform): `VITASHARP_GC_TRACE=1` (`config/env.txt` on the phone, off by default) makes
  every periodic report add `PERF gc phases`: per generation, the blocking GCs since the previous report with their
  pause, the thread suspension inside it and the GC itself (p50/p90/max), the mean marking time by root kind (thread
  stacks, finalization queue, handles, the older generations' cards), the mean and largest promotion, and the threads
  that set the GCs off (name and, on Linux/Android, nice value). The log's start has `GC config:` (the runtime's GC
  settings and the `GC effective:` summary) whether the trace is on or not, and the F8 report repeats the last line.
  The listener runs in every session: the `PERF gc window` line always ends with the young GCs' mean card scan and time
  after the marking (`young GC phases (N traced): cards X ms, after marking Y ms per GC`). It reads the runtime's GC events
  through an in-process `EventListener`; Native AOT raises them only with `EventSourceSupport`, which the Android
  Native AOT build turns on (`-p:VitaSharpEventSource=false` leaves it out; the line then says no event came).
  Cost: SIZE_COST.

## CPU cores and ADPF

The game process places its hot threads itself (`Platforms/Android/Game/GamePerformance.cs`; the decisions are in
`VitaSharp.Mobile.Core/Performance`, unit-tested: `AndroidPerformanceTests`, `ThreadPlacementTests`). Measured on the Redmi Note 14 ([Phone run 2](#phone-run-2-performance-31102026)): the main guest thread and the GPU worker run on cores 6-7, the rest on 0-5.

- **Clusters** (`CpuTopology`): read at start from `/sys/devices/system/cpu/cpuN/cpu_capacity` and
  `cpufreq/cpuinfo_max_freq`, cores grouped by (capacity, maximum frequency) and ordered slowest to fastest; capacity
  ranks first when every core has one (it separates an A55 from an A76 even at the same clock). No core number is
  assumed: the Helio G99 is 0-5 (A55) + 6-7 (A76), other SoCs are 4+4, 1+3+4, 2+3+3. One kind of core: nothing is
  pinned.
- **Placement** (`ThreadPlacementPlanner`, about once a second, `sched_setaffinity` on each thread's tid): the
  emulator's threads register their tid and role in the core (`NativeThread.Register(name, role)`: guest threads, the
  GPU worker, the JIT workers; the renderer's shader workers by name). Their CPU time over the last second (thread CPU
  clocks) decides, in **fast-core units**: a thread's CPU time is scaled by the relative capacity (`cpu_capacity`, or
  the maximum frequency) of the cores the previous step allowed it on, as the kernel compares capacity-invariant
  utilisation (docs.kernel.org/scheduler/sched-capacity.html). The same work shows 2-3x the CPU time on an A55, so with
  raw CPU time the thread just moved to the slow cores looked busier and took the fast core back at the next step (God
  of War 2, 28/11: main and Render swapped the A76 111 times in 115 s, 22 fps; 28 fps with the placement off):
  - fastest cluster: the **main guest thread** (the busiest guest thread; the first one until there are loads; another
    one takes its place only when it surely needs 1.5x + 0.05 of its fast-core time, at the slowest capacity it was
    allowed on, for 3 steps in a row and at least 10 steps after the previous change, so the pinning does not flap),
    the **GPU worker**, then other guest threads that may need at least 30% of a fast core while a fast core is left
    (4+4 phones);
  - **policy** (A/B, `VITASHARP_ANDROID_PLACEMENT`): `system` (the default), `fit` (above), `share` (busy guest threads beyond the
    fast cores run on every core, so the scheduler may give them the fast cores' idle time), `system` (the hot threads
    are not pinned: the scheduler places them; ADPF and the helpers' placement stay), `raw` (the rule before 28/11, raw
    CPU time, to compare);
  - **misfit rule** (on by default, `VITASHARP_ANDROID_PLACEMENT_MISFIT=0` in `config/env.txt` turns it off): a guest
    thread kept on the slow cores whose CPU time there fills at least 60% of a slow core counts as busy (so with
    `system` it runs on every core), and stays busy while its work would still fill that much of a slow core; without
    it such a thread is weighed at the slow core's speed and needs ~88% of an A55 to count as busy (FIFA 13 match:
    `main` stuck on the A55s at 65-73%: 47 fps, but the match clock ran at 28% of the Vita's; 55% at 37 fps with the rule). Same idea as the kernel's EAS misfit migration, which our affinity
    otherwise blocks;
  - the log has `ADPF/placement: hot threads ...` at every change of the hot set and, every 30 s, `ADPF/placement
    summary` (policy, main thread changes, each busy thread's cores, fast-core load and moves); a "Gravar tudo"
    capture's report.txt has **CPU placement** (each thread's cores at the stop and its moves during the recording, then the history of the last 60 steps: each
    thread's CPU time, cores before -> cores given, `*` when the misfit rule made it busy);
  - **back from the background** (`PlacementAfterResume`): while another app is in front Android moves the process
    to the background cpuset and back to top-app, and the kernel's cpuset attach gives every thread the cpuset's
    cores, undoing `sched_setaffinity` (kernels before Linux 6.2's user-requested affinity do not restore it). Every
    resume of the emulation (`EmulationPause`: the activity's onResume, the pause menu) makes the next step give
    all the masks again; the log says `CPU placement: masks given again to N thread(s) after the game went on from a
    pause` and the capture's **CPU placement** counts those steps;
    while the emulation is paused the steps do not plan (the guest threads wait, their loads are 0: a plan from
    them took a thread the misfit rule had promoted off the fast cores for ~30 s after the return); the first step
    after the resume gives the last plan again and the planning goes on from the next window;
  - a **single fast core** (1+3+4): the main guest thread has it, the GPU worker goes to the mid cluster (to the slow
    cores when there is none);
  - every other core: the other guest threads (audio, file, job threads; moved at the next step if one becomes the
    busiest) and the **JIT workers** (background compiles: the guest keeps running the interpreter/IL code meanwhile);
  - **shader workers**: the other cores while the hot threads use more than (fast cores - 0.25) of the fast cluster,
    every core once they leave half a fast core idle (hysteresis): when the GPU thread waits for a shader, or during a
    load, the compile it waits for runs on a fast core; a background compile during gameplay does not take time from
    the game;
  - **background threads** (`NativeThread.Role.Background`: the texture transcoders, see below): always the other
    cores, idle fast cores or not;
  - **the GC pacer's thread** (`NativeThread.Role.Gc`, below): always the fastest cluster, under every policy and while
    it sleeps, and one of the ADPF session's threads beyond the hot-thread slots (the collection runs on it, at its
    core's speed);
  - anything else (UI thread, runtime, driver threads) is left to the system.
- **Background priority** (Linux and Android, `HostThreads.LowerCurrent`): .NET's `Thread.Priority` does nothing on
  Linux (CoreCLR's PAL and NativeAOT leave every thread at nice 0), so the "lowest" speculative JIT precompile threads
  and the "below normal" spare shader workers used to compete as equals with the game's guest threads on the A55
  cores. They now lower their own nice value (`setpriority`, no privilege needed to lower): JIT precompile after the
  boot step nice 10 (Android's `THREAD_PRIORITY_BACKGROUND`), spare shader workers, the shader prewarm and the texture
  transcoders nice 5. Under the Linux scheduler a nice-0 guest thread sharing a core with a nice-5 one gets ~75% of
  it, with a nice-10 one ~90%. `VITASHARP_BG_NICE=0` in `config/env.txt` keeps them at nice 0 (A/B).
- **Frame-boundary young collections** (off by default, `Core Util/GcPacer.cs`): a workstation collection runs
  entirely on the thread whose allocation crossed the gen0 budget, while every managed thread waits; on the phone that
  is often a nice-10 precompile thread or a guest thread on a slow core, and FIFA 13's match paused 44-55 ms per GC
  (160 ms with background shader compiles busy) against 8.8 ms when a nice-0 thread crossed it.
  `VITASHARP_GC_PACE=<KB>` (in `config/env.txt`; on by default with `3072`, `0` turns it off; that is below the 4-6 MB gen0 budget) runs the gen0 collection
  on a nice-0 thread of its own, pinned to the fastest cluster (the A76s) and in the ADPF session, right after a
  present once that much was allocated since the last one (the match's young GCs on the A55s took 33 ms at the median
  for ~10 ms of work). The
  `PERF gc window` line then splits the pauses: `at the frame boundary ... ms per GC; on the thread that crossed the
  gen0 budget ... ms per GC`, and says what the frame-boundary ones promoted, the longest and the cores they ran on.
  `VITASHARP_GC_PACE_GEN0` (on by default on the phone, `0` turns it off) counts only the part of the allocations that
  went to gen0, as the pacer's own collections measure it: large objects (85 KB and up) do not fill the gen0 budget,
  and the young GCs they asked for freed almost nothing (FIFA 13's match, 26/12/2026: 24 per 30 s of 17-20 ms each,
  one with 345 KB of gen0 for 3 MB counted). The `PERF gc window` line says the share in effect.
- **Who allocates, by thread** (`VITASHARP_ALLOC_SAMPLES`, on by default on the phone, `0` turns it off; Core
  `Util/AllocSamples.cs`): the `PERF allocators` line ends with `by thread (GC allocation samples ...)`, the threads
  that allocate by their `PERF thread` names (`host#<id>` when unnamed), KB per frame, their share of large objects and
  the type with the most bytes, from the runtime's allocation samples (about one per 100 KB; the APK is built with
  EventSourceSupport for them). The F8 report carries the same line.
- **ASTC encodes never block the GPU worker: the provisional mode** (default since 28/11/2026,
  `VITASHARP_ASTC_ASYNC=provisional`): before an ASTC upload the renderer probes the levels (memory, disk read-ahead,
  disk index; nothing is encoded). Levels that are in no cache go to the texture transcoder threads (below) and the
  texture is uploaded uncompressed meanwhile: the RGBA8 CPU decode of the same BC/PVRTC data, the exact picture (ASTC
  is the lossy one). When its levels are done the texture is uploaded again as ASTC from memory, into a new image
  (the RGBA8 one is freed after the frames in flight), at most 8 MB of source data per frame. Bounded memory: the
  uncompressed images in use stay under `VITASHARP_ASTC_PROVISIONAL_MB` (default 64) and the queued source data under
  32 MB; over either limit the texture is encoded on the GPU worker as before (counted in `PERF texcache`, a warning
  once). New contents written by the game during an encode are a new key (content-addressed): the old result can never
  replace them. The `[hitch]` texUpload split says how many levels were shown uncompressed, how many are queued and the
  uncompressed memory. Measured cause: Killzone Mercenary walking on the Redmi Note 14, `[hitch]` lines of 243 ms
  (ASTC encode 112 ms for 20 levels on the GPU thread) and 128 ms (72 ms for 2 levels). `=0` is the A/B switch (the
  old behaviour). References: yuzu (and its Android forks) offer "ASTC decoding: CPU asynchronously", which decodes
  in the background and shows the texture only when it is done (wrong contents meanwhile); Dolphin's hybrid
  ubershaders draw with a slower but correct path while the fast one is built. VitaSharp does the same as the latter
  for textures: the slower correct path is the uncompressed image, never a wrong picture.
- **ASTC encodes off the GPU worker** (`AstcTranscoder.Mode`, `VITASHARP_ASTC_ASYNC=0|wait|placeholder`): the first
  session of Uncharted spent 37 s encoding BC/PVRTC levels on the GPU worker (frames with 1-2 s of `texUpload`), plus
  the encode's .NET thread-pool threads, which were never placed and ran on every core. With `wait` (opt-in, NOT the
  default on Android: see below) a level that is in neither ASTC cache goes to the **texture transcoder threads** (`VITASHARP_ASTC_WORKERS`,
  default 2 on 8 cores; registered as background threads: slow cores only, nice 5) in jobs of 4 block rows, and the
  GPU worker waits for the whole level, so every draw samples the exact texture, as on the console; while it waits it
  runs queued row jobs itself (`VITASHARP_ASTC_HELP=0`: it only waits), so it is never idle. `=0` (the default on every
  platform until the provisional mode above) encodes on
  the GPU worker as before; `=placeholder` (opt-in, not the console's behaviour) does not wait:
  the texture shows a coarse placeholder (each 4x4 block's mean colour as an ASTC void-extent block, `BcBlockMeans`)
  and is uploaded again once its levels are done. **Why `wait` is not the Android default:** the cold series on the Redmi
  Note 14 (Uncharted, 26/11/2026) showed it does not help and makes the stalls worse: the transcoders sit on the slow A55
  cores, slower than the GPU worker on an A76. Frames > 100 ms per run: 3-5 with `=0`, 5-8 with `wait`; Killzone fps
  27.7-28.0 with `=0` against 26.1-27.7 with `wait`. `VITASHARP_ASTC_BC1_DIRECT` and `VITASHARP_BG_NICE` stay on.
- **Memory reads of the scene's own surfaces keep the scene's copy** (`VITASHARP_MAPPED_SCENE_START`, default on for
  tile-based GPUs, chosen from the device's vendor and driver; `=0` turns it off, `=1` forces it on a desktop GPU): a
  shader that reads the colour or depth/stencil surface of the scene being rendered as memory sees what the Vita's
  memory holds, the surface as it was before the scene, so the copy taken in the scene stays valid for the rest of it.
  Refreshing it after each rendering ended the rendering for every such draw (Killzone Mercenary: nine 240x136 passes
  per frame at one spot, each copying the depth). Mali-G57 bench (4 rounds x 3): Killzone gameplay fixture 33.3 ->
  30.1 ms of GPU per frame, the stairs fixture 27.1 -> 26.4 ms, same picture.
- **ASTC disk cache read ahead** (`VITASHARP_ASTC_PRELOAD_MB`, default 160, `0` off): at the title start a background
  thread reads the most recently used entries of the title's ASTC cache into memory, so the first use of a texture
  the title transcoded before costs no file read on the GPU thread (shared storage goes through FUSE: Killzone's first
  weapon change and first aim spent 0.2-0.5 s of a frame in texture uploads reading the cache). Entries stay for the session in native memory, outside the GC heap (a level the in-memory transcode cache dropped is asked for again; a hit is copied straight into the upload buffer, with no array), and are freed when the title's cache is replaced; the `PERF mobile` line counts the hits served from the read-ahead, and a `[texcache] read ahead`
  line says how many entries of how many were read and when the read-ahead ended.
- **Hitches in the log** (`[hitch]` lines, `VITASHARP_HITCH_MS`, default 100 ms, `0` off): a present that comes more
  than that after the previous one (emulation time, pauses left out) logs the host time of the interval by cause,
  largest first: texture uploads (`texUpload`), shader translation/compilation and pipeline creation on the GPU thread,
  the GC (with the collection count), ARM code compilation (`jit`), guest file reads, the guest waiting for the GPU,
  the GPU worker's idle time. A stutter the player sees (a weapon change, the first aim) then names its cause in
  `last.log` without a capture; at most 200 lines per session.
- **BC1 mapped straight to ASTC** (`AstcEncoder.EncodeFromBc1`, `VITASHARP_ASTC_BC1_DIRECT=0` to compare): a
  four-colour BC1 block (its two RGB565 endpoints and the thirds between them) is exactly an ASTC RGB-direct block with
  8-bit endpoints and 4 weight levels, so it is written without the encoder's search; only BC1's three-colour blocks
  (half-way colour and transparent black) are searched.
- **ASTC disk cache index**: the title's folder (`shadercache/titles/<TITLEID>/astc`) is listed once per title on a
  thread-pool thread; afterwards a level that is not on disk costs no file system call (on Android's shared storage
  each one goes through FUSE). The `PERF mobile` line says the mode, what the transcoder threads encoded and how long
  the GPU worker waited for them.
- **ASTC disk cache writer**: a newly transcoded level is queued and written by the cache's own background thread
  ("ASTC cache writer", below normal priority), never by the GPU worker: each new file on shared storage costs tens of
  ms through FUSE, and God of War Collection's level loads (~200 new levels) stood still 7-13 s in `texUpload` while
  the GPU worker wrote them. A queued level is in the index and served from memory until its file is written. The
  `[hitch]` line splits `texUpload` into ASTC encodes, the disk cache's file reads on the GPU thread, the levels read
  from the cache and its read-ahead, the levels queued for the writer (with the writer's own file time) and the rest
  (decode, staging copy).
- **Timer slack**: guest threads and the GPU worker set a 1 µs timer slack (`PR_SET_TIMERSLACK`; Linux's default is
  50 µs), so their short sleeps end on time: nothing spins on a phone (`HostTuning.AvoidBusyWaits`, below).
- **ADPF** (API 31+, `PerformanceHintManager` through the Java API): one hint session for the hot threads (main guest
  thread, GPU worker, any extra hot guest thread; `setThreads` on API 34+, a new session below). Each frame the
  foreground guest process presents (`Display.Presented`) reports the CPU time of the busiest hot thread since the
  previous frame (`FrameWorkMeter`: time blocked on vblank, pacing sleeps or the GPU is not work; never more than the
  frame's wall time). The target is the game's frame time, 16.68 ms at 60 fps or 33.37 ms at 30 (`FrameRateEstimator`:
  the smallest frame interval, in whole vblanks, of the last 60 frames that were either one vblank long or contained
  a display wait longer than one vblank period, `VBlank.LongWaits`, which only `sceDisplayWaitVblankStartMulti` /
  `sceDisplayWaitSetFrameBufMulti` with 2+ vblanks produce; a 60 fps game that takes 20 ms and then waits for the next
  vblank also presents every 2 vblanks, but never waits that long, so it keeps the 16.7 ms target). Below API 31 or
  without a session (`createHintSession` returns null on some devices) nothing is reported.
- **Sustained performance mode** (`Window.setSustainedPerformanceMode`) is **off** by default: it holds the clocks at a
  level the phone can keep for hours, which is below its peak, while ADPF already asks for what each frame needs.
  `VITASHARP_ANDROID_SUSTAINED=1` turns it on where `PowerManager.isSustainedPerformanceModeSupported` (for long
  sessions on a phone that throttles hard; the log says whether it is supported).
- **Spare fast cores for guest threads** (A/B, off by default): `VITASHARP_ANDROID_HELPERS=spare` lets the guest threads
  that are not hot (a game's job, audio and file threads) run on every core while the hot threads leave at least half a
  fast core idle (the shader workers' rule), and sends them back to the slow cores once the hot threads fill the fast
  ones. For games whose main thread waits for its job threads.
- **The picture at the size of the Vita's screen** (on by default, `VITASHARP_ANDROID_SURFACE_SIZE=view` or `=0` in
  `config/env.txt` turns it off): the game surface's buffers are 544 lines high, in the view's proportions, and the
  display hardware scales them up.
- **The picture turned by the renderer** (on by default, `VITASHARP_PRESENT_PREROTATE=0` turns it off): on a turned
  display (a landscape game on a portrait phone) the renderer draws the frame in the panel's own orientation, so the
  system's compositor does not turn every frame. With the surface above, a match of FIFA 13 on a Mali phone went from
  49.0 to 52.9 frames per second (6 alternated matches, 26/12/2026). `PERF measure keys` has both states.
- **Presents on a queue of their own** (on by default, `VITASHARP_PRESENT_THREAD=0` in `config/env.txt` turns it off):
  `vkQueuePresentKHR` may block until the GPU finished the image before; on a thread and a device queue of their own the
  presents hold no submit of the next frame. A device with no queue to spare presents from the GPU worker, as with `0`.
- **A shorter time from the finger to the picture** (off by default, `VITASHARP_LOW_LATENCY`): `=1` (`input,images`), or a list of
  `input` (movements of a finger or stick delivered as they happen instead of once per refresh; before Android 11 only
  touch; presses are never held), `images` (the window shows the newest image, `MAILBOX`, where the surface offers it,
  so a finished one never waits behind another) and `display` (asks for the fastest refresh rate the game's rate
  divides: 120 Hz for a 60 fps game; uses more battery, so `1` leaves it out). Every 30 s the log, and the F8 capture's `session.txt`, has
  an `input latency` line (median/p95 in ms): event to the app, age of the newest event when the game reads it, read to
  present, present to the screen, and how much later than possible an image was shown (it waited behind another). The
  last three need `VK_GOOGLE_display_timing`. It ends with how each process reads the controller: function, samples asked
  for (`n`) and calls since the last line and in all. With `images` an image can be replaced before it is shown: count the frames
  with `dumpsys SurfaceFlinger --latency`, not only with the fps counter.
- **The turn of a thread that waits for a core** (off by default, `VITASHARP_SCHED_STARVED_PICK=1`): a guest
  thread of several cores that the Vita would be running, in line for one for 2 ms, takes the one of a thread the Vita would
  not be running (a game's file thread behind its render and job threads: voices that ran out of data).
- **The least turn of a low-priority thread** (on by default, `VITASHARP_SCHED_MIN_HOLD=0` turns it off): a guest thread of
  priority 0x80 or lower that may run on several cores keeps the core it got for 0.5 ms of guest time, 2 ms of real time
  at most. The Vita takes the core at once; this makes up for an emulated processor slower than it. The log's `PERF core
  line` counts the switches put off and the cores lost with less than that run.
- **GXM scene recorder on the fast cores** (off by default, `VITASHARP_ANDROID_GXM_THREAD`): `=big` moves the guest
  thread that began the last GXM scene (often a game's render job thread, not its main thread) to the fast cluster as
  soon as it changes. The previous one leaves the fast cores after 100 ms without a scene, to the cores its load gives
  it, so threads that take the scenes in turns cost no system call per scene; the log says `GXM scenes recorded on thread N: moved to ...`, and
  `PERF scene recorder` how many times a second it changes and between which threads, how many system calls that took
  and how long each, and how many placement steps came with the recorder before.
- **Detailed log for a whole run (developers)**: `VITASHARP_DEBUG_MODE=1` in `config/env.txt` keeps the detailed log
  on from the start (as `--debug-mode` / the variable on desktop). There is no setting for it: for the player the
  detailed log is part of the pause menu's **Gravar tudo**, on while it records or keeps its pre-recording.
- **Where the guest threads wait** (any platform): `VITASHARP_PERF_HLE_TIME=1` times every HLE call (wall clock, two
  timestamps per call) and adds `PERF hle time` lines to each periodic summary: per busy guest thread, its time in HLE
  calls per frame since the previous summary and the functions it went to (notification, display queue, lwcond,
  semaphore, event flag waits, delays).
- **HLE dispatch diagnostics** (any platform): every HLE call keeps its counts, but the host clock and the runtime's
  counters behind the time split, the HLE gaps' JIT/GC share and the allocation ledger are read on about one call in
  64 (those figures are scaled estimates; the `PERF hle time window` line says `diag sample 1/64`).
  `VITASHARP_HLE_SPLIT=full` reads them on every call, as before (~1.4 µs per call on the phone); a number sets
  another period.
- **Off switch**: `VITASHARP_ANDROID_AFFINITY=off` in `config/env.txt` disables both the placement and ADPF (timer slack,
  no spinning and the display rate stay), to compare.
- **Log** (also in logcat during gameplay), once the main thread is known, e.g.
  `CPU clusters: 0-5 @2.0GHz, 6-7 @2.2GHz; pinned guest main 'main' to 6-7 + gpu to 6-7; other guest threads and JIT
  workers to 0-5; shader workers to 0-5 (all cores while the fast ones are idle); ADPF session on (target 16.68 ms)`;
  in the file: `ADPF: hint session for threads ...` (with the device's preferred update rate), `ADPF/placement: hot
  threads ...` at each change of the hot set, `Game frame rate: 30 fps`.

## Performance notices

What slows the phone down is told to the player, briefly and seldom; the app never changes an option of the phone.
The decisions are in `VitaSharp.Mobile.Core/Performance` (`PowerSavingNotice`, `HeatNotice`), tests
`PerformanceNoticesTests`, `PerformanceNoticeLimitsTests`, `PerformanceNoticeCaptureTests`,
`AndroidPerformanceNoticeWiringTests`. No permission is needed.

- **Before a game**, while the battery saver is on (`PowerManager.isPowerSaveMode`, also while charging and when the phone
  turned it on by itself): open the battery settings, play anyway, or play and do not show again. Once answered it stays
  quiet until the saver was seen off (the answer is in `app.json`: Android may end the screens' process during a game).
  The battery **game mode** (API 31+) asks too, with its own text; no system screen leads to it, so the app says where it
  is. The settings open with `ACTION_BATTERY_SAVER_SETTINGS`, which a phone may not have;
  then `ACTION_POWER_USAGE_SUMMARY`, then the settings' first page, then a text that says where the option is. A start
  from a shortcut, from adb or at the app's opening asks nothing.
- **During a game**, at most once in 24 h, when heat slows it down: for 20 s in a row the system holds the fast cores back (the allowed clock
  below 90% of the session's highest, or below 90% of their maximum with a thermal status of at least moderate, or a
  severe status) and the game shows less than 95% of its own rate and of the best rate it kept in this session with the
  cores free. Pauses, loading, short dips and the battery saver do not count. The message takes no focus and no touch and
  pauses nothing.
- **Switches**: **Ajustes > Desempenho** has both; the battery saver's list also has "Do not show again".
- **Cost**: one sample every 2 s on the placement timer, nothing per frame and nothing on a game thread.
- **Log and F8**: `PERF limits:` (every 30 s in the log, and in `context.txt`) has each signal, how long each
  limit was in force in this game and the notices shown;
  `PERF clocks` (with every report and in `context.txt`) has the highest and average clock each group of cores reached,
  its ceiling with the time of the last change, and the thermal headroom;
  `PERF thermal:` (every 30 s) has the thermal status, the headroom, and the battery's temperature and power source
  (`battery 37.4 C charging usb`, or `not charging`; `battery unknown` when the phone does not tell). Some systems do not let an app read the allowed
  clock: `PERF limits` then says what the busy fast cores reach ("reach", or "allowed unknown" before it is known). That
  value does not show the message, because a light scene can look like a limit;
  `Battery saver notice shown: ...` is in `app.log`.
- Not used: the performance game mode (measured on the test phone: no gain), a maker's own settings keys (below), and the
  background data and battery restrictions, which do not apply to the app in front.
- A maker's key in `Settings.Secure`/`System`: Android 12+ throws a `SecurityException` for a key that the `Settings`
  classes define without `@Readable` (or with a lower `maxTargetSdk`); a key they do not define counts as readable and gives
  its value, or null when absent (`SettingsProvider.checkReadableAnnotation`). A maker can add its keys to those classes, and
  adb reads as the shell, which skips the check, so a value seen with adb does not prove that the app can read it.

## Frame pacing

- **Swapchain**: FIFO with VSync on (the default, Ajustes/Detalhes), 3 images on Android (`max(minImageCount, 3)`; the
  desktop keeps `minImageCount + 1`, at least 3). The `Swapchain ... (N images)` log line shows what the driver gave.
- **Display refresh rate** (API 30+): the game's frame rate (`FrameRateEstimator`: 60, or 30 for a 30 fps game) goes to
  `Surface.setFrameRate` (compatibility DEFAULT), so a 90/120 Hz panel runs at a rate the frames divide evenly instead
  of juddering; the first rate of a surface may change the display mode even when not seamless (API 31+
  `CHANGE_FRAME_RATE_ALWAYS`), later changes only when seamless. Log: `Surface frame rate: 60 Hz (display at N Hz now)`.
- **No busy waits** (`HostTuning.AvoidBusyWaits`, set by the game process): `PreciseSleep.Until` sleeps the whole wait
  instead of spinning its last 0.5 ms (vblank waits, timed guest waits, the 30 µs syscall wake-up latency of blocking
  waits), and the vblank callback notifier sleeps to the next vblank instead of waking every millisecond. The CPU pacing
  (`CpuCore.Throttle`) already never spun and never sleeps while the guest is behind: it sleeps only when a thread is
  more than 1 ms ahead of real time, and restarts its ledger when it falls more than 10 ms behind.
- **Not used**: Swappy (AGDK frame pacing) is a native library to build and bundle, and asking for present times
  with `VK_GOOGLE_display_timing` (only read, for the `input latency` line); FIFO with 3 images plus the matching display rate covers the judder
  case. Both are options if the phone measurements show uneven frame times.

**Measuring on/off** (Knightin'+, Devious Dungeon, F1 2011; same scene, phone cool, charger state the same): run each
game twice, once with an empty `config/env.txt` and once with `VITASHARP_ANDROID_AFFINITY=off`, ~3 minutes each, and
compare the average FPS Detalhes records for the session (`Session of ... ends after ..., N frames`), the FPS chip, and
`adb logcat -s VitaSharp` for the `CPU clusters:` line (absent when off). Where the threads run:
`adb shell ps -T -o TID,PSR,PCY,CMD -p $(adb shell pidof io.github.vitasharp:game)` (PSR = the core; the main guest
thread and `GPU worker` should show 6 or 7 on the G99) and `adb shell cat /proc/<pid>/task/<tid>/status | grep
Cpus_allowed_list`. Clocks during the run: `adb shell cat /sys/devices/system/cpu/cpufreq/policy6/scaling_cur_freq`
(the policy number is the first core of the fast cluster); ADPF effects in `adb shell dumpsys power | grep -i hint`
and Perfetto (`power.hint` / cpufreq tracks).

### Runtime and AOT choice (`VitaSharpAndroidRuntime`)

The work plan's "Custo do Mono" item: everything managed (HLE modules, renderer, GXM/shader translation, audio, the
JIT compilers themselves) ran on Mono's JIT, whose code is much weaker than CoreCLR's RyuJIT, and the .NET for
Android Release default only AOT-compiles the methods of the MAUI startup profiles plus the app assembly
(`profile-only`): `VitaSharp.Core.dll` (4.3 MB of IL) got a 384 KB AOT image, the renderer 19 KB. The csproj now
selects the runtime with one property; **Release defaults to `nativeaot`** (since 09/11/2026; `mono-aot-llvm` from 31/10),
Debug to `mono-jit`:

```
dotnet build src/VitaSharp.Android -c Release -m:2                                   # nativeaot (needs the NDK)
dotnet build src/VitaSharp.Android -c Release -m:2 -p:VitaSharpAndroidRuntime=coreclr    # CoreCLR, 6-8 minutes
dotnet build src/VitaSharp.Android -c Release -m:2 -p:VitaSharpAndroidRuntime=mono-aot-llvm  # the old Release
dotnet build src/VitaSharp.Android -c Release -m:2 -p:VitaSharpAndroidRuntime=mono-aot   # 5-minute build
dotnet build src/VitaSharp.Android -c Release -m:2 -p:VitaSharpAndroidRuntime=mono-jit   # the old Release
#   mono-jit | mono-aot | mono-aot-llvm | coreclr | nativeaot; anything else stops the build
```

| Value | What it sets | Runtime |
|---|---|---|
| `mono-jit` | nothing (SDK defaults: profiled AOT in Release, no AOT in Debug) | Mono JIT for everything outside the startup profiles |
| `mono-aot` | `RunAOTCompilation=true`, `AndroidEnableProfiledAot=false`, `AndroidAotMode=Normal` | every method AOT-compiled by Mono's own backend, the JIT kept |
| `mono-aot-llvm` | the same plus `EnableLLVM=true` | AOT through LLVM (`opt`/`llc` of the AOT cross pack), the JIT kept |
| `coreclr` | `UseMonoRuntime=false` | CoreCLR, RyuJIT with tiered PGO over a composite ReadyToRun image; warning XA1040 (experimental) |
| `nativeaot` | `UseMonoRuntime=false`, `PublishAot=true`, the NDK (`AndroidNdkDirectory`, `ANDROID_NDK_ROOT` or the newest `<sdk>/ndk/<version>`) | Native AOT: the whole app ILC-compiled into one `.so`, CoreCLR's GC, no JIT (no IL backend) |

**Phone, 09/11/2026** (Redmi Note 14, Killzone: Mercenary on the staircase, tree ebfe72c, interleaved runs): Native AOT
21-23 fps (p90 50 ms, GPU worker 25-27 ms, game thread 17-18 ms), CoreCLR 22-23 fps (p90 67 ms), `mono-aot` 13.5-14
fps. On the CoreCLR build the runtime itself was 6.9% of the game thread (Mono's runtime and transition stubs about
20%); its managed `SpanHelpers.Memmove` was 18.6% of the GPU worker until `FastCopy` sent bulk copies to libc on
ARM64 (`VITASHARP_NATIVE_MEMMOVE=off` turns that off). Native AOT also starts with no JIT warm-up. `nativeaot` needs
three fixes for the 36.1 workload, in the csproj: the runtime's libunwind against the NDK's
(`-Wl,--allow-multiple-definition`), the Android runtime pack's System.IO.Hashing 9.0 next to the core's 10.0
(XAAMP7004 duplicate key), and the resource-designer and satellite assemblies ILC was not given (MainActivity threw
FileNotFoundException at launch; the texts came out in English). Build with `-nr:false`: a reused MSBuild node kept
`linked/Java.Interop.dll` mapped and broke the next ILLink (IL1011). `-p:VitaSharpAndroidEnv=<file>` bakes
`KEY=VALUE` lines into the runtime environment (the `DOTNET_*` knobs are read before `config/env.txt`; used for
`DOTNET_PerfMapEnabled=1`).

Mono's AOT task starts one compiler per logical CPU (plus `opt`/`llc` each with LLVM), which pinned the PC's 8 cores
above 90%; the csproj sets `_DisableParallelAot=true` (one assembly at a time per ABI, two ABIs in parallel with
`-m:2`) unless `-p:VitaSharpParallelAot=true`. The variant is in the app assembly's metadata and the startup log
says which one ran: `Runtime: .NET 10.0.x (Mono), Arm64, android-arm64, build mono-aot`.

Measured on 30/10/2026 (both ABIs, `-m:2`, only the app's `obj/Release` cleaned; the referenced projects already
built; measured with libshaderc and libadrenotools in the app, before libshaderc left):

| Variant | Builds | App build | Signed APK | arm64 AOT images | `VitaSharp.Core` image | `Renderer.Vulkan` image |
|---|---|---|---|---|---|---|
| `mono-jit` | yes | 2 min 24 s | 44,156,522 | 13.6 MB, profile-only | 384,080 | 18,736 |
| `mono-aot` (default until 31/10) | yes | 4 min 46 s (3 min 41 s parallel) | 66,860,650 | 55.4 MB, all methods | 12,356,512 | 1,436,320 |
| `mono-aot-llvm` (default) | yes | 19 min 4 s | 68,417,130 | 51.1 MB, all methods | 9,407,576 | 1,139,272 |
| `coreclr` | yes (XA1040) | 2 min 55 s | 77,141,717 | partial R2R inside the DLLs | (R2R: 4.36 MB vs 4.30 MB IL) | |
| Native AOT (`-p:PublishAot=true`, publish) | **no** | 6 min 27 s to the link error | | | | |

- **`mono-aot`**: `VitaSharp.Core` compiles 21,303 of 24,155 methods; the other 2,852 are the `[UnsafeAccessor]`
  externs the HLE binder generates ("Method has zero rva"), tiny stubs the JIT builds on first call. The renderer:
  1,208/1,208. Size: +22.7 MB APK (the AOT images of the framework, MAUI and Iced are most of it; the hot managed code
  of the emulator also lives in CoreLib: collections, spans, `Math`, so the whole set is compiled, not only
  VitaSharp's assemblies).
- **`mono-aot-llvm`**: builds (NDK r30 present; the toolchain is the AOT cross pack's LLVM), 4x the build time,
  +1.5 MB over `mono-aot`, smaller code for VitaSharp.Core (9.4 vs 12.4 MB). LLVM usually generates much better
  loops and register use than Mono's own backend, but it is the riskier code generator: a candidate for the phone
  A/B, not the default.
- **`coreclr`**: builds and packs `libcoreclr.so` + `libclrjit.so` (the MAUI app included); RyuJIT is the best
  managed code generator of the four once the hot methods reach tier 1, but .NET 10 marks the runtime experimental
  (XA1040, "not intended for production"), the R2R of the release build is partial (VitaSharp.Core gains 54 KB of
  precompiled code, so startup and the first minutes are JIT time) and the APK is the largest (debugger libraries
  `libmscordaccore.so`/`libmscordbi.so` included). It is .NET 11's default, so it is the path forward: second
  candidate for the phone A/B.
- **Native AOT** (30/10/2026; superseded on 09/11/2026, see the phone results above): ILC compiled the whole app but
  the link failed with NDK r30 (`duplicate symbol: __unw_init_local`). `TrimMode=partial` turned out to be enough, and
  the IL backend is not needed on a phone (the native backend is the default there).
- **What each keeps of the CPU backends**: the native ARM64 JIT maps its arena with mmap/memfd and calls into it
  through `delegate* unmanaged`, with `[UnmanagedCallersOnly]` callouts: no Reflection.Emit, so it works under all of
  them (Mono's AOT compiles the native-to-managed wrappers of the callouts; under `Normal` the JIT can still build
  any missing one). Mono `Normal` AOT keeps `mono_aot_only` off, so dynamic code is supported and compiled: the startup
  line should stay `Dynamic code: supported True, compiled True` and `CPU backend selected: native (chain: native > il
  > interp)`, as with `mono-jit`; CoreCLR reports the same. The desktop build is untouched (only the Android csproj
  and `RuntimeReport`'s first line changed).

**Speed on the phone (31/10/2026, [Phone run 2](#phone-run-2-performance-31102026)): `mono-aot-llvm` is the Release
default now.** Same code (branch perf/android-phone), same scenes, VSync on, `mono-aot` against `mono-aot-llvm`:

| Game, scene | `mono-aot` | `mono-aot-llvm` |
|---|---|---|
| F1 2011, race start (GPU worker and NGS bound) | 10-12 fps; NGS thread 8.7 ms/frame | 15.4-15.8 fps (+35%); NGS 3.8 ms/frame |
| Devious Dungeon, town (JIT bound) | 49-50 fps; 13.8 fps in the first 30 s | 52 fps; 20.8 fps in the first 30 s |

LLVM's code is much better for the managed hot loops (renderer, HLE, NGS, copies) that Mono's own AOT backend compiles
poorly; the guest code is the native JIT's in both. The cost is the build: about 17 minutes for one ABI instead of 5
(single-threaded `opt`/`llc`, so it stays well under the CPU cap). One native crash happened in an LLVM run of F1 2011
(GPU worker, null pointer in `libGLES_mali.so` under `vkEndCommandBuffer`); the same crash (same driver pc) also
happened with `mono-aot` and in the earlier phone runs, so it is a driver issue, not the runtime (open, see below).
`coreclr` was not measured. `-p:VitaSharpAndroidRuntime=mono-aot` gives the faster-building variant.

#### Phone measurement plan (Redmi Note 14, one agent, serially)

1. Build the four APKs for the phone only, each into its own folder (the debug keystore is the same, so `adb install
   -r` keeps the data folder, firmware and games):
   `dotnet build src/VitaSharp.Android -c Release -r android-arm64 -m:2 -p:VitaSharpAndroidRuntime=<v> -o <dir>\<v>`
   for `mono-jit`, `mono-aot`, `mono-aot-llvm`, `coreclr`, deleting `src/VitaSharp.Android/obj/Release` before each
   (the SDK's property cache does not track `EnableLLVM`; the variant attribute changes the app assembly, which
   re-runs the AOT step, but a clean intermediate folder rules out stale images).
2. Settings for every run: CPU automatic, default clock, GPU profile native, **VSync off** (Ajustes), no
   `config/env.txt`, no **Gravar tudo** recording or pre-recording (the detailed log is on during them); phone on the charger, screen brightness fixed, `adb shell dumpsys thermalservice`
   at status 0 before each run (wait otherwise), the app killed between runs (`adb shell am force-stop
   io.github.vitasharp`).
3. Games and scenes, in this order: **Knightin'+** (title screen, then the first level, 3 minutes), **Devious
   Dungeon** (title, 3 minutes), **F1 2011** (intro movie skipped, menus, 3 minutes; the heaviest HLE/GXM load).
   Two runs per variant and game, alternating the variants (A B C D A B C D) so heat does not favour one.
4. Capture: `adb logcat -c`, then `adb logcat -v monotonic -s VitaSharp VitaSharp-Guest > <v>_<game>_<n>.txt` during
   the run; after it `adb pull <data>/logs/last.log` (`<data>`: [Storage](#storage)). While it runs, every 30 s:
   `adb shell cat /proc/$(adb shell pidof io.github.vitasharp:game)/stat` (fields 14-15, utime and stime in ticks).
5. Lines to read:
   - `Runtime: ... build <v>` (proves which APK ran), `Dynamic code: supported True, compiled True`,
     `CPU backend native (NativeArm64Compiler): available` and `CPU backend selected: native (chain: native > il >
     interp)`: must be identical for all four (else the run is invalid);
   - `Game <TITLEID> ...` and `Renderer: ...` (their monotonic timestamps: start-up time of the game process);
   - `Session of <TITLEID> ends after hh:mm:ss, N frames`: **average fps = N / seconds** (also Desempenho's "FPS
     médio");
   - the process CPU time from `/proc/<pid>/stat` divided by N: **CPU ms per frame** (the main A/B number: with VSync
     off it shows the managed-code gain even where a game already reaches its frame rate).
6. Compare with `mono-jit` as the baseline: fps and CPU ms/frame per game (mean of the two runs), plus game start-up
   time and the installed size (`adb shell pm path` + `du`). Keep `mono-aot` as the default unless `mono-aot-llvm` or
   `coreclr` is at least 10% better in CPU ms/frame on two of the three games with no crash or new log errors; then
   switch the default in the csproj and record the numbers here.

## Process model and the game screen

- The screens run in the app's main process; **each game runs in its own process** (`GameActivity`,
  `android:process=":game"`), started fresh and ended when the game is left, like the desktop launcher's `run`: no
  emulator state carries over between games, and a GPU driver change applies to the next game. The two processes
  share only files (settings, statistics, logs); the UI reloads them when it comes back to the front.
- **Surface**: a `SurfaceView`; `surfaceCreated` wraps its `Surface` in an `ANativeWindow` and the renderer creates
  a `VkSurfaceKHR` through `VK_KHR_android_surface` (with the renderer's own `Vk`, so a libadrenotools driver
  creates it too). The first surface boots the game on a `boot` thread (renderer, `LoadTitle`, `Start`);
  `surfaceDestroyed` calls `VulkanRenderer.DetachSurface` (waits for the GPU, destroys swapchain and surface; frames
  are still rendered but not presented) and the next `surfaceCreated` calls `AttachSurface`. The swapchain asks for
  the IDENTITY transform when the display reports a rotation (the compositor rotates).
- **Lifecycle**: `onPause` suspends the guest process (`Emulator.Suspend`) and pauses the AAudio streams; `onResume`
  resumes both. The guest clock keeps running meanwhile (as the Vita's RTC across a suspend). Leaving the game
  (pause menu > Sair) records the play time and average FPS in the game's statistics.
- **Loading screen** (`GameActivity.LoadingScreen.cs`, the same `Core.Boot.LoadingScreen` model as the desktop
  launcher's loading window): from the tap on, over the game, the game's start-up picture (`sce_sys/pic0.png`), its
  icon and name and the current boot step (`BootProgress.Reported`: firmware, audio, GPU, the game, the shader cache,
  the ARM code) with a bar. During the two boot waits, "Carregar o cache de shaders antes de jogar"
  (`ShaderCacheLoad.Reported`) and "Precompilar código ARM" (the code cache of earlier sessions, or the code reached
  from the entry points in a first one; `CodePrecompileLog.Reported`), the bar counts and "Cancelar" starts the game at
  once while the rest goes on in the background. After the boot steps it stays until the game's first frame is on
  screen (`Mobile.Core.Boot.GameStartScreen`; before, it went at the ready step and left a black screen for as long as
  the game loaded, 14 s in Dead Space): "Iniciando o jogo (N s)" with a running bar and what the emulator sees the game
  do, from the counters and thresholds of the `[input-wait]` detector (`InputWaitMonitor`, retained only until the
  first frame): reading files, translating ARM code, compiling shaders, or "Processando" (none of these: the game
  computes, or hangs; a "Gravar tudo" capture tells), with the MB read, code blocks and shaders since the boot steps
  ended. A start that fails keeps the screen with the reason and the log's place (`logs/last.log`) under the error
  dialog. Its colours, fonts, corners and button are the app's (`Mobile.Core.Ui.AppColors`, which the MAUI palette in
  `Ui/Theme.cs` also reads, and the pause menu's panel, text and secondary button).
- **MSAA** (the game's settings and the pause menu, the desktop's F3 modes): native, 2x supersampling (`ss`) or off;
  a change in the pause menu replaces the renderer between two scenes and is saved for the game.
- **Input** (`AndroidInput`, the core's `IInputBackend`): the on-screen pad (`OnScreenPad`, drawn by
  `OnScreenControlsView`) combined with every physical controller (`AndroidGamepads`): `InputDevice` hot-plug,
  `KeyEvent` buttons and `MotionEvent` axes become a standard-layout `PadSnapshot` mapped through the same controller
  profiles as the desktop (`<data>/config/input.json`; positional A = Cross, triggers also L/R, Mode/Home = PS, the
  right stick on AXIS_Z/RZ or RX/RY by what the device reports). TRÁS toggles rear touch (touches on the image go to
  the rear pad). The on-screen controls hide while a controller is connected (setting). In a game on its own the
  PS button (on-screen or the controller's) opens the pause menu; in Sistema do Vita it goes to the shell.
- **On-screen layout** (`OnScreenPad.DefaultLayout`): the overlay of `docs/android/mockups/jogo.html` on every
  screen, with the two sticks about 15% smaller than the mockup's (`OnScreenPad.StickDp` = 106 dp of the 844x390
  reference screen instead of 124, same centres), drawn and hit together. A finger that starts on the image outside a
  control's drawn shape (round controls: their circle plus a tenth of the radius) is the game's front touch, and a
  finger that starts on the image stays a touch when it slides over a control. On a 2400x1080, 2340x1080 or
  1920x1080 phone the centre of the icon tab at the image's lower-right corner (Uncharted's "Tutorial: Journal",
  (0.96, 0.78) and (0.98, 0.80) of the image) reaches the game; the tab's left edge is still under the right stick.
  A finger that starts on a stick keeps it wherever it moves until it lifts. The F8 capture's `context.txt` has an
  `input: on-screen fingers:` line: how many fingers went to the front touch, the rear touch, outside the image and
  each control (`OnScreenPad.RoutingLine`). Tests: `OnScreenLayoutTests`, `AndroidAppTests`.
- **Touch pad of a DualShock 4 / DualSense** (`ControllerTouchpads`, `GameActivity.Touchpad.cs`, tests
  `ControllerTouchpadsTests`): Android reports it as a mouse, from the controller's device or from a second one with
  the same vendor and product ids. The game screen captures the pointer while one is connected, so the touch pad gives
  its fingers (`SOURCE_TOUCHPAD`) and there is no cursor; they go to the controller profile as on the desktop: front
  touch, rear with L2 held, both with R2 held, apart from the fingers on the screen. The pause menu and the loading
  screen give the pointer back. With a real mouse connected, or when the phone refuses the capture, pressing the touch
  pad touches the point under its cursor. The log says each controller's sources and whether the capture was accepted.
- **Vibration** (Ajustes > Controles, `OnScreenHaptics`): one pulse for every newly pressed control, also with another
  finger on a stick. From Android 10 a pulse is the phone's predefined effect picked by the strength (Fraca = tick,
  Média = click, Forte = heavy click), tuned by the maker for its motor; before Android 10 a 20/30/45 ms one-shot at
  the strength's amplitude when the motor supports it. It plays with the media/game vibration usage, so the system's
  touch-vibration switch does not silence it (a short one-shot at the default amplitude was not felt on a linear motor).
- **Top row** (`GameChromeLayout`, tests `GameChromeLayoutTests`): the fps counter in the top centre, the pause chip
  at the top right and the on-screen controls button at the top left; the two buttons hide and come back together
  (`ChromeAutoHide`).
- **Hide the on-screen controls**: the small button at the top left (it hides and comes back with the pause chip,
  also when the fps counter is off) shows or hides the on-screen controls with one
  tap, and so does the pause menu's **Controles na tela** (the same code, `OnScreenVisibility`). The choice is saved
  for every game (`ShowOnScreenControls` in the app settings, like the controls' opacity and "hide with a
  controller"); hidden, the whole screen is the game's touch. A connected controller still hides them when "Esconder
  com controle conectado" is on; the button shows them over it.
- **Gravar tudo** (pause menu, every build): records a save state, the input, the GPU dump, every presented frame
  with its timing, the audio and the log into `files/captures/TITLE_DATE_tudo/` and a `.zip`, until **Parar
  gravação**; "● REC" shows by the fps counter. **Pré-gravação: ligada** keeps the seconds before the start (a save
  state every 30 s). Same Core code as the desktop's F8: `docs/notes/session-capture.md`; analysis with
  `build/android-capture-analyze.*`.
- **Hardware keyboard** (`AndroidKeyboard`, USB or Bluetooth): `GameActivity.OnKeyDown`/`OnKeyUp` hand the key codes
  of keyboard events that are not a connected controller's to the keyboard profile of `input.json`, the desktop's
  (key codes become the Silk.NET key names the desktop stores, `AndroidKeyNames`), so the default mapping is the
  desktop's: arrows = D-pad, X/Space = Cross, C = Circle, Z = Square, V = Triangle, Q/E = L/R, Enter = Start,
  Backspace/right Shift = Select, Home = PS, WASD/IJKL = sticks. P (the pause hotkey) opens the pause menu and never
  reaches the game; Home in a game on its own opens it too, like PS. The tilt keys (numeric keypad 8/2/4/6 tilt,
  7/9 twist, 5 re-centres; or T/G/F/H, R/Y, B) drive SceMotion through the core's `VirtualMotion` from their first
  use (`AndroidKeyboard` is the session's `IMotionSource`; the profile's motion source Off/Controller turns them off).
  Keys outside the profile (volume, Back, Escape, which Android turns into Back) keep their system meaning; held keys
  are released when a dialog takes the focus (pause menu, text entry) or the activity pauses. Text entry: the IME
  dialog (`AndroidImeDialog`) is an `EditText`, so a hardware keyboard types into it (Enter confirms, Escape/Back
  cancel) and Android leaves the soft keyboard down while one is attached. Letters follow the keyboard layout set in
  Android (the desktop names US physical positions).
- **Sistema do Vita** boots `vs0:vsh/shell/shell.self` from the installed firmware in the same activity with the
  PS-only layout.

## Storage

The data root is chosen in one place (`Mobile.Core/Storage/DataRoot.cs`, used by every screen, the game process and
the developer activities):

| Device | Data root |
|---|---|
| no root, **"All files access"** granted | **`/storage/emulated/0/.vitasharp`** (`/sdcard/.vitasharp`): visible and editable in any file manager or over USB/MTP, and kept when the app is uninstalled |
| no root, permission not granted (yet) | the app-specific folder `/sdcard/Android/data/io.github.vitasharp/files`, with a warning card in **Biblioteca** that opens the permission screen |
| rooted (`su` in PATH or in the usual root folders, `RootDetector`) | the app-specific folder, as before; nothing is asked |
| shared storage not mounted | the app-specific folder, else the internal files folder |

Without root the app asks once, on the first start, for **"All files access"** (`MANAGE_EXTERNAL_STORAGE`, the
system screen `ACTION_MANAGE_APP_ALL_FILES_ACCESS_PERMISSION`; on Android 8-10 the storage permission). Once it is
granted, the old app-specific folder is **moved** to `.vitasharp` with a progress dialog (`DataMigration`): everything
(`fs/` with games and firmware, saves, save states, captures, logs, `config/env.txt`, kernel plugins...) with the same
layout. Each top-level folder is renamed when both folders are on the same mount; otherwise each file is copied to
`name.part`, its size checked, renamed and only then deleted from the old folder. The list of every file
(`.vitasharp/.migration-journal`) is written first, so a move stopped anywhere (app killed, phone off, full disk, I/O
error) continues on the next start and the final check (count and size of every listed file) covers all of them. A
file `.vitasharp` already has is **never replaced**: the same content just drops the old copy, other content keeps the
`.vitasharp` one in place and puts the app folder's one beside it as `name.from-app-folder`. The move waits while a
game process is running, and the app restarts on the new folder when it ends.

**After a reinstall** Android resets "All files access" (`appops` back to `default`), while `.vitasharp` keeps the
games, firmware and saves. The app does not start empty in silence then:

| Situation at start | What the app does |
|---|---|
| no permission, `.vitasharp` holds VitaSharp data (anything beyond the empty layout every start creates — `fs/ux0/app`, the savedata folder, `config/games`, `logs/` — such as a game's or a save's folder, `fs/os0`, `savestates/`, or a move journal; folders are enough, since Android hides another install's files) | a dialog says the data is in `/storage/emulated/0/.vitasharp`, with **Conceder acesso** (the permission screen; the app goes back to that folder when it comes back granted) and **Usar a pasta interna**; it comes back on every return to the screens until one is chosen, and the library card says the same |
| permission granted, the app folder holds only what the app wrote by itself (empty folders, `logs/`) | merged into `.vitasharp` (nothing replaced) and `.vitasharp` used again |
| permission granted, **both** folders hold the user's data | nothing moves: a dialog shows what each holds (games, firmware, saves, save states, files, MB) and offers **Usar .vitasharp** (the app folder stays untouched), **Mesclar** (the move above, which overwrites nothing) or **Usar a pasta interna** (`.vitasharp` untouched; the library card lets the user choose again) |
| a move or merge was interrupted (`.migration-journal` in `.vitasharp`) | it resumes |
| no permission, the folder picked in Ajustes > "Pasta de dados" (outside the app's own folders) still holds VitaSharp data | the same dialog, naming that folder; granted, the app goes back to it |
| no permission, `.vitasharp` holds only the empty layout, or is a file | no question: the first start's permission request, as on a new device |

The choice is kept in the app's private preferences until it is uninstalled (`StorageChoice`, `DataRoot.Resolve`;
tests in `AndroidDataRootTests`).

**Picking the folder.** **Ajustes > Armazenamento > Trocar a pasta de dados** offers **Automática** (the rules above),
**Pasta do app** (`Android/data/io.github.vitasharp/files`) or **Outra pasta...**: the system's folder picker
(`ACTION_OPEN_DOCUMENT_TREE`). The emulator reads its data with plain file calls, so the picked tree is turned into
the path the device storage provider names (`primary:Games/VitaSharp` is `/storage/emulated/0/Games/VitaSharp`, an SD
card's `1234-ABCD:VitaSharp` is `/storage/1234-ABCD/VitaSharp`; `SafTreePath`), the way PPSSPP uses its picked
memstick folder; cloud folders have no path and are refused, and a folder outside the app's own needs "All files
access" first. The data in use is then copied, moved (confirmed) or left (`DataFolderTransfer`, shared with the
desktop: free space checked first, nothing in the new folder overwritten, progress dialog), the choice is saved
(`StorageChoice.CustomFolder` and the path, in the app's private preferences) and the app restarts. A picked folder
that is gone at start (SD card taken out) falls back to the rules above with a warning in Ajustes and the log;
`data-root.txt` keeps answering the folder actually in use. Tests in `DataFolderTests`. The detection only looks for folders on purpose: without the permission Android 11+
still answers whether a folder exists in the shared storage, but hides the files another install wrote. On Android
8-10 without the storage permission nothing of the shared storage is visible, so the dialog cannot appear there.

The layout is the desktop's (`fs/ux0/app` games, `fs/ux0/user/00/savedata` saves, `fs/vs0`... firmware, `logs`,
`np`, `config/app.json`, `config/games/TITLEID.json`, `config/input.json`, `gpu_driver.json`;
`DataLayout`). The shader and code caches (`cache/shadercache`, `cache/codecache`),
GPU driver packages (`gpu_drivers/`, `gpu_driver_files/`) and the running game's marker
(`run/game.json`) are in the **internal** files folder (`Context.FilesDir`) instead: the linker loads no library from
shared storage. Files still come in through SAF too: **Instalar VPK**, the firmware `.PUP` and GPU driver packages are
picked with `ACTION_OPEN_DOCUMENT` and read in place through `ContentResolver.OpenFileDescriptor` (a provider that only
streams, such as a cloud drive, is copied into the cache first). `MANAGE_EXTERNAL_STORAGE` needs a Play policy
exception, so a Play build would keep the app-specific folder.

**Scripts and agents using adb:** ask the app instead of guessing from what exists. Every app process writes the
folder it opened to `/sdcard/Android/data/io.github.vitasharp/data-root.txt` (`DataRootPointer`, beside the app folder,
so it is never part of the data; it goes away with an uninstall). The phone-side command in
`build/android-data-root.txt` prints that folder, except that a `.vitasharp` answer without "All files access"
(`appops get io.github.vitasharp MANAGE_EXTERNAL_STORAGE` not `allow`: the permission was taken away and the app falls
back at its next start) gives the app folder; with no answer yet (the app has not started since the install) it is
`/sdcard/.vitasharp` only when the permission is granted and no move is pending, else the app folder. The
`build/android-*.ps1`/`.sh` scripts all run it (`DATA_ROOT`/`$dataRoot`); in commands below, `<data>` is that folder:

```
adb shell "$(cat build/android-data-root.txt)"                                  # Linux/macOS (bash)
adb shell (Get-Content -Raw tools\dev\android-data-root.txt).Trim()                   # Windows PowerShell
```

## Audio, video and GPU drivers

- **Audio** (`AndroidAudioBackend`): one device stream per guest port, NDK **AAudio** on Android 8.1+ (low-latency
  performance mode, exclusive/MMAP sharing when granted, usage GAME, 16-bit) and the Java **AudioTrack** in
  low-latency mode on 8.0 (Oboe's rule: 8.0's AAudio is buggy) or when AAudio does not open. The stream runs at the
  rate the device reports (`AudioManager` `PROPERTY_OUTPUT_SAMPLE_RATE`), so AAudio adds no resampler of its own;
  the guest's 48 kHz is converted (linear) only when the device differs. `BufferedPcmStream` (Mobile.Core) holds
  the policy of the desktop OpenAL backend: up to `max(4, 2 × period grains + 2)` grains queued (the device buffer is
  sized to that), playback starting after one period plus a grain (primed before `requestStart`), Submit blocking
  while full (the guest's pacing). A dry spell (the device's xrun counter moved) counts once in `IAudioStream.Underruns`,
  so it shows in the `AUDIO summary` line and the debug-mode AUDIO lines; the next grain plays at once, with no
  silence of ours before it (the OpenAL-style re-buffer to the start threshold added a burst plus a grain, >= 43 ms on
  the phone, to every dry spell; `VITASHARP_AUDIO_REBUFFER=1` brings it back for an A/B). The AAudio error callback (headphones,
  Bluetooth, USB) and `AudioDeviceCallback` (an output added or removed) make the stream reopen on its next grain, on
  the guest thread, at the new device's rate; with no device at all the guest is paced by the clock. The device line
  of the AUDIO summary (`AudioDiagnostics.DeviceInfo`) has the backend, the mode AAudio granted (and that low-latency
  exclusive was asked), mmap or legacy, rate, burst, capacity, the queue the stream asks and the one it really holds
  (frames, ms, grains, growths), the frames queued at that moment, latency, underruns and the device's own xruns.
  - **Data callback over our ring** (default; `VITASHARP_AAUDIO_CALLBACK=0` = blocking writes, A/B): AAudio pulls
    the grains from a `PcmRingSink` (Mobile.Core, single producer/single consumer, no lock or allocation in the
    callback) through its data callback, as Oboe, PPSSPP and Dolphin feed their outputs. Blocking writes never get a
    FAST track on AAudio's legacy path (AOSP `AudioStreamTrack`: TRANSFER_SYNC denies FAST) and hold at most AAudio's
    capacity (Redmi Note 14: 4104 frames, two 2052-frame bursts, 85 ms), less than the policy asks; a guest mixer
    130 ms late (Dead Space) ran it dry at every gap. The ring holds what the policy asks; AAudio's own buffer stays at
    its capacity (it covers a late callback, a GC pause). A write on a full ring waits (1 ms sleeps) until the callback
    pulled, so the device still paces the guest. A short pull fades the last frame out over 64 frames instead of a
    step to zero (PPSSPP pads with the last value).
  - **Growth after an underrun** (Oboe's LatencyTuner): each underrun grows that stream's buffer by one device burst,
    up to `VITASHARP_AUDIO_MAX_QUEUE_MS` (default 250, 0 = never), never shrinking; a device at its capacity keeps
    its size. The `Audio: underrun: the stream's buffer grows to N frames` line says when.
- **Video** (`MediaCodecVideoBackend`, the default `VideoDecoders.Backend` in the game process): H.264 through the
  `android.media.MediaCodec` bindings without a surface. Hardware decoders first, then Android's own software decoder
  (`c2.android.avc.decoder` / `OMX.google.h264.decoder`, on every device); a decoder that fails while running hands
  over to the next one from the last IDR picture (`DecoderReplay`, the FFmpeg hwaccel fallback's scheme). Output is
  `COLOR_FormatYUV420Flexible` read with `getOutputImage` (plane row/pixel strides, crop rectangle; vendor layouts
  work), the raw buffer in the two standard layouts otherwise; `KEY_LOW_LATENCY` (API 30) where supported; colour
  range/standard from the output format. The pictures are the planar `DecodedPicture` the existing upload path takes
  (SceAvcdec, SceVideodec).
- **Movies** (`AndroidMediaPlayer`, installed as `MediaPlayers.Backend`): SceAvPlayer on the desktop demuxes and
  decodes AAC with FFmpeg, which the app does not carry. On Android `MediaExtractor` demuxes the MP4, H.264 goes
  through the same `IVideoDecoder` (csd-0/csd-1 in front of key frames) and AAC through a MediaCodec audio decoder, into
  the same NV21/16-bit queues as the desktop player (`MediaPlayerBase` in the core).
- **SceAudiodec MP3/AAC and SceMp4** (the games' own movie players: Persona 4 Golden's AvPlayer on sceMp4 +
  sceVideodec + sceAudiodec raw AAC in 0x200-byte ES slots, F1 2011's on sceMp4; verified on the Redmi Note 14): the
  core's `IMp4Demuxer` / `Mp4Demuxers.Backend` and `IAudioFrameDecoder` / `AudioFrameDecoders` have FFmpeg on the
  desktop and, in the game process, `MediaExtractorDemuxer` and `MediaCodecAacDecoder` (`AacBackend`). MediaCodec
  cannot say how long a raw AAC frame is, so SceMp4 records the length of every AAC unit it hands out
  (`RawAudioFrameLengths`) and the decoder takes exactly that many bytes; each call returns one frame of PCM (the
  decoder's frame size, silence only while it primes). MP3 (`Mp3Backend`, no game known to use it, not run on a
  device) drives the same class with "audio/mpeg", the frame size taken from the first frame's header (1152/576
  samples, FFmpeg's count) because Android's MP3 decoder drops its first 529 samples. `AudioFrameDecoderTests` checks
  FFmpeg's per-frame counts through the interface (1152/576 MP3, 1024 AAC) and the SceMp4 hook.
- **GPU drivers** (`AdrenoToolsDriverLoader`, see the [mobile GPU notes](../notes/mobile-gpu.md#custom-drivers-android)):
  a Turnip or Qualcomm package (zip with `meta.json`, the Skyline/yuzu format) installed from "Driver da GPU" goes to
  internal storage; the game process opens it through libadrenotools with the file-redirect, BCeNabler and turbo
  options. Each game process records the configuration it loaded (`run/game.json`); after a change the screen offers
  to restart the running game (kills the `:game` process and starts the game again).
- **One process per game** (`Mobile.Core/Storage/GameProcessLife.cs`, `GameLaunchWait.cs`): leaving a game marks
  `run/game.json` as leaving and ends the session at once; the process saves its caches and ends. A start made meanwhile
  waits until that process is gone (log and F8: `waited N ms for the previous game process`); it is never killed while it
  saves. A start that still reaches the old process creates no emulator there and is asked for again in a new one.

## Motion sensors and cameras

Compiled into the app, not run on a device yet (item 11 of the list at the end). `GameSensors` (game process) owns both
and follows the activity: listeners and cameras only between `onResume` and `onPause`. With
`VITASHARP_IDLE_SAVINGS` (on by default, `0` turns it off) the motion listeners also follow the game (`MotionSensorSwitch`,
`HostServices.MotionDemand`): registered while one of SceMotion's clients samples
(`sceMotionStartSampling` to `sceMotionStopSampling`, as the console's sensors) and the player has not paused, the
magnetometer only between `sceMotionMagnetometerOn` and `Off`; a loaded save state that samples turns them on. The F8
report's `motion:` line ends with whether they are on and for whom.

- **Motion** (`AndroidMotionSensors`, the core's `IMotionSource` through `AndroidMotion`): `TYPE_ACCELEROMETER` and
  `TYPE_GYROSCOPE` at `SENSOR_DELAY_GAME` on a `sensors` HandlerThread, each gyroscope event paired with the latest
  acceleration into a `MotionSample` with the event's timestamp (`SensorMotionSource`). The phone's axes are those of
  its natural orientation; `AndroidMotionAxes.DeviceToScreen` turns them into the screen's for `Display.getRotation()`
  (the game is `sensorLandscape`, so turning the phone over flips ROTATION_90/270 without a configuration change:
  a `DisplayManager` listener keeps the rotation current), which in landscape are the Vita's (x right, y top, z out
  of the screen); then `MotionAxes.FromDevice` (m/s² to G with the Vita's sign, flat = (0, 0, -1); rad/s unchanged).
  The orientation the game reads comes from the core's `MotionFusion`, as on the desktop, so
  `TYPE_GAME_ROTATION_VECTOR` is not used. "Movimento" (Controles screen, `AppPreferences.Motion`): **Sensores do
  celular** (the default when the phone has both sensors), **Giroscópio do controle** (a controller's sensors through
  `InputDevice.getSensorManager`, Android 12+, mapped like the desktop's SDL pads with `MotionOrientation.Natural`;
  the default when the phone has none) or **Desligado** (the Vita at rest). While the chosen device has not delivered,
  the session's earlier motion source (a hardware keyboard's tilt keys) drives the Vita, like the desktop where a
  controller's gyroscope wins over the keys. **Recentralizar movimento** (pause menu, while a sensor device is in use)
  makes the pose the phone is held in the Vita lying flat, screen up (the at-rest pose of the tilt keys); doing it with
  the phone lying flat clears it. With `VITASHARP_IDLE_SAVINGS=1` the sensors are off in the pause menu: the pose is the
  first one after it closes.
- **Camera** (`AndroidCamera`, the core's `ICameraSource`): Camera2 with an `ImageReader` in `YUV_420_888`; Vita
  camera 0 (front) opens the phone's front camera, 1 (back) the back one (an external camera, then any, when one is
  missing). The capture size is the smallest covering the game's request with the closest aspect ratio, the AE
  frame-rate range the steadiest one reaching the game's rate (`CameraSupport`). Each frame is converted (full-range
  BT.601) and turned upright for the sensor orientation and the current display rotation into RGBA, which the core
  crops/scales to the game's resolution and converts to its format (YUV422/YUV420 planar, packed, ARGB/ABGR:
  `CameraImage`), mirroring only when the game asks (SCE_CAMERA_REVERSE). One capture serves both Vita cameras and
  lingers 2 s after a stop (`SharedCapture`, as the desktop webcam). The `CAMERA` permission (manifest, not required
  hardware) is asked the first time a game starts a camera; denied, the game sees the grey "no camera" frames of a
  desktop without a webcam, for the rest of the process. In the background the camera is closed and reopened on resume;
  a disconnect (another app took it) or error is retried with a growing delay.
- **Camera source** (Ajustes > Cameras, `AppPreferences.CameraFront` / `CameraBack`, `CameraSettings`): what each
  Vita camera shows, as the desktop's "Camera frontal" / "Camera traseira": the phone's camera of that side (the
  default), a still PNG/JPEG picture (picked with the system's file picker and copied to `<data>/camera/front.<ext>`
  or `back.<ext>`, stored relative to the data folder) or none (grey frames). The game process builds the sources with
  the desktop's rule (`FacingCameras.FromSettings`); the phone's camera is only opened, and the permission only asked,
  when a side uses it.

## Logging

`LogcatSink` routes every line of VitaSharp's `Log` to logcat through `__android_log_write` (liblog): tag
**VitaSharp**, priorities Trace = VERBOSE, Debug = DEBUG, Info = INFO, Warn = WARN, Error = ERROR; guest output
(`sceClibPrintf`, TTY writes, `sceKernelPrintf`: the `[guest...]` lines) goes to **VitaSharp-Guest**. Lines are split
at line breaks and at 4,000 bytes (liblog truncates near 4 KB). The console copy is off (stdout would duplicate every
line). The file logs stay: `logs/app.log` (UI process, truncated at each start) and `logs/last.log` (the current or
last game; the previous ones kept as `<time>_<TITLEID>.log`, 10 at most). The detailed log is on while **Gravar tudo**
records (or keeps its pre-recording).

**During gameplay** (from the game's first frame) only warnings and errors go to logcat: every entry is a system call
into logd and a slot in a buffer the whole system shares, and info lines (guest `printf` output, thread creation,
shader and pipeline reports) fire per event. The session's log file keeps every line at the usual level. Boot lines
(runtime, renderer, swapchain, `env.txt`) still reach logcat, and a few one-off reports (the CPU placement line)
always do. `VITASHARP_ANDROID_LOGCAT=info` (or `debug`) in `env.txt` keeps forwarding them during gameplay.

**Session statistics** (`SessionReport` in the core, the same lines the desktop's `Runner` writes when a run stops):
when the game ends, `SessionStatistics` (from `EmulationSession`) writes the whole end-of-run report (JIT and `CPU backend report`, busiest HLE
functions, threads, `PERF cycles`, the renderer's report with `PERF gpu` and `PERF mobile`, `AUDIO summary`,
`PERF cpu`/`PERF thread`/`PERF allocated`). Android kills the game process more often than it lets it stop, so the
performance part (`SessionReport.PeriodicLines`, headed `PERF periodic summary: frame N`) also goes to the log file
every 30 s while the game runs and whenever it pauses (pause menu, home), through `Log.InfoFileOnly`: the file only,
not logcat. `VITASHARP_SESSION_REPORT_SECONDS` (in `config/env.txt`) changes the period, 0 turns it off;
`VITASHARP_THREAD_STATES=1` adds "PERF states" lines (what each guest thread did in the period, sampled every 5 ms) and a
"PERF stall" list of the guest threads when no frame was presented in a period. This is
what phone performance is measured from: `logs/last.log` (or the kept `<time>_<TITLEID>.log`). The short `[perf]`
lines `GameActivity` logs every 30 s (fps, JIT, audio) stay as they are; this report is the detailed one.

**Start-up line** (`StartupMeter` in the core, desktop and Android alike): one `Startup:` line in the log file once the
first minute after the game's first frame is over (or when the session ends before it): the seconds from the tap to
the first frame, then, over that minute, the frames, the slow ones (over 50 and 100 ms, and their time above a 33.3 ms
frame) and how many of the slow ones had more than 5 ms of JIT compilation around them, with the JIT time of the
minute. It is how "Precompilar código ARM" and the code cache are measured on the phone; the time is the emulation's,
so a pause does not count as a slow frame.

At the first frame a `Startup split:` line (also the F8 capture's `context.txt` line `boot:`) says where the time to it
went: each boot step's seconds up to the next (`firmware`, `audio`, `gpu`, `game`, `shader-cache`, `code-precompile`),
the game's own start from the ready step to the first frame, and the GC collections and pause meanwhile. A LoadExec
(the next executable) starts the split over, so its own precompilation is in it. The `PERF boot phases` line next to it
(also in `context.txt`) splits the same time by kind of work: the emulated CPU's cycles (guest code and what HLE calls
charged, by function), ARM compilation, file reads, the files the title wrote (its own caches), shaders and waits on the GPU.

```
adb logcat -s VitaSharp VitaSharp-Guest
```

**Environment switches** (`config/env.txt`, `EnvironmentFile`): an Android process cannot be started with
environment variables, so each process reads `<data>/config/env.txt` at startup (before any emulator type reads its
switches) and sets the `VITASHARP_*` variables in it, one `NAME=value` per line (`#` comments; other names are
ignored). It applies to the next game started; the log shows each one (`env.txt: NAME=value`). For example:

```
# VITASHARP_GPU_QUIRKS=-TextureCompressionBC  (ASTC transcoding on a GPU with BC)
# VITASHARP_GPU_PROFILE=adreno-vk11           (render passes + static state)
# VITASHARP_NET_ALLOW=localhost,example.org   (with "Internet real": only these hosts, the desktop's --net-allow)
VITASHARP_NATIVE_VERIFY=1
```
```
adb push env.txt <data>/config/env.txt
adb shell rm <data>/config/env.txt
```

## Bench mode ("Modo bancada", developer APK only)

The developer APK (`-p:VitaSharpDeveloper=true`) runs a whole measurement matrix by itself: games, boots, variants
(sets of env.txt switches), each boot a cold start of the game process, interleaved A B / B A between boots. Nothing of
it is in a normal APK (`#if VITASHARP_DEVELOPER`; `DeveloperGatingTests`, `build/check-dev-gating.*`).

```
build/android-bench.sh --matrix kz.txt          # or: build/android-bench.ps1 -Matrix kz.txt   (BENCH_DIR / -BenchDir: ./bench)
# by hand:
adb push kz.txt <data>/bench/matrix/kz.txt
adb shell am start -n io.github.vitasharp/io.github.vitasharp.BenchActivity --es matrix kz[:RUN]
```

The matrix file (`<data>/bench/matrix/NAME.txt`, `key=value`, `#` comments; `Mobile.Core/Developer/BenchMatrix.cs`):

```
game=PCSC00045 state=1            # one line per game: TITLEID, then state=SLOT (1-6) or boot
game=PCSA00029 boot script=waitinput:120|key:button_cross   # UI script lines to reach gameplay (Developer/UiScript.cs)
boots=3                           # boots per game and variant
variants=base|fast=VITASHARP_X=1;VITASHARP_Y=2   # '|'-separated NAME[=KEY=VALUE;...]; "base" = nothing added
env=VITASHARP_PHASE_PROF=1        # env.txt lines of every variant
wait=180                          # s from the start until gameplay, else the boot is "no gameplay"
ready=active                      # the [input-wait] state that is gameplay: active, waiting, any
ready-hold=5                      # s that state must hold
warmup=20                         # s of gameplay before the first window
windows=3                         # measured windows
window=30                         # s per window
autocapture=0                     # VITASHARP_AUTO_CAPTURE of every boot (automatic "Gravar tudo", below)
```

How a series runs (`Developer/BenchActivity.cs`, process `:bench`, and `Developer/BenchRunProbe.cs` in the game):
- The user's `config/env.txt` is put aside (`env.txt.bench-matrix`) and put back at the end; each boot gets its own
  env.txt: the matrix and variant lines, `VITASHARP_BENCH_RUN=<row file>`, `VITASHARP_INPUT_WAIT=1` (the gameplay
  criterion), the auto capture and, for a game with `script=`, `VITASHARP_ANDROID_UI_INPUT`.
- The game starts like a launch-intent start (screen on, over the lock screen), in its save state slot. Its probe
  samples every 250 ms: frames shown, the `[input-wait]` state, black frames, the audio ports, the lag clock. Gameplay =
  the `ready` state held `ready-hold` s (the state of `docs/games/screens.json`'s detector: ACTIVE in gameplay, WAITING
  FOR INPUT on a still screen that reads the controls). Then the warm-up, then the windows.
- At the end of the windows (or of `wait` without gameplay) the game writes a screenshot of the next present
  (`NNN.png`) and its row, logs `[bench-matrix] row: ...`, `PERF lag clock` and the `AUDIO summary` lines into its
  `last.log`, and the runner ends the game process (it would have ended it anyway after `wait + warmup + windows x
  window + 60` s). `touch <data>/bench/matrix/results/NAME_RUN/STOP` ends a series before its next boot.
- Results in `<data>/bench/matrix/results/`: `NAME_RUN.tsv` (one row per boot), `NAME_RUN.txt` (the summary),
  `NAME_RUN/` (the rows and screenshots), `NAME_RUN.done` last; the runner's log is `logs/bench.log`.

Columns of the TSV (`Mobile.Core/Developer/BenchTable.cs`):

| Column | Meaning |
|---|---|
| `run`, `title`, `start`, `variant`, `boot` | the boot (`start` = `state1`..`state6` or `boot`) |
| `gameplay` | s from the start until gameplay, or `no` |
| `fps`, `fps-mean` | frames shown per second in each window, and their mean |
| `audio` | per open port: outputs/s measured / expected, underruns per minute |
| `underruns-min` | all ports' underruns per minute |
| `frozen-port` | the first port that got no output for 2 s while frames were presented, and when (s from the start of the measure), or `-` |
| `lag-ms-min` | ms per minute the lag clock left out of the guest clock (`PERF lag clock`) |
| `hung` | `yes` when a window presented no frame |
| `black` | share of black frames (97% of the picture under 10) during the measure |
| `shot` | the screenshot of the end (in `NAME_RUN/`) |
| `note` | why a boot has no row or no gameplay (the `[input-wait]` line) |

The summary groups the boots by game and variant: boots that reached gameplay, median of the boots' mean fps (min-max),
median underruns/min, boots with a frozen port, hung boots, median lag clock ms/min. The probe reads counters the game
already keeps (`Display.FramesShown`, `AudioDiagnostics`, `GuestClock`); its 250 ms sample allocates a few hundred bytes
on its own thread, nothing on the game's threads. Tests: `BenchMatrixTests` (file, order, env.txt, the probe over
synthetic samples, the table; run with `dotnet test tests/VitaSharp.Tests -c Release -p:VitaSharpDeveloper=true`).

### Automatic "Gravar tudo" (developer builds, desktop and Android)

`VITASHARP_AUTO_CAPTURE=1` (env.txt, or the desktop's environment; or a list: `music,black,noframe`) starts a
"Gravar tudo" capture by itself when one of these shows up (`Core/Util/Developer/AutoCapture*.cs`):

| Kind | Rule |
|---|---|
| `music` | an open audio port that made at least 1 s of outputs gets none for 2 s while the game presents frames (the last at most 0.5 s ago, 10 or more during the silence) |
| `black` | 120 presented frames in a row black (the anomaly rule: 97% of a sample under 10) while the `[input-wait]` state is WAITING FOR INPUT or BUSY (not LOADING) |
| `noframe` | nothing presented for 5 s after the first frame, with no file read or opened, no module loaded and no code compiled for 5 s, and the state not LOADING |

Time is the host time without pauses (a pause menu never triggers). Each kind records once per session: the 10 s
pre-roll (armed when nothing armed one) holds the seconds before, the recording stops 5 s after the trigger. The log
says `[autocapture] on: ...` at the start and `[autocapture] <cause>: recording ...` when one fires; the cause is the
start mark of `input.tsv` (`start auto: <cause>`) and the `auto capture: <cause>` line of `report.txt`. Cost: off, one
static test per presented frame in a developer build (nothing in a normal one); on, the input-wait detector runs (the
renderer's debug copy of each frame), plus 2.5 us per frame for the black check of a gameplay picture and 17 us for a
black one (AutoCaptureTests, desktop), 0 bytes allocated per frame, and a 4 Hz tick on a thread of its own.

## Screens

Real screenshots from the phone (Redmi Note 14, Mali-G57, 14/11/2026):

<table>
<tr>
<td rowspan="3" valign="top"><img src="../assets/screenshots/android-library.webp" width="260" alt="The app's game library"><br><sub><b>Library</b></sub></td>
<td><img src="../assets/screenshots/android-killzone-mercenary.webp" width="420" alt="Killzone: Mercenary on the phone with the on-screen controls"><br><sub><b>Killzone: Mercenary</b>, on-screen controls</sub></td>
</tr>
<tr>
<td><img src="../assets/screenshots/android-pause-menu.webp" width="420" alt="The pause menu over Killzone: Mercenary"><br><sub><b>Pause menu</b>, save states and Record everything</sub></td>
</tr>
<tr>
<td><img src="../assets/screenshots/android-uncharted.webp" width="420" alt="Uncharted: Golden Abyss on the phone"><br><sub><b>Uncharted: Golden Abyss</b>, the Prologue</sub></td>
</tr>
</table>

The design mockups (below) are rendered from HTML, not taken from the phone:

| Biblioteca | Detalhes do jogo | Troféus | Controles |
| --- | --- | --- | --- |
| <img src="screens/biblioteca.png" width="200" alt="Game library"> | <img src="screens/detalhes.png" width="200" alt="Game details"> | <img src="screens/trofeus.png" width="200" alt="Trophy list"> | <img src="screens/controles.png" width="200" alt="Controller settings"> |

**Troféus cache.** The trophy screen loads through `Mobile.Core/Library/TrophyListCache.cs`, kept in the internal
storage (`<internal>/cache/trophies/<COMMID>/`): the set's texts per language (`texts_<lang>.json`) and its pictures
extracted from the TRP in one pass (`TROPnnn.PNG`, `icons.stamp`). Both are rebuilt when the TRP's path, size or write
time changes; the user's progress (`ux0:user/00/trophy/<COMMID>.json`) is read again only when it changes, without the
TRP. A second opening (also after a restart) reads no TRP: the rows point at the extracted files, which the image loader
decodes off the UI thread at the view's size, the list is a CollectionView (only the rows on screen are built, recycled while scrolling). Each opening logs
`Trophies: <TITLEID>: N rows in X ms (TRP reads, picture extractions, sets from disk); from the tap: mount, spinner,
appearing, data, render, built, frame, drawn` (ms from the tap; `OpenPhases`) in the app log (and so in the F8 capture).
A list already in memory loads before the first render (no spinner page). The screen finds its game with
`GameLibrary.Find` without measuring folders (the whole-library scan measured every game's size on the UI thread:
~1.3 s on the phone; now ~170-270 ms from the tap to the drawn list on a second opening, ~320 ms after a restart).
`VITASHARP_ANDROID_TROPHIES_OPEN=async|noanim` are the A/B variants used for that measurement. Tests: `TrophyListCacheTests`. Deleting the folder is safe (the next opening rebuilds it).

**Dialogs.** Every dialog (MAUI `DisplayAlert`/`DisplayActionSheet`/`DisplayPrompt` behind `Choose`, `Confirm`,
`Alert`, `Prompt`; the framework `AlertDialog`s of the pad capture, storage setup, in-game keyboard and fatal error)
uses the app's palette whatever the system's light or dark mode: `Platforms/Android/Resources/values/styles.xml`
overrides `Maui.MainTheme`'s dialog themes and gives `GameActivity` `VitaSharp.GameTheme`, all through the colour
tokens of `values/colors.xml` (the values of `Ui/Theme.cs` `Palette`; no fixed colour in a dialog). Tests:
`AndroidDialogThemeTests` (tokens = palette, WCAG contrast in both system modes).

| Menu de pausa | Ajustes | Firmware | Conta PSN e rede |
| --- | --- | --- | --- |
| <img src="screens/pausa.png" width="200" alt="Pause menu"> | <img src="screens/ajustes.png" width="200" alt="Settings"> | <img src="screens/firmware.png" width="200" alt="Firmware"> | <img src="screens/psn.png" width="200" alt="PSN account and network"> |

| Driver da GPU | Informações da GPU |
| --- | --- |
| <img src="screens/driver-gpu.png" width="200" alt="GPU driver"> | <img src="screens/gpu-info.png" width="200" alt="GPU information"> |

The mockups (`mockups/*.html`, rendered to `screens/*.png` by `build/render-android-mockups.ps1` or `.sh`) are the visual
reference; the app follows them with these differences:

- **Biblioteca**: as the mockup, plus a fourth tab "Desempenho" (runtime/CPU backends, GPU pages, play statistics).
  Covers are the game's `icon0.png`, or coloured initials. The badge says "Jogável" for applications (no
  compatibility database yet).
- **Detalhes do jogo**: CPU backend, clock (333/444 MHz), GPU profile (`--gpu-profile`), VSync and FPS per game,
  each "Padrão" following Ajustes; no resolution row (the renderer has no internal-resolution scaling). Saves: size,
  date, delete. The "⋯" menu uninstalls.
- **Menu de pausa**: an Android dialog (continue, rear touch, on-screen controls, leave); no save states or
  screenshot (the emulator has no save states yet).
- **Controles**: connected controllers, the mapping of the selected one, O/X swap, deadzone, the on-screen controls'
  opacity, vibration and auto-hide; no live layout lighting up (the screens' process does not receive the
  controller's events) and no remapping editor yet.
- **Ajustes**: no system-language row (`EmulatorOptions.Language` is not used by the core); adds data-folder and
  debugging sections.
- **Driver da GPU / Informações da GPU**: the information comes from a surface-less `VkCore` probe in the screens'
  process (the system driver); the driver list, install (SAF picker, then "Usar este driver agora?"), select, remove
  and the three libadrenotools switches work on files and apply to the next start of a game; a game running with
  another configuration is offered a restart.

## Emulator run (30/10/2026)

**AVD `VitaSharp_Test`** (kept on the dev PC; `avdmanager create avd -n VitaSharp_Test -k
"system-images;android-36;google_apis;x86_64" -d pixel_8`, then in its `config.ini`): Android 16 (API 36) Google APIs
x86_64 image (its `abilist64` is `x86_64,arm64-v8a`: the image carries Google's ARM translation, so arm64-only apps
install too; the APK's x86_64 libraries are used, so the native backend is x64), Pixel 8 profile (1080x2400, 420 dpi),
`hw.ramSize=6144`, `hw.cpu.ncore=4`, `vm.heapSize=512M`, `disk.dataPartition.size=16G`, `hw.keyboard=yes`,
`hw.gpu.enabled=yes`, `hw.gpu.mode=host`. Started with

```
emulator -avd VitaSharp_Test -gpu host -cores 4 -feature Vulkan,GLDirectMem -no-snapshot-save -no-boot-anim
```

WHPX acceleration (`emulator -accel-check`); the `Vulkan` feature is off in the emulator's default
`advancedFeatures.ini`, `-feature Vulkan` turns it on: the guest sees the GTX 1650 through gfxstream as Vulkan 1.3
(`NvidiaProprietary 546.17`, BC, ASTC LDR emulated by gfxstream, ETC2, dynamic rendering, extended dynamic state, no
`VK_EXT_memory_budget`). Games were copied into the app's own folder (`adb push <game> /sdcard/Android/data/io.github
.vitasharp/files/fs/ux0/app/`, the `.rif` into `ux0/license/<TITLEID>/`); no firmware was installed (the games run on
HLE).

**Clock source caveat.** Under WHPX the guest kernel has no kvm-clock; it uses the TSC when it trusts it and HPET
otherwise (`/sys/devices/system/clocksource/clocksource0/current_clocksource`, needs `adb root`). The first boot, made
while the PC was building shaderc, fell back to HPET: every `clock_gettime` then traps to the hypervisor (~13 µs, all
of a guest thread's time in `read_hpet` in `simpleperf`), and Knightin'+ took minutes in its loading screen. Later
boots on an idle PC chose the TSC. Forcing `clocksource=tsc tsc=reliable` with `kernel.parameters` froze the display
(vsync stopped): do not. If games crawl, check the clock source (`adb root`, then
`echo tsc > .../current_clocksource` if `tsc` is listed). A phone reads the clock in the vDSO.

| Checklist item | Result |
|---|---|
| 1. shaderc (historical: the app has no shader compiler any more) | **pass**: `libshaderc_shared.so` for both ABIs in the APK, loaded by Silk.NET; Devious Dungeon compiled its 6 shaders (`shaderc (Zero): 6 compiled in 220 ms`), the pipeline cache and shader recipes are reused on the next start |
| 2. screens, SAF | **pass**: Biblioteca (empty and with games, "Continuar jogando"), Detalhes, Troféus, Controles, Desempenho (Mono, dynamic code, Nativo (x64)), Informações da GPU, Driver da GPU, Ajustes, Firmware; the PUP picker (`ACTION_OPEN_DOCUMENT`) opens and returns on cancel. **Untested**: picking a real VPK/PUP/driver zip end to end (nothing may be put in public storage here), Keystore (no RPCN password set) |
| 3. game process, surface | **pass**: surface → renderer → `LoadTitle` → frames; landscape 2400x1080 swapchain, IDENTITY on a `ROTATE_90` surface; home → back (`Presentation surface detached`/`attached`, `suspended`/`resumed`); PS and Back open the pause menu; "Sair do jogo" ends the `:game` process and Detalhes shows the play time (after the fix below). **Inconclusive**: 180° rotation (the emulator's rotation commands did not flip the sensor-landscape activity) |
| 4. CPU | **pass**: `Runtime: .NET 10.0.11 (Mono), X64, android-x64`, `Dynamic code: supported True, compiled True`, chain `native > il > interp`; the native x64 JIT executes from the memfd dual mapping (SELinux allowed it on API 36); Detalhes > CPU switches native / IL / interpreter per game |
| 5. input | **pass**: on-screen D-pad and Cross drive the menus, PS opens the pause menu. **Untested**: a real controller (`adb shell input gamepad` comes from a virtual device, which `AndroidGamepads` ignores by design); a hardware keyboard was not mapped to the pad yet (`AndroidKeyboard` since, not run) |
| 6. logcat | **pass**: `VitaSharp` (I/W/E) and `VitaSharp-Guest` lines; `logs/last.log` per game. Mono prints harmless `Shared library 'libc'/'libaaudio.so' not loaded, p/invoke ... may fail` warnings for P/Invokes that then resolve |
| 7. audio | **pass (emulator)**: AAudio opened (`AAudio normal shared, capacity 8192 frames 48000 Hz, burst 4096 frames`): the emulator grants neither low latency nor exclusive mode; pause/resume on home. **Untested**: pitch/pace by ear, headphones/Bluetooth reopening, a 44.1 kHz device |
| 8. video | **untested**: neither game uses SceAvcdec/SceAvPlayer |
| 9. GPU drivers | libadrenotools and the four hooks are in `lib/arm64-v8a`; on the emulator "Driver da GPU" shows the system driver (no `/dev/kgsl-3d0`). **Device only** |
| 10. renderer paths | **pass on gfxstream**: native profile = dynamic rendering, no quirks; `VITASHARP_GPU_QUIRKS=-TextureCompressionBC` (env.txt) transcodes BC to ASTC 4x4 through gfxstream's ASTC emulation (disk cache written, frames as with BC); `VITASHARP_GPU_PROFILE=adreno-vk11` (render passes, static state, ASTC) renders Devious Dungeon's menus the same. Real Vulkan 1.1 / Adreno / Mali drivers: **device only** |

**Fixed during the run:**

- `GameActivity` crashed at start on API 30+: `EnterImmersive` ran before `SetContentView`, and
  `Window.InsetsController` needs the decor view (NullPointerException in `PhoneWindow.getInsetsController`).
- The swapchain was recreated every frame: Android returns `VK_SUBOPTIMAL_KHR` from every acquire/present while
  `preTransform` (IDENTITY, by design) differs from `currentTransform`, and the renderer recreated the swapchain on
  SUBOPTIMAL (with a `vkDeviceWaitIdle`; 13 fps on Knightin'+'s logo, 30 after). SUBOPTIMAL is now ignored when the
  transform mismatch was chosen; OUT_OF_DATE and resizes still recreate it.
- **Mono miscompiled `Arm.SignExtend`**: `(int)(v << n) >> n` folded to a logical shift when `v` is a constant, which it
  is once the IL backend inlines a handler with the instruction word as a constant: every backward Thumb `B` jumped
  4 KB forward. The IL backend crashed the game in 1.6 s (`__stack_chk_fail`), and the native backend after ~95 s
  (blocks it hands to the IL backend). Found with `VITASHARP_NATIVE_VERIFY=1`, which now also checks store-free IL
  blocks against the interpreter; `SignExtend` is written with unsigned xor/subtract. After the fix Knightin'+ reaches
  its title menu on the native backend and runs on the IL backend.
- A game process that ends by itself (guest exit, stack-protector failure) left a frozen image: the game screen now
  shows "O jogo terminou." with the log path.
- Play time was not shown after leaving a game: the screens resume (and re-read the statistics) before the game
  activity's `onDestroy`, which wrote them; they are written when the player leaves now.
- Dark status/navigation bar icons on the dark screens (MAUI's light window flags); the pause chip took the keyboard
  focus (arrow keys drew Android's focus highlight over the game); the ASTC log line claimed transcoding on GPUs with
  BC; "Driver do sistema" said "aberto pela libadrenotools" on GPUs where libadrenotools is not used.

Screenshots of the run are not committed (they show game content).

**Still device-only:** the ARM64 native JIT under a phone's SELinux policy (memfd/ashmem RX views), Adreno/Mali
proprietary driver behaviour and every quirk of the table, libadrenotools (custom drivers, BCeNabler, file redirect,
turbo), `VK_EXT_rasterization_order_attachment_access`, tile memory savings, AAudio low-latency/exclusive streams and
output changes, hardware MediaCodec decoders, Bluetooth/USB controllers, 180° rotation, thermal behaviour and speed.
(The phone run below covered the JIT, the Mali driver, MediaCodec, AAudio shared streams, thermals and speed.)

## Phone run: Redmi Note 14, Mali-G57 (30/10/2026)

**Device:** Xiaomi Redmi Note 14 (24117RN76L, "tanzanite"), MediaTek MT6789 (Helio G99: 2x Cortex-A76 2.2 GHz + 6x
A55 2.0 GHz), Mali-G57 MC2 (Vulkan 1.3, driver r54 `ArmProprietary 54.1.0`), 8 GB, Android 16 (HyperOS), arm64-v8a,
2400x1080. Games and `.rif` licences in the app's own folder (`ux0/app`, `ux0/license`), no firmware (HLE).

**First failure:** "Mali-G57 MC2 lacks shaderClipDistance (needed for the GXM far plane)": the renderer required clip
distances, which Mali does not have. Fixed with a fragment-shader far-plane clip (`GpuQuirk.FarPlaneDiscard`); the
device's full capability list and its quirks are in the [mobile GPU notes](../notes/mobile-gpu.md#real-device-mali-g57-mc2-30102026).

**Driving the phone from the PC.** HyperOS refuses `adb shell input` (INJECT_EVENTS) unless "USB debugging (Security
settings)" is on, a system setting this run did not change. Instead:

- the launcher intent takes a title: `adb shell am start -n io.github.vitasharp/crc64ca1c02f6e48bb1c7.MainActivity
  --es titleId PCSB01240` (`adb shell cmd package resolve-activity --brief io.github.vitasharp` prints the activity);
- `VITASHARP_ANDROID_INPUT` in `config/env.txt` scripts the pad: `cross@20,start@31:0.5,lstick@40:1:0:2,tap@50:0.5:0.6`
  (ScriptedPad, seconds since the game first read the pad; buttons, sticks, front/rear taps);
- `VITASHARP_AUDIO_DUMP=<folder>` writes the guest's audio as WAVs (as the desktop's `--audio-dump`);
- every 30 s the game log gets `[perf]` lines: fps, the CPU backends' statistics, the audio streams;
- `build/android-device-test.ps1` (or `.sh`) does a whole run: pushes the game if it is not on the phone, runs it
  with a pad script, collects `last.log`, screenshots, the audio WAVs and a summary, and removes the game again
  (`-Keep` / `KEEP=1` keeps it). Only the app's files folder is touched.

| Game | Result on the phone |
|---|---|
| Devious Dungeon (PCSB01240, Unity) | title, story, menus correct; 6-11 fps in the first 30 s (loading, JIT warm-up: the Unity main thread at 93 % of an A76), 46 fps the next 30 s, then 55-60 fps |
| Knightin'+ (PCSE01444, Construct 2) | logos, title, story scroll correct; 27-30 fps (the game's 30) |
| F1 2011 (PCSE00002) | was black (SceMp4 needed FFmpeg); now the intro movies play through MediaExtractor + MediaCodec (`c2.mtk.avc.decoder` hardware, `c2.android.aac.decoder`) with sound; about 20 fps in the menus. Movies show black frames: the game's movie player skips its picture draw when its decoder thread is late (CPU-bound; reproduced on the desktop with `--cpu-mhz=120`, see the GPU notes) |
| Persona 4 Golden (PCSB00245) | CRIWARE logo, PSN prompt, opening movie (AvPlayer-style player on SceMp4/SceAvcdec/AAC), title and main menu; 26-30 fps (the game's 30) |
| Killzone Mercenary (PCSC00045) | intro, main menu, into gameplay with correct 3D (BC/PVRTC-II transcoded to ASTC, 4X MSAA); menus 22-29 fps, the first gameplay seconds 1-3 fps (shader/pipeline compiles and transcodes on a first run) |
| Uncharted: Golden Abyss (PCSA00029) | intro movie, title and main menu at 21-27 fps. Two bugs found and fixed: the title's background stayed black (its R32G32_SFLOAT surface fell back to RGBA8 because the Mali cannot blend 32-bit float formats; the renderer now keeps any renderable format and draws blended draws into it unblended), and the game screen said "O jogo terminou" during the game's LoadExec (launcher to `uncharted.self`). Open: a single dark, stale movie picture about every 5 s on the title background (not the decoder's "no picture" case; cause not found yet) |

- **CPU:** `CPU backend selected: native` (NativeArm64Compiler), and it executes: Devious Dungeon 28k blocks (164k
  guest instructions, about 160 µs per block to compile), Killzone 32k blocks, no rejections; HyperOS's SELinux allows
  the dual-mapped code. The phone is CPU-bound everywhere: slow first minutes (compiling) and F1's 20 fps.
- **Audio:** AAudio at 48 kHz, but only as a *normal shared* stream: the track lands on the speaker's primary mixer
  thread, which has no FastMixer on this phone (`dumpsys media.audio_flinger`: flags 0x0, HAL period 1024 frames), so
  the reported burst is 4096 frames and the latency about 180-230 ms; no underruns on the device side in any run.
  Garbled sound in Devious Dungeon's first 90 s was the guest's own: its WAV repeats whole 512-frame grains (428
  discontinuities, none on the desktop) only while the game ran at 6-46 fps, i.e. its mixer thread missed deadlines;
  at 60 fps the sound is clean. F1's movie sound has the game's own silence grains for the same reason.
- **Video:** SceAvcdec through the hardware decoder. MediaCodec is asynchronous (pictures come out one or more calls
  late): Videodec repeats the previous picture rather than returning none, and drops older pictures when several
  arrive at once; blocking for every picture made the movies slower than real time.
- **On-screen controls:** drawn over the image and used by hand on the phone (the scripted pad drove the runs).
- **Thermals:** no throttling: thermal status 0 after an hour of runs, skin 36.5 °C, battery 30 -> 34 °C (charging
  over USB).

**Fixed during the run:** `shaderClipDistance` required; colour surfaces whose format renders but cannot blend on the GPU (R32G32_SFLOAT on Mali) fell back to RGBA8 (Uncharted's black title background); "O jogo terminou" shown during a LoadExec (`Emulator.Execing`); SceMp4 and SceAudiodec AAC without FFmpeg (MediaExtractor,
MediaCodec); `MediaFormat` csd buffers are heap buffers (`GetDirectBufferAddress` 0: a crash in the demuxer, latent in
`AndroidMediaPlayer`); the asynchronous decoder behaviour above; the Vulkan error hint mentioned `vulkan-1.dll`.

## Phone run 2: performance (31/10/2026)

Same Redmi Note 14, branch perf/android-phone (from main 4603a03), one agent. Scenes driven by
`VITASHARP_ANDROID_INPUT` (Cross every 4 s; F1: Start at 40 s, then Cross every 5 s into the first race; Uncharted:
Start), the phone on USB power, thermal status 0 throughout (A76 at 2.0-2.2 GHz). The game settings on the phone were
left as found (F1 2011 and Knightin'+ at 444 MHz, F1 2011 with the `desktop` GPU profile, VSync on). Desktop
reference: the same games and saves on the PC (GTX 1650, `VITASHARP_DATA` without firmware like the phone).

| Game, scene | Desktop | Phone before (main, `mono-aot`) | Phone after (`mono-aot-llvm`) | What limits it now |
|---|---|---|---|---|
| Knightin'+, first dungeon room (30 fps game) | 30.0 | 28-30 (main 10.5 + GPU worker 8.6 ms/frame) | **30.0** steady after the first minute (main 11.7, GPU worker 5.6 ms) | nothing (the game's rate) |
| Devious Dungeon, town (60 fps game) | 60 | 27-30; first 30 s 6.5 | **50-52**; first 30 s 20 | the Unity main thread: 18.9 ms/frame on an A76, 75% of it generated code |
| F1 2011, menus | 60 | 60 | 60 | - |
| F1 2011, intro movies (25 fps) | 25 | 25, black one-frame flashes, half the pictures shown twice | 25, no flashes in 30 s recordings, 5/150 pictures repeated | - |
| F1 2011, race start | 53 | 3-6 | **16.3-16.5** | the GPU worker (one A76, ~1,000 draws per frame) and the HLE main thread (~15,000 calls per frame) |
| Uncharted, title (movie background) | 60 | 21-30 | 25 | the Mali GPU: 33.7 ms of GPU time per frame (4.2 on the desktop) |

**Bottlenecks found (simpleperf `--app` on a `<profileable>` build, `-p:_AndroidAotStripLibraries=false` for symbols;
`VITASHARP_NATIVE_MAP` for the JIT arena) and what was done:**
- HLE round trip (Unity's lwmutex/TLS: 5,100 calls per frame): SVCs handled inside `CpuCore.Run`, then called from the
  native code itself (`VITASHARP_NATIVE_HLE_CALLOUT`), resume through the dispatch table, two clock reads per native entry
  sampled 1 in 16. Mono's GC transition on every native entry (7.7% of the Unity thread): skipped
  (`SuppressGCTransition`, Mono only, `VITASHARP_NATIVE_GC_TRANSITION=on` restores it).
- JIT code: linked exits patched into direct branches, dispatch table 4x larger, evicted targets republished
  ([native JIT notes](../notes/native-jit.md#on-the-device-branch-perfandroid-phone-31102026-redmi-note-14)).
- Mono's managed block copy (~250 MB/s on an A76): F1 copies 8 MB of uniforms and uploads 13 MB per race frame;
  `FastCopy` sends large copies to libc's `memmove` on Mono. Vertex streams are uploaded from the lowest index used.
- Render-target writebacks read through uncached memory (20 ms per frame in F1): cached readback buffers (5 ms, then
  0.8 ms with `FastCopy`).
- NGS (F1's audio thread, 14.6 ms per frame on an A55): HEVAG decode, resampler and mixer without per-sample calls (7.7 ms;
  3.8 with LLVM).
- Per-draw descriptor writes on Mali: repeated texture sets reused.
- Managed code quality: `mono-aot-llvm` made the Release default ([Runtime and AOT choice](#runtime-and-aot-choice-vitasharpandroidruntime)).

**Movies.** F1's "broken" movies were the MediaTek decoder's bursts: the newest picture of a burst was shown and repeated
on the next call (73 of 150 pictures repeated), and repeated pictures carried an old pts, after which the game's player
skipped its picture draw now and then (black flashes, seen in `adb shell screenrecord` + ffmpeg `signalstats`). Pictures
now queue and go out one per call with the pts of that call's unit (repeats 73/150 -> 0-6, no black flash in 30 s
recordings); until its first picture a new or flushed decoder answers with the last picture it (or the previous
decoder) produced: Uncharted's looping title movie flashed an older, darker frame at every loop (4 flashes in a 40 s
recording -> 1). Hardware decoding (`c2.mtk.avc.decoder`) was already used. **Movie sound is still wrong:** F1's
movie port gets a 1024-sample block of silence every 4096 samples (one AAC frame in four; 304 silent grains in a 5 s
movie, none on the desktop with FFmpeg), so the movie sound runs 40% longer with gaps. All 235 AAC frames are decoded
(2 answered with silence), so it is the rate at which the game's player gets them through SceMp4 (MediaExtractor) and
SceAudiodec (MediaCodec); a one-frame decode cushion instead of waiting for each frame did not change it. Open.

**Audio.** AAudio still opens as a normal shared stream (the speaker path has no fast mixer on this phone; the backend
already asks for low latency and exclusive mode). Guest-side WAV dumps against the desktop (`VITASHARP_AUDIO_DUMP`,
`--audio-dump`): Knightin'+ clean (no repeated grains, no gaps, no clicks); Devious Dungeon has no repeated grains any
more (428 in the first run, when the game ran at 6-30 fps) but still 288 clicks (sample jumps above 12,000) in 165 s,
most of them in its slow first 45 s and then one every few seconds at 52 fps (none on the desktop at 60): the FMOD
mixer missing deadlines while the game runs below its rate, so it goes with the speed work. Uncharted's title
music has no clicks.

**Rendering parity** (phone screenshots against desktop frames of the same scenes, `phone_shots` of the run):
Knightin'+ room, Devious Dungeon town, F1 2011 race start (chase camera), Uncharted title match apart from the on-screen controls drawn over
the phone's picture.

**Open:** F1 2011 races (16 fps of the desktop's 53) need the GPU worker split over two threads and fewer per-draw
Vulkan calls; Devious Dungeon's last 15% is generated-code quality (cross-block registers); Uncharted is GPU bound on
the Mali-G57; F1's movie sound (a silent AAC frame in four, above); Devious Dungeon's clicks below 60 fps; one stale frame per
~40 s left in Uncharted's title loop; an intermittent Mali driver crash (null pointer in `libGLES_mali.so` under `vkEndCommandBuffer`, GPU
worker) between F1's menu and race, also seen with the previous builds (2 of about 12 F1 runs today, 6 the day before).

**Next steps, in order** (status at the end of 31/10/2026; the final `mono-aot-llvm` build of the branch is installed
on the phone):
1. F1 2011 races: profile the GPU worker per draw (simpleperf, `GPU worker` thread) and split it into a preparing
   thread (texture resolve, uniform packing, pipeline key) and a recording thread; then cut per-draw Vulkan calls
   (push constants only when changed, uniform sets with dynamic offsets). Main thread: the ~15,000 HLE calls per frame
   (GXM state setters, `sceClibMemset`, `sceKernelGetProcessTimeWide`) through the SVC callouts are next to make cheaper.
2. F1 movie sound: log per `sceAudiodecDecode` and `sceMp4` call when the game's player asks for the next AAC frame
   and when it gets it (MediaExtractor read time), to find which side is late; compare with the desktop FFmpeg path.
3. The Mali `vkEndCommandBuffer` crash: catch it with `VITASHARP_GPU_DUMP_AT` around F1's menu-to-race load and replay
   the dump with `--gpu-profile=mali`, or package the Khronos validation layer in a debug APK.
4. Devious Dungeon's last 15%: generated code (cross-block guest registers, smaller exit stubs, flag materialisation
   only when live).
5. Uncharted's remaining stale frame per loop: log the decoder calls around a loop (`sceAvcdecDecodeStop`/`Flush`).

## Phone run 3: correctness tooling, God of War, flicker (31/10/2026)

Same Redmi Note 14, branch perf/android-phone-2 (from main ca6f938). The phone captures; the investigation runs on
the PC wherever the bug survives a GPU dump.

**The PC loop.** `VITASHARP_GPU_DUMP_AT=F1:F2[:file]` in `env.txt` now records a GPU dump on the phone too
(`<data>/gpudumps`; presents count from 1 again after a LoadExec). `build/android-gpu-dump.ps1`/`.sh` starts a game with
it, pulls the dump and replays it with `replay-gpu --validation` and synchronization validation (needs the Khronos
layer on the PC: not installed on this one). Replay aids: `VITASHARP_GPU_POISON=1` (new render targets magenta,
depth/stencil discarded at a scene's end cleared to 0/0xFF, so tiler-only dependencies on undefined contents show on a
desktop GPU; with `--gpu-profile=mali` for the tile-based paths), `vitasharp-perf flicker <dir>` (frames that differ
from both neighbours while the neighbours match; tools/VitaSharp.PerfTools), and work
counters in the `PERF sync` line (draws, pipeline binds, descriptor sets and writes, uploads per frame: deterministic
for a replay). The startup log also lists the GXM vertex formats the device cannot fetch (none on the Mali-G57).

**God of War: Kratos' patches** ([notes](../notes/gow-textures.md)). Yellow, purple and blue patches on Kratos and the
enemies, only on the phone. Ruled out on the phone: ASTC (`VITASHARP_ASTC=0`), descriptor-set reuse, the vertex rebase,
zero-initialised registers, an integer register file (NaN canonicalisation), the `desktop` profile, the JIT
(`VITASHARP_NATIVE_VERIFY=1`); the phone's dump replayed correctly on the PC. The draw trace showed the cause: 19-byte
vertex strides with F16 attributes at offsets 3 and 11; Vulkan requires component-size alignment, NVIDIA tolerates
the misalignment, Mali reads garbage. Misaligned attributes are now fetched as R8 bytes and rebuilt in the vertex
shader (no copy; aligned attributes keep their shaders; the phone dump replays pixel-identical on the PC, 15/15
frames). Fixed on the phone (`phone2_shots/gow_bytefetch`).

**Flicker.** Phone dumps of all five games (120 consecutive frames each: Knightin'+ room, Devious Dungeon town,
Uncharted title, God of War gameplay, F1 2011) replayed on the PC, plain and with `--gpu-profile=mali` +
`VITASHARP_GPU_POISON=1`: 0 flagged frames. Screen recordings on the phone (`adb exec-out screenrecord`, streamed to
the PC, frames through `flicker` and ffmpeg `signalstats`): Knightin'+ 241, Devious Dungeon 380, God of War 124, F1 45
and Uncharted 259 frames, 0 flagged and no luma outliers with the default settings.

**Mali GPU cost, Uncharted's title.** 28 ms of GPU per frame on the phone; the `PERF gpu` line showed 5.4 renderings
per scene: every small programmable-blending draw (about 18 a frame: particles) renders in a render pass of its own
reading the surface as an input attachment, each a store and load of the whole surface and depth. Keeping that pass
open across consecutive such draws (the GPU orders the reads with `VK_ARM_rasterization_order_attachment_access`):
1.6 renderings per scene, 25 -> 36 fps, 24 ms of GPU. But one frame in seven came out 15% darker on the phone (luma 74
-> 63 in the recording; a dump of such a run replays without them on the PC, so it is the Mali side), so it is off by
default (`VITASHARP_FETCH_PASS_MERGE=1`), cause open. Work per frame (replays of the phone dumps): Uncharted title 233
draws, 366 descriptor sets, 2,520 descriptor writes, 4.2 MB uploaded; God of War 394 / 451 / 2,478 / 3.0 MB;
Knightin'+ 69 / 125 / 1,175 / 2.2 MB; Devious Dungeon 32 / 49 / 400 / 0.5 MB.

**Mali cost of Uncharted's title** (`vitasharp-perf mali-cost` on the phone dump, Mali-G57, 61 frames): 31.7 ms estimated against
28-32 ms measured; 27.5 ms of it tile loads and stores (210 MB per frame, the fetch passes' renderings); half-precision
registers would save 0.6% (1.0% with every fragment float mediump), one shader of 41 runs at 50% occupancy. Fewer
renderings (the fetch-pass merge, once its dark frames are understood) is the lever, not fp16.

The vertex/index cache (unchanged ranges of 16 KB or more kept in buffers of their own, page-dirty tracked) cut F1's
race uploads from 18.7 to 15.3 MB per frame on the PC replay; on the phone the race stayed at 12.4-13.3 fps
(`mono-aot` build), the GPU worker at about 30 ms per frame: it needs a profile before the prepare/record split.

**F1 2011's GPU worker.** The race replay (phone dump, PC) showed 1,626 draws, 2,164 descriptor sets and 15,110
descriptor writes per frame: texture sets wrote all 16 units per stage and the uniform set all four buffers, dummies
included. Only the units and buffers the shaders declare are written now: 3,877 writes per frame, all five phone dumps
pixel-identical on the PC. Still 18.7 MB of vertex, index and uniform uploads per race frame (next: cache static vertex
streams with the dirty-page tracker). The Mali crash in `libGLES_mali.so` between F1's menu and race happened once in
three runs of this build, as often as before.

**Numbers on the phone** (`mono-aot-llvm` build of the branch, VSync on, same scenes as Phone run 2; CPU ms per frame
of the busiest threads and GPU ms from the session's `PERF` lines):

| Game, scene | Desktop | Phone run 2 | Phone run 3 | Busiest threads (ms/frame) | GPU ms | What limits it |
|---|---|---|---|---|---|---|
| Knightin'+, first room (30) | 30 | 30 | **30.0** | main 6.7, GPU worker 4.7 | 10.6 | nothing (the game's rate) |
| Devious Dungeon, town (60) | 60 | 52-53 | 48.7 at 150 s (still warming up; 52-53 later in run 2) | Unity main 21.9 | 7.8 | the Unity main thread (generated code) |
| F1 2011, race start | 53 | 16.5 | **17.3**; 17.8-20.7 with fewer descriptor writes (the user drove in that run: at the back of the field, fewer cars in view) | GPU worker 25.7 -> 23.4, main 23.8 -> 21.0 | 13.0 -> 12.3 | CPU: the GPU worker and the HLE main thread |
| Uncharted, title | 60 | 25 | **25.4** (36 with `VITASHARP_FETCH_PASS_MERGE=1`, dark frames) | GPU worker 13.6, game 11.4 | 32.2 | the Mali GPU (fetch passes) |
| God of War I, first fight (30) | 30 | patches on the characters | **23-29.5, correct picture** | Render 10.3, GPU worker 8.8 | 10.8 | CPU (the game's render thread) |

**Audio.** `vitasharp-perf audio-check` reads the guest audio dumps (`VITASHARP_AUDIO_DUMP` on the phone,
`--audio-dump` on the desktop): silent gaps inside the sound, repeated grains, clicks (jumps above 12,000).

| Game | Phone (guest dump) | Desktop (same scene) | Notes |
|---|---|---|---|
| Knightin'+ | 72 s of sound, 1 gap (85 ms, a load), 0 repeats, 0 clicks | - | clean |
| Devious Dungeon | 90 s, 0 repeats, 204-270 clicks | - | the FMOD mixer late below 60 fps (guest side; goes with the speed work) |
| F1 2011 movies | first movie 6.53 s of sound for 5 s of audio, 75 gaps -> **5.85 s, 45 gaps** | 4.95 s, 1 gap | movie players paced by picture timestamps: Android's own H.264 decoder now (below) |
| F1 2011 menus and race | 250 s, 2 gaps, 245 clicks | - | to compare with a desktop dump of the same scene |
| Uncharted title | music 85 s, 0 gaps, 0 clicks; movie port 63 -> **40 gaps** | movie port 2 gaps | as F1 |
| God of War | 129 s + 36 s, 30 + 127 clicks | - | to compare with a desktop dump |

- **Movies.** The decoders are not slow (phone: AAC 5 ms per call, H.264 12.8 ms after faster picture copies,
  MediaExtractor 0.3-0.4 ms per unit), but the MediaTek H.264 decoder holds pictures in flight and the players pace
  themselves by the pictures' timestamps: F1's first movie took 6.25 s instead of 5 (one AAC frame in four became a
  silent grain). Android's own decoder (`c2.android.avc.decoder`) answers in the same call, as the Vita does: 5.6 s, 45
  gaps; no black frame in a recording. Still slower than the desktop's 4.8 s (open: the guest player threads).
- **Latency.** The AAudio stream no longer requests 8192 frames: AAudio's own capacity (4104 frames, a 2052-frame
  burst) halves the latency, 181 -> 96 ms, no underrun in Devious Dungeon (86 s) or Knightin'+. Still "normal shared":
  `aaudio.mmap_policy` is 2 (auto) but the speaker's output thread has no fast or MMAP path on this phone.

**Next steps, in order** (status at the end of 31/10/2026; the `mono-aot-llvm` build of the branch up to the
descriptor-write change is installed on the phone):
1. Uncharted: the fetch-pass merge's dark frames (`VITASHARP_FETCH_PASS_MERGE=1`; one frame in seven 15% darker in a
   screen recording, none in the PC replay of a dump of such a run). Ruled out: lazily closed passes using the wrong
   surface for their barriers, passes continued across scenes. Then the DONT_CARE ideas (colourless renderings,
   scene-start loads covered by the first draw).
2. F1 2011's race: a simpleperf profile of the GPU worker and the main thread on the phone, then the prepare/record
   split and cheaper hot HLE calls; uniform uploads (most of the 15 MB a frame) are the next copy to avoid.
3. Movies still slower than on the PC (F1's first movie 5.6 s against 4.8 s): profile the guest player threads.
4. Devious Dungeon's generated code; audio comparisons of F1 and God of War against desktop dumps of the same scenes.
5. The Mali crash in `libGLES_mali.so` between F1's menu and race (1 in 3 runs): Khronos validation layer in a debug
   APK (the Android binaries are on the Vulkan-ValidationLayers releases page).

**Desktop revalidation** of the 34 installed games (Croixleur Sigma excluded; scratch data root with copied saves,
sheets and the review in `phone2_shots/pc`): no crash; Sonic & All-Stars Racing still hangs at frame 29
(known). New: The Deer God unpaced (214-348 fps), Shinobido 2 green line under the intro movie and
`sceKernelGetCpuId` unimplemented (31,410 calls), Call of Duty's title in Russian, slow screens confirmed on an idle PC: Silent
Hill's Zone Select (15-22 fps) and Crazy Market's terms of service (16 fps); the Soul Sacrifice and Skullgirls dips
were loads or CPU contention (60 and 30 fps at the end of the reruns); Tearaway's static-menu stall not rerun, Zero Time Dilemma's title at
47-57 fps (was 60). The scenarios that start a new game need a data root without saves (they took Continue).

## Phone run 4: validation on the phone, the Mali crash, dark frames (31/10/2026)

Same Redmi Note 14, branch perf/android-phone-3 (main b8d2331, then a6e5928 with the JIT work), `mono-aot` builds.

**Validation layer on the phone.** `-p:VitaSharpValidationLayer=<dir>/arm64-v8a/libVkLayer_khronos_validation.so` packages
the Khronos layer (Android binaries from the Vulkan-ValidationLayers releases; 1.4.357.0 used) and `VITASHARP_VK_VALIDATION=1`
in `env.txt` enables it (the loader finds layers in the app's own library directory); `=sync` adds synchronization
validation through `VK_EXT_layer_settings`, without the per-VUID message limit. Messages go to the log once per kind
(handles stripped). The games run at 3-11 fps with it. Found and fixed:
- **The Mali crash** in `vkEndCommandBuffer` (F1 2011 between menu and race, about one load in three): a sync point
  submits the frame early, and a barrier and writeback copies recorded right after went into the next frame's command
  buffer before `vkBeginCommandBuffer`. The primary command buffer now begins the next frame first. F1 menu-to-race
  loads afterwards: 3 of 3 reached the race (15.3-19.7 fps), no crash.
- The present's render-done semaphore was per frame in flight (a frame could signal it while an earlier image's present
  still waited on it): one per swapchain image now. The present blit's read of the display surface was not ordered
  before later renderings into it (write-after-read): an execution barrier after the blit.
- Sampled depth copies were used in `DEPTH_STENCIL_READ_ONLY_OPTIMAL` without the attachment usage; the dummy cube view
  was made from an image that was not cube-compatible.
- Still reported: F1's race samples rendered surfaces (the car liveries) through a `samplerCube` with a 2D view
  (undefined in Vulkan; NVIDIA and the Mali show the livery). A dummy cube there turned the liveries white, so it stays.
All five phone dumps replay pixel-identical on the PC against main (121/121 frames each).

**Uncharted's dark frames are not the fetch-pass merge.** The title shows frames without its lighting layer (the lit
stairs and the light shafts: luma 74 -> 63 in a screen recording) with the merge off too, main included: 7/191 and 9/179
frames at 27 fps; 29-44 of about 260 with the merge on (35 fps). Not in PC replays of phone dumps (a new 300-frame dump
of a merged run: 0 dark frames; the dump records what the GPU worker read, so its input is right), not reported by
synchronization validation (at 10 fps, where the dark frames do not appear either), and unchanged with
`VITASHARP_SCENE_BREAKS=strict`, `VITASHARP_ASYNC_PIPELINES=0`, `VITASHARP_ASYNC_SHADERS=0`, `VITASHARP_VERTEX_CACHE=0`,
writebacks off, rasterization-order access off (the merge now also runs with by-region barriers, so desktops can replay
that path), a barrier between merged draws, at most two draws per merged pass (5/235), visibility queries recorded
inside the pass (they had ended it mid-draw: fixed), present semaphores and blit barrier fixed, or a BeginScene wait on
the display buffer's sync object (tried, not kept). A phone-side fault that grows with the frame rate; the merge stays
off by default until it is found. Next: read back the rendered lighting buffer (0x60A9FEC0, a 720x408 64-bit surface
alternating with a 32-bit one at the same address every frame) on the phone each frame to see which pass loses it.

**Audio references** (desktop guest dumps, same scenes, `vitasharp-perf audio-check`): F1 2011 race main port 326 s,
2 gaps, **221 clicks** (phone 245: F1's clicks are its own sound, not an emulator defect); Devious Dungeon 147 s, 2 gaps,
**0 clicks** (phone 204-270). Devious Dungeon's clicks are made by the guest: FMOD mixes through SceNgs on three threads
pinned to one core (mixer 2.8-4.4 ms of CPU per frame on the phone) while the Unity main thread takes 20 ms per frame;
the next step is the NGS voice-buffer timing when the mixer is late. God of War's desktop run wrote no WAV (it starts
through a LoadExec; to retry).

**JIT branch (perf/a64-regalloc 158aec2) on the phone:** `VITASHARP_NATIVE_VERIFY=1` 0 mismatches (Knightin'+ 18.0 M block
runs, Devious Dungeon 11.2 M); Devious Dungeon town 49.3-49.8 fps against 47.2-48.4 with `VITASHARP_NATIVE_A64_NOOPT=cond,stub`.

**Next steps, in order:**
1. Uncharted's dark frames (above); then the merge on by default on Mali (27 -> 35 fps).
2. Devious Dungeon's clicks (SceNgs timing with a late FMOD mixer); movie audio gaps (F1 45, Uncharted 40 against 1-2).
3. F1 2011's race CPU (15-20 fps): simpleperf of the GPU worker and main thread, uniform copies, prepare/record split.
4. Movie pacing (F1's first movie 5.6 s against 4.8 s): the guest player threads.

## Before the first run: what the emulator/device step must verify

1. **Shaders**: no library to load (the translator writes SPIR-V); check that the first shaders of a game become pipelines
   (the `[shadercache] session` line of the log, no `invalid-spirv` verdict in `shaders.tsv`).
2. Install, launch, navigate every screen (portrait), fonts and colours; SAF pickers return (VPK, PUP, driver zip);
   VPK install and firmware install end to end; the Keystore stores the RPCN password.
3. Game process: `surfaceCreated` → renderer → `LoadTitle` → frames on screen; landscape orientation and the
   swapchain extent/transform (the IDENTITY choice); home → back (detach/attach, `Suspend`/`Resume`, audio pause);
   rotation by 180°; leaving the game kills the `:game` process and the library shows the new play time.
4. CPU: the log's `RuntimeReport` lines (Mono, `build mono-aot`, dynamic code supported and compiled true; the
   full-AOT images load, no AOT-related crash at startup); the native backend selected (x64 on the x86_64
   emulator, ARM64 on a phone) and that SELinux lets the memfd/ashmem RX view execute; `--cpu`-equivalent choices from
   Detalhes.
5. Input: on-screen buttons and sticks, front touch on the image, TRÁS rear touch, PS opens the pause menu; a
   Bluetooth/USB controller (hot-plug, right stick axes, analog and digital triggers, Home = PS). A USB/Bluetooth
   keyboard (or `adb shell input keyevent`, the virtual keyboard): arrows/X/C/Z/V/WASD drive the game, P and Home
   open the pause menu, no key stays held after the menu or the IME dialog, numpad 8/2/4/6 (or T/G/F/H) tilt a
   motion game (the log's `Input: keyboard tilt keys drive the Vita's motion sensors` line), volume keys still change
   the volume, typing into a game's IME dialog with the keyboard (Enter confirms) while the soft keyboard stays down,
   a controller and a keyboard together (a gamepad's D-pad auto-repeat must not leave a key held).
6. Logcat tags and priorities (`adb logcat -s VitaSharp VitaSharp-Guest`), the file logs. Session statistics:
   `PERF periodic summary` blocks in `logs/last.log` every 30 s and at each pause but never in logcat; after leaving a
   game through the menu, the full end-of-run report (`Stopping.`, `CPU backend report`, `PERF gpu`, `PERF mobile`,
   `AUDIO summary`, `PERF cpu`) after `Session of ... ends`; a process killed from the recents screen keeps the last
   periodic block; `PERF thread` lines list named threads with non-zero CPU times under Mono (if they are missing,
   Mono does not report per-thread times there). They count from the start of the process; `PERF thread window`
   gives the busiest threads' CPU since the previous report (ms and % of one core), to tell whether a thread (the
   background `JIT precompile`, say) ran during the underruns or lag of the last seconds or only during the loading
   screen. `PERF precompile` gives the blocks the background precompilation translated so far and its slots
   (all the module loads' runs share `CodePrecompiler.BackgroundWorkers` threads translating at once).
7. **Audio**: the log's `Audio:` lines (AAudio on 8.1+, low-latency and exclusive or shared, the device rate and burst;
   AudioTrack on the x86_64 emulator image if it is API 26); sound plays at the right pitch and pace (a 44.1 kHz
   device exercises the resampler), the `AUDIO summary` device line and underruns after a session (a **Gravar tudo**
   recording, whose detailed log has the periodic AUDIO lines); home → back (pause/resume, no burst of stale grains); plugging/unplugging headphones and
   connecting a Bluetooth headset during a game ("reopening the output", sound continues on the new device, at its
   rate); writes before `requestStart` (priming) are accepted by AAudio.
8. **Video**: SceAvcdec/SceVideodec games and SceAvPlayer movies (an intro movie, F1 2011's): the log's
   `MediaCodec: H.264 with <decoder>` and output-format lines; frames correct (no green/garbled chroma: the
   `getOutputImage` plane strides and the crop), the fallback to `c2.android.avc.decoder` when a hardware decoder fails
   (`MediaCodec: ... failed`), movie sound (AAC through MediaCodec) in sync; on the x86_64 emulator only the software
   decoder exists. **SceAudiodec MP3** (no game known yet): if one turns up, the log's `sceAudiodec: MP3 through
   MediaCodec <decoder>` line, every `sceAudiodecDecode` returning a full 1152/576-sample frame and clean sound.
9. **GPU drivers** on an Adreno phone: the APK has `lib/arm64-v8a/libadrenotools.so` and the four hooks (when
   `build/build-android-adrenotools.ps1` or `.sh` ran) and they are extracted to the native library directory
   (`extractNativeLibs`); install a Turnip package (K11MCH1/AdrenoToolsDrivers or Mesa Turnip releases) from "Driver da
   GPU", select it, start a game: the log's `Vulkan driver: ... via libadrenotools` line, the capability block shows
   Turnip (`TurnipDriver` quirk, none of the blob quirks); BCeNabler on a stock driver without BCn (`BCeNabler:` line);
   file redirect and turbo; change the driver while a game runs and accept the restart (the `:game` process is killed,
   the game starts again with the new driver); a Mali phone uses the system loader. The quirk table on Adreno/Mali
   ([mobile GPU notes](../notes/mobile-gpu.md)).
10. **Renderer paths** ([mobile renderer notes](../notes/mobile-renderer.md)): the capability block's `RenderPasses`
    line (proprietary Adreno/Mali/PowerVR drivers and every device without Vulkan 1.3 dynamic rendering render with
    render passes; `VITASHARP_GPU_QUIRKS=-RenderPasses` tries dynamic rendering on a 1.3 driver); an Adreno 6xx on an
    old driver (Vulkan 1.1) boots instead of "No Vulkan 1.1 capable device", with `StaticExtendedDynamicState` and
    `StaticDepthBiasEnable`; the `[texcache] BC/PVRTC textures are transcoded to ASTC 4x4` line and the ASTC part of
    `PERF mobile` (levels encoded, M texels/s, memory/disk hits) after a session, BC games look as on desktop (no
    blocky or discoloured textures, BC4/BC5 normal maps lit correctly), a second start of the same game hits the disk
    cache (`<data>/shadercache/titles/<TITLEID>/astc`, at most 512 MB, `VITASHARP_ASTC_CACHE_MB`); `PERF gpu`'s
    renderings per scene and hoisted breaks, and the tile load/store counters in the device's profiler (Snapdragon
    Profiler / Arm Performance Studio: fewer GMEM loads and stores per frame than with `VITASHARP_SCENE_BREAKS=strict`).
11. **Motion sensors and cameras** ([above](#motion-sensors-and-cameras)): the log's `Motion:` line at start
    (`Sensores do celular`), then (with `VITASHARP_IDLE_SAVINGS=1`, once the game samples and not before)
    `phone sensors registered (<accelerometer>,
    <gyroscope>, rotation 90, magnetometer off)` and `phone sensors drive the Vita's motion sensors`. Axes, in a SceMotion game (Tearaway,
    Invizimals; also Devious Dungeon, God of War, Killzone import SceMotion): phone flat on the table = the game's at-rest
    view; raising the screen's top edge, lowering its right edge and turning the phone flat on the table each move the
    game the way a Vita would (not mirrored or swapped), the same after turning the phone over (ROTATION_270; the
    `Display rotation 270 degrees` line); no drift while still. Pause menu > Recentralizar movimento (`Motion: re-centred`
    line) makes the held pose the flat one; Controles > Movimento > Desligado keeps the game at rest; Giroscópio do
    controle with a DualShock 4/DualSense on Android 12+ (`controller '<name>' registered`; check its axes the same
    way, the mapping is the desktop's SDL one, unverified on Android's kernel drivers); the listeners stop in the
    background (no `sensors` thread CPU in a profiler while paused) and resume. Camera, in Tearaway or Invizimals' AR
    mode: the permission dialog appears on the first camera start, not at app start; allowed: `Camera: ... -> front
    camera <id> 640x480 YUV_420_888, fps 30-30` and `Camera: first frame` lines, the image upright (not rotated or
    upside down, both landscape directions), the front camera for the Vita's front camera and the back one for the back,
    colours right (not green/pink: the chroma planes and their pixel stride), the frame rate the game asked for; a
    sensor switch in Tearaway reuses or reopens the capture without errors; home and back to the game reopens the
    camera; denied (and on a second start): grey frames, no crash, no new dialog.

## Stack

- **.NET MAUI** for the app shell, reusing `VitaSharp.Core` and the Vulkan renderer; the game view is a native
  activity with a SurfaceView hosting the Vulkan swapchain.
- **Declarative C#, no XAML**: [MauiReactor](https://github.com/adospace/reactorui-maui) 4 (MVU components written
  in C#). Existing/community libraries only; no custom UI framework.
- **Own visual style, not Material**: dark surfaces, one blue accent (#6E9BFF), rounded cards, Sora for headings and
  Inter for text.
- **Input**: the platform-neutral model in `src/VitaSharp.Core/Input` (profiles, mapping, deadzone, touch layers)
  is shared with the desktop controller screen ([notes](../notes/controller-config.md)).
- **CPU**: the native ARM64 JIT, picked automatically on ARM64 ([notes](../notes/native-jit.md)).

### In game (landscape)

<img src="screens/jogo.png" width="640" alt="Game with on-screen controls">

The 960×544 image is scaled to the screen height and centred. Translucent controls sit over the side margins: L/R in
the corners, D-pad and left stick on the left, face buttons and right stick on the right, SELECT/PS/START at the
bottom, a rear-touch toggle (TRÁS) and along the top the controls button (left), the FPS counter (centre) and the pause chip (right). Pressed controls switch to the accent
colour. A trophy unlock shows a toast ("Troféu desbloqueado", name and grade) at the top right. In a game started on
its own (no shell running) the PS button opens the pause menu.

### Sistema do Vita (landscape)

<img src="screens/sistema.png" width="640" alt="The firmware's shell running full screen">

"Sistema do Vita" boots the installed firmware's own `vs0:vsh/shell/shell.self` full screen
([system apps notes](../notes/system-apps.md)). The home screen, LiveArea and system apps are the firmware's, drawn
by the emulator; the app never redraws or imitates them. Only the app's chrome sits around it: the PS button (it
reaches the shell like the console's: a running game goes to its LiveArea), the FPS/pause bar and the back gesture
for the menu. Touches on the image are the front touch screen.

## Files

- [`mockups/`](mockups): standalone HTML for each screen (open in a browser).
- [`screens/`](screens): PNG renders of the mockups (2× scale), made with `build/render-android-mockups.ps1` (Windows) or `build/render-android-mockups.sh` (Linux/macOS)
  (headless Edge, the centred phone frame cropped out).
