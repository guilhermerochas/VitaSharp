namespace VitaSharp.Renderer.Vulkan;

/// <summary>Writes the title's driver pipeline cache to its file.</summary>
internal interface IDriverCacheWriter
{
    /// <param name="reason">why it is written now, for the log line</param>
    void Write(string reason);
}

/// <summary>
/// Decides when the title's driver pipeline cache is written. The file reaches hundreds of megabytes (520 MB in Killzone:
/// Mercenary), so it is written only when it has something new:
/// <list type="bullet">
/// <item>a pipeline the driver found in the cache adds nothing and does not count;</item>
/// <item>every <see cref="SaveEveryPipelines"/> new pipelines during the game (a killed process keeps most of them);</item>
/// <item>never while the game waits for its recorded pipelines (<see cref="BeginBootLoad"/>): once at the end, if any of
/// them was new;</item>
/// <item>a request made during a write is served by another write after it, whose data has what the first one missed.</item>
/// </list>
/// Thread-safe: the shader workers and the GPU thread report their pipelines here.
/// </summary>
/// <param name="writer">writes the file</param>
/// <param name="run">runs a write in the background (the thread pool; a test holds it)</param>
internal sealed class DriverCacheSaver(IDriverCacheWriter writer, Action<Action> run)
{
    /// <summary>New pipelines between two writes during the game.</summary>
    public const int SaveEveryPipelines = 96;

    private readonly object _lock = new();
    private int _newPipelines;
    private int _bootLoads;
    private bool _writing;
    private string? _requested;

    /// <summary>A pipeline was created. <see cref="DriverCacheAnswer.Unknown"/> counts as new: writing once too often
    /// loses nothing.</summary>
    public void PipelineCreated(DriverCacheAnswer cacheAnswer)
    {
        if (cacheAnswer == DriverCacheAnswer.Hit)
        {
            return;
        }

        int newPipelines = Interlocked.Increment(ref _newPipelines);
        if (newPipelines >= SaveEveryPipelines && Volatile.Read(ref _bootLoads) == 0)
        {
            Request($"{SaveEveryPipelines} new pipelines");
        }
    }

    /// <summary>The game starts waiting for its recorded pipelines: no write until <see cref="EndBootLoad"/>.</summary>
    public void BeginBootLoad() => Interlocked.Increment(ref _bootLoads);

    /// <summary>The wait ended (or was cancelled): what it added is written now.</summary>
    public void EndBootLoad()
    {
        Interlocked.Decrement(ref _bootLoads);
        RequestIfNew("end of the shader cache load");
    }

    /// <summary>Asks for a write if there is a new pipeline since the last one; during a boot load its end asks.</summary>
    public void RequestIfNew(string reason)
    {
        if (Volatile.Read(ref _newPipelines) > 0 && Volatile.Read(ref _bootLoads) == 0)
        {
            Request(reason);
        }
    }

    private void Request(string reason)
    {
        lock (_lock)
        {
            _requested ??= reason;
            if (_writing)
            {
                return; // the write under way serves it when it ends
            }

            _writing = true;
        }

        run(WriteRequested);
    }

    private void WriteRequested()
    {
        while (true)
        {
            string reason;
            lock (_lock)
            {
                if (_requested == null)
                {
                    _writing = false;
                    return;
                }

                reason = _requested;
                _requested = null;
                // before the write reads the cache: a pipeline created meanwhile counts for the next one
                Interlocked.Exchange(ref _newPipelines, 0);
            }

            writer.Write(reason);
        }
    }
}
