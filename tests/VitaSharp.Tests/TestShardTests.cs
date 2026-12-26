using System.Globalization;
using System.Reflection;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace VitaSharp.Tests;

/// <summary>
/// The suite's shards (<see cref="TestShard"/>, VITASHARP_TEST_SHARD, build/test-shards): xUnit's own discovery of
/// this assembly, through the sharded discoverer, finds every test of the whole suite in exactly one shard (no test
/// lost, none run twice), the "guest" collection is split across the shards (the point of sharding), and a malformed
/// value is an error rather than a silent whole suite in every process.
/// </summary>
public sealed class TestShardTests
{
    private static readonly Lazy<List<string>> s_whole = new(() => Discover(TestShard.All));

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void TheShardsTogetherDiscoverEveryTestOfTheSuiteExactlyOnce(int count)
    {
        List<string> whole = s_whole.Value;
        Assert.NotEmpty(whole);
        Assert.Equal(whole.Count, whole.Distinct().Count());
        var seen = new HashSet<string>();
        for (int index = 0; index < count; index++)
        {
            List<string> shard = Discover(new TestShard(index, count));
            Assert.NotEmpty(shard);
            foreach (string id in shard)
            {
                Assert.True(seen.Add(id), $"{id} is in two shards of {count}");
            }
        }

        Assert.Equal(whole.Count, seen.Count);
        Assert.True(seen.SetEquals(whole), $"the {count} shards do not discover the tests of the whole suite");
    }

    /// <summary>The estimated time of the longest shard is at most 10% over the shortest possible one: the suite's time divided
    /// equally, or its longest class.</summary>
    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void TheShardsTakeAboutTheSameTime(int count)
    {
        IReadOnlyList<TestWeight> weights = TestShardPlan.SuiteWeights;
        Assert.True(weights.Count > 100, $"{weights.Count} classes with a time");
        var loads = new TestShardLoad[count];
        var whole = new TestShardLoad();
        foreach (TestWeight weight in weights)
        {
            int shard = Enumerable.Range(0, count).Single(index => new TestShard(index, count).Includes(weight.ClassName));
            loads[shard] = loads[shard].With(weight.Queue, weight.Milliseconds);
            whole = whole.With(weight.Queue, weight.Milliseconds);
        }

        long longest = loads.Max(load => load.Milliseconds);
        long best = Math.Max(whole.Milliseconds / count, weights.Max(weight => weight.Queue == TestQueue.Parallel ? 0 : weight.Milliseconds));
        Assert.True(longest <= best * 1.1, $"{count} shards take {string.Join(", ", loads.Select(load => load.Milliseconds / 1000))} s; about {best / 1000} s each is possible");
    }

    /// <summary>A new class, the time of a class that is gone and no times at all: every class still has one shard.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void ClassesWithoutATimeAndTimesWithoutAClassLoseNoTest(int count)
    {
        string known = typeof(TestShardTests).FullName!, gone = "VitaSharp.Tests.AClassThatIsGone";
        Dictionary<string, long> times = TestShardPlan.ParseWeights($"# times\r\n\r\n{gone} 900\r\n{known} 30.5\r\n");
        Assert.Equal(30_500, times[known]);
        TestWeight[] weights = TestShardPlan.WeightsOf(typeof(TestShardTests).Assembly, times);
        Assert.Equal(new TestWeight(known, TestQueue.Parallel, 30_500), Assert.Single(weights));

        // the class that is gone does not take the first shard's time either
        Assert.Equal(0, TestShardPlan.Create(weights, count).ShardOf(known));
        foreach (string file in new[] { "", $"{gone} 900", $"{known} 30.5" })
        {
            var plan = TestShardPlan.Create(TestShardPlan.WeightsOf(typeof(TestShardTests).Assembly, TestShardPlan.ParseWeights(file)), count);
            foreach (Type type in typeof(TestShardTests).Assembly.GetTypes())
            {
                int shard = plan.ShardOf(type.FullName!);
                Assert.InRange(shard, 0, count - 1);
                if (type.FullName != known || file.Length == 0)
                {
                    Assert.Equal((int)(TestShard.Hash(type.FullName!) % (uint)count), shard);
                }
            }
        }
    }

    /// <summary>The same division whatever the order of the classes and the machine's culture.</summary>
    [Fact]
    public void TheDivisionDependsOnTheTimesOnly()
    {
        TestWeight[] weights =
        [
            new("G.Long", TestQueue.Guest, 100), new("G.Short", TestQueue.Guest, 40), new("G.Other", TestQueue.Guest, 40),
            new("A.One", TestQueue.Alone, 30), new("P.a", TestQueue.Parallel, 50), new("P.B", TestQueue.Parallel, 50),
        ];
        int[] expected = [0, 1, 1, 1, 0, 0];
        CultureInfo before = CultureInfo.CurrentCulture;
        try
        {
            foreach (string culture in new[] { "", "pt-BR", "tr-TR" })
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
                Assert.Equal(1_500, TestShardPlan.ParseWeights("I.i 1.5")["I.i"]);
                Assert.Equal(expected, Shards(TestShardPlan.Create(weights, 2)));
                Assert.Equal(expected, Shards(TestShardPlan.Create(Enumerable.Reverse(weights), 2)));
            }
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }

