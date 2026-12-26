using FFmpeg.AutoGen;
using System.Collections.Concurrent;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using VitaSharp.Core.Media;
using VitaSharp.Core.Util;
using VitaSharp.Libretro;
using VitaSharp.Renderer.Vulkan;

namespace VitaSharp.Tests;

/// <summary>A build can have FFmpeg's decoders inside VitaSharp itself (the libretro core): they are then used, all of them or
/// none, and only the H.264 encoder comes from the "ffmpeg" folder. Each test loads its own copy of VitaSharp.Core and of
/// FFmpeg's bindings: FFmpeg is chosen once in a process, and the other tests' stays as it is.</summary>
public sealed class FFmpegInsideTests
{
    private const BindingFlags AnyStatic = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    [Fact]
    public void TheFunctionsInsideAreUsed()
    {
        if (!FFmpegRequirement.CanRun())
        {
            return;
        }

        var copy = new Copy();
        var inside = new Inside();
        copy.SetInside(inside.Find);

        Assert.True(copy.Available);
        Assert.Equal("inside VitaSharp", copy.LoadedFolder);
        inside.Asked.Clear();
        using var decoder = (IDisposable?)copy.Call("AudioFrameDecoders", "CreateAac", 48000, 2, null);
        Assert.NotNull(decoder);
        Assert.Contains("avcodec_find_decoder", inside.Asked);
        Assert.Contains("avcodec_open2", inside.Asked);
    }

    /// <summary>Libraries of two versions do not mix: without one of the functions, none of the others is used.</summary>
    [Fact]
    public void WithAFunctionMissingInsideAllComeFromTheFolder()
    {
        if (!FFmpegRequirement.CanRun())
        {
            return;
        }

        var copy = new Copy();
        var inside = new Inside { Missing = "av_read_frame" };
        copy.SetInside(inside.Find);

        Assert.True(copy.Available);
        Assert.Equal(FFmpegLoader.Loaded?.Folder, copy.LoadedFolder);
        Assert.NotEmpty(inside.Asked);
        inside.Asked.Clear();
        using var decoder = (IDisposable?)copy.Call("AudioFrameDecoders", "CreateAac", 48000, 2, null);
        using var encoder = (IDisposable?)copy.Call("H264Encoder", "TryCreate", 64, 48, 30, 0, 30);
        Assert.NotNull(decoder);
        Assert.NotNull(encoder);
        Assert.Empty(inside.Asked);
    }

    /// <summary>The camera's encoder takes every function it calls from the folder: a picture that one FFmpeg allocated never
    /// goes to the other.</summary>
    [Fact]
    public void TheEncoderIsTheFoldersFFmpeg()
    {
        if (!FFmpegRequirement.CanRun())
        {
            return;
        }

        var copy = new Copy();
        var inside = new Inside();
        copy.SetInside(inside.Find);
        Assert.True(copy.Available);
        inside.Asked.Clear();

        using var encoder = (IDisposable?)copy.Call("H264Encoder", "TryCreate", 64, 48, 30, 0, 30);
        Assert.NotNull(encoder);
        Assert.Empty(inside.Asked);
    }

    /// <summary>VITASHARP_FFMPEG is what the person asked for: it comes before the FFmpeg inside.</summary>
    [Fact]
    public void ThePersonsFolderComesBeforeTheInside()
    {
        if (!FFmpegRequirement.CanRun() || FFmpegLoader.Loaded?.Folder is not { Length: > 0 } folder)
        {
            return; // the system's libraries have no folder to name
        }

        var copy = new Copy();
        var inside = new Inside();
        copy.SetInside(inside.Find);
        string? before = Environment.GetEnvironmentVariable(EnvVars.Ffmpeg);
        try
        {
            // the folder the other tests already use: nothing changes for them
            Environment.SetEnvironmentVariable(EnvVars.Ffmpeg, folder);
            Assert.True(copy.Available);
        }
        finally
        {
            Environment.SetEnvironmentVariable(EnvVars.Ffmpeg, before);
        }

        Assert.Equal(folder, copy.LoadedFolder);
        Assert.Empty(inside.Asked);
    }

    [Fact]
    public void TheCoreGivesItsOwnFunctionsToTheLoader()
    {
        if (!FFmpegRequirement.CanRun())
        {
            return;
        }

        var copy = new Copy();
        nint library = new Inside().Library("avcodec");
        copy.LookInside(library);

        Func<string, nint>? inside = copy.GetInside();
        Assert.NotNull(inside);
        Assert.Equal(NativeLibrary.GetExport(library, "avcodec_version"), inside("avcodec_version"));
        Assert.Equal((nint)0, inside("not_a_function"));
        copy.LookInside(0);
        Assert.Null(copy.GetInside());
    }

    [Fact]
    public void TheCaptureSaysThatFFmpegIsInsideTheCore()
    {
        Assert.Equal("inside the core", CoreLibraries.FFmpegOrigin("inside VitaSharp"));
    }

