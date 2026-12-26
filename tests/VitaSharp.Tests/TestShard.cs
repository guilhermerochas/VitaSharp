using System.Globalization;
using VitaSharp.Core.Util;
using Xunit.Abstractions;
using Xunit.Sdk;

[assembly: Xunit.TestFramework("VitaSharp.Tests.ShardedTestFramework", "VitaSharp.Tests")]

namespace VitaSharp.Tests;

/// <summary>
/// One shard of the suite (<see cref="EnvVars.TestShard"/> = "i/n"): the test classes that <see cref="TestShardPlan"/>
/// gives to i, by their measured time (test-weights.txt) or, without one, by the hash of their name. A class is never split, so the static state a class shares with itself (and the "guest"
/// collection's one-class-at-a-time rule inside each process) holds as in the whole suite; each shard is a process of
/// its own, with its own static state. build/test-shards runs the shards in parallel and checks the total.
/// </summary>
public readonly record struct TestShard(int Index, int Count)
{
    /// <summary>The whole suite (no variable).</summary>
    public static readonly TestShard All = new(0, 1);

    /// <summary>The shard of this process, from <see cref="EnvVars.TestShard"/>.</summary>
    public static TestShard Current { get; } = Parse(Environment.GetEnvironmentVariable(EnvVars.TestShard));

    /// <summary>"i/n" with 0 &lt;= i &lt; n; null or empty is <see cref="All"/>. Anything else throws: a typo must not
    /// quietly run the whole suite (or nothing) in every shard.</summary>
    public static TestShard Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return All;
        }

        string[] parts = value.Split('/');
        if (parts.Length == 2
            && int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int index)
            && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int count)
            && count >= 1
            && index < count)
        {
            return new TestShard(index, count);
        }

        throw new ArgumentException($"{EnvVars.TestShard}=\"{value}\": expected i/n with 0 <= i < n", nameof(value));
    }

    /// <summary>Whether the test class <paramref name="fullName"/> belongs to this shard.</summary>
    public bool Includes(string fullName)
    {
        return Count == 1 || TestShardPlan.Suite(Count).ShardOf(fullName) == Index;
    }

    /// <summary>FNV-1a (32 bits) of the UTF-16 code units: the same on every machine and .NET version
    /// (string.GetHashCode is randomized per process).</summary>
    public static uint Hash(string text)
    {
        uint hash = 2166136261;
        foreach (char c in text)
        {
            hash ^= c;
            hash *= 16777619;
        }

        return hash;
    }
}

/// <summary>xUnit's own framework with discovery limited to <see cref="TestShard.Current"/>. Without the variable it
/// discovers every class, exactly as the default framework.</summary>
public sealed class ShardedTestFramework(IMessageSink messageSink) : XunitTestFramework(messageSink)
{
    protected override ITestFrameworkDiscoverer CreateDiscoverer(IAssemblyInfo assemblyInfo)
    {
        return new ShardedTestFrameworkDiscoverer(assemblyInfo, SourceInformationProvider, DiagnosticMessageSink);
    }

    protected override ITestFrameworkExecutor CreateExecutor(System.Reflection.AssemblyName assemblyName)
    {
        return new ShardedTestFrameworkExecutor(assemblyName, SourceInformationProvider, DiagnosticMessageSink);
    }
}

/// <summary>The discoverer of <see cref="ShardedTestFramework"/>: a class outside the shard (by default
/// <see cref="TestShard.Current"/>) is not a test class.</summary>
public sealed class ShardedTestFrameworkDiscoverer(IAssemblyInfo assemblyInfo, ISourceInformationProvider sourceProvider, IMessageSink diagnosticMessageSink, TestShard? shard = null)
    : XunitTestFrameworkDiscoverer(assemblyInfo, sourceProvider, diagnosticMessageSink)
{
    private readonly TestShard _shard = shard ?? TestShard.Current;

    protected override bool IsValidTestClass(ITypeInfo type)
    {
        return base.IsValidTestClass(type) && _shard.Includes(type.Name);
    }
}

/// <summary>The executor of <see cref="ShardedTestFramework"/>: "run all" (a runner that runs without discovering
/// first) discovers through the sharded discoverer too.</summary>
public sealed class ShardedTestFrameworkExecutor(System.Reflection.AssemblyName assemblyName, ISourceInformationProvider sourceProvider, IMessageSink diagnosticMessageSink)
    : XunitTestFrameworkExecutor(assemblyName, sourceProvider, diagnosticMessageSink)
{
    protected override ITestFrameworkDiscoverer CreateDiscoverer()
    {
        return new ShardedTestFrameworkDiscoverer(AssemblyInfo, SourceInformationProvider, DiagnosticMessageSink);
    }
}
