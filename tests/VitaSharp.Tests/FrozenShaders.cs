using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using VitaSharp.Core.Gxm.Shader;
using VitaSharp.Core.Util;
using VitaSharp.Renderer.Vulkan;

namespace VitaSharp.Tests;

/// <summary>
/// The SPIR-V glslang wrote for the programs of one family of parity tests, kept in Fixtures/ShaderReference: the
/// reference the translator's own SPIR-V is drawn against, without a GLSL compiler. <c>family.tsv</c> has one line per
/// module and is what a review reads; <c>family.pack</c> has the modules, without names, under Brotli.
/// </summary>
/// <remarks>Recorded by build/shader-reference (<see cref="EnvVars.ShaderReference"/>), while the translator
/// still wrote GLSL: since then nothing can be added, a module of the translator's own is refused (<see cref="NotGlslang"/>), and a
/// new case is checked by the value it must give.</remarks>
internal sealed partial class FrozenShaders
{
    /// <summary>The case of the vertex program every scene shares.</summary>
    internal const string VertexCase = "vertex";
    internal const string Glslang = "glslang", Active = "active", Retired = "retired";

    /// <summary>How a scene starts the note of a module whose blocks, bindings, locations or types are not the reference's.</summary>
    internal const string OtherInterface = "declares something else than its reference: ";

    private const string Header = "scene\tcase\tstage\tgxp\thints\toptions read\toption values\tsha256\torigin\tstate\treason";
    private const int HeaderBytes = 5 * sizeof(uint);

    /// <summary>What the translation of a module depends on. The hints go by <see cref="ShaderHints.CanonicalKey"/>: the
    /// renderer may translate with predicted hints of another <see cref="ShaderHints.Key"/>, depending on its threads.</summary>
    internal readonly record struct ModuleKey(string Scene, ulong Gxp, ulong Hints, ulong OptionsRead, ulong OptionValues);

    internal sealed record Row(ModuleKey Key, string Case, bool IsVertex, string Sha256, string Origin, string State, string Reason)
    {
        public override string ToString() =>
            $"{Key.Scene} / {Case} ({(IsVertex ? "vertex" : "fragment")} {Key.Gxp:X16}, hints {Key.Hints:X16}, options {Key.OptionValues:X}/{Key.OptionsRead:X})";
    }

    /// <summary>A program the tests draw now.</summary>
    internal readonly record struct Case(string Scene, string Name, byte[] Gxp)
    {
        public ulong Hash => new GxpProgram(Gxp, 0x81000000).Hash;
    }

    private readonly string _family, _folder;
    private readonly List<Row> _rows = [];
    private readonly Dictionary<string, byte[]> _modules = new(StringComparer.Ordinal);
    private readonly List<string> _damage = [];
    private bool _swapped; // the references are of other programs on purpose

    private FrozenShaders(string family, string folder)
    {
        _family = family;
        _folder = folder;
    }

    internal static string Folder => Path.Combine(TestRepoRoot.Get(), "tests", "VitaSharp.Tests", "Fixtures", "ShaderReference");

    internal IReadOnlyList<Row> Rows => _rows;

    private string TablePath => Path.Combine(_folder, _family + ".tsv");
    private string PackPath => Path.Combine(_folder, _family + ".pack");

    /// <summary>Whether this run writes new modules, by the <see cref="EnvVars.ShaderReference"/> value and the CI's variable.</summary>
    internal static bool Records(string? mode, string? ci)
    {
        if (string.IsNullOrEmpty(mode))
        {
            return false;
        }

        if (mode != "record")
        {
            throw new InvalidOperationException($"{EnvVars.ShaderReference}={mode}: only \"record\" is known");
        }

        if (FFmpegRequirement.IsCi(ci))
        {
            throw new InvalidOperationException("the CI never records shader references: record them on a computer and commit them");
        }

        return true;
    }

    internal static bool RecordsNow => Records(Environment.GetEnvironmentVariable(EnvVars.ShaderReference), Environment.GetEnvironmentVariable("CI"));

