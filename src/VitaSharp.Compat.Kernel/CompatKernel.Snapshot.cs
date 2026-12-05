using VitaSharp.Core.SaveState;

namespace VitaSharp.Core.Compat.Kernel;

/// <summary>
/// The kernel's save state (docs/notes/save-states.md "The PSP compat core"), taken between two runs: the core, then everything
/// the kernel keeps about the title. The memory, the PSP-side hardware, the shared SRAM and the mailbox are SceCompat's. A
/// request ScePspemu still has cannot be saved: the save waits for its answer.
/// </summary>
public sealed partial class CompatKernel : ISnapshotState
{
    /// <summary>What the state has changes with it: another one is refused, never half read.</summary>
    private const int SnapshotVersion = 4;

    private const uint SnapshotEnd = 0x4B505350;

    /// <summary>Why the kernel cannot be saved now; null: it can.</summary>
    private string? SnapshotProblem()
    {
        CompatHostCall? pending = _hostCalls.Values.FirstOrDefault();
        return pending == null ? null : $"the PSP title waits for an answer ({pending.Description})";
    }

    void ISnapshotState.SaveState(SnapshotWriter w)
    {
        if (SnapshotProblem() is { } problem)
        {
            throw new SnapshotRetryException(problem);
        }

        w.Write(SnapshotVersion);
        w.Write((ISnapshotState)_core);
        Transfer(new CompatStateStream(w));
        w.Write(SnapshotEnd);
    }

    void ISnapshotState.LoadState(SnapshotReader r)
    {
        try
        {
            int version = r.ReadInt32();
            if (version != SnapshotVersion)
            {
                throw new SnapshotException($"the save state's PSP kernel is of version {version}, this build's of {SnapshotVersion}");
            }

            r.ReadInto(_core);
            lock (_tablesLock)
            {
                Transfer(new CompatStateStream(r));
            }

            if (r.ReadUInt32() != SnapshotEnd)
            {
                throw CompatStateStream.Damaged();
            }
        }
        catch (Exception problem) when (problem is SnapshotException or ArgumentException or InvalidOperationException or KeyNotFoundException or IndexOutOfRangeException or OverflowException)
        {
            // half a title must not run
            State = CompatKernelState.Failed;
            Failure = "save state not loaded: " + problem.Message;
            CompatLog.Warn("compat kernel: " + Failure);
            throw problem as SnapshotException ?? CompatStateStream.Damaged();
        }
    }

    private void Transfer(CompatStateStream stream)
    {
        TransferScheduler(stream);
        TransferObjects(stream);
        TransferInterrupts(stream);
        TransferHost(stream);
        TransferPicture(stream);
        TransferPad(stream);
        TransferSound(stream);
    }

    private void TransferScheduler(CompatStateStream stream)
    {
        State = stream.Value(State);
        Failure = stream.Text(Failure);
        _lastUid = stream.Value(_lastUid);
        _skippedUs = stream.Value(_skippedUs);
        _booted = stream.Value(_booted);
        _wakingCore = stream.Value(_wakingCore);
        _idleThreads = stream.Text(_idleThreads);
        _lastReadyOrder = stream.Value(_lastReadyOrder);
        _firstReadyOrder = stream.Value(_firstReadyOrder);
        _lastWaitOrder = stream.Value(_lastWaitOrder);
        _interruptContext = CompatThread.Transfer(stream, _interruptContext)!;
        List<CompatThread> threads = stream.Items(_threads.Values, thread => CompatThread.Transfer(stream, thread)!);
        List<CompatCallback> callbacks = stream.Items(_callbacks.Values, callback => CompatCallback.Transfer(stream, callback)!);
        if (stream.IsLoading)
        {
            _threads.Clear();
            threads.ForEach(thread => _threads.Add(thread.Uid, thread));
            _callbacks.Clear();
            callbacks.ForEach(callback => _callbacks.Add(callback.Uid, callback));
        }

        _current = CompatThread.Transfer(stream, _current);
        _dispatchSuspendedBy = CompatThread.Transfer(stream, _dispatchSuspendedBy);
        _modules = [.. stream.Items(_modules, module => CompatModule.Transfer(stream, module)!)];
        _loader.LastRefused = stream.Text(_loader.LastRefused);
        _linker.Transfer(stream);
        _threadReturnCode = _linker.CodeOf("", ThreadReturnName);
        _callbackReturnCode = _linker.CodeOf("", CallbackReturnName);
        _interruptReturnCode = _linker.CodeOf("", InterruptReturnName);
        _fileThreadCode = _linker.CodeOf("", FileThreadName);
        UserPartition.Transfer(stream);
        stream.Values(_memoryBlocks);
    }

