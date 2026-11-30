# Audio corpus: ATRAC9 checked against an independent decoder, without playing

Our ATRAC9 decoder (`src/VitaSharp.Core/Hle/Audio/Atrac9`) is a port of LibAtrac9, so comparing it with LibAtrac9
proves nothing. The independent reference is FFmpeg's `atrac9` decoder (`libavcodec/atrac9dec.c`, written separately
from the same reverse engineering), which the build already downloads (`build/FFmpeg.Common.props`: the BtbN LGPL
shared builds; their `avcodec` has the decoder, checked in the Windows and Linux packages). `Atrac9Reference` decodes
every superframe both ways and measures the difference per superframe in 16-bit steps (LSB): the largest
|ours − FFmpeg| and the RMS.

```
VitaSharp.Desktop audiocorpus [--out=<table.tsv>]
```

- Scans every `.at9` (RIFF WAVE, WAVEFORMATEXTENSIBLE with the ATRAC9 sub-format) of every installed title of the data
  folder (`--data` / `VITASHARP_DATA`, read only; titles from `FirmwareLayout`, as `shadercorpus`), once per distinct
  file. Encrypted or other files are counted as "not readable" and skipped.
- Table (default `%LOCALAPPDATA%\VitaSharpTools\audio-corpus\<yyyyMMdd-HHmmss>.tsv`, `~/.local/share/...` on Linux,
  `~/Library/Application Support/...` on macOS): title, XxHash3 of the file, configuration, superframes, compared,
  refused by ours / by FFmpeg, superframes over the tolerance, worst max and RMS (LSB), worst superframe, verdict
  (`ok`, `differs`, `refused`). The audio is the game's: the table names files by hash only, never by path or content.
- Exit code: 0 when every file is within the tolerance, 1 when a file differs, 2 when FFmpeg or its ATRAC9 decoder is
  missing.

## Tolerance: ATRAC9 is deterministic, but not bit-exact between decoders

Sony publishes no ATRAC9 specification nor conformance streams. The bitstream fixes the quantised spectrum exactly,
but the PCM comes out of a floating-point inverse MDCT and window (LibAtrac9 in double, FFmpeg in float through
`av_tx`): each decoder is deterministic, two correct ones are not bit-exact with each other, as for every MDCT codec.
The bound is the one ISO/IEC 11172-4 (MPEG-1 audio conformance) sets for a "full accuracy" decoder: RMS of the
difference at most 2^-15/√12 of full scale and no sample off by more than 2^-14. In 16-bit steps that is RMS ≤ 0.289
and max ≤ 2; our decoder also rounds to 16 bits and the float reference does not (uniform, RMS 0.289, at most 0.5),
so the limits are RMS ≤ 0.578 and max ≤ 2.5 LSB (`Atrac9Reference.MaxRmsError`, `MaxAbsError`). A wrong band, scale
factor, stereo or band-extension decision is hundreds to thousands of LSB.

## In the repository: synthetic streams

`Atrac9ReferenceTests` feeds both decoders random superframes under valid configurations (48 kHz stereo and mono,
12 kHz, 44.1 kHz; fixed seeds): random bits reach every coding path the bitstream has, and the superframes both
decoders accept are compared within the tolerance. No game audio. Skipped (with the reason in the output) when FFmpeg
or its ATRAC9 decoder is missing.

## In the F8 capture: the decoded PCM's hash

`audio_inputs/frames.tsv` has an `out_xxh3` column: the XxHash3 of the PCM each frame decoded to (interleaved 16-bit
little-endian), for `sceAudiodec` and libatrac (`-` for the NGS voices). With the recorded input bytes
(`--capture-files-mb`) the decoder's output can be checked without the game.