    /// <summary>Reads a family; what cannot be read is told by <see cref="Problems"/>.</summary>
    internal static FrozenShaders Load(string family, string? folder = null)
    {
        var frozen = new FrozenShaders(family, folder ?? Folder);
        frozen.ReadTable();
        frozen.ReadPack();
        return frozen;
    }

    private void ReadTable()
    {
        if (!File.Exists(TablePath))
        {
            _damage.Add($"missing file {_family}.tsv");
            return;
        }

        string[] lines = File.ReadAllLines(TablePath);
        if (lines.Length == 0 || lines[0] != Header)
        {
            _damage.Add($"{_family}.tsv has another header");
            return;
        }

        foreach (string line in lines.Skip(1))
        {
            string[] cells = line.Split('\t');
            if (cells.Length != 11 || !TryHex(cells[3], out ulong gxp) || !TryHex(cells[4], out ulong hints) || !TryHex(cells[5], out ulong read)
                || !TryHex(cells[6], out ulong values))
            {
                _damage.Add($"{_family}.tsv has a malformed line: {line}");
                continue;
            }

            _rows.Add(new Row(new ModuleKey(cells[0], gxp, hints, read, values), cells[1], cells[2] == "vertex", cells[7], cells[8], cells[9], cells[10]));
        }
    }

    private static bool TryHex(string text, out ulong value) => ulong.TryParse(text, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out value);

    private void ReadPack()
    {
        if (!File.Exists(PackPath))
        {
            _damage.Add($"missing file {_family}.pack");
            return;
        }

        try
        {
            using var plain = new MemoryStream();
            using (var brotli = new BrotliStream(File.OpenRead(PackPath), CompressionMode.Decompress))
            {
                brotli.CopyTo(plain);
            }

            ReadOnlySpan<byte> left = plain.ToArray();
            while (left.Length > 0)
            {
                int length = BinaryPrimitives.ReadInt32LittleEndian(left);
                byte[] module = left.Slice(sizeof(int), length).ToArray();
                _modules[Sha(module)] = module;
                left = left[(sizeof(int) + length)..];
            }
        }
        catch (Exception e) when (e is InvalidDataException or InvalidOperationException or IOException or ArgumentOutOfRangeException)
        {
            _damage.Add($"corrupted file {_family}.pack: {e.Message}");
        }
    }

    internal static string Sha(byte[] module) => Convert.ToHexStringLower(SHA256.HashData(module));

    /// <summary>Everything wrong with the files themselves and against the programs the tests draw now. No GPU needed.</summary>
    internal List<string> Problems(IReadOnlyCollection<Case> cases)
    {
        var problems = new List<string>(_damage);
        ILookup<(string Scene, string Name), Case> current = cases.ToLookup(one => (one.Scene, one.Name));
        foreach (IGrouping<ModuleKey, Row> same in _rows.GroupBy(row => row.Key).Where(group => group.Count() > 1))
        {
            problems.Add($"repeated line: {same.First()}");
        }

        foreach (Row row in _rows)
        {
            if (row.Origin != Glslang)
            {
                problems.Add($"unknown origin \"{row.Origin}\": {row}");
            }

            if (row.State == Retired)
            {
                CheckRetired(row, problems);
                continue;
            }

            if (row.State != Active)
            {
                problems.Add($"unknown state \"{row.State}\": {row}");
            }

            Case[] drawn = [.. current[(row.Key.Scene, row.Case)]];
            if (drawn.Length == 0)
            {
                problems.Add($"left over, no test draws it: {row}");
            }
            else if (!drawn.Any(one => one.Hash == row.Key.Gxp))
            {
                problems.Add($"old, the program is {drawn[0].Hash:X16} now: {row}");
            }

            CheckModule(row, problems);
        }

        foreach (Case one in cases.Where(one => !_rows.Exists(row => row.Key.Scene == one.Scene && row.Case == one.Name && row.State == Active)))
        {
            problems.Add($"missing: {one.Scene} / {one.Name}");
        }

        HashSet<string> named = [.. _rows.Where(row => row.State == Active).Select(row => row.Sha256)];
        problems.AddRange(_modules.Keys.Where(sha => !named.Contains(sha)).Select(sha => $"left over or corrupted, a module no line names: {sha}"));
        return problems;
    }

