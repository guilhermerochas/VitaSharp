# Shader corpus: every GXP program of the installed titles, with a static verdict

`VitaSharp.Desktop shadercorpus` translates every GXP program (SceGxmProgram) of every installed title and gives each
one a verdict, so a change to the USSE translator shows which programs of which games it made worse, without playing.
It is the static half of "find errors without playing" (work plan, "Testes de regressão", item 1); executing the
translated programs against a reference interpreter is a later step.

## Data rules

The programs are the studios' work. The tool reads them from the user's own installed copies and writes **only hashes,
title IDs and verdicts**, into a folder outside the repository. Nothing from it goes into git, CI or off the machine.
The tests in the repository (`ShaderCorpusTests`) use synthetic programs written for them. A failure the corpus finds
becomes a synthetic test that recreates only the pattern of the error.

## Running it

```
VitaSharp.Desktop --data=<data folder> shadercorpus [--out=<table.tsv>] [--keep-gxp]
VitaSharp.Desktop shadercorpus compare <old.tsv> <new.tsv>
```

- The data folder is read only (`--data=` or `VITASHARP_DATA`; without either, the user's data folder). The titles are
  the entries of the application folders of the firmware's layout (`FirmwareLayout`): `vs0:app`, `ux0:app`,
  `gro0:app`, `ux0:patch`, `grw0:patch`. Each title's files are scanned by `GxpScanner` (loose `.gxp`, programs
  linked into the executable and modules after decryption, programs stored uncompressed in the game's archives).
- Each program is translated with neutral hints (as `shadertest` does) and the module the translator writes is
  checked with `spirv-val`, when it is in `VULKAN_SDK` or on the PATH (see [development.md](../development.md) for each OS);
  without it the modules are taken as they are, and the command says so. Only a program the translator writes no module for
  (`needs-glsl`) has its GLSL compiled with shaderc.
- `--keep-gxp` also keeps each distinct program as `gxp/<hash>.gxp` next to the table (local only, for later steps).
- Run it as heavy work (it compiles a few thousand shaders).

## Where the table is

Default: `VitaSharpTools/shader-corpus/<yyyyMMdd-HHmmss>.tsv` under the local application data folder:

| OS | Folder |
|---|---|
| Windows | `%LOCALAPPDATA%\VitaSharpTools\shader-corpus` |
| Linux | `$XDG_DATA_HOME/VitaSharpTools/shader-corpus` (default `~/.local/share/...`) |
| macOS | `~/Library/Application Support/VitaSharpTools/shader-corpus` |

Next to it, `<name>.summary.tsv` has one line per title (program count and the count of each verdict), the total and
the number of distinct programs (the SDK's programs repeat across games).

Table columns (tab separated, header `title hash stage verdict detail needs-glsl`; a table without the last one still reads): the title folder, the program hash
(`GxpProgram.Hash`, the same hash the renderer, the shader cache and the F8 capture use), `vert`/`frag`, the verdict,
the translator's warnings (sorted, `; `-joined) or the first line of the error, and why the direct path to SPIR-V
(`VITASHARP_SHADER_SPIRV_DIRECT`) still gives the program to the GLSL compiler, per kind of device (`PC`, `Mali`,
`Qualcomm`: `ShaderCorpusTable.DeviceProfiles`); empty when it writes the program itself on all of them. The summary's last
line counts those programs by reason.

## Verdicts (best to worst)

| Verdict | Meaning |
|---|---|
| `ok` | translated without a warning into a module |
| `warning` | compiles, but the translator degraded an operand (unknown register bank, index register past its two, no sampler at an SA...) |
| `unsupported-instruction` | compiles, but an instruction or an encoding of one is not implemented (the translator's `UnsupportedInstructions`: an unhandled opcode, an ALU, VLDST, VBW, VTST or VTSTMSK operation it does not know); the program runs without it |
| `invalid-spirv` | `spirv-val` refuses the module, or the GLSL of a program without one does not compile: the renderer cannot draw with the program |
| `translate-exception` | the translation threw: the draw is dropped |

## Comparing two builds

`shadercorpus compare <old.tsv> <new.tsv>` matches programs by title and hash and prints `WORSE` lines (the verdict got
worse, or it stayed `warning`/`unsupported-instruction` with a warning the old table did not have), `better` lines,
and the counts of worse, better, new and gone programs. Exit code 2 when anything got worse, 0 otherwise.

## The F8 capture's table (shaders.tsv)

Every F8 capture ("Gravar tudo", desktop and Android) writes `shaders.tsv` in the same format: every distinct program
the session registered (`GxmProgramInfo.DistinctPrograms`, one line per program content, whatever the addresses it
was registered at), translated again with the same neutral hints and verdicts, under the title ID of the session
(`NOTITLE` without one). Like the corpus it holds only hashes, verdicts and the translator's warnings, so it can go
with a public report. So a capture compares directly with a corpus table of the same build or another:

```
VitaSharp.Desktop shadercorpus compare <corpus.tsv> <capture>/shaders.tsv
```

Programs of the corpus the session did not use are counted as `gone`; programs the session registered that the
corpus does not have (built or decompressed at run time) as `new`.

- The GLSL is checked by a shaderc compiler of the capture's own (`ShaderCompiler.ForChecks`: no disk cache, left out
  of the PERF shaderc counters and of the input-wait monitor). A front-end without one writes the table with
  `SPIR-V not checked` (no `invalid-spirv` verdict).
- `session.txt` has the line `shaders: shaders.tsv N distinct programs (<count per verdict>), SPIR-V checked, <ms>`;
  when the window closes while saving, the table holds what was evaluated so far and the line says `cut short`.
- `report.txt` has a "Shaders" section: the count per verdict, then the programs that are not `ok`, the worst verdict
  first, up to 20 per verdict (`ShaderCorpusTable.ReportListMax`). Its second line counts the programs that need the GLSL
  compiler, by reason (in a capture: with the generator options of the process, not of each kind of device).
- The tests (`ShaderCaptureTableTests`) register synthetic programs and check the table, the comparison and the report.
