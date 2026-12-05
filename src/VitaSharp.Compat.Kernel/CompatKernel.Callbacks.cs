namespace VitaSharp.Core.Compat.Kernel;

/// <summary>A function of the title's that runs on the thread that made it, once it was notified and the thread waits
/// with callbacks.</summary>
internal sealed class CompatCallback(int uid, string name, CompatThread thread, uint entry, uint argument)
{
    public int Uid => uid;

    public string Name => name;

    public CompatThread Thread => thread;

    public uint Entry => entry;

    public uint Argument => argument;

    /// <summary>The notifications since it last ran.</summary>
    public uint NotifyCount { get; set; }

    /// <summary>The last notification's argument.</summary>
    public uint NotifyArgument { get; set; }

    public static CompatCallback? Transfer(CompatStateStream stream, CompatCallback? callback)
    {
        return stream.Object(
            callback,
            kept => new CompatCallback(
                stream.Value(kept?.Uid ?? 0),
                stream.Name(kept?.Name),
                CompatThread.Transfer(stream, kept?.Thread)!,
                stream.Value(kept?.Entry ?? 0),
                stream.Value(kept?.Argument ?? 0)),
            kept =>
            {
                kept.NotifyCount = stream.Value(kept.NotifyCount);
                kept.NotifyArgument = stream.Value(kept.NotifyArgument);
            });
    }
}

/// <summary>What a thread goes back to after a callback.</summary>
internal sealed class CompatCallbackFrame(uint[] gpr, uint pc, CompatWait wait)
{
    public uint[] Gpr => gpr;

    public uint Pc => pc;

    public CompatWait Wait => wait;

    /// <summary>The callback that runs.</summary>
    public CompatCallback? Callback { get; set; }

    public static CompatCallbackFrame? Transfer(CompatStateStream stream, CompatCallbackFrame? frame)
    {
        return stream.Object(
            frame,
            kept =>
            {
                uint[] gpr = kept?.Gpr ?? new uint[32];
                stream.Fixed(gpr);
                return new CompatCallbackFrame(gpr, stream.Value(kept?.Pc ?? 0), CompatWait.Transfer(stream, kept?.Wait ?? new CompatWait()));
            },
            kept => kept.Callback = CompatCallback.Transfer(stream, kept.Callback));
    }
}

/// <summary>The compat kernel's callbacks: a notified one is called on its thread as if from inside the wait, and the
/// wait goes on after it.</summary>
public sealed partial class CompatKernel
{
    /// <summary>A callback that waits with callbacks lets others run, but not deeper.</summary>
    private const int DeepestCallback = 2;

    /// <summary>The callbacks return into the system call here, in the usersystemlib's memory.</summary>
    private const uint CallbackReturnAddress = CompatKernelMemory.UserStart;

    private readonly Dictionary<int, CompatCallback> _callbacks = [];

    /// <summary>Makes a callback of the running thread; its id.</summary>
    internal uint CreateCallback(string name, uint entry, uint argument)
    {
        CompatCallback callback = new(NewUid(), name, _current!, entry, argument);
        _callbacks[callback.Uid] = callback;
        _current!.Callbacks = [.. _current.Callbacks, callback];
        return (uint)callback.Uid;
    }

    /// <summary>The callback of an id; null when there is none.</summary>
    internal CompatCallback? FindCallback(uint uid)
    {
        return _callbacks.GetValueOrDefault((int)uid);
    }

    internal void DeleteCallback(CompatCallback callback)
    {
        _callbacks.Remove(callback.Uid);
        callback.Thread.Callbacks = Array.FindAll(callback.Thread.Callbacks, kept => kept != callback);
    }

    /// <summary>The running thread's notified callbacks run before its call returns; false when there are none.</summary>
    internal bool RunCallbacks()
    {
        if (_current!.NotifiedCallback == null)
        {
            return false;
        }

        Wait(CompatWaitKind.None, 0, null, callbacks: true);
        return true;
    }

    internal static bool CanRunCallback(CompatThread thread)
    {
        return thread.Status == CompatThreadStatus.Waiting && thread.Wait.RunsCallbacks && thread.Frames.Count < DeepestCallback && thread.NotifiedCallback != null;
    }

