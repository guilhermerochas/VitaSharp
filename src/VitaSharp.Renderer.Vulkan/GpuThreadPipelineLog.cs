namespace VitaSharp.Renderer.Vulkan;

/// <summary>
/// For the F8 report (report.txt), in every mode: the first <see cref="Capacity"/> pipelines the GPU thread had to build
/// itself, each classified by what the workers (draw prefetch or program load) predicted for it: nothing yet for its
/// fragment program ("not reached by a worker"), the same key ("same key", with how long before or after the GPU
/// thread started it the worker reached it: a worker that came too late, not a wrong prediction), or only other keys
/// of the program ("another key", with the fields of the closest prediction that differ). Thread-safe. The tables are
/// bounded: nothing more is stored once they are full. Predictions and GPU-thread builds are pipeline events, not draws.
/// </summary>
/// <typeparam name="TKey">the pipeline key</typeparam>
/// <param name="diff">the fields of the second key that differ from the first (empty when equal)</param>
internal sealed class GpuThreadPipelineLog<TKey>(Func<TKey, TKey, List<string>> diff) where TKey : IEquatable<TKey>
{
    /// <summary>GPU-thread pipelines kept for the report.</summary>
    public const int Capacity = 16;

    /// <summary>Predictions kept per fragment program (the latest ones).</summary>
    public const int PredictionsPerProgram = 8;

    /// <summary>Fragment programs whose predictions are kept.</summary>
    public const int Programs = 4096;

    private sealed class Entry(TKey key, ulong program, long started)
    {
        public TKey Key { get; } = key;

        public ulong Program { get; } = program;

        public long Started { get; } = started;

        /// <summary>When a worker predicted the same key (0 = not yet).</summary>
        public long SameKeyAt { get; set; }

        /// <summary>The fields of the closest other prediction that differ (null = none for the program).</summary>
        public string? Closest { get; set; }

        public int PredictedForProgram { get; set; }
    }

    private readonly object _lock = new();
    private readonly List<Entry> _entries = [];
    private readonly Dictionary<ulong, Queue<(TKey Key, long At)>> _predictions = [];
    private int _built;

    /// <summary>GPU-thread pipelines noted, including those past <see cref="Capacity"/>.</summary>
    public int Built => Volatile.Read(ref _built);

    /// <summary>A worker predicted <paramref name="key"/> for fragment program <paramref name="program"/>.</summary>
    public void NotePredicted(TKey key, ulong program, long timestamp)
    {
        lock (_lock)
        {
            foreach (Entry entry in _entries)
            {
                if (entry.SameKeyAt == 0 && entry.Program == program && entry.Key.Equals(key))
                {
                    entry.SameKeyAt = timestamp;
                }
            }

            if (!_predictions.TryGetValue(program, out Queue<(TKey Key, long At)>? list))
            {
                if (_predictions.Count >= Programs)
                {
                    return;
                }

                list = new Queue<(TKey Key, long At)>(PredictionsPerProgram);
                _predictions[program] = list;
            }

            if (list.Count == PredictionsPerProgram)
            {
                list.Dequeue();
            }

            list.Enqueue((key, timestamp));
        }
    }

    /// <summary>The GPU thread starts building <paramref name="key"/> (fragment program <paramref name="program"/>) itself.</summary>
    public void NoteBuilt(TKey key, ulong program, long timestamp)
    {
        Interlocked.Increment(ref _built);
        lock (_lock)
        {
            if (_entries.Count >= Capacity)
            {
                return;
            }

            var entry = new Entry(key, program, timestamp);
            if (_predictions.TryGetValue(program, out Queue<(TKey Key, long At)>? list))
            {
                entry.PredictedForProgram = list.Count;
                int best = int.MaxValue;
                foreach ((TKey predicted, long at) in list)
                {
                    if (predicted.Equals(key))
                    {
                        entry.SameKeyAt = at;
                        break;
                    }

                    List<string> fields = diff(key, predicted);
                    if (fields.Count < best)
                    {
                        best = fields.Count;
                        entry.Closest = string.Join(", ", fields);
                    }
                }
            }

            _entries.Add(entry);
        }
    }

    /// <summary>One line per kept pipeline, for the report ("none" when the GPU thread built none).</summary>
    public string Describe()
    {
        lock (_lock)
        {
            if (_entries.Count == 0)
            {
                return "none";
            }

            var parts = new List<string>(_entries.Count);
            foreach (Entry entry in _entries)
            {
                parts.Add($"fs {entry.Program:X16}: {Classify(entry)}");
            }

            int more = Built - _entries.Count;
            return string.Join("; ", parts) + (more > 0 ? $"; {more} more not listed" : "");
        }
    }

    private static string Classify(Entry entry)
    {
        if (entry.SameKeyAt != 0)
        {
            double ms = (entry.SameKeyAt - entry.Started) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            return ms >= 0
                ? FormattableString.Invariant($"same key, the worker reached it {ms:F1} ms late")
                : FormattableString.Invariant($"same key, predicted {-ms:F1} ms before but not built in time");
        }

        return entry.Closest == null
            ? "not reached by a worker"
            : $"another key ({entry.PredictedForProgram} predicted), closest differs in [{entry.Closest}]";
    }
}