    private void CheckModule(Row row, List<string> problems)
    {
        if (!_modules.TryGetValue(row.Sha256, out byte[]? module))
        {
            problems.Add($"missing or corrupted, no module has its SHA-256: {row}");
        }
        else if (NotGlslang(module) is { } reason)
        {
            problems.Add($"{reason}: {row}");
        }
    }

    /// <summary>Why a module cannot be a reference, or null. The translator's own modules have generator 0 in the header, so
    /// a reference recorded from them (compared with itself, it would always be right) shows.</summary>
    internal static string? NotGlslang(byte[] module)
    {
        if (module.Length < HeaderBytes || module.Length % sizeof(uint) != 0 || BinaryPrimitives.ReadUInt32LittleEndian(module) != 0x07230203)
        {
            return "not a SPIR-V module";
        }

        return BinaryPrimitives.ReadUInt32LittleEndian(module.AsSpan(2 * sizeof(uint))) == 0 ? "written by the translator, not by glslang" : null;
    }

    /// <summary>A module whose behaviour was corrected on purpose leaves the pack; its line says since which generator
    /// version and names the test that checks the calculated value instead.</summary>
    private static void CheckRetired(Row row, List<string> problems)
    {
        Match reason = RetiredReason().Match(row.Reason);
        Type? tests = reason.Success ? typeof(FrozenShaders).Assembly.GetType($"{typeof(FrozenShaders).Namespace}.{reason.Groups[1].Value}") : null;
        if (tests?.GetMethod(reason.Groups[2].Value) == null)
        {
            problems.Add($"retired without \"generator N; Class.Test: why\" of a test that exists: {row}");
        }
    }

    [GeneratedRegex(@"^generator \d+; (\w+)\.(\w+): \S")]
    private static partial Regex RetiredReason();

    /// <summary>The module of the only active line of a case.</summary>
    internal byte[] Module(string scene, string name) =>
        _modules[_rows.Single(row => row.Key.Scene == scene && row.Case == name && row.State == Active).Sha256];

    /// <summary>Makes each of two cases draw the module of the other (the test that the comparison sees it).</summary>
    internal void Swap(string scene, string first, string second)
    {
        _swapped = true;
        int a = _rows.FindIndex(row => row.Key.Scene == scene && row.Case == first);
        int b = _rows.FindIndex(row => row.Key.Scene == scene && row.Case == second);
        (_rows[a], _rows[b]) = (_rows[a] with { Sha256 = _rows[b].Sha256 }, _rows[b] with { Sha256 = _rows[a].Sha256 });
    }

    /// <summary>Writes the family: the old lines as they were, the new ones after them in a fixed order.</summary>
    private void Save(IEnumerable<Row> added)
    {
        _rows.AddRange(added.OrderBy(row => row.Key.Scene, StringComparer.Ordinal).ThenBy(row => row.Case, StringComparer.Ordinal)
            .ThenBy(row => row.Key.Gxp).ThenBy(row => row.Key.Hints).ThenBy(row => row.Key.OptionsRead).ThenBy(row => row.Key.OptionValues));
        using var plain = new MemoryStream();
        byte[] length = new byte[sizeof(int)];
        foreach ((string _, byte[] module) in _modules.OrderBy(module => module.Key, StringComparer.Ordinal))
        {
            BinaryPrimitives.WriteInt32LittleEndian(length, module.Length);
            plain.Write(length);
            plain.Write(module);
        }

        byte[] packed = new byte[BrotliEncoder.GetMaxCompressedLength((int)plain.Length)];
        if (!BrotliEncoder.TryCompress(plain.ToArray(), packed, out int written, quality: 11, window: 24))
        {
            throw new InvalidOperationException("Brotli did not compress the pack");
        }

        Directory.CreateDirectory(_folder);
        File.WriteAllBytes(PackPath, packed[..written]);
        File.WriteAllText(TablePath, string.Join('\n', _rows.Select(Line).Prepend(Header)) + "\n");
        _damage.Clear();
    }

