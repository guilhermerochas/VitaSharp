using Silk.NET.Vulkan;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Hashing;
using System.Runtime.InteropServices;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Gxm;
using VitaSharp.Core.Gxm.Shader;
using VitaSharp.Core.Util;

namespace VitaSharp.Renderer.Vulkan;

/// <summary>
/// Per-title persistent caches, under &lt;ShaderCacheDir&gt;/titles/&lt;TITLEID&gt;/:
/// <list type="bullet">
/// <item>shaders.pack: (GXP program hash, shader hints, generator version, the values of the generator options that
/// shader's translation read, <see cref="CompilerKey"/>) → translation metadata + SPIR-V, so a known program skips the
/// translation entirely. A new or changed option invalidates only the shaders that read it (see
/// <see cref="ShaderPackKey"/>);</item>
/// <item>pipelines.list: every pipeline the title used (see <see cref="PipelineRecipe"/>: shader identities,
/// fixed-function state, guest vertex attributes/streams), in first-use order. Independent of the generator version.
/// On the next boot a background thread compiles them all before/while the game starts, so the first frames of a
/// scene do not hitch on pipeline compilation;</item>
/// <item>programs.pack: the GXP bytes and hints of every shader the title used, in first-use order
/// (<see cref="ShaderRecipeStore"/>), independent of the generator version. When shaders.pack is stale (generator
/// bump) or partial, the boot rebuild (<see cref="RebuildFromRecipes"/>) retranslates them on the shader workers;</item>
/// <item>vk_&lt;vendor&gt;_&lt;device&gt;.cache: the driver's VkPipelineCache blob (driver-side compiled code), only
/// reused on the same GPU and driver.</item>
/// </list>
/// </summary>
public sealed unsafe partial class VulkanRenderer
{
    /// <summary>Bump when the renderer changes what it puts in pipelines (vertex input layout, fixed-function state).</summary>
    /// <remarks>2: version 1 lists could hold vertex layouts built from shader-pack metadata that had lost the raw
    /// (register-format) attribute sizes, i.e. normalised/float fetches where the shader expects raw integers.
    /// 3: records carry the rasterization sample count (real MSAA).
    /// 4: <see cref="PipelineRecipe"/> records (guest vertex description instead of the resolved Vulkan layout), and
    /// the file is no longer keyed by the generator version. A version 3 list of the current generator is still
    /// prewarmed once (<see cref="ReadLegacyPipelineList"/>) and migrates as the game uses its pipelines.
    /// Version 4 records later took the fetch-pass and tile-word variants in spare flag bits (see
    /// <see cref="PipelineRecipe"/>): no bump, the existing records keep their bytes and keys.</remarks>
    private const uint PipelineFormatVersion = 4;
    private const uint LegacyPipelineFormatVersion = 3;
    /// <summary>Bump when the shader-pack record layout changes (2: vertex inputs carry the raw attribute size/count;
    /// 3: the flags carry the raw colour output component size; 4: shaders keyed by the options their translation
    /// read, with one option record per shader).</summary>
    private const uint ShaderPackFormatVersion = 4;
    /// <summary>Bit 63 of a shader-pack key: set on option records, clear on shader records.</summary>
    private const ulong OptionRecordKeyBit = 1ul << 63;
    private const int OptionRecordSize = 16, ShaderRecordOptionsSize = 16;
    private const uint VkCacheMagic = 0x43505356; // "VSPC"
    private const uint VkCacheFormatVersion = 1;
    private const int VkCacheHeaderSize = 48;
    /// <summary>Save the driver cache after this many newly compiled pipelines (a killed process keeps most of them).</summary>
    private const int SaveEveryPipelines = 96;

    private readonly object _titleLock = new();
    private string? _titleId;
    private string? _vkCachePath;
    private BlobPack? _shaderPack;
    /// <summary>Option records of the shader pack read or written this session, by (program hash, hint key).</summary>
    private readonly ConcurrentDictionary<(ulong, ulong), ShaderPackOptions> _packOptions = new();
    private readonly object _packOptionsLock = new();
    /// <summary>Why the boot found recorded shaders missing from the pack (log line and F8 report), or null.</summary>
    private string? _packCheckSummary;
    private BlobPack? _pipelineList;
    private ShaderRecipeStore? _recipes;
    /// <summary>Records of a version 3 pipelines.list of the current generator (prewarmed once, then migrated).</summary>
    private List<byte[]>? _legacyPipelines;
    private Thread? _prewarmThread;
    private volatile bool _stopPrewarm;
    private readonly object _vkCacheLock = new();
    private bool _vkCacheClosed;
    private int _newPipelines, _saveQueued;

    // statistics (GPU thread unless noted)
    private int _statShaderMemHits, _statShaderPackHits, _statShaderMisses, _statPrewarmUsed, _statGpuPipelines;
    private long _statShaderTicks, _statGpuPipelineTicks, _statGpuPipelineMaxTicks;
    private int _statPrewarmed, _statPrewarmModules; // prewarm thread

    // frames whose GPU-thread work included shader translation/compilation or pipeline compilation (hitches)
    private const double HitchMs = 4;
    private long _frameStallTicks, _statWorstFrameStallTicks, _statPipelineWaitTicks;
    private int _statHitchFrames, _statLongHitchFrames, _statSevereHitchFrames;
    /// <summary>A stall this long costs a whole 60 Hz frame (a visible hitch rather than a late frame).</summary>
    private const double LongHitchMs = 16.7;
    /// <summary>A stall this long loses more than a whole 30 Hz frame: the hitch a player sees in any game.</summary>
    private const double SevereHitchMs = 50;

    /// <summary>Translation and driver time of the session and of the stalled frames (session line, stall lines
    /// and F8 renderer description).</summary>
    private readonly ShaderPathTimes _shaderPath = new(LongHitchMs);

    /// <summary>The shader path's times so far (tests, diagnostics).</summary>
    internal ShaderPathTimes ShaderPath => _shaderPath;

    private static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

    /// <summary>What the prefetch could not foresee: pipelines the GPU thread had to build (or link) itself, by the first
    /// variant that applies to the key (tile-word attachment, fetch pass, integer view, multisampled, other).</summary>
    private readonly int[] _statGpuPipelineKinds = new int[5];

    private void NoteGpuThreadPipelineKind(in PipelineKey key)
    {
        int kind = key.TileWord1 != 0 ? 0 : key.InputPass || key.Interlock ? 1 : IsUintFormat(key.ColorFormat) ? 2 : key.Samples != SampleCountFlags.Count1Bit ? 3 : 4;
        _statGpuPipelineKinds[kind]++;
    }

    /// <summary>GPU thread: built-in pipelines (fixed shaders of their own: MSAA load, depth unpack/pack/resample, memory
    /// order, shell overlay) built on first use, with their shader compiles; counted as frame stall like a draw's.</summary>
    private int _statBuiltinPipelines;
    private long _statBuiltinTicks, _statBuiltinMaxTicks;

    private void NoteBuiltinPipeline(long startTicks, string what)
    {
        long ticks = Stopwatch.GetTimestamp() - startTicks;
        Log.Info($"[shadercache] present {_presentCount}: built-in {what} pipeline built on the GPU thread in {Ms(ticks):F1} ms");
        _statBuiltinPipelines++;
        _statBuiltinTicks += ticks;
        _statBuiltinMaxTicks = Math.Max(_statBuiltinMaxTicks, ticks);
        _frameStallTicks += ticks;
    }

    private void NoteShaderTime(long ticks)
    {
        _statShaderTicks += ticks;
        _frameStallTicks += ticks;
    }

    /// <summary>What stalled the current frame (GPU thread; the shaders and pipelines that took at least 5 ms, at most
    /// 6), printed with the frame's stall line so a log or capture names them: new to this title (translated now), or
    /// known (from the pack, the program-load prefetch, a worker's queue).</summary>
    private readonly List<string> _frameStallWhat = new();