    /// <summary>A waiting thread's context becomes a call of its notified callback.</summary>
    private static void StartCallback(CompatThread thread)
    {
        thread.Frames.Push(new CompatCallbackFrame([.. thread.Gpr], thread.Pc, thread.Wait));
        thread.Wait = new CompatWait();
        CallNotified(thread);
    }

    /// <summary>(notifications, the last one's argument, the callback's argument)</summary>
    private static void CallNotified(CompatThread thread)
    {
        CompatCallbackFrame frame = thread.Frames.Peek();
        CompatCallback callback = thread.NotifiedCallback!;
        frame.Callback = callback;
        thread.Gpr[4] = callback.NotifyCount;
        thread.Gpr[5] = callback.NotifyArgument;
        thread.Gpr[6] = callback.Argument;
        thread.Gpr[29] = frame.Gpr[29] - StackReturnArea;
        thread.Gpr[31] = CallbackReturnAddress;
        thread.Pc = callback.Entry;
        callback.NotifyCount = 0;
        callback.NotifyArgument = 0;
    }

    /// <summary>A callback returned: a result that is not 0 deletes it. The thread's other notified ones run, then its
    /// wait goes on.</summary>
    private static uint CallbackReturned(CompatKernel kernel)
    {
        CompatThread thread = kernel._current!;
        uint result = kernel._core.Gpr[2];
        if (!thread.Frames.TryPeek(out CompatCallbackFrame? frame))
        {
            return CompatKernelError.IllegalContext;
        }

        // the floating point registers stay as the callback left them, as after any call
        thread.SaveContext(kernel._core);
        kernel._current = null;
        if (result != 0)
        {
            kernel.DeleteCallback(frame.Callback!);
        }

        if (thread.NotifiedCallback != null)
        {
            CallNotified(thread);
            kernel.MakeReady(thread);
        }
        else
        {
            thread.Frames.Pop();
            frame.Gpr.CopyTo(thread.Gpr, 0);
            thread.Pc = frame.Pc;
            thread.Wait = frame.Wait;
            kernel.GoOnWaiting(thread);
        }

        if (thread.Status == CompatThreadStatus.Ready)
        {
            // it never gave the core away
            thread.ReadyOrder = --kernel._firstReadyOrder;
        }

        return result;
    }

    /// <summary>A wait goes on after a callback, at the end of the queue; what it waits for may be there by now.</summary>
    private void GoOnWaiting(CompatThread thread)
    {
        thread.Status = CompatThreadStatus.Waiting;
        thread.Wait.Order = ++_lastWaitOrder;
        if (ResultAfterCallback(thread) is { } result)
        {
            Wake(thread, result);
        }
        else if (thread.Wait.WakeTimeUs != null)
        {
            // the core's run was cut for the wake-ups known before this one
            _core.Stop();
        }
    }

    /// <summary>What the waiting call answers now; null: the thread has to wait on.</summary>
    private uint? ResultAfterCallback(CompatThread thread)
    {
        CompatWait wait = thread.Wait;
        switch (wait.Kind)
        {
            case CompatWaitKind.None:
                return thread.Gpr[2];
            case CompatWaitKind.Sleep when thread.WakeupCount > 0:
                thread.WakeupCount--;
                return CompatKernelError.Ok;
            case CompatWaitKind.Vblank:
                return wait.VblankTarget <= Vblanks ? CompatKernelError.Ok : null;
            case CompatWaitKind.ThreadEnd:
                CompatThread? waited = FindThread(wait.Uid);
                if (waited == null)
                {
                    return CompatKernelError.WaitDeleted;
                }

                return waited.Status == CompatThreadStatus.Dormant ? waited.ExitStatus : null;
            case CompatWaitKind.Object:
                if (!_objects.TryGetValue(wait.Uid, out CompatWaitObject? wanted))
                {
                    return CompatKernelError.WaitDeleted;
                }

                return wanted.TryGive(this, thread) ? CompatKernelError.Ok : null;
            default:
                return null;
        }
    }
}
