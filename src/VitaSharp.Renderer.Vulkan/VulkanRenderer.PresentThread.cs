using Silk.NET.Vulkan;
using VitaSharp.Core.Util;

namespace VitaSharp.Renderer.Vulkan;

/// <summary>
/// VITASHARP_PRESENT_THREAD=1: vkQueuePresentKHR runs on a thread of its own instead of the GPU worker (on the Mali-G57
/// it took 2.6-3.6 ms of the worker's frame). One present at most is in flight: the worker hands the image over and goes
/// on with the next frame; the next acquire, a swapchain change, a device wait or the renderer's end first wait for it.
/// The queue is shared by both threads, so every vkQueueSubmit/vkQueuePresentKHR holds <see cref="_queueLock"/>; the
/// swapchain is never used by both at once (the acquire waits for the present).
/// <para>
/// VITASHARP_PRESENT_THREAD=queue:
/// the same, on a queue of its own (<see cref="VkCore.TryGetPresentQueue"/>). Android
/// takes the image at once and then, still inside vkQueuePresentKHR, may wait until the GPU finished the image queued
/// before it (BufferQueueProducer, "Throttling EGL Production"): two flips close together kept the GPU worker asleep
/// there for 12-15 ms with the next frame's work already queued (FIFA 13 on a Helio G99: 4.4-5.5 ms
/// per flip, and most of its frames of three vblanks). On the renderer's own queue the present thread would hold the
/// queue's lock all that time and the next submit would wait just the same; and the fence that goes with an image would
/// also cover what was submitted on that queue before the present. A device with no queue to spare presents from the
/// worker, as with 0.
/// </para>
/// </summary>
public sealed unsafe partial class VulkanRenderer
{
    /// <summary>Where the presents are made: the GPU worker, a thread on the renderer's queue, or one on its own.</summary>
    internal enum PresentMode
    {
        Worker, Thread, Queue
    }

    /// <summary>The mode for a value of <see cref="EnvVars.PresentThread"/>; unset or anything
    /// else (0): the GPU worker.</summary>
    internal static PresentMode PresentModeFrom(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "1" => PresentMode.Thread,
        "queue" => PresentMode.Queue,
        _ => PresentMode.Worker,
    };

    /// <summary>The mode a renderer or a device made now gets.</summary>
    internal static PresentMode PresentModeAsked() =>
        PresentModeFrom(Environment.GetEnvironmentVariable(EnvVars.PresentThread), OperatingSystem.IsAndroid());

    /// <summary>Unset is <see cref="PresentMode.Queue"/> on the phone (PhoneDefaults) and the GPU worker elsewhere.</summary>
    internal static PresentMode PresentModeFrom(string? value, bool phone) =>
        phone && string.IsNullOrWhiteSpace(value) ? PresentMode.Queue : PresentModeFrom(value);

    /// <summary>Read per renderer (not static): tests compare the modes in one process.</summary>
    private readonly PresentMode _presentMode = PresentModeAsked();
    /// <summary>Tests: runs where vkQueuePresentKHR would block, with the queue's lock held.</summary>
    internal Action? PresentCallForTests { get; set; }

    internal VkCore CoreForTests => _core;

    private string? _presentPath;

    /// <summary>Where the last present was made: "queue" asked for on a device with no queue to spare, or whose second
    /// queue the PSP compat core took meanwhile, says the worker.</summary>
    public string? PresentPath => Volatile.Read(ref _presentPath);

    internal long PresentsOnOwnQueue => _presentsOnOwnQueue;

    internal long PresentsWithNoQueueToSpare => _presentsWithNoQueueToSpare;

    /// <summary>The queue of the present that is pending, and what its users lock.</summary>
    private Queue _pendingQueue;
    private object _pendingQueueLock = new();
    /// <summary>Presents made on a queue of their own, and the time inside vkQueuePresentKHR (PERF sync).</summary>
    private long _presentsOnOwnQueue, _presentsWithNoQueueToSpare, _presentCalls, _presentCallTicks, _presentCallMaxTicks, _presentCallsOver2Ms;
    /// <summary>Time the worker waited for a present in flight (the next acquire, a surface change).</summary>
    private long _presentDrainTicks;

    /// <summary>The queue's external synchronization (vkQueueSubmit on the worker, vkQueuePresentKHR on the present thread).</summary>
    private readonly object _queueLock = new();
    private readonly object _presentSlot = new();
    private Thread? _presentThread;
    private bool _presentPending, _presentQuit;
    private SwapchainKHR _pendingSwapchain;
    private uint _pendingIndex;
    private Silk.NET.Vulkan.Semaphore _pendingWait;
    private long _pendingInputReadUs;