    private void NoteStallWhat(string what, long ticks)
    {
        if (Ms(ticks) >= 5 && _frameStallWhat.Count < 6)
        {
            _frameStallWhat.Add(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{what} {Ms(ticks):F0} ms"));
        }
    }

    private static string ShaderName(GxpProgram program, ulong hintKey) => $"{(program.IsVertex ? "vs" : "fs")} {program.Hash:X16}/{hintKey:X16}";

    private static string PipelineName(in PipelineKey key) =>
        $"pipeline {key.ColorFormat} x{(int)key.Samples}{(key.TileWord1 != 0 ? " tile-word" : "")}{(key.InputPass ? " fetch-pass" : "")}{(key.Interlock ? " interlock" : "")}{(key.Static != 0 ? " static-state" : "")}";

    /// <summary>Called once per presented frame (GPU thread): counts frames stalled by shader/pipeline work.</summary>
    private void EndFrameStallStats()
    {
        if (_frameStallTicks == 0)
        {
            _frameStallWhat.Clear();
            return;
        }

        if (Ms(_frameStallTicks) >= HitchMs)
        {
            _statHitchFrames++;
        }

        if (Ms(_frameStallTicks) >= LongHitchMs)
        {
            _statLongHitchFrames++;
        }

        if (Ms(_frameStallTicks) >= SevereHitchMs)
        {
            _statSevereHitchFrames++;
            Log.Info($"[shadercache] present {_presentCount}: stalled {Ms(_frameStallTicks):F0} ms by shader/pipeline work"
                + (_frameStallWhat.Count > 0 ? ": " + string.Join(", ", _frameStallWhat) : "")
                + $" [{_shaderPath.DescribeFrame(_frameStallTicks)}]");
        }

        if (_frameStallTicks > _statWorstFrameStallTicks)
        {
            _statWorstFrameStallTicks = _frameStallTicks;
        }

        _shaderPath.EndFrame(_frameStallTicks);
        _frameStallTicks = 0;
        _frameStallWhat.Clear();
    }

    // =================================================================== title setup

    /// <summary>The title whose caches this renderer opened (<see cref="BeginTitle"/>).</summary>
    public string? TitleId => _titleId;

    public void BeginTitle(string titleId)
    {
        lock (_titleLock)
        {
            if (_titleId != null || _options.ShaderCacheDir == null)
            {
                return;
            }

            _titleId = titleId;
            string safe = string.Concat(titleId.Select(c => char.IsLetterOrDigit(c) || c is '_' or '-' ? c : '_'));
            string dir = Path.Combine(_options.ShaderCacheDir, "titles", safe.Length > 0 ? safe : "unknown");
            try
            {
                Directory.CreateDirectory(dir);
            }
            catch (Exception e)
            {
                Log.Warn($"[shadercache] cannot create {dir}: {e.Message}");
                return;
            }
            OpenAstcCache(dir);

            PhysicalDeviceProperties props = _core.Properties;
            // drivers whose cache UUID does not identify the build (custom Adreno/Turnip drivers): one file per build
            string build = _core.Caps.Has(Core.Gpu.GpuQuirk.PipelineCachePerDriverBuild)
                ? $"_{System.IO.Hashing.XxHash32.HashToUInt32(System.Text.Encoding.UTF8.GetBytes(_core.DriverBuildId)):x8}" : "";
            _vkCachePath = Path.Combine(dir, $"vk_{props.VendorID:x4}_{props.DeviceID:x4}{build}.cache");
            string vkStatus = LoadVkPipelineCache(_vkCachePath, out long vkBytes);

            // debug shader overrides and draw traces need freshly translated shaders: only the driver cache is used then
            if (ShaderGenerator.DebugOverridesActive || _options.TraceDrawsFrame >= 0)
            {
                Log.Info($"[shadercache] {titleId}: shader/pipeline caches bypassed (debug shader overrides or draw trace active); driver cache {vkStatus}");
                // VITASHARP_DEBUG_NAN=draws: every pipeline is an instrumented variant, kept out of the driver cache file
                if (ShaderGenerator.NanDraws)
                {
                    _vkCachePath = null;
                }

                return;
            }
            _shaderPack = BlobPack.Open(Path.Combine(dir, "shaders.pack"), ShaderPackFormatVersion << 16 | (uint)ShaderGenerator.CacheVersion);
            string listPath = Path.Combine(dir, "pipelines.list");
            _legacyPipelines = ReadLegacyPipelineList(listPath);
            _pipelineList = BlobPack.Open(listPath, PipelineFormatVersion << 16);
            _recipes = ShaderRecipeStore.Open(Path.Combine(dir, "programs.pack"));
            List<ShaderRecipe> recipes = _recipes?.Recipes(out _statRecipesCorrupted) ?? [];
            int missing = _shaderPack == null ? 0 : CheckShaderPack(recipes, out _packCheckSummary);
            int shaders = _shaderPack?.Keys().Count(k => (k & OptionRecordKeyBit) == 0) ?? 0, pipelines = _pipelineList?.Count ?? 0, legacy = _legacyPipelines?.Count ?? 0;
            string head = $"[shadercache] {titleId}: driver cache {vkStatus} ({vkBytes / 1024} KB), {shaders} shaders (generator v{ShaderGenerator.CacheVersion}), "
                + $"{recipes.Count} shader recipes and {pipelines} pipelines on record"
                + (legacy > 0 ? $" (+{legacy} in a version {LegacyPipelineFormatVersion} list)" : "")
                + (_statRecipesCorrupted > 0 ? $", {_statRecipesCorrupted} unreadable recipes skipped" : "");
            if (_shaderPack == null || _pipelineList == null)
            {
                Log.Info(head);
                return;
            }
            if (missing > 0 && s_rebuildEnabled)
            {
                // stale (generator bump) or partial shader pack: rebuild from the recipes. With background compilation
                // off it runs now, behind the boot (the guest has not started yet), instead of during gameplay
                bool sync = !_asyncShaders;
                Log.Info($"{head}; {missing} shaders missing from the shader pack ({_packCheckSummary}): rebuilding " + (sync ? "before the game starts (background compilation is off)" : "in the background"));
                _rebuildActive = true;
                // the translator's JIT first, as with a complete pack: a shader the game needs before the rebuild reaches it
                // is translated by the GPU thread (ShaderJob.RunOrWait), and the first translation of a process costs 42-55 ms
                _prewarmThread = new Thread(() =>
                {
                    WarmTranslator(recipes);
                    RebuildFromRecipes(recipes, missing, sync);
                })
                {
                    Name = "Shader rebuild",
                    IsBackground = true,
                };
                _prewarmThread.Start();
                if (sync)
                {
                    _prewarmThread.Join();
                }

                return;
            }
            if (pipelines + legacy == 0)
            {
                Log.Info(head + " - first run, nothing to prewarm");
                // recorded shaders but no pipeline to prewarm (a lost or reset pipelines.list): the game will still translate
                // the shaders it meets that are not in the pack, so the translator is warmed up all the same
                if (recipes.Count > 0)
                {
                    _prewarmThread = new Thread(() =>
                    {
                        HostThreads.LowerCurrent(ThreadPriority.BelowNormal);
                        WarmTranslator(recipes);
                    })
                    {
                        Name = "Shader prewarm",
                        IsBackground = true,
                        Priority = ThreadPriority.BelowNormal,
                    };
                    _prewarmThread.Start();
                }

                return;
            }
            _prewarmThread = new Thread(() =>
            {
                HostThreads.LowerCurrent(ThreadPriority.BelowNormal);
                WarmTranslator(recipes);
                Prewarm(head);
            })
            {
                Name = "Shader prewarm",
                IsBackground = true,
                Priority = ThreadPriority.BelowNormal,
            };
            _prewarmThread.Start();
        }
    }

    /// <summary>The records of a version 3 pipelines.list written by the current generator (its resolved vertex layouts
    /// are still valid), or null. The file is then reset to the version 4 format by the caller.</summary>
    private static List<byte[]>? ReadLegacyPipelineList(string path)
    {
        uint legacy = LegacyPipelineFormatVersion << 16 | (uint)ShaderGenerator.CacheVersion;
        if (BlobPack.PeekVersion(path) != legacy)
        {
            return null;
        }

        using var old = BlobPack.Open(path, legacy);
        if (old == null || old.IsReadOnly)
        {
            return null; // (in use by another session: leave it alone)
        }

        var list = new List<byte[]>();
        foreach (ulong k in old.Keys())
        {
            if (old.TryRead(k) is { } rec)
            {
                list.Add(rec);
            }
        }

        return list;
    }

    /// <summary>GPU thread, first use of a shader in this session: records its program and hints in programs.pack.</summary>
    private void RecordShaderRecipe(GxpProgram program, ulong hintKey, Func<DrawCommand, uint, ShaderHints> hints, DrawCommand d, uint colorFormat)
    {
        ShaderRecipeStore? store = _recipes;
        if (store == null || store.IsReadOnly || store.Has(program.Hash, hintKey))
        {
            return;
        }

        ShaderHints shaderHints = hints(d, colorFormat);
        if (shaderHints.Key() != hintKey)
        {
            Log.WarnOnce("recipe-key", $"[shadercache] shader {program.Hash:X16}: hints do not reproduce the key, not recorded");
            return;
        }
        store.Add(program, hintKey, shaderHints);
    }

    // =================================================================== shader pack

    /// <summary>
    /// Key of a shader in the pack: the program, its hints, and only what changes that shader's SPIR-V besides the
    /// generator version (the pack's own version): the generator options its translation read
    /// (<paramref name="optionMask"/>, <see cref="GeneratedShader.OptionsRead"/>) with their values, and
    /// <see cref="CompilerKey"/>. An option a shader never reads, a GPU quirk that only changes pipeline state (descriptor layout, render
    /// passes) or a new option added to the generator keeps the shader's key, so the pack is not rebuilt for it; a
    /// changed option recompiles the shaders that read it. Ryujinx and yuzu version their disk caches the same way, per
    /// shader. The mask is the union of the options every stored translation of the shader read (its option record):
    /// the set can depend on the values, and the union keeps the key stable across them.
    /// </summary>
    internal static ulong ShaderPackKey(ulong programHash, ulong hintKey, ulong optionMask, ulong optionWord, uint compilerLevel)
    {
        Span<ulong> k = stackalloc ulong[5] { programHash, hintKey, optionMask, optionWord & optionMask, compilerLevel };
        return XxHash64.HashToUInt64(MemoryMarshal.AsBytes(k)) & ~OptionRecordKeyBit;
    }

    /// <summary>Key of a shader's option record (<see cref="ShaderPackOptions"/>) in the pack.</summary>
    internal static ulong ShaderOptionRecordKey(ulong programHash, ulong hintKey)
    {
        Span<ulong> k = stackalloc ulong[3] { programHash, hintKey, 0x4F5054494F4E53 }; // "OPTIONS"
        return XxHash64.HashToUInt64(MemoryMarshal.AsBytes(k)) | OptionRecordKeyBit;
    }

    /// <summary>A shader's option record: the union of the options its stored translations read (the key's mask) and
    /// the option word of the last one stored (what changed since, for the log).</summary>
    internal readonly record struct ShaderPackOptions(ulong Mask, ulong LastWord)
    {
        public void Write(Span<byte> record)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(record, Mask);
            BinaryPrimitives.WriteUInt64LittleEndian(record[8..], LastWord);
        }

        public static ShaderPackOptions? Read(byte[]? record) => record is { Length: OptionRecordSize }
            ? new ShaderPackOptions(BinaryPrimitives.ReadUInt64LittleEndian(record), BinaryPrimitives.ReadUInt64LittleEndian(record.AsSpan(8)))
            : null;
    }

