using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;

namespace VitaSharp.Tests;

/// <summary>How xUnit runs a test class inside a shard's process.</summary>
public enum TestQueue
{
    /// <summary>The "guest" collection: one class at a time, beside the parallel ones.</summary>
    Guest,

    /// <summary>A collection with DisableParallelization: one class at a time, with nothing beside it.</summary>
    Alone,

    /// <summary>Any other class: beside the rest, on the runner's threads.</summary>
    Parallel,
}

/// <summary>The measured time of a test class.</summary>
public readonly record struct TestWeight(string ClassName, TestQueue Queue, long Milliseconds);

/// <summary>What a shard has to run, by queue (milliseconds).</summary>
public readonly record struct TestShardLoad(long Guest, long Alone, long Parallel)
{
    /// <summary>The threads the time is estimated for: a constant, so that every machine divides the suite the same
    /// way.</summary>
    public const int Threads = 2;

    public TestShardLoad With(TestQueue queue, long milliseconds)
    {
        return queue switch
        {
            TestQueue.Guest => this with { Guest = Guest + milliseconds },
            TestQueue.Alone => this with { Alone = Alone + milliseconds },
            _ => this with { Parallel = Parallel + milliseconds },
        };
    }

    /// <summary>The time the shard takes: its guest queue, or everything that shares the threads when that is longer,
    /// then the classes that run alone.</summary>
    public long Milliseconds => Math.Max(Guest, (Guest + Parallel) / Threads) + Alone;
}

/// <summary>
/// The shard of each test class with a measured time (test-weights.txt): the longest classes first, each to the shard
/// that then ends earliest. A class without a weight goes to the shard of its name's hash, so a missing or old file
/// only makes the shards uneven: every class is always in exactly one. The result depends on the names, the times and
/// the queues only, not on the machine, its culture or the order the classes are found in.
/// </summary>
public sealed class TestShardPlan
{
    private const string WeightsResource = "test-weights.txt";

    private static readonly Lazy<TestWeight[]> s_suiteWeights = new(ReadSuiteWeights);
    private static readonly ConcurrentDictionary<int, TestShardPlan> s_suitePlans = new();

    private readonly Dictionary<string, int> _shards = new(StringComparer.Ordinal);
    private readonly int _count;

    private TestShardPlan(int count)
    {
        _count = count;
    }

    /// <summary>The weights of this assembly's test classes (a line about a class that no longer exists is left out);
    /// none without the file.</summary>
    public static IReadOnlyList<TestWeight> SuiteWeights => s_suiteWeights.Value;

    /// <summary>The division of this assembly's test classes into <paramref name="count"/> shards.</summary>
    public static TestShardPlan Suite(int count)
    {
        return s_suitePlans.GetOrAdd(count, static shards => Create(SuiteWeights, shards));
    }

    public static TestShardPlan Create(IEnumerable<TestWeight> weights, int count)
    {
        var plan = new TestShardPlan(count);
        var loads = new TestShardLoad[count];
        // the parallel classes last: they fill what the queues that cannot be divided leave
        IOrderedEnumerable<TestWeight> longestFirst = weights
            .OrderBy(weight => weight.Queue)
            .ThenByDescending(weight => weight.Milliseconds)
            .ThenBy(weight => weight.ClassName, StringComparer.Ordinal);
        foreach (TestWeight weight in longestFirst)
        {
            int best = 0;
            for (int shard = 1; shard < count; shard++)
            {
                if (EndsEarlier(loads[shard].With(weight.Queue, weight.Milliseconds), loads[best].With(weight.Queue, weight.Milliseconds)))
                {
                    best = shard;
                }
            }

            loads[best] = loads[best].With(weight.Queue, weight.Milliseconds);
            plan._shards.Add(weight.ClassName, best);
        }

        return plan;
    }

    /// <summary>The shard of the test class <paramref name="className"/>.</summary>
    public int ShardOf(string className)
    {
        return _shards.TryGetValue(className, out int shard) ? shard : (int)(TestShard.Hash(className) % (uint)_count);
    }

    /// <summary>The lines "class seconds" of a weights file; empty lines and lines that start with # say nothing.
    /// Anything else throws.</summary>
    public static Dictionary<string, long> ParseWeights(string text)
    {
        var weights = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (string rawLine in text.Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.Length == 0 || line[0] == '#')
            {
                continue;
            }

            string[] fields = line.Split(' ');
            if (fields.Length != 2
                || !decimal.TryParse(fields[1], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out decimal seconds)
                || !weights.TryAdd(fields[0], (long)(seconds * 1000)))
            {
                throw new FormatException($"{WeightsResource}: \"{line}\": expected one line \"class seconds\" for each class");
            }
        }

        return weights;
    }

    /// <summary>The weights of the classes that <paramref name="assembly"/> has.</summary>
    public static TestWeight[] WeightsOf(Assembly assembly, IReadOnlyDictionary<string, long> milliseconds)
    {
        HashSet<string> alone = CollectionsThatRunAlone(assembly);
        var weights = new List<TestWeight>();
        foreach ((string className, long time) in milliseconds)
        {
            if (assembly.GetType(className) is { } type)
            {
                weights.Add(new TestWeight(className, QueueOf(type, alone), time));
            }
        }

        return [.. weights];
    }

    private static bool EndsEarlier(TestShardLoad load, TestShardLoad other)
    {
        if (load.Milliseconds != other.Milliseconds)
        {
            return load.Milliseconds < other.Milliseconds;
        }

        return load.Guest + load.Alone + load.Parallel < other.Guest + other.Alone + other.Parallel;
    }

    private static TestWeight[] ReadSuiteWeights()
    {
        Assembly assembly = typeof(TestShardPlan).Assembly;
        using Stream? file = assembly.GetManifestResourceStream(WeightsResource);
        if (file == null)
        {
            return [];
        }

        using var reader = new StreamReader(file);
        return WeightsOf(assembly, ParseWeights(reader.ReadToEnd()));
    }

    private static TestQueue QueueOf(Type testClass, HashSet<string> alone)
    {
        for (Type? type = testClass; type != null; type = type.BaseType)
        {
            if (FirstArgument(type, typeof(CollectionAttribute)) is { } collection)
            {
                return collection == "guest" ? TestQueue.Guest : alone.Contains(collection) ? TestQueue.Alone : TestQueue.Parallel;
            }
        }

        return TestQueue.Parallel;
    }

    private static HashSet<string> CollectionsThatRunAlone(Assembly assembly)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (Type type in assembly.GetTypes())
        {
            if (type.GetCustomAttribute<CollectionDefinitionAttribute>() is { DisableParallelization: true }
                && FirstArgument(type, typeof(CollectionDefinitionAttribute)) is { } name)
            {
                names.Add(name);
            }
        }

        return names;
    }

    private static string? FirstArgument(Type type, Type attribute)
    {
        return type.CustomAttributes.FirstOrDefault(data => data.AttributeType == attribute)?.ConstructorArguments[0].Value as string;
    }
}