    /// <summary>Hands the present to the present thread (starting it the first time); the caller holds _presentLock.</summary>
    private void QueuePresentAsync(Queue queue, object queueLock, uint index, Silk.NET.Vulkan.Semaphore wait, long inputReadUs)
    {
        if (_presentThread == null)
        {
            _presentThread = new Thread(PresentThreadMain) { IsBackground = true, Name = PresentThreadName };
            _presentThread.Start();
            Log.Info($"{EnvVars.PresentThread}: vkQueuePresentKHR runs on its own thread, on {(_presentMode == PresentMode.Queue ? "a queue of its own" : "the renderer's queue")}");
        }
        lock (_presentSlot)
        {
            while (_presentPending)
            {
                Monitor.Wait(_presentSlot);
            }

            _pendingQueue = queue;
            _pendingQueueLock = queueLock;
            _pendingSwapchain = _swapchain;
            _pendingIndex = index;
            _pendingWait = wait;
            _pendingInputReadUs = inputReadUs;
            _presentPending = true;
            Monitor.PulseAll(_presentSlot);
        }
    }

    /// <summary>Waits until no present is in flight (before an acquire, a swapchain change, vkDeviceWaitIdle, the end).</summary>
    private void DrainPresent()
    {
        if (_presentThread == null)
        {
            return;
        }

        lock (_presentSlot)
        {
            if (!_presentPending)
            {
                return;
            }

            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            while (_presentPending)
            {
                Monitor.Wait(_presentSlot);
            }

            _presentDrainTicks += System.Diagnostics.Stopwatch.GetTimestamp() - t0;
        }
    }

    private void NotePresentCall(long ticks)
    {
        _presentCalls++;
        _presentCallTicks += ticks;
        _presentCallMaxTicks = Math.Max(_presentCallMaxTicks, ticks);
        if (Ms(ticks) > 2)
        {
            _presentCallsOver2Ms++;
        }
    }

    private string PresentCallReport()
    {
        double calls = Math.Max(1, _presentCalls);
        return $"; vkQueuePresentKHR {Ms(_presentCallTicks) / calls:F3} ms each ({_presentCalls} calls, {_presentCallsOver2Ms} over 2 ms, max {Ms(_presentCallMaxTicks):F1}; mode {_presentMode}, {_presentsOnOwnQueue} on a queue of their own, {_presentsWithNoQueueToSpare} from the worker with none to spare, worker waited {Ms(_presentDrainTicks) / calls:F3} ms each for one in flight)";
    }

    private const string PresentThreadName = "VitaSharp present";

    /// <summary>The present thread, named in the PERF thread lines and PERF clusters while it runs.</summary>
    private void PresentThreadMain()
    {
        NativeThread.Register(PresentThreadName, NativeThread.Role.Present);
        try
        {
            PresentLoop();
        }
        finally
        {
            NativeThread.Unregister(PresentThreadName);
        }
    }

    private void PresentLoop()
    {
        while (true)
        {
            Queue queue;
            object queueLock;
            SwapchainKHR swapchainKHR;
            uint index;
            Silk.NET.Vulkan.Semaphore wait;
            long inputReadUs;
            lock (_presentSlot)
            {
                while (!_presentPending && !_presentQuit)
                {
                    Monitor.Wait(_presentSlot);
                }

                if (_presentQuit && !_presentPending)
                {
                    return;
                }

                queue = _pendingQueue;
                queueLock = _pendingQueueLock;
                swapchainKHR = _pendingSwapchain;
                index = _pendingIndex;
                wait = _pendingWait;
                inputReadUs = _pendingInputReadUs;
            }
            try
            {
                PresentNow(queue, queueLock, swapchainKHR, index, wait, inputReadUs);
            }
            catch (Exception e)
            {
                Log.Warn($"present thread: {e.Message}");
            }
            lock (_presentSlot)
            {
                _presentPending = false;
                Monitor.PulseAll(_presentSlot);
            }
        }
    }

    private void StopPresentThread()
    {
        if (_presentThread == null)
        {
            return;
        }

        lock (_presentSlot)
        {
            _presentQuit = true;
            Monitor.PulseAll(_presentSlot);
        }
        _presentThread.Join();
        _presentThread = null;
    }
}