    private static uint CompilerLevel => CompilerKey(BuiltinShaders.UsedLevel);

    /// <summary>What wrote a shader, in its pack key. Bit 8 is the translator: the modules older versions compiled from GLSL
    /// have it clear and are never taken for its own. The level changes none of its modules any more; it stays in the key so
    /// that the packs players have remain valid.</summary>
    internal static uint CompilerKey(BuiltinShaderLevel level) => (uint)level | 0x100u;

    /// <summary>The option record of a shader (cached per session), or null when the pack has none.</summary>
    private ShaderPackOptions? PackOptions(BlobPack pack, ulong programHash, ulong hintKey)
    {
        if (_packOptions.TryGetValue((programHash, hintKey), out ShaderPackOptions options))
        {
            return options;
        }

        ShaderPackOptions? read = ShaderPackOptions.Read(pack.TryRead(ShaderOptionRecordKey(programHash, hintKey)));
        if (read is { } found)
        {
            _packOptions.TryAdd((programHash, hintKey), found);
        }

        return read;
    }

    /// <summary>Key of a shader's record under the current options, or null when it was never stored. A fragment
    /// record that predates the pixel-position bit gets it when the program reads those registers
    /// (<see cref="ShaderPackPixelRegisters"/>; <paramref name="pixelRegisterCheck"/> null: not checked now).</summary>
    private ulong? CurrentShaderKey(BlobPack pack, ulong programHash, ulong hintKey, bool vertex, out ShaderPackOptions options, Func<bool?>? pixelRegisterCheck)
    {
        options = default;
        if (PackOptions(pack, programHash, hintKey) is not { } found)
        {
            return null;
        }

        options = found;
        ulong mask = _packPixelRegisters.Mask(pack, programHash, vertex, found.Mask, OptionRecordKeyBit, pixelRegisterCheck);
        return ShaderPackKey(programHash, hintKey, mask, ShaderGenerator.OptionWord(_generatorOptions), CompilerLevel);
    }

    /// <summary>Whether a fragment program reads the pixel-position global registers: one translation without
    /// compilation, under this renderer's options (<see cref="ShaderPackPixelRegisters"/>). The program comes from the
    /// caller or from programs.pack; null when neither has it or the translation fails (then it is rebuilt once).</summary>
    private Func<bool?> PixelRegisterCheck(ulong programHash, GxpProgram? program, Func<ShaderHints>? hints) => () =>
    {
        try
        {
            GxpProgram? source = program;
            if (source == null && _recipes?.ProgramBytes(programHash) is { } bytes)
            {
                source = new GxpProgram(bytes, 0);
            }

            if (source == null)
            {
                return null;
            }

            ShaderHints shaderHints = hints?.Invoke() ?? new ShaderHints([], [], 0x00000000, false, 0);
            GeneratedShader gen = ShaderGenerator.Generate(source, shaderHints, _generatorOptions);
            return (gen.OptionsRead & ShaderOptions.PixelPositionRegisters) != 0;
        }
        catch (Exception e)
        {
            Log.WarnOnce($"pixreg{programHash:X16}", $"[shadercache] shader {programHash:X16}: pixel-register check failed ({e.Message}), rebuilt once");
            return null;
        }
    };

    private readonly ShaderPackPixelRegisters _packPixelRegisters = new();

    /// <summary>Boot check of the recorded shaders against the pack: the number to rebuild, and why (how many were never
    /// stored, and which option changes made the others stale).</summary>
    private int CheckShaderPack(List<ShaderRecipe> recipes, out string? summary)
    {
        summary = null;
        BlobPack pack = _shaderPack!;
        ulong current = ShaderGenerator.OptionWord(_generatorOptions);
        var staleBy = new Dictionary<string, int>();
        int notStored = 0, stale = 0;
        foreach (ShaderRecipe recipe in recipes)
        {
            ulong? key = CurrentShaderKey(pack, recipe.ProgramHash, recipe.HintKey, recipe.Vertex, out ShaderPackOptions options, pixelRegisterCheck: null);
            if (key == null)
            {
                notStored++;
                continue;
            }

            if (pack.Contains(key.Value))
            {
                continue;
            }

            stale++;
            string reason = ShaderOptions.DescribeChanges(options.Mask, options.LastWord, current);
            reason = reason.Length > 0 ? reason : "shader path, shader level or an older variant";
            staleBy[reason] = staleBy.GetValueOrDefault(reason) + 1;
        }
        _statPackNotStored = notStored;
        _statPackStale = stale;
        if (notStored + stale == 0)
        {
            return 0;
        }

        summary = $"{notStored} never stored, {stale} stale"
            + (staleBy.Count > 0 ? " by " + string.Join("; ", staleBy.OrderByDescending(e => e.Value).Select(e => $"{e.Key}: {e.Value}")) : "");
        return notStored + stale;
    }

    private int _statPackNotStored, _statPackStale;

    // record: flags u8 (vertex, uses frag colour, writes depth, attribute fallback, bits 4-5 raw colour output size:
    // 0 none, 1 = 8, 2 = 16, 3 = 32 bits, bits 6-7 TileWord1Use), input count u16 (bit 15: writes memory),
    // inputs (reg u32, location i32, kind u16, components i32, location count i32, raw size i32, raw components i32),
    // then the SPIR-V. Every VertexInputInfo field must round-trip: BuildVertexInput derives the Vulkan vertex formats
    // from them, and a lost raw size turns a raw U8/U16 register-format fetch into a normalised/float one (garbage
    // positions and texture coordinates, only when the shader came from the pack)
    private const int InputRecordSize = 26;

