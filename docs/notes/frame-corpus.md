# Frame corpus: renderer regressions from the recorded GPU dumps, without playing

`VitaSharp.Desktop framecorpus` is Dolphin's FifoCI run locally: every GPU dump already recorded (the `gpu.vsgd` of
the F8 "Gravar tudo" captures, or any `.vsgd`) is replayed by `replay-gpu`, the hash of each replayed frame goes into
a table, and the table is set against the previous one. A change in the renderer then shows at once which frames of
which games changed picture, without running any game.

```
VitaSharp.Desktop framecorpus [--corpus=<dir>]... [--baseline=<tsv>] [--out=<dir>] [--runs=N] [--env=K=V]... [--gpu=software|host] [--timeout=S]
VitaSharp.Desktop framecorpus compare <old.tsv> <new.tsv>
```

- `--corpus=<dir>` (repeatable): where the dumps are; `*.vsgd` in the folder and two levels below it (a capture folder
  each). Default: `<data>/captures`. A `.vsgd` file can be given too.
- `--out=<dir>`: the tables (default `%LOCALAPPDATA%\VitaSharpTools\frame-corpus`, `~/.local/share/VitaSharpTools/frame-corpus`
  on Linux, `~/Library/Application Support/VitaSharpTools/frame-corpus` on macOS). One table per run,
  `<yyyyMMdd-HHmmss>.tsv`.
- `--baseline=<tsv>`: the table to compare with (default: the newest one in `--out`). Without one, the run is the
  baseline.
- `--runs=N` (default 2): each dump is replayed N times; a frame whose hash differs between the runs of the same build
  is marked unstable (`stable` 0) and left out of every comparison.
- `--env=K=V`: passed to `replay-gpu` (a renderer switch to try, as in `replay-gpu --env=`).
- `--gpu=host`: replay on the machine's GPU instead of a software device (not comparable across machines or drivers).

Exit code: 0 when every compared frame is the same (or the run is the baseline), 1 when a frame changed, is missing
or is new in a dump of the baseline, or a replay failed, 2 when no software Vulkan device is found.

## Determinism: a software device

The replays run on a software Vulkan device, so the same build gives the same pixels on every run and on every
machine with the same driver: Windows uses SwiftShader as Microsoft Edge or Google Chrome ship it
(`vk_swiftshader.dll`, loaded directly; else Mesa lavapipe unpacked in `%LOCALAPPDATA%\VitaSharpTools\mesa\<version>\x64`),
Linux uses Mesa lavapipe (`sudo apt install mesa-vulkan-drivers libvulkan1`), macOS needs `VK_DRIVER_FILES` pointing at a
SwiftShader or lavapipe ICD manifest. A device given in `VK_DRIVER_FILES` / `VK_ICD_FILENAMES` / `VITASHARP_VULKAN_LIB` is
used as it is. The table's first line names the device; comparing tables of two devices prints a note.
`replay-gpu` already keeps shaders synchronous by default (`--async-shaders=off`), which the hashes need.

## The table

```
# framecorpus 2026-11-30 12:00:00; device SwiftShader (vk_swiftshader.dll); runs 2
title	dump	dump_xxh3	frame	hash	stable	as_recorded
PCSB01240	PCSB01240_20261128_101010_tudo/gpu.vsgd	0d3c...	1234	9a1f...	1	size
```

- `dump`: the path inside the corpus folder; `dump_xxh3` the hash of the dump file (a dump file that changed is
  listed apart, its frames are not compared).
- `frame`: the replay's `frame_N.png` number, which is the recording's present number.
- `hash`: XxHash3 of the frame's size and the red, green and blue of every pixel (`Core/Capture/FrameHash.cs`; alpha is
  left out). Frame -1 with `replay-failed`: the replay did not end well.
- `as_recorded`: the frame set against the capture's `frames.tsv` (below): `yes`/`no` when the recording kept the
  picture at the replay's size, `size` when it kept it smaller (frames.vsfr is downscaled to fit 480x272), `-` when the
  capture has no such frame.

Only hashes are kept: the replayed frames go to a temporary folder that is deleted after each dump. The tables stay
outside the repository and the CI (they come from the user's games); the tests use a synthetic dump.

## frames.tsv in the F8 capture

The capture's analysis (`report.txt`) writes `frames.tsv` next to it: one line per presented picture of
`frames.vsfr` (present, flip, pre-roll, width, height, hash), and the report says
`gpu dump frames: N, presented hashes in frames.tsv (xxh3 per present: P pictures, D of them frames of the dump)`.
It is what the player saw, by present number, so a replay of the dump on another build (`framecorpus`'s
`as_recorded`) can be set against it.

## Tests

`tests/VitaSharp.Tests/FrameCorpusTests.cs`: the hash (alpha left out, every colour and the size seen), frames.tsv
read back, the report line, the comparison (changed, missing, new, unstable, replaced and new dumps, a different
device), the table read back; on the software device: a synthetic capture's analysis writes frames.tsv, and
`framecorpus` over a corpus with that capture is the baseline (2 runs, every frame stable), the same on a second run
(exit 0) and lists the changed frames (exit 1) when a renderer switch (`VITASHARP_DEBUG_TEX0=hash`) paints the scene's
fragment program one colour.