    [Fact]
    public void WithNothingInsideTheFolderIsUsedAsBefore()
    {
        if (!FFmpegRequirement.CanRun())
        {
            return;
        }

        var copy = new Copy();
        Assert.True(copy.Available);
        Assert.Equal(FFmpegLoader.Loaded?.Folder, copy.LoadedFolder);
        using var encoder = (IDisposable?)copy.Call("H264Encoder", "TryCreate", 64, 48, 30, 0, 30);
        Assert.NotNull(encoder);
    }

    /// <summary>A function that a build with FFmpeg inside does not export would be missing only there, when a game's movie
    /// calls it.</summary>
    [Fact]
    public void TheListHasEveryFunctionTheCodeCalls()
    {
        Assembly[] core = [typeof(FFmpegLoader).Assembly, typeof(VulkanRenderer).Assembly, typeof(CoreLibraries).Assembly];
        IEnumerable<string> functions = typeof(vectors).GetFields().Select(field => field.Name);
        IEnumerable<string> called = core.SelectMany(assembly => ReferredMembers(assembly, nameof(ffmpeg))).Intersect(functions);
        Assert.Equal(called.Order(StringComparer.Ordinal), FFmpegInside.s_functions);
    }

    /// <summary>The names of the members of another assembly's type that the assembly's code refers to.</summary>
    private static HashSet<string> ReferredMembers(Assembly assembly, string type)
    {
        using FileStream file = File.OpenRead(assembly.Location);
        using var executable = new PEReader(file);
        MetadataReader metadata = executable.GetMetadataReader();
        var names = new HashSet<string>();
        foreach (MemberReferenceHandle handle in metadata.MemberReferences)
        {
            MemberReference member = metadata.GetMemberReference(handle);
            if (member.Parent.Kind == HandleKind.TypeReference
                && metadata.GetString(metadata.GetTypeReference((TypeReferenceHandle)member.Parent).Name) == type)
            {
                names.Add(metadata.GetString(member.Name));
            }
        }

        return names;
    }

    /// <summary>What a build with FFmpeg inside answers, here with the functions of the tests' own libraries.</summary>
    private sealed class Inside
    {
        private readonly FunctionResolverBase _libraries = (FunctionResolverBase)FunctionResolverFactory.Create();

        /// <summary>The names asked for.</summary>
        public ConcurrentBag<string> Asked { get; } = [];

        /// <summary>A function that this build does not have.</summary>
        public string? Missing { get; init; }

        public nint Library(string name) => _libraries.GetOrLoadLibrary(name, true);

        public nint Find(string function)
        {
            Asked.Add(function);
            if (function == Missing)
            {
                return 0;
            }

            foreach (string library in new[] { "avutil", "avcodec", "avformat" })
            {
                if (NativeLibrary.TryGetExport(Library(library), function, out nint address))
                {
                    return address;
                }
            }

            return 0;
        }
    }

    /// <summary>VitaSharp's assemblies and FFmpeg's bindings once more, with their own static state.</summary>
    private sealed class Copy : AssemblyLoadContext
    {
        private readonly Type _loader;

        public Copy() : base("ffmpeg", isCollectible: false)
        {
            _loader = Media("FFmpegLoader");
            Assert.NotEqual(typeof(FFmpegLoader), _loader);
        }

        public bool Available => (bool)_loader.GetProperty("Available", AnyStatic)!.GetValue(null)!;

        public string? LoadedFolder => (((string Version, string Folder)?)_loader.GetProperty("Loaded", AnyStatic)!.GetValue(null))?.Folder;

        protected override Assembly? Load(AssemblyName name)
        {
            string file = Path.Combine(Path.GetDirectoryName(typeof(FFmpegLoader).Assembly.Location)!, $"{name.Name}.dll");
            bool own = name.Name == "FFmpeg.AutoGen" || name.Name!.StartsWith("VitaSharp.", StringComparison.Ordinal);
            return own && File.Exists(file) ? LoadFromAssemblyPath(file) : null;
        }

        public void SetInside(Func<string, nint> inside) => InsideProperty().SetValue(null, inside);

        public Func<string, nint>? GetInside() => (Func<string, nint>?)InsideProperty().GetValue(null);

        public void LookInside(nint core)
        {
            Type libraries = LoadFromAssemblyPath(typeof(CoreLibraries).Assembly.Location).GetType(typeof(CoreLibraries).FullName!)!;
            libraries.GetMethod("LookInside", AnyStatic)!.Invoke(null, [core]);
        }

        /// <summary>Calls a static method of a class of VitaSharp.Core.Media.</summary>
        public object? Call(string type, string method, params object?[] arguments)
        {
            MethodInfo target = Media(type).GetMethods(AnyStatic).Single(candidate => candidate.Name == method && candidate.GetParameters().Length == arguments.Length);
            return target.Invoke(null, arguments);
        }

        private Type Media(string name)
        {
            return LoadFromAssemblyPath(typeof(FFmpegLoader).Assembly.Location).GetType($"{typeof(FFmpegLoader).Namespace}.{name}")!;
        }

        private PropertyInfo InsideProperty()
        {
            PropertyInfo? property = _loader.GetProperty("Inside", AnyStatic);
            Assert.True(property != null, "FFmpegLoader only looks for files: it has no place for the functions inside VitaSharp");
            return property;
        }
    }
}
