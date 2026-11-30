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
  noise-filled or after one (`noise` + `history`), refused by ours / by FFmpeg, superframes over the tolerance, worst max and RMS (LSB), worst superframe, verdict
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

## Polarity, noise and overlap: what is not compared sample by sample

- **Polarity.** FFmpeg's output is ours negated, on every superframe (least-squares gain −1.0000 on random
  superframes; the "32849 LSB" difference first seen at 12 kHz was this). The bitstream fixes the spectrum, not the
  sign convention of the inverse MDCT: LibAtrac9's (reverse engineered from Sony's decoder; Vita3K plays the same) and
  `av_tx`'s differ by a sign, an inversion that is inaudible on its own. The comparison is up to that sign
  (`Atrac9Reference.ReferenceScale` = −32768). Which of the two is Sony's is open: it needs PCM from Sony's decoder
  (the Vita, or `at9tool`) for one stream.
- **Noise.** Band-extension modes 0 and 1 fill high bins with pseudo-random noise: ours with the codec's xorshift
  seeded from the scale factors (LibAtrac9), FFmpeg with its own Gaussian generator. Same scale factors, different
  samples: such superframes are reported as `noise` and not held to the tolerance.
- **Overlap.** The superframe after a noise-filled or refused one starts from a different MDCT overlap in each
  decoder: reported as `history`, not held to the tolerance.
- **Validation.** On random bits our decoder refuses far more superframes than FFmpeg (it checks the gradient start
  unit, the band-extension data length and reads past the frame; FFmpeg reads zeros past the end) and FFmpeg refuses
  superframe index 1 (two frames per superframe; real streams use 0 or 2). Neither matters for streams an encoder
  wrote.
- **Open.** On random superframes 0 to 18% of the ones both decode (per configuration, the most in stereo) still
  differ beyond the tolerance, all with extreme parameters (scale factors near 31 with high precisions, fine
  precision, mode-0 gradients): not yet explained. Real streams do not reach them (below).

## Result on a real corpus (30/11/2026)

Killzone: Mercenary, the only title of the test data folder with `.at9` files: 402 files, 390 distinct, 885902
superframes, all decoded by both and all within the tolerance (worst max 0.51 LSB, worst RMS 0.32 LSB; no superframe
refused, none noise-filled).

## In the repository: synthetic streams

`Atrac9ReferenceTests` feeds both decoders random superframes under valid configurations (48 kHz stereo and mono,
12 kHz, 24 kHz, 44.1 kHz stereo; one frame per superframe; fixed seeds; a fresh decoder pair per superframe): random
bits reach every coding path the bitstream has, and the superframes both decoders accept are compared within the
tolerance (at least 20 compared per configuration, at most one in four beyond it: the open residual above,
measured 0 to 18% per configuration). No game audio. Skipped (with the reason in the output) when FFmpeg
or its ATRAC9 decoder is missing.

## In the F8 capture: the decoded PCM's hash

`audio_inputs/frames.tsv` has an `out_xxh3` column: the XxHash3 of the PCM each frame decoded to (interleaved 16-bit
little-endian), for `sceAudiodec` and libatrac (`-` for the NGS voices). With the recorded input bytes
(`--capture-files-mb`) the decoder's output can be checked without the game.