    private static string Line(Row row) => string.Create(CultureInfo.InvariantCulture,
        $"{row.Key.Scene}\t{row.Case}\t{(row.IsVertex ? "vertex" : "fragment")}\t{row.Key.Gxp:X16}\t{row.Key.Hints:X16}\t{row.Key.OptionsRead:X}\t{row.Key.OptionValues:X}\t{row.Sha256}\t{row.Origin}\t{row.State}\t{row.Reason}");

    /// <summary>The module without its names, source and lines, which no driver reads.</summary>
    internal static byte[] WithoutNames(byte[] module)
    {
        using var kept = new MemoryStream(module.Length);
        kept.Write(module, 0, HeaderBytes);
        for (int at = HeaderBytes; at < module.Length;)
        {
            uint word = BinaryPrimitives.ReadUInt32LittleEndian(module.AsSpan(at));
            int bytes = (int)(word >> 16) * sizeof(uint);
            bool debug = (word & 0xFFFF) is >= 2 and <= 8 /* OpSourceContinued to OpLine */ or 317 /* OpNoLine */ or 330 /* OpModuleProcessed */;
            if (!debug)
            {
                kept.Write(module, at, bytes);
            }

            at += bytes;
        }

        return kept.ToArray();
    }

    /// <summary>What a recording is offered: there is no GLSL any more, so only the translator's own module, which a recording
    /// refuses (<see cref="NotGlslang"/>). A reference that is missing is told, and the ones recorded stay.</summary>
    internal static byte[] Compile(GeneratedShader shader) =>
        shader.Spirv ?? throw new InvalidOperationException(shader.NoModuleReason ?? "no SPIR-V");

    /// <summary>The reference of one scene, for <see cref="VulkanRendererOptions.ReferenceSpirv"/>.</summary>
    /// <param name="options">the generator options of both sides of the comparison, whatever the GPU of the run has</param>
    /// <param name="compile">null: the modules are only read; else what a recording is offered</param>
    internal Scene SceneOf(string name, IReadOnlyCollection<Case> cases, ShaderGenerator.DeviceOptions options, Func<GeneratedShader, byte[]>? compile) =>
        new(this, name, cases, options, compile);

    /// <summary>Serves the modules of a scene and notes what went wrong: the renderer logs an exception of a translation and
    /// draws on, so only the notes can fail the test.</summary>
    internal sealed class Scene
    {
        private readonly FrozenShaders _frozen;
        private readonly string _name;
        private readonly Dictionary<ulong, string> _programs;
        private readonly ShaderGenerator.DeviceOptions _options;
        private readonly Func<GeneratedShader, byte[]>? _compile;
        private readonly Lock _lock = new();
        private readonly Dictionary<ModuleKey, Row> _served = [];
        private readonly Dictionary<ModuleKey, Row> _added = [];
        private readonly SortedSet<string> _notes = new(StringComparer.Ordinal);
        private ShaderGenerator.DeviceOptions _device;

        internal Scene(FrozenShaders frozen, string name, IReadOnlyCollection<Case> cases, ShaderGenerator.DeviceOptions options, Func<GeneratedShader, byte[]>? compile)
        {
            _frozen = frozen;
            _name = name;
            _options = options;
            _device = options;
            _compile = compile;
            _programs = cases.Where(one => one.Scene == name).ToDictionary(one => one.Hash, one => one.Name);
        }

        /// <summary>For <see cref="VulkanRendererOptions.AdjustGeneratorOptions"/>: the options of the references.</summary>
        internal ShaderGenerator.DeviceOptions Pin(ShaderGenerator.DeviceOptions device)
        {
            _device = device;
            return _options;
        }