    private void TransferObjects(CompatStateStream stream)
    {
        List<CompatWaitObject> objects = stream.Items(_objects.Values, kept => stream.Object(kept, old => MakeObject(stream, old), made => made.Transfer(stream))!);
        if (stream.IsLoading)
        {
            _objects.Clear();
            objects.ForEach(kept => _objects.Add(kept.Uid, kept));
        }
    }

    /// <summary>The types' numbers are the state's: new ones go at the end.</summary>
    private CompatWaitObject MakeObject(CompatStateStream stream, CompatWaitObject? kept)
    {
        int type = stream.Value(kept switch
        {
            CompatSemaphore => 1,
            CompatEventFlag => 2,
            CompatLightMutex => 4,
            CompatMutex => 3,
            CompatMessageBox => 5,
            CompatFixedPool => 6,
            CompatVariablePool => 7,
            CompatMessagePipe => 8,
            CompatFileOperation => 9,
            null => 0,
            _ => throw new SnapshotException($"the PSP kernel's {kept.TypeName} has no save state"),
        });
        string name = stream.Name(kept?.Name);
        uint attributes = stream.Value(kept?.Attributes ?? 0);
        switch (type)
        {
            case 1:
                CompatSemaphore? semaphore = kept as CompatSemaphore;
                return new CompatSemaphore(name, attributes, stream.Value(semaphore?.InitialCount ?? 0), stream.Value(semaphore?.MaximumCount ?? 0));
            case 2:
                return new CompatEventFlag(name, attributes, stream.Value((kept as CompatEventFlag)?.InitialPattern ?? 0));
            case 3:
                return new CompatMutex(name, attributes, stream.Value((kept as CompatMutex)?.InitialCount ?? 0));
            case 4:
                CompatLightMutex? light = kept as CompatLightMutex;
                return new CompatLightMutex(name, attributes, stream.Value(light?.InitialCount ?? 0), Memory, stream.Value(light?.WorkArea ?? 0));
            case 5:
                return new CompatMessageBox(name, attributes);
            case 6:
                CompatFixedPool? blocks = kept as CompatFixedPool;
                return new CompatFixedPool(
                    name,
                    attributes,
                    stream.Value(blocks?.Address ?? 0),
                    stream.Value(blocks?.BlockSize ?? 0),
                    stream.Value(blocks?.Spacing ?? 0),
                    (int)stream.Value(blocks?.BlockCount ?? 0));
            case 7:
                CompatVariablePool? pool = kept as CompatVariablePool;
                return new CompatVariablePool(name, attributes, stream.Value(pool?.Address ?? 0), stream.Value(pool?.Size ?? 0) + CompatVariablePool.Overhead);
            case 8:
                CompatMessagePipe? pipe = kept as CompatMessagePipe;
                return new CompatMessagePipe(name, attributes, stream.Value(pipe?.Address ?? 0), stream.Value(pipe?.Size ?? 0));
            case 9:
                CompatFileOperation? operation = kept as CompatFileOperation;
                return new CompatFileOperation(name, stream.Value(operation?.FileId ?? 0), stream.Value(operation?.ThreadUid ?? 0));
            default:
                throw CompatStateStream.Damaged();
        }
    }

    private void TransferInterrupts(CompatStateStream stream)
    {
        List<CompatSubInterrupt> subInterrupts = stream.Items(_subInterrupts.Values, handler => CompatSubInterrupt.Transfer(stream, handler)!);
        List<CompatTimer> timers = stream.Items(_timers.Values, timer => TransferTimer(stream, timer)!);
        if (stream.IsLoading)
        {
            _subInterrupts.Clear();
            subInterrupts.ForEach(handler => _subInterrupts.Add((handler.Interrupt, handler.Number), handler));
            _timers.Clear();
            timers.ForEach(timer => _timers.Add(timer.Uid, timer));
        }

        TransferGraphics(stream);
        stream.Refill(_pendingInterrupts, stream.Items(_pendingInterrupts, handler => TransferHandler(stream, handler)!));
        _runningInterrupt = TransferHandler(stream, _runningInterrupt);
        _interruptsSuspended = stream.Value(_interruptsSuspended);
        _lastVblankUs = stream.Value(_lastVblankUs);
    }

    private static CompatTimer? TransferTimer(CompatStateStream stream, CompatTimer? timer)
    {
        return stream.Object(
            timer,
            kept => stream.Value(kept is CompatAlarm)
                ? new CompatAlarm(stream.Value(kept?.Entry ?? 0), stream.Value((kept as CompatAlarm)?.Argument ?? 0))
                : new CompatVirtualTimer(stream.Name((kept as CompatVirtualTimer)?.Name)),
            kept => kept.Transfer(stream));
    }

