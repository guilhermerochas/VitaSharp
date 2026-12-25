# The renderer's own shaders

The shaders that are not translated from a game (MSAA load, depth pack/unpack/resample, rotated present, NaN scan,
stencil scale, the GE rasterizer, the GPU bench's discard) are SPIR-V files embedded in `VitaSharp.Renderer.Vulkan`
(`Shaders/<name>.<stage>.o0.spv`; `o0`: written without optimisation, the only level there is). `--shaderc-opt`, which
chose another one, is accepted with a warning in the log and does nothing.

- The renderer finds a module by its name and stage (`BuiltinShaders.Load`). A name without a module is an error that
  gives the file's name; nothing is compiled at run time (the emulator has no shader compiler).
- Two sets of parameters with the same GLSL share a name: the 2X depth pack in a 4-sample image uses the modules of the
  2-sample one.
- The session line and the F8 report say `built-in shaders: N from the embedded SPIR-V, M missing`.

The GLSL is in the same folder, and only there: a text file per shader with the start of its module's name
(`Shaders/<name>.<stage>`), and `DepthShaders.cs` for the depth passes, whose text depends on the sample layout or on a ratio.
No build carries the text files. `BuiltinShadersTests` fails for a `.spv`, or GLSL of the emulator's own, anywhere else.

After a change to the GLSL of one, or a new one in `BuiltinShaders.Variants`, write the files again and commit them:

```sh
build/builtin-shaders.ps1     # Windows
build/builtin-shaders.sh      # Linux, macOS
```

`Shaders/sources.tsv` records the hash of the GLSL each module was written from (line ends do not count).
`BuiltinShadersTests` fails while a source and its recorded hash differ, naming the shader; with the test project's GLSL compiler
(shaderc, `tests/VitaSharp.Tests/GlslCompiler.cs`, development only) on the machine it also compiles every source and compares the bytes.