        /// <summary>The module to draw with, or null with a note. A program that is no case of the scene (the workload
        /// creates some it does not draw, whose hints depend on the GPU) keeps the renderer's module.</summary>
        internal byte[]? Spirv(GxpProgram program, ShaderHints hints, GeneratedShader shader)
        {
            if (!_programs.TryGetValue(program.Hash, out string? name))
            {
                return null;
            }

            var key = new ModuleKey(_name, program.Hash, hints.CanonicalKey(), shader.OptionsRead, shader.OptionValues);
            lock (_lock)
            {
                Row? row = _served.GetValueOrDefault(key) ?? _frozen._rows.Find(one => one.Key == key);
                return _compile != null ? Record(key, name, shader, row) : Read(key, name, shader, row);
            }
        }

        private byte[]? Read(ModuleKey key, string name, GeneratedShader shader, Row? row)
        {
            if (row == null)
            {
                _notes.Add($"missing: {new Row(key, name, shader.IsVertex, "", Glslang, Active, "")}");
                return null;
            }

            if (row.State != Active || !_frozen._modules.TryGetValue(row.Sha256, out byte[]? module))
            {
                _notes.Add($"no module ({row.State}): {row}");
                return null;
            }

            if (!_served.ContainsKey(key) && !_frozen._swapped && shader.Spirv != null && ModuleInterface.Difference(module, shader.Spirv) is { } difference)
            {
                _notes.Add($"{OtherInterface}{row}: {difference}");
            }

            _served[key] = row;
            return module;
        }

        private byte[]? Record(ModuleKey key, string name, GeneratedShader shader, Row? row)
        {
            byte[] module;
            try
            {
                module = WithoutNames(_compile!(shader));
            }
            catch (InvalidOperationException e)
            {
                _notes.Add($"{name}: {e.Message}");
                return null;
            }

            if (NotGlslang(module) is { } reason)
            {
                _notes.Add($"{reason}: {name}");
                return null;
            }

            string sha = Sha(module);
            if (row != null && (row.State != Active || row.Sha256 != sha))
            {
                _notes.Add($"recorded with other bytes; a reference is never written again: {row}");
                return null;
            }

            if (row == null)
            {
                row = new Row(key, name, shader.IsVertex, sha, Glslang, Active, "");
                _added[key] = row;
            }

            _frozen._modules[sha] = module;
            _served[key] = row;
            return module;
        }

        /// <summary>What was noted, the lines of the scene nothing asked for, and what the GPU of this run lacks.</summary>
        internal List<string> Problems()
        {
            lock (_lock)
            {
                var problems = new List<string>(_notes);
                problems.AddRange(_programs.Where(one => !_served.Values.Any(row => row.Key.Gxp == one.Key)).Select(one => $"never served: {_name} / {one.Value}"));
                problems.AddRange(_frozen._rows.Where(row => row.Key.Scene == _name && row.State == Active && !_served.ContainsKey(row.Key))
                    .Select(row => $"left over, the scene did not ask for it: {row}"));
                Need(problems, ShaderOptions.PerSampleFramebufferFetch, _options.PerSampleFramebufferFetch && !_device.PerSampleFramebufferFetch);
                Need(problems, ShaderOptions.VertexStores, _options.VertexStores && !_device.VertexStores);
                Need(problems, ShaderOptions.FragmentStores, _options.FragmentStores && !_device.FragmentStores);
                Need(problems, ShaderOptions.FarPlane,
                    _options.FarPlane == ShaderGenerator.FarPlaneClip.ClipDistance && _device.FarPlane == ShaderGenerator.FarPlaneClip.Hardware);
                return problems;
            }
        }

        private void Need(List<string> problems, ulong option, bool lacking)
        {
            if (lacking && _served.Keys.Any(key => (key.OptionsRead & option) != 0))
            {
                problems.Add($"the modules need {ShaderOptions.All.First(one => one.Mask == option).Name}, which this GPU does not have");
            }
        }

        /// <summary>Writes what a recording added, once the scene proved right (nothing in an ordinary run).</summary>
        internal void Keep()
        {
            Assert.Empty(Problems());
            if (_added.Count > 0)
            {
                _frozen.Save(_added.Values);
                _added.Clear();
            }
        }
    }
}