    private static CompatInterruptHandler? TransferHandler(CompatStateStream stream, CompatInterruptHandler? handler)
    {
        int type = stream.Value(handler switch
        {
            CompatSubInterrupt => 1,
            CompatTimer => 2,
            CompatDisplayListHandler => 3,
            null => 0,
            _ => throw new SnapshotException($"the PSP kernel's {handler.Description} has no save state"),
        });
        return type switch
        {
            0 => null,
            1 => CompatSubInterrupt.Transfer(stream, handler as CompatSubInterrupt),
            2 => TransferTimer(stream, handler as CompatTimer),
            3 => stream.Object(handler as CompatDisplayListHandler, kept => CompatDisplayListHandler.Make(stream, kept)),
            _ => throw CompatStateStream.Damaged(),
        };
    }

    private void TransferGraphics(CompatStateStream stream)
    {
        for (int i = 0; i < _displayLists.Length; i++)
        {
            _displayLists[i] = CompatDisplayList.Transfer(stream, _displayLists[i]);
        }

        stream.Refill(_displayQueue, stream.Items(_displayQueue, list => CompatDisplayList.Transfer(stream, list)!));
        _nextDisplayList = stream.Value(_nextDisplayList);
        _graphicsCallbacks = stream.Value(_graphicsCallbacks);
        _graphicsDueUs = stream.Optional(_graphicsDueUs);
        CompiledSdkVersion = stream.Value(CompiledSdkVersion);
        EdramTranslation = stream.Value(EdramTranslation);
    }

    /// <summary>No request is under way: <see cref="SnapshotProblem"/>.</summary>
    private void TransferHost(CompatStateStream stream)
    {
        _hostState = stream.Value(_hostState);
        _hostRequests = stream.Value(_hostRequests);
        _hostAnswers = stream.Value(_hostAnswers);
        _titlePath = stream.Text(_titlePath);
        _lastHostError = stream.Text(_lastHostError);
        _commandSlotFull = stream.Value(_commandSlotFull);
        _nextHostArea = stream.Value(_nextHostArea);
        stream.Stack(_freeHostAreas, stream.Value);
        CurrentDirectory = stream.Text(CurrentDirectory);
        AsyncPriority = stream.Value(AsyncPriority);
        stream.Values(_stickCallbacks);
        stream.Refill(_refusedControls, stream.Items(_refusedControls, stream.Name));
        List<CompatFile> files = stream.Items(_files.Values, file => CompatFile.Transfer(stream, file)!);
        if (stream.IsLoading)
        {
            _hostCalls.Clear();
            _unpostedCalls.Clear();
            _files.Clear();
            files.ForEach(file => _files.Add(file.Id, file));
        }
    }

    private void TransferPicture(CompatStateStream stream)
    {
        _scannedFrameBuffer = stream.Value(_scannedFrameBuffer);
        ShownFrameBuffer = stream.Value(ShownFrameBuffer);
        NextFrameBuffer = stream.Value(NextFrameBuffer);
    }

    private void TransferPad(CompatStateStream stream)
    {
        stream.Fixed(_padSamples);
        stream.Fixed(_rapidFires);
        _nextPadSample = stream.Value(_nextPadSample);
        _padSampleDue = stream.Value(_padSampleDue);
        _nextPadSampleUs = stream.Value(_nextPadSampleUs);
        _pad = stream.Value(_pad);
        _lastPadRead = stream.Optional(_lastPadRead);
        UnreadPadSamples = stream.Value(UnreadPadSamples);
        PadCycleUs = stream.Value(PadCycleUs);
        PadHasSticks = stream.Value(PadHasSticks);
        PadIdleThresholds = stream.Value(PadIdleThresholds);
        PadLatch = stream.Value(PadLatch);
    }

    private void TransferSound(CompatStateStream stream)
    {
        foreach (CompatSoundChannel channel in _soundChannels)
        {
            channel.Transfer(stream);
        }

        List<uint> unposted = stream.Items(_unpostedSound, stream.Value);
        if (stream.IsLoading)
        {
            _unpostedSound.Clear();
            unposted.ForEach(_unpostedSound.Enqueue);
        }

        _soundSlotFull = stream.Value(_soundSlotFull);
        _mixing = stream.Value(_mixing);
        _mixStartUs = stream.Value(_mixStartUs);
        _mixedBlocks = stream.Value(_mixedBlocks);
        _nextBlockUs = stream.Value(_nextBlockUs);
        _nextSource = stream.Value(_nextSource);
        _sourceBuffers = stream.Value(_sourceBuffers);
        _sourceEndUs = stream.Value(_sourceEndUs);
        SourceFrames = stream.Value(SourceFrames);
        SourceRate = stream.Value(SourceRate);
    }
}