    private void StorePackedShader(ulong programHash, ulong hintKey, GeneratedShader gen, byte[] spv)
    {
        BlobPack? pack = _shaderPack;
        if (pack == null)
        {
            return;
        }

        // the option word of this translation: its own reads as generated, the rest as now
        ulong word = gen.OptionValues | (ShaderGenerator.OptionWord(_generatorOptions) & ~gen.OptionsRead);
        ulong mask;
        lock (_packOptionsLock)
        {
            ShaderPackOptions? old = PackOptions(pack, programHash, hintKey);
            mask = (old?.Mask ?? 0) | gen.OptionsRead;
            if (old is not { } known || known.Mask != mask || (known.LastWord & mask) != (word & mask))
            {
                var options = new ShaderPackOptions(mask, word);
                Span<byte> record = stackalloc byte[OptionRecordSize];
                options.Write(record);
                pack.Replace(ShaderOptionRecordKey(programHash, hintKey), record);
                _packOptions[(programHash, hintKey)] = options;
            }
        }

        _packPixelRegisters.Stored(pack, programHash, gen.IsVertex, gen.OptionsRead, OptionRecordKeyBit);
        int n = gen.VertexInputs.Count;
        byte[] buf = new byte[ShaderRecordOptionsSize + 3 + n * InputRecordSize + spv.Length];
        BinaryPrimitives.WriteUInt64LittleEndian(buf, gen.OptionsRead);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(8), gen.OptionValues);
        Span<byte> body = buf.AsSpan(ShaderRecordOptionsSize);
        body[0] = (byte)((gen.IsVertex ? 1 : 0) | (gen.UsesFragColor ? 2 : 0) | (gen.WritesDepth ? 4 : 0) | (gen.AttributeFallback ? 8 : 0)
            | (gen.RawColorBits switch
            {
                8 => 1,
                16 => 2,
                32 => 3,
                _ => 0
            }) << 4 | ((int)gen.TileWord1 & 3) << 6);
        BinaryPrimitives.WriteUInt16LittleEndian(body[1..], (ushort)(n | (gen.WritesMemory ? 0x8000 : 0) | (gen.FetchesRawWords ? 0x4000 : 0)
            | (gen.InterlockColor ? 0x2000 : 0) | (gen.InterlockEarlyTests ? 0x1000 : 0)));
        int o = 3;
        foreach (VertexInputInfo vertexInputInfo in gen.VertexInputs)
        {
            Span<byte> s = body[o..];
            BinaryPrimitives.WriteUInt32LittleEndian(s, vertexInputInfo.RegIndex);
            BinaryPrimitives.WriteInt32LittleEndian(s[4..], vertexInputInfo.Location);
            BinaryPrimitives.WriteUInt16LittleEndian(s[8..], vertexInputInfo.Kind);
            BinaryPrimitives.WriteInt32LittleEndian(s[10..], vertexInputInfo.Components);
            BinaryPrimitives.WriteInt32LittleEndian(s[14..], vertexInputInfo.LocationCount);
            BinaryPrimitives.WriteInt32LittleEndian(s[18..], vertexInputInfo.RawSize);
            BinaryPrimitives.WriteInt32LittleEndian(s[22..], vertexInputInfo.RawComponents);
            o += InputRecordSize;
        }
        spv.CopyTo(body[o..]);
        pack.Add(ShaderPackKey(programHash, hintKey, mask, word, CompilerLevel), buf);
    }

    /// <summary>Stores the pack record of (<paramref name="programHash"/>, <paramref name="fromHintKey"/>) under
    /// <paramref name="toHintKey"/> as well (same SPIR-V and option record): a draw served the module of hints that
    /// translate to the same shader (<see cref="TryProgramLoadModule"/>). Nothing when the source is not stored under the
    /// current options or the target already is.</summary>
    private void CopyPackedShader(ulong programHash, ulong fromHintKey, ulong toHintKey, bool vertex)
    {
        BlobPack? pack = _shaderPack;
        if (pack == null || pack.IsReadOnly
            || CurrentShaderKey(pack, programHash, fromHintKey, vertex, out ShaderPackOptions options, vertex ? null : PixelRegisterCheck(programHash, null, null)) is not { } fromKey)
        {
            return;
        }

        lock (_packOptionsLock)
        {
            if (PackOptions(pack, programHash, toHintKey) is not null)
            {
                return;
            }

            byte[]? record = pack.TryRead(fromKey);
            if (record == null)
            {
                return;
            }

            Span<byte> optionRecord = stackalloc byte[OptionRecordSize];
            options.Write(optionRecord);
            pack.Replace(ShaderOptionRecordKey(programHash, toHintKey), optionRecord);
            _packOptions[(programHash, toHintKey)] = options;
            ulong mask = _packPixelRegisters.Mask(pack, programHash, vertex, options.Mask, OptionRecordKeyBit, null);
            pack.Add(ShaderPackKey(programHash, toHintKey, mask, ShaderGenerator.OptionWord(_generatorOptions), CompilerLevel), record);
        }
    }

    /// <summary>A packed fragment shader that stores to memory, translated before the option existed
    /// (<see cref="ShaderOptions.EarlyTestsWithStores"/>): its tests run after its stores, so it is translated again.
    /// Every other record stays valid.</summary>
    internal static bool PredatesTestsBeforeStores(bool vertex, bool writesMemory, ulong optionsRead) =>
        !vertex && writesMemory && (optionsRead & ShaderOptions.EarlyTestsWithStores) == 0;

    /// <summary>Whether a SPIR-V module declares the EarlyFragmentTests execution mode.</summary>
    internal static bool SpirvTestsEarly(ReadOnlySpan<byte> spirv)
    {
        const uint OpExecutionMode = 16;
        const uint OpFunction = 54;
        const uint EarlyFragmentTests = 9;
        int offset = 20; // past the header
        while (offset + 4 <= spirv.Length)
        {
            uint word = BinaryPrimitives.ReadUInt32LittleEndian(spirv[offset..]);
            uint opcode = word & 0xFFFF;
            int bytes = (int)(word >> 16) * 4;
            if (bytes == 0 || opcode == OpFunction)
            {
                return false;
            }

            if (opcode == OpExecutionMode && offset + 12 <= spirv.Length && BinaryPrimitives.ReadUInt32LittleEndian(spirv[(offset + 8)..]) == EarlyFragmentTests)
            {
                return true;
            }

            offset += bytes;
        }

        return false;
    }

    /// <summary>The SPIR-V the shader pack has for a program under the current options, or null (the F8 capture's copy of a
    /// shader loaded from the pack).</summary>
    private byte[]? PackedSpirv(GxpProgram program, ulong hintKey, Func<ShaderHints> hints)
    {
        bool vertex = program.IsVertex;
        if (_shaderPack is not { } pack
            || CurrentShaderKey(pack, program.Hash, hintKey, vertex, out _, vertex ? null : PixelRegisterCheck(program.Hash, program, hints)) is not { } key
            || pack.TryRead(key) is not { } record || record.Length < ShaderRecordOptionsSize + 3)
        {
            return null;
        }

        int inputs = BinaryPrimitives.ReadUInt16LittleEndian(record.AsSpan(ShaderRecordOptionsSize + 1)) & 0x0FFF;
        int offset = ShaderRecordOptionsSize + 3 + inputs * InputRecordSize;
        return offset < record.Length ? record[offset..] : null;
    }

    /// <summary>Module + metadata from the shader pack, or null (not stored, corrupted, or no pack).
    /// <paramref name="program"/>/<paramref name="hints"/>: for the pixel-register check of a record that predates it
    /// (else the program comes from programs.pack, with default hints).</summary>
    private ModuleEntry? LoadPackedShader(ulong programHash, ulong hintKey, bool vertex, GxpProgram? program = null, Func<ShaderHints>? hints = null)
    {
        BlobPack? pack = _shaderPack;
        if (pack == null || CurrentShaderKey(pack, programHash, hintKey, vertex, out _, vertex ? null : PixelRegisterCheck(programHash, program, hints)) is not { } key)
        {
            return null;
        }

        byte[]? record = pack.TryRead(key);
        if (record == null || record.Length < ShaderRecordOptionsSize + 3)
        {
            return null;
        }

        // the options the record's translation read must have their current values (else: a key collision)
        ulong read = BinaryPrimitives.ReadUInt64LittleEndian(record);
        if ((BinaryPrimitives.ReadUInt64LittleEndian(record.AsSpan(8)) & read) != (ShaderGenerator.OptionWord(_generatorOptions) & read))
        {
            return null;
        }

        ReadOnlySpan<byte> data = record.AsSpan(ShaderRecordOptionsSize);

        byte flags = data[0];
        if (((flags & 1) != 0) != vertex)
        {
            return null;
        }

        int n = BinaryPrimitives.ReadUInt16LittleEndian(data[1..]);
        bool writesMemory = (n & 0x8000) != 0;
        if (PredatesTestsBeforeStores(vertex, writesMemory, read))
        {
            return null;
        }

        bool fetchesRawWords = (n & 0x4000) != 0;
        bool interlockColor = (n & 0x2000) != 0;
        bool interlockEarlyTests = (n & 0x1000) != 0;
        n &= 0x0FFF;
        int spvOffset = 3 + n * InputRecordSize;
        int spvLength = data.Length - spvOffset;
        if (spvLength < 20 || (spvLength & 3) != 0 || BinaryPrimitives.ReadUInt32LittleEndian(data[spvOffset..]) != 0x07230203)
        {
            return null;
        }

        var gen = new GeneratedShader
        {
            IsVertex = vertex,
            UsesFragColor = (flags & 2) != 0,
            WritesDepth = (flags & 4) != 0,
            AttributeFallback = (flags & 8) != 0,
            RawColorBits = ((flags >> 4) & 3) switch { 1 => 8, 2 => 16, 3 => 32, _ => 0 },
            TileWord1 = (TileWord1Use)((flags >> 6) & 3),
            WritesMemory = writesMemory,
            FetchesRawWords = fetchesRawWords,
            InterlockColor = interlockColor,
            InterlockEarlyTests = interlockEarlyTests,
            // what the renderer asks of a shader after its translation (KeepTargetNative, the F8 draw lines)
            OptionsRead = read,
            OptionValues = BinaryPrimitives.ReadUInt64LittleEndian(record.AsSpan(8)) & read,
            TestsEarly = !vertex && writesMemory && SpirvTestsEarly(data.Slice(spvOffset, spvLength)),
        };
        for (int i = 0; i < n; i++)
        {
            ReadOnlySpan<byte> s = data[(3 + i * InputRecordSize)..];
            gen.VertexInputs.Add(new VertexInputInfo(BinaryPrimitives.ReadUInt32LittleEndian(s), BinaryPrimitives.ReadInt32LittleEndian(s[4..]),
                (char)BinaryPrimitives.ReadUInt16LittleEndian(s[8..]), BinaryPrimitives.ReadInt32LittleEndian(s[10..]), BinaryPrimitives.ReadInt32LittleEndian(s[14..]),
                BinaryPrimitives.ReadInt32LittleEndian(s[18..]), BinaryPrimitives.ReadInt32LittleEndian(s[22..])));
        }
        return new ModuleEntry(CreateShaderModule(data.Slice(spvOffset, spvLength)), gen) { Origin = ShaderOrigin.Pack };
    }

    // =================================================================== pipeline list

    /// <summary>GPU thread, first use of a pipeline in this session: records it (no-op when already on record).</summary>
    private void RecordPipeline(in PipelineKey key, VsEntry vs, FsEntry fs, PrimitiveTopology topology)
    {
        BlobPack? list = _pipelineList;
        // every graphics pipeline of a guest draw is recorded, also those of the tile-word attachment and of one-sample
        // fetch passes (VulkanRenderer.TileWord1.cs, VulkanRenderer.SingleFetch.cs): left out, the replay of a dump
        // built its 8 fetch-pass pipelines on the GPU thread in every session
        // the F8 position range variants (VulkanRenderer.ClipZw.cs) exist only while a capture records
        if (list == null || list.IsReadOnly || vs.Vp is not { } vp || fs.Gen == null || StaticEds || vs.PositionRange)
        {
            return;
        }

        // a pixel-interlock pipeline (VulkanRenderer.Interlock.cs) is recorded as a fetch pass without colour: the only
        // fetch-pass key that has none
        byte[] rec = new PipelineRecipe(vs.ProgramHash, vs.HintKey, fs.ProgramHash, fs.HintKey, (int)key.ColorFormat, key.HasColor, key.Blend,
            key.ColorFunc, key.AlphaFunc, key.ColorSrc, key.ColorDst, key.AlphaSrc, key.AlphaDst, key.Mask,
            (byte)topology, (byte)key.Polygon, (byte)key.Samples, fs.Gen.UsesFragColor, (byte)fs.Gen.RawColorBits, vp.Attributes, vp.Streams,
            key.TileWord1, key.InputPass || key.Interlock).Encode();
        list.Add(PipelineRecipe.KeyOf(rec), rec);
    }

    /// <summary>Module of a recorded shader: in memory, being built (waited for / run here), or loaded from the pack;
    /// null when none of these has it.</summary>
    private ModuleEntry? RecordedModule(ulong programHash, ulong hintKey, bool vertex)
    {
        (ulong programHash, ulong hintKey) key = (programHash, hintKey);
        if (_modules.TryGetValue(key, out ModuleEntry? moduleEntry))
        {
            return moduleEntry;
        }

        if (_inflight.TryGetValue(key, out ShaderJob? job))
        {
            return job.RunOrWait(this, byGame: false);
        }

        if (_modules.TryGetValue(key, out moduleEntry))
        {
            return moduleEntry;
        }

        ModuleEntry? loaded = LoadPackedShader(programHash, hintKey, vertex);
        if (loaded == null)
        {
            return null;
        }

        Interlocked.Increment(ref _statPrewarmModules);
        return PublishModule(key, loaded);
    }

    /// <summary>Builds a recorded pipeline into the shared table (background thread). The vertex layout is derived
    /// from the recorded guest attributes and the current vertex shader, exactly like the GPU thread derives it.</summary>
    private SharedBuild BuildRecordedPipeline(PipelineRecipe r, out bool stale)
    {
        stale = false;
        if (StaticEds)
        {
            return SharedBuild.Failed; // recipes carry no depth/stencil state (VulkanRenderer.StaticState.cs)
        }

        ModuleEntry? vsM = RecordedModule(r.VsHash, r.VsHint, true);
        ModuleEntry? fsM = RecordedModule(r.FsHash, r.FsHint, false);
        if (vsM?.Gen == null || fsM?.Gen == null || vsM.Module.Handle == 0 || fsM.Module.Handle == 0 || !vsM.Gen.IsVertex || fsM.Gen.IsVertex)
        {
            return SharedBuild.Failed;
        }
        // the fixed-function state was resolved against these (blend off for framebuffer fetch, integer view for raw outputs)
        if (fsM.Gen.UsesFragColor != r.FsUsesFragColor || fsM.Gen.RawColorBits != r.FsRawColorBits)
        {
            stale = true;
            return SharedBuild.Failed;
        }
        var vs = new VsEntry { Module = vsM.Module, Gen = vsM.Gen, Origin = vsM.Origin, ProgramHash = r.VsHash, HintKey = r.VsHint };
        BuildVertexInput(r.Attributes, r.Streams, vsM.Gen, vs);
        PrimitiveTopology topology = DeviceTopology((PrimitiveTopology)r.Topology);
        var key = new PipelineKey(vs.Module.Handle, fsM.Module.Handle, vs.LayoutHash, (Format)r.AttachFormat, r.HasColor, r.Blend,
            r.ColorFunc, r.AlphaFunc, r.ColorSrc, r.ColorDst, r.AlphaSrc, r.AlphaDst, r.Mask, TopologyClass(topology), (PolygonMode)r.Polygon,
            r.Samples == 0 ? SampleCountFlags.Count1Bit : (SampleCountFlags)r.Samples, TileWord1: r.TileWord1, InputPass: r.InputPass && r.HasColor,
            Interlock: r.InputPass && !r.HasColor, DepthClamp: FragmentDepthClamp(fsM.Gen));
        // whole pipelines also with pipeline libraries: with a cold driver cache, linking the 447 recorded Killzone
        // pipelines from libraries took 51 s on two workers against 20 s whole (docs/notes/pipeline-skip.md)
        return BuildSharedPipeline(key, vs, fsM.Module, topology);
    }

    // =================================================================== prewarm (shader pack up to date)

    /// <summary>
    /// Background thread: loads the modules and compiles the pipelines the title used last time. It only adds to the
    /// shared module/pipeline tables, so the GPU thread never waits for it: a draw that needs a pipeline the
    /// prewarm has not reached yet just compiles it itself (the loser of such a race destroys its copy).
    /// <para>With background compilation on, the shader workers take part (Ryujinx and yuzu build their pipeline
    /// caches on all their compile threads too): this thread reads the records into <see cref="_prewarmJobs"/>, which
    /// the workers serve after the draw-driven queues and the boot rebuild, and works on the queue itself. With a warm
    /// driver cache each pipeline is a cache hit (under 1 ms); after a driver update or with a cleared driver cache
    /// every one is a real compile (60-90 ms on a GTX 1650), and one thread took most of a minute for a few hundred
    /// pipelines while the game, already running, built them itself on its GPU thread.</para>
    /// </summary>
    private void Prewarm(string head)
    {
        var sw = Stopwatch.StartNew();
        int failed = 0;
        bool shared = false;
        try
        {
            foreach (ulong recordKey in _pipelineList!.Keys())
            {
                if (_stopPrewarm || _deviceLost)
                {
                    break;
                }

                byte[]? rec = _pipelineList.TryRead(recordKey);
                PipelineRecipe? r = rec == null ? null : PipelineRecipe.Decode(rec);
                if (r == null)
                {
                    failed++;
                    continue;
                }
                EnqueuePrewarm(r);
            }
            if (_legacyPipelines != null)
            {
                foreach (byte[] rec in _legacyPipelines)
                {
                    EnqueuePrewarm(rec);
                }
            }
            // the workers start on first use; they poll their queues, so a release only saves them the wait
            if (_asyncShaders && !_prewarmJobs.IsEmpty && EnsureShaderWorkers())
            {
                shared = true;
                _workAvailable.Release(_shaderWorkerCount);
            }
            while (RunPrewarmItem())
            {
            }
            // items a worker is still building
            while (Volatile.Read(ref _prewarmPending) > 0 && !_stopPrewarm && !_stopShaderJobs && !_deviceLost)
            {
                Thread.Sleep(2);
            }
        }
        catch (Exception e)
        {
            Log.Warn($"[shadercache] prewarm aborted: {e.Message}");
        }
        _legacyPipelines = null;
        failed += _statPrewarmFailed;
        bool stopped = _stopPrewarm || _stopShaderJobs || _deviceLost;
        Log.Info($"{head}; prewarmed {_statPrewarmed} pipelines ({_statPrewarmModules} shader modules) in {sw.ElapsedMilliseconds} ms"
            + (shared ? $" (with {_shaderWorkerCount} shader workers)" : "")
            + (failed > 0 ? $", {failed} skipped" : "") + (_statPrewarmStale > 0 ? $", {_statPrewarmStale} stale" : "") + (stopped ? " (stopped early)" : ""));
        if (!stopped && _statPrewarmed > 0)
        {
            ScheduleVkCacheSave();
        }
    }

    /// <summary>Recorded pipelines to prewarm: <see cref="PipelineRecipe"/>s, or byte[] version 3 records.</summary>
    private readonly ConcurrentQueue<object> _prewarmJobs = new();
    private int _prewarmPending, _statPrewarmFailed, _statPrewarmStale;
    /// <summary>Tests only (set by reflection): runs before each prewarm item, so a test can hold the prewarm and see
    /// who waits for it (RendererPathsTests, "Carregar o cache de shaders antes de jogar").</summary>
    internal static Action<VulkanRenderer>? PrewarmItemHook { get; set; }

    private void EnqueuePrewarm(object item)
    {
        Interlocked.Increment(ref _bootItemsQueued);
        Interlocked.Increment(ref _prewarmPending);
        _prewarmJobs.Enqueue(item);
    }

    /// <summary>Builds one queued prewarm item (prewarm thread or a shader worker); false when the queue is empty.
    /// After shutdown started the items are dropped.</summary>
    private bool RunPrewarmItem()
    {
        if (!_prewarmJobs.TryDequeue(out object? item))
        {
            return false;
        }

        PrewarmItemHook?.Invoke(this);

        try
        {
            if (_stopPrewarm || _stopShaderJobs || _deviceLost)
            {
                return true;
            }

            if (item is PipelineRecipe r)
            {
                SharedBuild res = BuildRecordedPipeline(r, out bool stale);
                if (res == SharedBuild.Built)
                {
                    Interlocked.Increment(ref _statPrewarmed);
                }
                else if (stale)
                {
                    Interlocked.Increment(ref _statPrewarmStale);
                }
                else if (res == SharedBuild.Failed)
                {
                    Interlocked.Increment(ref _statPrewarmFailed);
                }
            }
            else if (item is byte[] rec && !PrewarmLegacy(rec))
            {
                Interlocked.Increment(ref _statPrewarmFailed);
            }
        }
        catch (Exception e)
        {
            Log.WarnOnce("prewarm-item", $"[shadercache] prewarm item failed: {e.Message}");
        }
        finally
        {
            Interlocked.Decrement(ref _prewarmPending);
            Interlocked.Increment(ref _bootItemsDone);
        }
        return true;
    }

    /// <summary>
    /// Before the prewarm or the boot rebuild, or alone when only the pipelines list is missing: translates one recorded
    /// vertex and one fragment program and drops the result, so the translator's code is compiled by the JIT here and
    /// not when the game first meets a new shader (the first translation of a process took 42-55 ms, the next ones
    /// 0.3-10 ms).
    /// </summary>
    private void WarmTranslator(List<ShaderRecipe> recipes)
    {
        if (_stopPrewarm || _recipes is not { } store)
        {
            return;
        }

        try
        {
            long t0 = Stopwatch.GetTimestamp();
            foreach (bool vertex in (ReadOnlySpan<bool>)[true, false])
            {
                if (recipes.FirstOrDefault(r => r.Vertex == vertex) is not { } r || store.ProgramBytes(r.ProgramHash) is not { } bytes)
                {
                    continue;
                }

                var prog = new GxpProgram(bytes, 0);
                if (prog.IsVertex == vertex)
                {
                    ShaderGenerator.Generate(prog, r.Hints, _generatorOptions);
                }
            }
            Log.Info($"[shadercache] shader translator warmed up in {Ms(Stopwatch.GetTimestamp() - t0):F0} ms (background)");
        }
        catch (Exception e)
        {
            Log.WarnOnce("translator-warm", $"[shadercache] translator warm-up failed: {e.Message}");
        }
    }

    // version 3 record: vs program u64, vs hints u64, fs program u64, fs hints u64, colour format i32, has colour, blend,
    // colour func, alpha func, colour src, colour dst, alpha src, alpha dst, mask, topology, polygon mode (u8 each),
    // binding count u16, attribute count u16, sample count u8, bindings (binding, stride, rate: u32), attributes
    // (location, binding, format, offset: u32)
    private const int LegacyRecordHead = 32 + 4 + 11 + 4 + 1;

    /// <summary>One version 3 record (resolved Vulkan vertex layout): true when built or already there.</summary>
    private bool PrewarmLegacy(byte[] rec)
    {
        if (rec.Length < LegacyRecordHead || StaticEds)
        {
            return false;
        }

        Span<byte> r = rec.AsSpan();
        int nb = BinaryPrimitives.ReadUInt16LittleEndian(r[47..]), na = BinaryPrimitives.ReadUInt16LittleEndian(r[49..]);
        if (rec.Length != LegacyRecordHead + nb * 12 + na * 16)
        {
            return false;
        }

        ModuleEntry? vs = RecordedModule(BinaryPrimitives.ReadUInt64LittleEndian(r), BinaryPrimitives.ReadUInt64LittleEndian(r[8..]), true);
        ModuleEntry? fs = RecordedModule(BinaryPrimitives.ReadUInt64LittleEndian(r[16..]), BinaryPrimitives.ReadUInt64LittleEndian(r[24..]), false);
        if (vs?.Gen == null || fs?.Gen == null || vs.Module.Handle == 0 || fs.Module.Handle == 0)
        {
            return false;
        }

        VertexInputBindingDescription[] bindings = MemoryMarshal.Cast<byte, VertexInputBindingDescription>(r.Slice(LegacyRecordHead, nb * 12)).ToArray();
        VertexInputAttributeDescription[] attrs = MemoryMarshal.Cast<byte, VertexInputAttributeDescription>(r.Slice(LegacyRecordHead + nb * 12, na * 16)).ToArray();
        PrimitiveTopology topology = DeviceTopology((PrimitiveTopology)r[45]);
        var key = new PipelineKey(vs.Module.Handle, fs.Module.Handle, LayoutHash(bindings, attrs), (Format)BinaryPrimitives.ReadInt32LittleEndian(r[32..]),
            r[36] != 0, r[37] != 0, r[38], r[39], r[40], r[41], r[42], r[43], r[44], TopologyClass(topology), (PolygonMode)r[46],
            r[51] == 0 ? SampleCountFlags.Count1Bit : (SampleCountFlags)r[51], DepthClamp: FragmentDepthClamp(fs.Gen));
        var entry = new VsEntry { Module = vs.Module, Gen = vs.Gen, Origin = vs.Origin, Bindings = bindings, Attributes = attrs, LayoutHash = key.VertexLayout };
        SharedBuild res = BuildSharedPipeline(key, entry, fs.Module, topology);
        if (res == SharedBuild.Built)
        {
            Interlocked.Increment(ref _statPrewarmed);
        }

        return res != SharedBuild.Failed;
    }

    // =================================================================== rebuild (shader pack stale or partial)

    /// <summary>VITASHARP_SHADER_REBUILD=0 disables the boot rebuild (a stale shader pack then fills up during gameplay, as before).</summary>
    private static readonly bool s_rebuildEnabled = Environment.GetEnvironmentVariable(EnvVars.ShaderRebuild) is not ("0" or "off" or "false");
    private volatile bool _rebuildActive;
    /// <summary>Rebuild work for the shader workers (<see cref="ShaderJob"/> or <see cref="PipelineRecipe"/>), in
    /// recorded first-use order; served after the draw-driven queues.</summary>
    private readonly ConcurrentQueue<object> _rebuildJobs = new();
    private int _rebuildPending;
    private readonly ManualResetEventSlim _rebuildDone = new();
    private int _statRebuiltShaders, _statRebuiltPipelines, _statRebuildTakenByGame, _statRebuildFailed, _statRebuildStale, _statRecipesCorrupted;
    private string? _rebuildSummary;

    /// <summary>
    /// Boot rebuild after a generator bump (or a partial shader pack): queues every recorded shader and pipeline to the
    /// shader workers in first-use order (each pipeline right after its shaders, then the shaders no pipeline
    /// referenced), waits for them and logs a summary. Gameplay never waits for the rebuild as a whole: a shader the game
    /// needs first is promoted by <see cref="Prefetch"/> or run by the GPU thread itself (the job sits in the
    /// in-flight table, so it is compiled once), and pipelines are claimed like prefetched ones.
    /// </summary>
    private void RebuildFromRecipes(List<ShaderRecipe> recipes, int missing, bool sync)
    {
        var sw = Stopwatch.StartNew();
        int queuedShaders = 0, queuedPipelines = 0, noProgram = 0;
        try
        {
            if (!EnsureShaderWorkers())
            {
                return;
            }

            var byKey = new Dictionary<(ulong, ulong), ShaderRecipe>();
            foreach (ShaderRecipe r in recipes)
            {
                byKey.TryAdd((r.ProgramHash, r.HintKey), r);
            }

            var programs = new Dictionary<ulong, GxpProgram?>();
            var seen = new HashSet<(ulong, ulong)>();
            Volatile.Write(ref _rebuildPending, 1); // released after the last item is queued
            _rebuildDone.Reset();

            void QueueShader(ulong hash, ulong hintKey)
            {
                (ulong hash, ulong hintKey) key = (hash, hintKey);
                if (!seen.Add(key) || _modules.ContainsKey(key) || _inflight.ContainsKey(key))
                {
                    return;
                }

                if (!byKey.TryGetValue(key, out ShaderRecipe? r))
                {
                    return; // no recipe: the pipeline loads it from the pack or is skipped
                }

                if (!programs.TryGetValue(hash, out GxpProgram? prog))
                {
                    byte[]? bytes = _recipes!.ProgramBytes(hash);
                    try
                    {
                        prog = bytes == null ? null : new GxpProgram(bytes, 0);
                    }
                    catch (Exception) // (bytes verified against the hash, but stay defensive)
                    {
                        prog = null;
                    }
                    programs[hash] = prog;
                }
                if (prog == null || prog.IsVertex != r.Vertex)
                {
                    noProgram++;
                    return;
                }
                var job = new ShaderJob(prog, hintKey, r.Hints, rebuild: true);
                if (!_inflight.TryAdd(key, job))
                {
                    return;
                }

                queuedShaders++;
                EnqueueRebuild(job);
            }

            foreach (ulong recordKey in _pipelineList!.Keys())
            {
                if (_stopPrewarm || _stopShaderJobs || _deviceLost)
                {
                    break;
                }

                byte[]? rec = _pipelineList.TryRead(recordKey);
                PipelineRecipe? pipelineRecipe = rec == null ? null : PipelineRecipe.Decode(rec);
                if (pipelineRecipe == null)
                {
                    Interlocked.Increment(ref _statRebuildFailed);
                    continue;
                }
                QueueShader(pipelineRecipe.VsHash, pipelineRecipe.VsHint);
                QueueShader(pipelineRecipe.FsHash, pipelineRecipe.FsHint);
                queuedPipelines++;
                EnqueueRebuild(pipelineRecipe);
            }
            foreach (ShaderRecipe r in recipes)
            {
                if (_stopPrewarm || _stopShaderJobs || _deviceLost)
                {
                    break;
                }

                QueueShader(r.ProgramHash, r.HintKey);
            }
            if (Interlocked.Decrement(ref _rebuildPending) == 0)
            {
                _rebuildDone.Set();
            }

            while (!_rebuildDone.Wait(100))
            {
                if (_stopPrewarm || _stopShaderJobs || _deviceLost)
                {
                    break;
                }
            }
        }
        catch (Exception e)
        {
            Log.Warn($"[shadercache] rebuild aborted: {e.Message}");
        }
        finally
        {
            _rebuildActive = false;
        }
        bool stopped = !_rebuildDone.IsSet;
        _rebuildSummary = $"rebuilt {_statRebuiltShaders} shaders + {_statRebuiltPipelines} pipelines for generator v{ShaderGenerator.CacheVersion} in {sw.Elapsed.TotalSeconds:F1} s on {_shaderWorkers?.Length ?? 0} workers"
            + (sync ? " (before the game started)" : "")
            + $" ({queuedShaders} shaders and {queuedPipelines} pipelines queued, {missing} missing from the pack, {_statRebuildTakenByGame} reached by the game first"
            + (_statRebuildFailed + noProgram > 0 ? $", {_statRebuildFailed + noProgram} unusable" : "") + (_statRebuildStale > 0 ? $", {_statRebuildStale} stale" : "")
            + (stopped ? ", stopped early" : "") + ")";
        Log.Info("[shadercache] " + _rebuildSummary);
        if (!stopped)
        {
            ScheduleVkCacheSave();
        }
    }

    private void EnqueueRebuild(object item)
    {
        Interlocked.Increment(ref _bootItemsQueued);
        Interlocked.Increment(ref _rebuildPending);
        _rebuildJobs.Enqueue(item);
        _workAvailable.Release();
    }

    /// <summary>Worker side of the rebuild queue.</summary>
    private void RunRebuildItem(object item)
    {
        try
        {
            switch (item)
            {
                case ShaderJob sj:
                    if (_stopShaderJobs || _deviceLost)
                    {
                        sj.Cancel(this);
                    }
                    else
                    {
                        sj.TryRun(this); // (no-op when promoted and already run, or taken by the GPU thread)
                    }

                    break;
                case PipelineRecipe pr when !_stopShaderJobs && !_deviceLost:
                    SharedBuild res = BuildRecordedPipeline(pr, out bool stale);
                    if (res == SharedBuild.Built)
                    {
                        Interlocked.Increment(ref _statRebuiltPipelines);
                    }
                    else if (stale)
                    {
                        Interlocked.Increment(ref _statRebuildStale);
                    }
                    else if (res == SharedBuild.Failed)
                    {
                        Interlocked.Increment(ref _statRebuildFailed);
                    }

                    break;
            }
        }
        catch (Exception e)
        {
            Log.WarnOnce("rebuild-item", $"[shader worker] rebuild item failed: {e.Message}");
        }
        finally
        {
            Interlocked.Increment(ref _bootItemsDone);
            if (Interlocked.Decrement(ref _rebuildPending) == 0)
            {
                _rebuildDone.Set();
            }
        }
    }

    /// <summary>Shutdown: drops the queued rebuild work (shader jobs are cancelled, so nobody waits for them).</summary>
    private void DrainRebuildQueue()
    {
        while (_rebuildJobs.TryDequeue(out object? item))
        {
            if (item is ShaderJob sj)
            {
                sj.Cancel(this);
            }

            if (Interlocked.Decrement(ref _rebuildPending) == 0)
            {
                _rebuildDone.Set();
            }
        }
    }

    private void StopPrewarm()
    {
        _stopPrewarm = true;
        _prewarmThread?.Join();
        _prewarmThread = null;
    }

    // =================================================================== driver pipeline cache

    /// <summary>Merges the saved driver cache into <see cref="_vkPipelineCache"/> after checking that it was written
    /// by the same GPU and driver (Vulkan validates the header too, but some drivers misbehave on foreign blobs).</summary>
    private string LoadVkPipelineCache(string path, out long bytes)
    {
        bytes = 0;
        byte[] file;
        try
        {
            if (!File.Exists(path))
            {
                return "empty";
            }

            file = File.ReadAllBytes(path);
        }
        catch (Exception e)
        {
            return $"unreadable ({e.Message})";
        }
        PhysicalDeviceProperties props = _core.Properties;
        Span<byte> f = file.AsSpan();
        if (f.Length < VkCacheHeaderSize || BinaryPrimitives.ReadUInt32LittleEndian(f) != VkCacheMagic || BinaryPrimitives.ReadUInt32LittleEndian(f[4..]) != VkCacheFormatVersion)
        {
            return "discarded (bad header)";
        }

        if (BinaryPrimitives.ReadUInt32LittleEndian(f[8..]) != props.VendorID || BinaryPrimitives.ReadUInt32LittleEndian(f[12..]) != props.DeviceID)
        {
            return "discarded (other GPU)";
        }

        if (BinaryPrimitives.ReadUInt32LittleEndian(f[16..]) != props.DriverVersion || !f.Slice(20, 16).SequenceEqual(new ReadOnlySpan<byte>(props.PipelineCacheUuid, 16)))
        {
            return "discarded (driver changed)";
        }

        int len = BinaryPrimitives.ReadInt32LittleEndian(f[36..]);
        if (len <= 0 || len != f.Length - VkCacheHeaderSize || XxHash64.HashToUInt64(f[VkCacheHeaderSize..]) != BinaryPrimitives.ReadUInt64LittleEndian(f[40..]))
        {
            return "discarded (corrupted)";
        }

        Span<byte> data = f[VkCacheHeaderSize..];
        // the driver's own header: length, version ONE, vendor, device, pipeline cache UUID
        if (data.Length < 32 || BinaryPrimitives.ReadUInt32LittleEndian(data) < 32 || BinaryPrimitives.ReadUInt32LittleEndian(data[4..]) != 1
            || BinaryPrimitives.ReadUInt32LittleEndian(data[8..]) != props.VendorID || BinaryPrimitives.ReadUInt32LittleEndian(data[12..]) != props.DeviceID
            || !data.Slice(16, 16).SequenceEqual(new ReadOnlySpan<byte>(props.PipelineCacheUuid, 16)))
        {
            return "discarded (driver header mismatch)";
        }

        fixed (byte* p = data)
        {
            var ci = new PipelineCacheCreateInfo { SType = StructureType.PipelineCacheCreateInfo, InitialDataSize = (nuint)data.Length, PInitialData = p };
            if (_vk.CreatePipelineCache(_dev, in ci, null, out PipelineCache loaded) != Result.Success)
            {
                return "rejected by the driver";
            }
            // the title starts before its first GPU command: nothing else uses the cache yet
            Result r = _vk.MergePipelineCaches(_dev, _vkPipelineCache, 1, in loaded);
            _vk.DestroyPipelineCache(_dev, loaded, null);
            if (r != Result.Success)
            {
                return $"merge failed ({r})";
            }
        }
        bytes = data.Length;
        return "loaded";
    }

    private void NotePipelineCreated()
    {
        if (Interlocked.Increment(ref _newPipelines) >= SaveEveryPipelines)
        {
            ScheduleVkCacheSave();
        }
    }

    private void ScheduleVkCacheSave()
    {
        if (_vkCachePath == null || Interlocked.CompareExchange(ref _saveQueued, 1, 0) != 0)
        {
            return;
        }

        ThreadPool.UnsafeQueueUserWorkItem(_ =>
        {
            try
            {
                SaveVkPipelineCache();
            }
            finally
            {
                Volatile.Write(ref _saveQueued, 0);
            }
        }, null);
    }

    /// <summary>Writes the driver cache atomically (temp file + rename). Thread-safe; a no-op once closed.</summary>
    private byte[] _vkCacheSaveBuf = [];

    private void SaveVkPipelineCache()
    {
        lock (_vkCacheLock)
        {
            if (_vkCacheClosed || _vkCachePath == null)
            {
                return;
            }

            Interlocked.Exchange(ref _newPipelines, 0);
            try
            {
                // the prewarm thread may add pipelines between the size query and the copy: retry on VK_INCOMPLETE
                // (a truncated blob is not guaranteed to be a valid cache)
                byte[]? file = null;
                nuint size = 0;
                for (int attempt = 0; attempt < 4 && file == null; attempt++)
                {
                    size = 0;
                    if (_vk.GetPipelineCacheData(_dev, _vkPipelineCache, ref size, null) != Result.Success || size == 0 || size > int.MaxValue / 2)
                    {
                        return;
                    }

                    size += size / 8; // headroom for concurrent additions
                    // reused between saves (guarded by _vkCacheLock): the cache grows to megabytes and is saved repeatedly
                    if (_vkCacheSaveBuf.Length < VkCacheHeaderSize + (int)size)
                    {
                        _vkCacheSaveBuf = new byte[VkCacheHeaderSize + (int)size + (int)size / 4];
                    }

                    byte[] buf = _vkCacheSaveBuf;
                    Result r;
                    fixed (byte* p = &buf[VkCacheHeaderSize])
                    {
                        r = _vk.GetPipelineCacheData(_dev, _vkPipelineCache, ref size, p);
                    }

                    if (r == Result.Success)
                    {
                        file = buf;
                    }
                    else if (r != Result.Incomplete)
                    {
                        return;
                    }
                }
                if (file == null)
                {
                    return;
                }

                PhysicalDeviceProperties props = _core.Properties;
                Span<byte> f = file.AsSpan();
                BinaryPrimitives.WriteUInt32LittleEndian(f, VkCacheMagic);
                BinaryPrimitives.WriteUInt32LittleEndian(f[4..], VkCacheFormatVersion);
                BinaryPrimitives.WriteUInt32LittleEndian(f[8..], props.VendorID);
                BinaryPrimitives.WriteUInt32LittleEndian(f[12..], props.DeviceID);
                BinaryPrimitives.WriteUInt32LittleEndian(f[16..], props.DriverVersion);
                new ReadOnlySpan<byte>(props.PipelineCacheUuid, 16).CopyTo(f[20..]);
                Span<byte> data = f.Slice(VkCacheHeaderSize, (int)size);
                BinaryPrimitives.WriteInt32LittleEndian(f[36..], data.Length);
                BinaryPrimitives.WriteUInt64LittleEndian(f[40..], XxHash64.HashToUInt64(data));
                string tmp = _vkCachePath + ".tmp";
                using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    fs.Write(f[..(VkCacheHeaderSize + data.Length)]);
                    fs.Flush(true);
                }
                File.Move(tmp, _vkCachePath, true);
            }
            catch (Exception e)
            {
                Log.WarnOnce("vkcache-save", $"[shadercache] saving the driver pipeline cache failed: {e.Message}");
            }
        }
    }

    /// <summary>Title exit: stop the prewarm, persist the driver cache, close the packs and log the session summary.</summary>
    private void CloseTitleCaches()
    {
        StopPrewarm();
        SaveVkPipelineCache();
        lock (_vkCacheLock)
        {
            _vkCacheClosed = true;
        }

        _shaderPack?.Dispose();
        _pipelineList?.Dispose();
        _recipes?.Dispose();
        if (_titleId != null)
        {
            Log.Info($"[shadercache] session {_titleId}: shaders {_statShaderPackHits} from cache, {_statShaderMisses} translated+compiled, {_statShaderMemHits} prewarmed/shared, rebuilt for a Global register: {_packPixelRegisters.Refreshed}"
                + $" ({Ms(_statShaderTicks):F0} ms on the GPU thread); pipelines {_statPrewarmed} prewarmed ({_statPrewarmUsed} used),"
                + $" {_statGpuPipelines} compiled on the GPU thread ({Ms(_statGpuPipelineTicks):F0} ms, worst {Ms(_statGpuPipelineMaxTicks):F1} ms;"
                + $" built or linked there: tile-word {_statGpuPipelineKinds[0]}, fetch pass {_statGpuPipelineKinds[1]}, integer view {_statGpuPipelineKinds[2]}, MSAA {_statGpuPipelineKinds[3]}, other {_statGpuPipelineKinds[4]});"
                + $" built-in pipelines on the GPU thread: {_statBuiltinPipelines} ({Ms(_statBuiltinTicks):F1} ms, worst {Ms(_statBuiltinMaxTicks):F1} ms), MSAA load built by the workers {_statMsLoadPrebuilt} ({_statMsLoadPrebuiltUsed} used);"
                + $" frames stalled >= {HitchMs} ms by shader/pipeline work: {_statHitchFrames}, >= {LongHitchMs} ms: {_statLongHitchFrames}, >= {SevereHitchMs} ms: {_statSevereHitchFrames} (worst {Ms(_statWorstFrameStallTicks):F1} ms);"
                + $" prefetch: {_statAsyncQueued} shaders queued to {(_shaderWorkers == null ? 0 : _workerBudget.Steady)}-{(_shaderWorkers?.Length ?? 0)} workers ({_statJobsInStall} jobs beyond {_workerBudget.Steady} while the GPU thread waited), {_statAsyncWaited} waited for by the GPU thread; {_statPipelinesPrefetched} pipelines prefetched, {_statPipelineWaits} waited for ({Ms(_statPipelineWaitTicks):F0} ms)"
                + $"; rebuild: {_rebuildSummary ?? (_rebuildActive ? "still running" : "not needed")}" + PipelineLibraryReport() + ProgramLoadReport() + GpuThreadPredictionReport() + $"; {_workerPipelineTimes.Describe()}; {_shaderPath.Describe()}; {BuiltinShaders.Describe()}");
        }

        if (_titleId != null)
        {
            Log.Info(StallReport());
        }

        _stalls.Clear();
    }
}