        IEnumerable<int> Shards(TestShardPlan plan)
        {
            return weights.Select(weight => plan.ShardOf(weight.ClassName));
        }
    }

    [Theory]
    [InlineData("A.Class")]
    [InlineData("A.Class 1,5")]
    [InlineData("A.Class -1")]
    [InlineData("A.Class 1 guest")]
    [InlineData("A.Class 1\nA.Class 2")]
    public void RejectsAMalformedTime(string text)
    {
        Assert.Throws<FormatException>(() => TestShardPlan.ParseWeights(text));
    }

    /// <summary>The queue a class runs in, from its collection.</summary>
    [Fact]
    public void ATimeKnowsTheQueueOfItsClass()
    {
        Type[] types = [typeof(CpuFuzzTests), typeof(GcPacerTests), typeof(TestShardTests)];
        TestWeight[] weights = TestShardPlan.WeightsOf(typeof(TestShardTests).Assembly, types.ToDictionary(type => type.FullName!, _ => 1L));
        Assert.Equal([TestQueue.Guest, TestQueue.Alone, TestQueue.Parallel], weights.Select(weight => weight.Queue));
    }

    [Fact]
    public void EachOfTwoShardsGetsPartOfTheGuestCollection()
    {
        Type[] guest = typeof(TestShardTests).Assembly.GetTypes()
            .Where(type => type.GetCustomAttribute<CollectionAttribute>() != null && CollectionName(type) == "guest")
            .ToArray();
        Assert.True(guest.Length > 100, $"{guest.Length} guest classes");
        int inFirst = guest.Count(type => new TestShard(0, 2).Includes(type.FullName!));
        Assert.InRange(inFirst, guest.Length / 4, guest.Length * 3 / 4);
    }

    [Theory]
    [InlineData(null, 0, 1)]
    [InlineData("", 0, 1)]
    [InlineData("0/2", 0, 2)]
    [InlineData("1/2", 1, 2)]
    [InlineData("2/3", 2, 3)]
    [InlineData("0/1", 0, 1)]
    public void ParsesTheShardOfTheVariable(string? value, int index, int count)
    {
        Assert.Equal(new TestShard(index, count), TestShard.Parse(value));
    }

    [Theory]
    [InlineData("2/2")]
    [InlineData("0/0")]
    [InlineData("-1/2")]
    [InlineData("1")]
    [InlineData("a/b")]
    [InlineData("1/2/3")]
    [InlineData(" 1/2")]
    public void RejectsAMalformedShard(string value)
    {
        Assert.Throws<ArgumentException>(() => TestShard.Parse(value));
    }

    [Fact]
    public void TheHashIsTheSameOnEveryMachine()
    {
        // FNV-1a 32 of "a" and of the empty string (the published test vectors)
        Assert.Equal(0xE40C292Cu, TestShard.Hash("a"));
        Assert.Equal(2166136261u, TestShard.Hash(""));
        Assert.True(TestShard.All.Includes("Any.Class"));
    }

    private static string? CollectionName(Type type)
    {
        CustomAttributeData data = type.GetCustomAttributesData().First(a => a.AttributeType == typeof(CollectionAttribute));
        return data.ConstructorArguments[0].Value as string;
    }

    /// <summary>The unique IDs of the test cases xUnit discovers in this assembly for <paramref name="shard"/>.</summary>
    private static List<string> Discover(TestShard shard)
    {
        IAssemblyInfo assembly = Reflector.Wrap(typeof(TestShardTests).Assembly);
        using var sink = new DiscoverySink();
        using var discoverer = new ShardedTestFrameworkDiscoverer(assembly, new NoSourceInformation(), sink, shard);
        discoverer.Find(false, sink, new DiscoveryOptions());
        Assert.True(sink.Finished.WaitOne(TimeSpan.FromMinutes(5)), "the discovery did not finish");
        return sink.TestCases;
    }

    /// <summary>No source file and line for the test cases (not needed to compare them).</summary>
    private sealed class NoSourceInformation : LongLivedMarshalByRefObject, ISourceInformationProvider
    {
        public ISourceInformation GetSourceInformation(ITestCase testCase)
        {
            return null!;
        }

        public void Dispose()
        {
        }
    }

    private sealed class DiscoverySink : LongLivedMarshalByRefObject, IMessageSink, IDisposable
    {
        public List<string> TestCases { get; } = [];
        public ManualResetEvent Finished { get; } = new(false);

        public bool OnMessage(IMessageSinkMessage message)
        {
            if (message is ITestCaseDiscoveryMessage discovered)
            {
                lock (TestCases)
                {
                    TestCases.Add(discovered.TestCase.UniqueID);
                }
            }
            else if (message is IDiscoveryCompleteMessage)
            {
                Finished.Set();
            }

            return true;
        }

        public void Dispose()
        {
            Finished.Dispose();
        }
    }

    /// <summary>The discovery options: every value at its default (theories expanded into their data rows, as the
    /// test runner does).</summary>
    private sealed class DiscoveryOptions : ITestFrameworkDiscoveryOptions
    {
        private readonly Dictionary<string, object?> _values = [];

        public TValue GetValue<TValue>(string name)
        {
            return _values.TryGetValue(name, out object? value) && value is TValue typed ? typed : default!;
        }

        public void SetValue<TValue>(string name, TValue value)
        {
            _values[name] = value;
        }
    }
}
