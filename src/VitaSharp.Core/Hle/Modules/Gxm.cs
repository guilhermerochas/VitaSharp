using System.Collections.Concurrent;
using System.Numerics;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Gxm;
using VitaSharp.Core.Gxm.Shader;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Memory;
using VitaSharp.Core.SaveState;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Hle.Modules;

/// <summary>SceGxm: GPU command recording. Draws become <see cref="GpuCommand"/>s executed by the GPU worker.</summary>
public sealed partial class Gxm : HleModule
{
    /// <summary>libgxm builds command lists in user mode; its kernel calls go through the GPU driver's own
    /// syscalls.</summary>
    public override HleCost DefaultCost => HleCost.UserLibrary;

    const int ERR_UNINITIALIZED = unchecked((int)0x805B0000), ERR_ALREADY_INITIALIZED = unchecked((int)0x805B0001),
        ERR_INVALID_VALUE = unchecked((int)0x805B0003), ERR_INVALID_POINTER = unchecked((int)0x805B0004),
        ERR_INVALID_ALIGNMENT = unchecked((int)0x805B0005), ERR_NOT_WITHIN_SCENE = unchecked((int)0x805B0006),
        ERR_WITHIN_SCENE = unchecked((int)0x805B0007), ERR_NULL_PROGRAM = unchecked((int)0x805B0008),
        ERR_UNSUPPORTED = unchecked((int)0x805B0009), ERR_RESERVE_FAILED = unchecked((int)0x805B000B),
        ERR_DRIVER = unchecked((int)0x805B0017),
        // Vita3K gxm/types.h only (absent from vita-headers)
        ERR_WITHIN_COMMAND_LIST = unchecked((int)0x805B002C), ERR_NOT_WITHIN_COMMAND_LIST = unchecked((int)0x805B002D);

    const uint TexLinearStrided = 0xC0000000, TexSwizzled = 0, TexCube = 0x40000000, TexLinear = 0x60000000, TexTiled = 0x80000000,
        TexSwizzledArbitrary = 0xA0000000, TexCubeArbitrary = 0xE0000000;

    readonly ConcurrentDictionary<uint, GxmContext> _contexts = new();
    readonly ConcurrentDictionary<uint, GxmRenderTarget> _renderTargets = new();
    readonly ConcurrentDictionary<uint, GxmShaderPatcher> _patchers = new();
    readonly GxmProgramTable<GxmVertexProgram> _vertexPrograms = new();
    readonly GxmProgramTable<GxmFragmentProgram> _fragmentPrograms = new();
    readonly ConcurrentDictionary<uint, GxmSyncObject> _syncObjects = new();
    readonly ConcurrentDictionary<uint, (uint Base, uint Size)> _mapped = new();

    bool _initialized;
    uint _notificationRegion, _parameterBufferSize;
    uint _displayCallback, _displayDataSize;
    BoundedQueue<(uint Data, GpuQueue.Fence Done, GxmSyncObject? Old, long OldDisplays, long InputReadUs)>? _displayQueue;
    int _displayPending;
    /// <summary>displayQueueMaxPendingCount (capped at 3): entries queued or flipping at once.</summary>
    int _displayMaxInFlight = 2;
    readonly object _displayLock = new();
    GuestThread? _displayThread;

    /// <summary>
    /// libgxm 3.74's "SceGxmDisplayQueueComplete" event flag (libgxm_es4 0x8100B05C, 0x8100B578): the display queue
    /// thread sets bit 1 each time a callback has returned, and sceGxmDisplayQueueAddEntry, in the calling thread, waits
    /// on it (bit 1, OR with clear) while displayQueueMaxPendingCount entries are pending. A kernel wait: the caller
    /// sleeps in the thread manager (its core free for every other thread, no lock held) and the set wakes it as a
    /// thread. Used for a pending count of 1 only (<see cref="WaitsForTheCallback"/>); not kept in save states (a save
    /// waits for an empty queue, and a stale bit only makes the waiter look once more).
    /// </summary>
    [VitaSharp.Core.SaveState.SnapshotIgnore]
    readonly EventFlag _displayComplete = new() { Name = "SceGxmDisplayQueueComplete", Attr = EventFlag.AttrMulti };

    /// <summary>A pending count of 1 waits for the previous entry's callback to return before it accepts the next
    /// entry, as libgxm does; <see cref="EnvVars.DisplayQueueStrict"/>=0 keeps the old limit (one entry queued while the
    /// display thread holds the other). Larger counts keep their old path.</summary>
    bool WaitsForTheCallback => _displayMaxInFlight == 1 && !DisplayQueueLoose;

    GpuQueue Gpu => Emu.Gpu;
    /// <summary>The backend told about created programs and surfaces (null for a module without an emulator, in tests).</summary>
    IGpuBackend? CompileAheadBackend => Emu?.Gpu?.Backend;

    /// <summary>The program objects of two live handles (tests).</summary>
    internal (GxmVertexProgram? Vertex, GxmFragmentProgram? Fragment) ProgramsForTest(uint vertexProgram, uint fragmentProgram)
    {
        return (_vertexPrograms.GetValueOrDefault(vertexProgram), _fragmentPrograms.GetValueOrDefault(fragmentProgram));
    }

    uint AllocObj(uint size, string name)
    {
        uint a = Emu.Memory.Alloc(Math.Max(size, 16), name, MemoryRegion.User, 16);
        GuestMemory.Fill(a, 0, Math.Max(size, 16));
        return a;
    }

    /// <summary>The bytes of a shader patcher handle (a registered program id, a vertex or fragment program).</summary>
    const uint PatcherHandleSize = 16;

    [VitaSharp.Core.SaveState.SnapshotIgnore] readonly Lock _patcherHandleLock = new();
    /// <summary>The page the next patcher handles come from (0: none yet) and the bytes of it given out. Not saved: a
    /// loaded state has other memory, so the first handle after it starts a page of its own.</summary>
    [VitaSharp.Core.SaveState.SnapshotIgnore] uint _patcherHandlePage;
    [VitaSharp.Core.SaveState.SnapshotIgnore] uint _patcherHandleUsed;

    /// <summary>
    /// A zeroed shader patcher handle, many to a page. A block of its own took a whole page (4 KB) of the game's memory
    /// for 16 bytes, for good: a game that releases and creates its programs again as it streams levels lost 8 KB a pair.
    /// A released handle's address is not given out again: a context, a precomputed state or a command list may still
    /// name it, and would find another program there.
    /// </summary>
    uint AllocPatcherHandle()
    {
        lock (_patcherHandleLock)
        {
            if (_patcherHandlePage == 0 || _patcherHandleUsed + PatcherHandleSize > GuestMemory.PageSize)
            {
                _patcherHandlePage = AllocObj(GuestMemory.PageSize, "SceGxm shader patcher handles");
                _patcherHandleUsed = 0;
            }

            uint handle = _patcherHandlePage + _patcherHandleUsed;
            _patcherHandleUsed += PatcherHandleSize;
            return handle;
        }
    }

    // =========================================================== init / memory mapping

    /// <summary>sceGxmVshInitialize (SceGxmInternalForVsh, libpaf and the shell): the same parameters; its flags word
    /// (+0) differs from the public one, and neither is used here.</summary>
    [Hle]
    [Hle("sceGxmVshInitialize")]
    int sceGxmInitialize(uint pParams)
    {
        if (pParams == 0) return ERR_INVALID_POINTER;
        if (_initialized) return ERR_ALREADY_INITIALIZED;
        uint pendingMax = GuestMemory.R32(pParams + 4);
        _parameterBufferSize = GuestMemory.R32(pParams + 16);
        _displayCallback = GuestMemory.R32(pParams + 8);
        _displayDataSize = GuestMemory.R32(pParams + 12);
        _notificationRegion = Emu.Memory.Alloc(1 << 20, "SceGxmNotificationRegion", MemoryRegion.User);
        GuestMemory.Fill(_notificationRegion, 0, 1 << 20);
        _displayMaxInFlight = (int)Math.Clamp(pendingMax, 1u, 3u);
        lock (_displayLock)
        {
            _displayThread = null; // a thread of the session before this one that has not ended yet takes no entry of the new queue
            CreateDisplayQueue();
        }

        var t = K.CreateThread(DisplayQueueThreadName, 0, 64, 0x4000, 0, 0);
        t.HostBody = DisplayQueueThread;
        _displayThread = t;
        t.Start(0, 0);
        _initialized = true;
        Log.Info($"sceGxmInitialize: displayQueue pending={pendingMax} callback=0x{_displayCallback:X8} dataSize={_displayDataSize}");
        return 0;
    }

    /// <summary>The display queue thread's name (fixed: its identity in a save state, SaveState.IServiceThreadOwner).</summary>
    internal const string DisplayQueueThreadName = "SceGxmDisplayQueue";

    /// <summary>The display queue of <see cref="_displayMaxInFlight"/> entries (sceGxmInitialize, or a state load of a
    /// state that had one while this session has none yet).</summary>
    void CreateDisplayQueue()
    {
        int capacity = Math.Max(_displayMaxInFlight - 1, 1);
        _displayQueue = new BoundedQueue<(uint, GpuQueue.Fence, GxmSyncObject?, long, long)>(capacity);
        FrameRate.EarlyHold = 0; // a new display queue: no early hold measured yet
        if (UbLate)
        {
            GpuQueue.LateUniformCopy = CopyLateUniforms;
            HeldKickShare.CopyChunk = CopyHeldUniformChunk;
        }
    }

    void DisplayQueueThread(GuestThread self)
    {
        while (true)
        {
            (uint data, GpuQueue.Fence done, GxmSyncObject? old, long oldDisplays, long inputReadUs) entry;
            // a thread a state load let go, a queue a state load dropped (the state had none), or a thread that is still here
            // after sceGxmTerminate and a new sceGxmInitialize (two threads took the new queue's entries): no more entries
            bool current;
            BoundedQueue<(uint, GpuQueue.Fence, GxmSyncObject?, long, long)>? queue;
            lock (_displayLock)
            {
                current = ReferenceEquals(_displayThread, self);
                queue = _displayQueue;
            }

            if (!current || queue == null || self.Core.StopRequested)
            {
                break;
            }

            using (Scheduler.Block()) // blocked on the queue: do not hold an emulated core
            {
                // a process ended by the shell never calls sceGxmTerminate: its threads are asked to stop instead, and
                // this one waiting for an entry kept the process (its end event to the shell) 10 s past the shell's close
                try { if (!queue.TryTake(out entry, () => !self.Core.StopRequested)) break; }
                catch (InvalidOperationException) { break; } // queue completed
            }
            var (data, done, oldSync, oldDisplays, inputReadUs) = entry;
            // the hardware calls back once the frame's rendering completed and its results are in memory
            long rendering = System.Diagnostics.Stopwatch.GetTimestamp();
            using (Scheduler.Block())
            {
                done.Wait(() => Emu.Running);
            }

            GpuQueue.CountDisplayEntry(ProcessScope.CurrentPid, System.Diagnostics.Stopwatch.GetTimestamp() - rendering);
            if (!Emu.Running && Emu.MainModule != null && K.MainThread?.Status == ThreadStatus.Dormant) break;
            try
            {
                if (_displayCallback != 0)
                {
                    // the callback's sceDisplaySetFrameBuf flips this finished frame (Display.OnDisplayQueue)
                    Display.OnDisplayQueue = true;
                    Display.QueuedInputReadUs = inputReadUs;
                    self.CallGuest(_displayCallback, data);
                }
            }
            catch (GuestThreadExitException) { break; }
            catch (Exception e) { Log.Error($"display queue callback failed: {e.Message}"); }
            finally
            {
                Display.OnDisplayQueue = false;
                Emu.Memory.Free(data);
                // the flip is done: the old buffer is off screen, and scenes waiting to render into it may run
                if (oldSync != null)
                {
                    lock (oldSync)
                    {
                        if (oldSync.Released < oldDisplays)
                        {
                            oldSync.Released = oldDisplays;
                        }

                        Monitor.PulseAll(oldSync);
                    }

                    Gpu.DisplayReleased();
                }

                lock (_displayLock)
                {
                    GpuQueue.CountDisplayPending(ProcessScope.CurrentPid, _displayPending, _displayMaxInFlight);
                    _displayPending--;
                    Monitor.PulseAll(_displayLock);
                }

                // the read index moved: libgxm sets its "Complete" flag for an entry waiting for this callback
                if (WaitsForTheCallback)
                {
                    _displayComplete.Set(1);
                }
            }
        }
    }

    [Hle]
    int sceGxmTerminate()
    {
        _displayQueue?.CompleteAdding();
        _initialized = false;
        return 0;
    }

    [Hle]
    int sceGxmMapMemory(uint baseAddr, uint size, uint attribs)
    {
        if (baseAddr == 0) return ERR_INVALID_POINTER;
        _mapped[baseAddr] = (baseAddr, size);
        return 0;
    }

    [Hle] int sceGxmUnmapMemory(uint baseAddr) => _mapped.TryRemove(baseAddr, out _) ? 0 : ERR_INVALID_VALUE;

    [Hle]
    [Hle("sceGxmMapVertexUsseMemoryInternal")]
    int sceGxmMapVertexUsseMemory(uint baseAddr, uint size, Ptr<uint> offset)
    {
        if (baseAddr == 0 || offset.Address == 0) return ERR_INVALID_POINTER;
        offset.Value = baseAddr;
        return 0;
    }

    [Hle]
    [Hle("sceGxmMapFragmentUsseMemoryInternal")]
    int sceGxmMapFragmentUsseMemory(uint baseAddr, uint size, Ptr<uint> offset)
    {
        if (baseAddr == 0 || offset.Address == 0) return ERR_INVALID_POINTER;
        offset.Value = baseAddr;
        return 0;
    }

    [Hle][Hle("sceGxmUnmapVertexUsseMemoryInternal")] int sceGxmUnmapVertexUsseMemory(uint baseAddr) => 0;
    [Hle][Hle("sceGxmUnmapFragmentUsseMemoryInternal")] int sceGxmUnmapFragmentUsseMemory(uint baseAddr) => 0;
    /// <summary>Whether this process's libgxm is initialized: libgxm 3.74 returns a flag that sceGxmInitialize (and
    /// sceGxmVshInitialize) set and sceGxmTerminate clears (0x8100D5F4, the byte at 0x81024001). The common dialog
    /// (libcdlg 3.74 0x81002004) refuses every dialog of a program built with SDK 2.50 or later with 0x80020436 when
    /// it is 0: the PSP emulator's error dialog (type 0x10) ended at once, without its SceCommonDialogPafMain thread,
    /// and the emulator left for its LiveArea without showing it. libpaf asks before it initializes GXM itself.</summary>
    [Hle] int sceGxmIsInitializationInternal() => _initialized ? 1 : 0;
    /// <summary>The UID of the display queue thread sceGxmInitialize made (the Browser asks for it before it starts its web
    /// engine); SCE_GXM_ERROR_UNINITIALIZED before.</summary>
    [Hle] int sceGxmGetDisplayQueueThreadIdInternal() => _displayThread is { } t ? t.Uid : ERR_UNINITIALIZED;
    [Hle] int sceGxmPadHeartbeat(uint displaySurface, uint displaySync) => 0;
    /// <summary>SCE_GXM_WCLAMP_MODE_ENABLED = 0x8000. Stored in the draw state; the clamp itself is not applied by the
    /// renderer yet (Vulkan clipping already handles W &lt;= 0).</summary>
    [Hle(Cost = HleCost.UserCall)] void sceGxmSetWClampEnable(uint ctx, uint enable) { if (Ctx(ctx) is { } c) c.State.WClampEnabled = enable != 0; }
    [Hle(Cost = HleCost.UserCall)] void sceGxmSetWClampValue(uint ctx, float value) { if (Ctx(ctx) is { } c) c.State.WClampValue = value; }
    [Hle] int sceGxmIsDebugVersion() => 0;
    [Hle(Cost = HleCost.UserCall)] int sceGxmSetValidationEnable(uint ctx, uint enable) => 0;
    /// <summary>Inferred (not in vita-headers): toggles a warning class of the debug libgxm; a no-op in release.</summary>
    [Hle(Cost = HleCost.UserCall)] int sceGxmSetWarningEnabled(uint warning, uint enable) => 0;

    /// <summary>Parameter buffer threshold: VitaSharp has no parameter buffer (never partial-renders), so the size given to
    /// sceGxmInitialize is reported (actual hardware fraction unknown).</summary>
    [Hle]
    int sceGxmGetParameterBufferThreshold(Ptr<uint> size)
    {
        if (size.IsNull) return ERR_INVALID_POINTER;
        size.Value = _parameterBufferSize;
        return 0;
    }

    /// <summary>
    /// Sleeps until the GPU signals or 100 ms pass. libgxm_es4 ignores the arguments: it calls
    /// sceGpuSignalWait(its TLS signal object, 100000 µs) and returns 0 on a signal or on the timeout. Games use it
    /// in polling loops (wait for a notification or a flag another thread sets); returning at once made those
    /// loops spin (Jak and Daxter: 67 million calls in 50 s from main). Our "GPU signal" is a notification write.
    /// </summary>
    [Hle]
    int sceGxmWaitEvent()
    {
        using var blocked = Scheduler.Block();
        using var ledger = FrameLedger.Time(FrameLedger.Cat.GuestGpuWait);
        lock (Gpu.NotificationLock) Monitor.Wait(Gpu.NotificationLock, 100);
        return 0;
    }

    // ---- Razor user markers: debug grouping of draws, no visual effect

    [Hle]
    int sceGxmPushUserMarker(uint ctx, uint tag)
    {
        if (Ctx(ctx) is not { } c) return ERR_INVALID_POINTER;
        c.MarkerDepth++;
        return 0;
    }

    [Hle]
    int sceGxmPopUserMarker(uint ctx)
    {
        if (Ctx(ctx) is not { } c) return ERR_INVALID_POINTER;
        if (c.MarkerDepth > 0) c.MarkerDepth--;
        return 0;
    }

    [Hle(Cost = HleCost.UserCall)] int sceGxmSetUserMarker(uint ctx, uint tag) => Ctx(ctx) == null ? ERR_INVALID_POINTER : 0;

    // ---- Razor GPU capture/trace (devkit profiler): no capture is ever taken, so registering memory is a no-op

    /// <summary>Inferred <c>int (void *base, SceSize size)</c>.</summary>
    [Hle] int sceGxmAddRazorGpuCaptureBuffer(uint baseAddr, uint size) => baseAddr == 0 ? ERR_INVALID_POINTER : 0;
    /// <summary>Inferred <c>int (void *base)</c>.</summary>
    [Hle] int sceGxmRemoveRazorGpuCaptureBuffer(uint baseAddr) => baseAddr == 0 ? ERR_INVALID_POINTER : 0;
    [Hle] int sceGxmPadTriggerGpuPaTrace() => 0;

    // =========================================================== contexts / render targets / sync

    [Hle]
    int sceGxmCreateContext(uint p, Ptr<uint> outContext)
    {
        if (p == 0 || outContext.Address == 0) return ERR_INVALID_POINTER;
        uint h = AllocObj(GxmContext.GuestBindingsSize, "SceGxmContext");
        var c = new GxmContext
        {
            Handle = h,
            VdmRing = GuestMemory.R32(p + 8), VdmRingSize = GuestMemory.R32(p + 12),
            VertexRing = GuestMemory.R32(p + 16), VertexRingSize = GuestMemory.R32(p + 20),
            FragmentRing = GuestMemory.R32(p + 24), FragmentRingSize = GuestMemory.R32(p + 28),
        };
        AttachGuestState(c, HleGuestCode.ContextState, HleGuestCode.ContextBindings);
        _contexts[h] = c;
        outContext.Value = h;
        return 0;
    }

    [Hle] int sceGxmDestroyContext(uint ctx) { Gpu.WaitIdle(); _contexts.TryRemove(ctx, out _); return 0; }

    /// <summary>SceGxmContextType: IMMEDIATE 0, DEFERRED 1 (Vita3K gxm/types.h).</summary>
    [Hle]
    int sceGxmGetContextType(uint ctx, Ptr<uint> type)
    {
        if (Ctx(ctx) is not { } c || type.IsNull) return ERR_INVALID_POINTER;
        type.Value = c.Deferred ? 1u : 0u;
        return 0;
    }

    [Hle]
    [Hle("sceGxmGetRenderTargetMemSizeInternal")]
    int sceGxmGetRenderTargetMemSize(uint p, Ptr<uint> size)
    {
        if (p == 0 || size.Address == 0) return ERR_INVALID_POINTER;
        size.Value = 0x10000;
        return 0;
    }

    [Hle]
    [Hle("sceGxmCreateRenderTargetInternal")]
    int sceGxmCreateRenderTarget(uint p, Ptr<uint> outRt)
    {
        if (p == 0 || outRt.Address == 0) return ERR_INVALID_POINTER;
        uint h = AllocObj(32, "SceGxmRenderTarget");
        var rt = new GxmRenderTarget
        {
            Handle = h,
            Width = GuestMemory.Read<ushort>(p + 4), Height = GuestMemory.Read<ushort>(p + 6),
            ScenesPerFrame = GuestMemory.Read<ushort>(p + 8), MultisampleMode = GuestMemory.Read<ushort>(p + 10),
            DriverMemBlock = (int)GuestMemory.R32(p + 16),
        };
        _renderTargets[h] = rt;
        outRt.Value = h;
        CompileAheadBackend?.RenderTargetCreated(rt.MultisampleMode);
        return 0;
    }

    [Hle] int sceGxmDestroyRenderTarget(uint rt) { _renderTargets.TryRemove(rt, out _); return 0; }

    [Hle]
    int sceGxmRenderTargetGetDriverMemBlock(uint rt, Ptr<int> block)
    {
        if (!_renderTargets.TryGetValue(rt, out var r) || block.Address == 0) return ERR_INVALID_POINTER;
        block.Value = r.DriverMemBlock;
        return 0;
    }

    [Hle]
    int sceGxmSyncObjectCreate(Ptr<uint> outSync)
    {
        if (outSync.Address == 0) return ERR_INVALID_POINTER;
        uint h = AllocObj(16, "SceGxmSyncObject");
        _syncObjects[h] = new GxmSyncObject { Handle = h };
        outSync.Value = h;
        return 0;
    }

    [Hle] int sceGxmSyncObjectDestroy(uint sync) { _syncObjects.TryRemove(sync, out _); return 0; }

    /// <summary>Display sync objects the shell shares with the system programs by key (the shared framebuffer's
    /// buffer number, 1-based), as libpaf uses them: the owner registers its own with sceGxmVshSyncObjectCreate,
    /// the others look them up with sceGxmVshSyncObjectOpen.</summary>
    readonly System.Collections.Concurrent.ConcurrentDictionary<uint, uint> _vshSyncObjects = new();

    /// <summary>(key, SceGxmSyncObject *sync): registers an existing sync object under <paramref name="key"/>.</summary>
    [Hle]
    int sceGxmVshSyncObjectCreate(uint key, uint sync)
    {
        if (sync == 0) return ERR_INVALID_POINTER;
        _vshSyncObjects[key] = sync;
        return 0;
    }

    /// <summary>(key, SceGxmSyncObject **sync): the sync object registered under <paramref name="key"/>; without an
    /// owner process (no shell running) one is created for it.</summary>
    [Hle]
    int sceGxmVshSyncObjectOpen(uint key, Ptr<uint> outSync)
    {
        if (outSync.IsNull) return ERR_INVALID_POINTER;
        outSync.Value = _vshSyncObjects.GetOrAdd(key, _ =>
        {
            uint h = AllocObj(16, "SceGxmSyncObject (vsh)");
            _syncObjects[h] = new GxmSyncObject { Handle = h };
            return h;
        });
        return 0;
    }

    [Hle] int sceGxmVshSyncObjectClose(uint key, uint sync) => 0;
    [Hle] int sceGxmVshSyncObjectDestroy(uint key) { _vshSyncObjects.TryRemove(key, out _); return 0; }

    GxmContext? Ctx(uint h) => _contexts.TryGetValue(h, out var c) ? c : null;

    /// <summary>Gives an immediate context the guest layout of its hot state (GxmContext.GuestState: the setters that are
    /// guest code write it there) and writes its current state into it.</summary>
    void AttachGuestState(GxmContext c, bool on, bool bindings)
    {
        c.GuestState = on;
        c.GuestBindings = on && bindings;
        c.ResolveVertexProgram = h => _vertexPrograms.GetValueOrDefault(h);
        c.ResolveFragmentProgram = h => _fragmentPrograms.GetValueOrDefault(h);
        c.PublishGuestState();
        c.MarkAllDirty(); // a new context, or one of a save state (its guest bytes may be older than its C# fields): read all
    }

    /// <summary>A C# edit of state that may live in the context's guest memory: read it, change it, write it back.</summary>
    static void Edit<T>(GxmContext c, T arg, Action<GxmContext, T> edit)
    {
        c.SyncGuestState();
        edit(c, arg);
        c.PublishGuestState();
    }

    // =========================================================== surfaces

    [Hle]
    int sceGxmColorSurfaceInit(uint surface, uint colorFormat, uint surfaceType, uint scaleMode, uint outputRegisterSize,
        uint width, uint height, uint strideInPixels, uint data)
    {
        // data may be NULL: a surface can be described first and get its memory later (sceGxmColorSurfaceSetData).
        // Zero Time Dilemma (vita_game+4294) passes a literal NULL for the surface of a strided texture and asserts
        // (BKPT) on any error, so the firmware accepts it. Only the surface pointer itself is required. A scene takes
        // such a surface only once it has memory (or, before SDK 3.10, as no colour): see ColorSurfaceEnabled.
        if (surface == 0) return ERR_INVALID_POINTER;
        if (width == 0 || width > 4096 || height == 0 || height > 4096) return ERR_INVALID_VALUE;
        if ((strideInPixels & 1) != 0) return ERR_INVALID_ALIGNMENT;
        if (strideInPixels < width || (data & 3) != 0) return ERR_INVALID_VALUE;
        GuestMemory.Fill(surface, 0, 48);
        GuestMemory.W32(surface, scaleMode == 1 ? 2u : 0u);
        GuestMemory.W32(surface + 4, width);
        GuestMemory.W32(surface + 8, height);
        GuestMemory.W32(surface + 12, strideInPixels);
        GuestMemory.W32(surface + 16, data);
        GuestMemory.W32(surface + 20, colorFormat);
        GuestMemory.W32(surface + 24, surfaceType);
        GuestMemory.W32(surface + 28, outputRegisterSize & 1);
        WriteClip(surface, 0, 0, width - 1, height - 1);
        uint texType = surfaceType switch { 0x08000000 => TexSwizzled, 0x04000000 => TexTiled, _ => TexLinear };
        InitTexture(surface + 32, data, ColorToTextureFormat(colorFormat), width, height, 1, texType);
        CompileAheadBackend?.ColorSurfaceInitialised(colorFormat, scaleMode == 1);
        return 0;
    }

    static uint ColorToTextureFormat(uint colorFormat)
    {
        // base formats differ; the common ones map 1:1 on the swizzle field
        uint baseFmt = colorFormat & 0xF1800000;
        uint swz = (colorFormat >> 20) & 7;
        uint texBase = baseFmt switch
        {
            0x00000000 => 0x0C000000, 0x10000000 => 0x98000000, 0x30000000 => 0x05000000, 0x40000000 => 0x04000000,
            0x50000000 => 0x02000000, 0x60000000 => 0x03000000, 0xF0000000 => 0x0B000000, 0x00800000 => 0x11000000,
            0x10800000 => 0x12000000, 0x20800000 => 0x0A000000, 0x30800000 => 0x10000000, 0x40800000 => 0x09000000,
            0x50800000 => 0x0F000000, 0x60800000 => 0x0E000000, 0x80800000 => 0x00000000, 0x90800000 => 0x01000000,
            0xA0800000 => 0x06000000, 0xB0800000 => 0x07000000, 0xC0800000 => 0x08000000, 0xD0800000 => 0x14000000,
            0xE0800000 => 0x0D000000, 0x01000000 => 0x1B000000, 0x11000000 => 0x1E000000, 0x21000000 => 0x1A000000,
            0x31000000 => 0x19000000, 0x41000000 => 0x9A000000, _ => 0x0C000000,
        };
        return texBase | (swz << 12);
    }

    [Hle] int sceGxmColorSurfaceInitDisabled(uint surface) { GuestMemory.Fill(surface, 0, 48); GuestMemory.W32(surface, 1); return 0; }

    // Colour surface clip (VitaSharp layout): w0 bits 8-19 xMax, bits 20-31 yMax; +0x1C (outputRegisterSize in bit 0)
    // bits 8-19 xMin, bits 20-31 yMin. Kept in the guest struct because games copy surfaces by value. The renderer does
    // not apply it yet (it would intersect the scissor with it).
    static void WriteClip(uint surface, uint xMin, uint yMin, uint xMax, uint yMax)
    {
        uint w0 = GuestMemory.R32(surface) & 0xFFu, w7 = GuestMemory.R32(surface + 0x1C) & 0xFFu;
        GuestMemory.W32(surface, w0 | ((xMax & 0xFFF) << 8) | ((yMax & 0xFFF) << 20));
        GuestMemory.W32(surface + 0x1C, w7 | ((xMin & 0xFFF) << 8) | ((yMin & 0xFFF) << 20));
    }

    [Hle]
    void sceGxmColorSurfaceSetClip(uint surface, uint xMin, uint yMin, uint xMax, uint yMax)
    {
        if (surface == 0) return;
        uint w = GuestMemory.R32(surface + 4), h = GuestMemory.R32(surface + 8);
        if (w > 0) { xMin = Math.Min(xMin, w - 1); xMax = Math.Min(xMax, w - 1); }
        if (h > 0) { yMin = Math.Min(yMin, h - 1); yMax = Math.Min(yMax, h - 1); }
        WriteClip(surface, xMin, yMin, xMax, yMax);
    }

    [Hle]
    void sceGxmColorSurfaceGetClip(uint surface, Ptr<uint> xMin, Ptr<uint> yMin, Ptr<uint> xMax, Ptr<uint> yMax)
    {
        if (surface == 0) return;
        uint w0 = GuestMemory.R32(surface), w7 = GuestMemory.R32(surface + 0x1C);
        xMin.TrySet((w7 >> 8) & 0xFFF); yMin.TrySet((w7 >> 20) & 0xFFF);
        xMax.TrySet((w0 >> 8) & 0xFFF); yMax.TrySet((w0 >> 20) & 0xFFF);
    }

    [Hle]
    int sceGxmColorSurfaceSetGammaMode(uint surface, uint mode)
    {
        uint w = GuestMemory.R32(surface) & ~0xCu;
        GuestMemory.W32(surface, w | (((mode >> 12) & 3) << 2));
        return 0;
    }

    [Hle] uint sceGxmColorSurfaceGetGammaMode(uint surface) => ((GuestMemory.R32(surface) >> 2) & 3) << 12;
    [Hle] uint sceGxmColorSurfaceGetData(uint surface) => GuestMemory.R32(surface + 16);

    /// <summary>sceGxmColorSurfaceSetData (libgxm, FW 3.74): NULL surface SCE_GXM_ERROR_INVALID_POINTER, a disabled
    /// one (<see cref="ColorSurfaceEnabled"/>) SCE_GXM_ERROR_UNSUPPORTED, data not 4-byte aligned
    /// SCE_GXM_ERROR_INVALID_VALUE.</summary>
    [Hle]
    int sceGxmColorSurfaceSetData(uint surface, uint data)
    {
        if (surface == 0)
        {
            return ERR_INVALID_POINTER;
        }

        if (!ColorSurfaceEnabled(surface))
        {
            return ERR_UNSUPPORTED;
        }

        if ((data & 3) != 0)
        {
            return ERR_INVALID_VALUE;
        }

        GuestMemory.W32(surface + 16, data);
        GuestMemory.W32(surface + 40, data);
        return 0;
    }

    [Hle(ReturnsValue = true)] uint sceGxmColorSurfaceGetFormat(uint surface) => GuestMemory.R32(surface + 20);
    /// <summary>
    /// sceGxmColorSurfaceSetFormat (libgxm, FW 3.74): NULL surface SCE_GXM_ERROR_INVALID_POINTER; a disabled surface
    /// (<see cref="ColorSurfaceEnabled"/>: before SDK 3.10, compatibility bit 0x8000, one without data; from 3.10 on, one
    /// sceGxmColorSurfaceInit did not describe) SCE_GXM_ERROR_UNSUPPORTED; a format libgxm does not know (or 0xD0800000
    /// from SDK 3.10 on) SCE_GXM_ERROR_INVALID_VALUE; a format of another pixel size (bits, or bytes before SDK 1.60),
    /// or one a downscaled surface cannot take, SCE_GXM_ERROR_UNSUPPORTED. The surface's texture takes the format too.
    /// </summary>
    [Hle]
    int sceGxmColorSurfaceSetFormat(uint surface, uint format)
    {
        if (surface == 0)
        {
            return ERR_INVALID_POINTER;
        }

        if (!ColorSurfaceEnabled(surface))
        {
            return ERR_UNSUPPORTED;
        }

        if (!ColorFormatKnown(format, out GxmColorFormatInfo info))
        {
            return ERR_INVALID_VALUE;
        }

        ColorFormatKnown(GuestMemory.R32(surface + 20), out GxmColorFormatInfo current);
        bool samePixelSize = MainModuleSdkVersion() < ColorFormatBytesSdkLimit
            ? current.BytesPerPixel == info.BytesPerPixel
            : current.BitsPerPixel == info.BitsPerPixel;
        if (!samePixelSize)
        {
            return ERR_UNSUPPORTED;
        }

        if (sceGxmColorSurfaceGetScaleModeThroughEntry(surface) != 0 && !info.Downscalable)
        {
            return ERR_UNSUPPORTED;
        }

        GuestMemory.W32(surface + 20, format);
        sceGxmTextureSetFormatThroughEntry(surface + 32, ColorToTextureFormat(format));
        return 0;
    }

    /// <summary>libgxm 3.74 sets bit 2 of its compatibility word for programs built with an SDK before 1.60: they
    /// compare colour formats by bytes per pixel (its format table keeps both sizes; one format differs).</summary>
    const uint ColorFormatBytesSdkLimit = 0x01600000;

    /// <summary>A colour format of libgxm 3.74's table: its pixel size in bits and the byte size the pre-1.60 rules
    /// use, whether a downscaled (MSAA) surface takes it, and whether only programs before SDK 3.10 may use it.</summary>
    readonly record struct GxmColorFormatInfo(byte BitsPerPixel, byte BytesPerPixel, bool Downscalable, bool BeforeSdk310Only);

    /// <summary>Whether libgxm 3.74 takes <paramref name="format"/> as a colour format (its base: bits 28-31 and
    /// 23-24); the rest of the word is the swizzle.</summary>
    bool ColorFormatKnown(uint format, out GxmColorFormatInfo info)
    {
        info = ColorFormatTable(format & 0xF1800000);
        if (info.BitsPerPixel == 0)
        {
            return false;
        }

        return !info.BeforeSdk310Only || MainModuleSdkVersion() < ColorSurfaceEnabledByDataSdkLimit;
    }

    static GxmColorFormatInfo ColorFormatTable(uint formatBase) => formatBase switch
    {
        0x00000000 => new(32, 4, true, false),
        0x10000000 => new(24, 3, true, false),
        0x30000000 or 0x40000000 or 0x50000000 => new(16, 2, true, false),
        0x60000000 => new(16, 4, true, false),
        0xF0000000 => new(16, 2, true, false),
        0x00800000 => new(32, 4, true, false),
        0x10800000 => new(32, 4, false, false),
        0x20800000 => new(16, 2, true, false),
        0x30800000 => new(32, 4, true, false),
        0x40800000 => new(16, 2, true, false),
        0x50800000 or 0x60800000 => new(32, 4, true, false),
        0x80800000 or 0x90800000 => new(8, 1, true, false),
        0xA0800000 or 0xB0800000 or 0xC0800000 => new(16, 2, true, false),
        0xD0800000 => new(32, 4, true, true),
        0xE0800000 => new(32, 4, true, false),
        0x01000000 => new(64, 8, true, false),
        0x11000000 => new(64, 8, false, false),
        0x21000000 or 0x31000000 or 0x41000000 => new(32, 4, true, false),
        _ => default,
    };
    [Hle(ReturnsValue = true)] uint sceGxmColorSurfaceGetType(uint surface) => GuestMemory.R32(surface + 24);
    [Hle] uint sceGxmColorSurfaceGetStrideInPixels(uint surface) => GuestMemory.R32(surface + 12);
    [Hle] bool sceGxmColorSurfaceIsEnabled(uint surface) => ColorSurfaceEnabled(surface);

    /// <summary>libgxm 3.74 sets bit 15 of its compatibility word for programs built with an SDK before 3.10
    /// (sceKernelGetMainModuleSdkVersion below 0x03100000): for them a colour surface is enabled by its data address
    /// (NULL data = disabled), and a scene takes such a surface as no colour; from 3.10 on a surface is enabled once
    /// sceGxmColorSurfaceInit described it, and a scene refuses one with NULL data.</summary>
    const uint ColorSurfaceEnabledByDataSdkLimit = 0x03100000;

    /// <summary>Whether the colour surface is enabled for this program (<see cref="ColorSurfaceEnabledByDataSdkLimit"/>):
    /// before SDK 3.10 its data address is not NULL; from 3.10 on sceGxmColorSurfaceInit described it (not
    /// sceGxmColorSurfaceInitDisabled, not zeroed memory, which has no size).</summary>
    bool ColorSurfaceEnabled(uint surface)
    {
        if (ColorSurfaceEnabledByData)
        {
            return GuestMemory.R32(surface + 16) != 0;
        }

        return (GuestMemory.R32(surface) & 1) == 0 && GuestMemory.R32(surface + 4) != 0;
    }

    bool ColorSurfaceEnabledByData => MainModuleSdkVersion() < ColorSurfaceEnabledByDataSdkLimit;

    /// <summary>The SDK version the main module was built with (SceProcessParam +0xC, as
    /// sceKernelGetMainModuleSdkVersion); the system software version (3.74) without one.</summary>
    uint MainModuleSdkVersion()
    {
        uint processParam = Emu?.Linker.ProcessParam ?? 0;
        if (processParam == 0 || GuestMemory.R32(processParam + 4) != 0x32505350)
        {
            return SystemMisc.SystemSwVersion;
        }

        return GuestMemory.R32(processParam + 0xC);
    }
    [Hle] uint sceGxmColorSurfaceGetScaleMode(uint surface) => (GuestMemory.R32(surface) >> 1) & 1;
    [Hle] void sceGxmColorSurfaceSetScaleMode(uint surface, uint mode) { uint w = GuestMemory.R32(surface) & ~2u; GuestMemory.W32(surface, w | (mode != 0 ? 2u : 0)); }
    /// <summary>Dither mode (SCE_GXM_COLOR_SURFACE_DITHER_ENABLED = 8) kept in w0 bit 4 (bits 2-3 are the gamma mode).
    /// Vulkan has no fixed-function dither, so it has no visual effect.</summary>
    [Hle] uint sceGxmColorSurfaceGetDitherMode(uint surface) => surface != 0 && ((GuestMemory.R32(surface) >> 4) & 1) != 0 ? 8u : 0u;

    [Hle]
    int sceGxmColorSurfaceSetDitherMode(uint surface, uint mode)
    {
        if (surface == 0) return ERR_INVALID_POINTER;
        uint w = GuestMemory.R32(surface) & ~0x10u;
        GuestMemory.W32(surface, w | (mode != 0 ? 0x10u : 0));
        return 0;
    }

    static readonly Dictionary<(uint, uint, uint, uint, uint, uint, bool, uint, uint, bool), ColorSurfaceInfo> ColorSurfaces = new();
    /// <summary>A scene's depth/stencil surface as the hardware gets it: the control word, the store and load addresses,
    /// the background depth (raw bits: exact match) and the background control word.</summary>
    readonly record struct DepthSurfaceKey(uint ControlWord, uint DepthData, uint StencilData, uint LoadDepthData, uint LoadStencilData,
        uint BackgroundDepthBits, uint BackgroundControl);

    static readonly Dictionary<DepthSurfaceKey, DepthSurfaceInfo> DepthSurfaces = new();

    static ColorSurfaceInfo? ReadColorSurface(uint s)
    {
        if (s == 0) return null;
        uint w0 = GuestMemory.R32(s);
        if ((w0 & 1) != 0) return null;
        // a surface sceGxmColorSurfaceInit never accepted (it refuses a zero width or height) has no pixels to write:
        // the scene renders without colour. Passed on, the renderer built a 0x0 target and its zero-byte readback and
        // writeback buffers failed as out of memory (Croixleur Sigma, when Init still refused NULL data).
        uint width = GuestMemory.R32(s + 4), height = GuestMemory.R32(s + 8);
        if (width == 0 || height == 0)
        {
            Log.WarnOnce($"gxm-cs0-{s:X}", $"[gxm] colour surface 0x{s:X8} has no size ({width}x{height}, data 0x{GuestMemory.R32(s + 16):X8}): the scene renders without colour");
            return null;
        }
        // scenes reuse the same few surfaces every frame: share one (immutable) record per distinct value
        var key = (GuestMemory.R32(s + 16), width, height, GuestMemory.R32(s + 12),
            GuestMemory.R32(s + 20), GuestMemory.R32(s + 24), (w0 & 2) != 0, (w0 >> 2) & 3, GuestMemory.R32(s + 28) & 1, (w0 & 0x10) != 0);
        lock (ColorSurfaces)
        {
            if (ColorSurfaces.TryGetValue(key, out var shared)) return shared;
            if (ColorSurfaces.Count >= 256) ColorSurfaces.Clear();
            return ColorSurfaces[key] = new ColorSurfaceInfo(key.Item1, key.Item2, key.Item3, key.Item4, key.Item5, key.Item6, key.Item7, key.Item8)
            {
                OutputRegisterSize = key.Item9,
                Dither = key.Item10,
            };
        }
    }

    /// <summary>The SceGxmDepthStencilFormat values libgxm 3.74 accepts: DF32 0x44000, S8 0x22000, DF32_S8 0x66000,
    /// DF32M 0xCC000, DF32M_S8 0xEE000, S8D24 0x1266000 and D16 0x2444000.</summary>
    static bool IsDepthStencilFormat(uint format)
    {
        return format is 0x00044000 or 0x00022000 or 0x00066000 or 0x000CC000 or 0x000EE000 or 0x01266000 or 0x02444000;
    }

    /// <summary>SCE_GXM_DEPTH_STENCIL_FORMAT_S8: the only format without depth data.</summary>
    const uint DepthStencilFormatS8 = 0x00022000;

    /// <summary>The formats whose stencil data libgxm 3.74 requires: the separate-stencil ones (S8, DF32_S8,
    /// DF32M_S8).</summary>
    static bool DepthStencilFormatNeedsStencil(uint format)
    {
        return format is 0x00066000 or 0x00022000 or 0x000EE000;
    }

    /// <summary>libgxm 3.74 (NID 0xCA9D41D1): NULL surface 0x805B0004; a format outside the seven it knows, or a stride
    /// of 0 or not a multiple of 32, 0x805B0003; depth or stencil data not 16-byte aligned 0x805B0005; then 0x805B0003
    /// for a surface type other than linear (0) or tiled (0x11000) (allowed for programs of an SDK before 2.50, bit 13
    /// of libgxm's compatibility word, <see cref="LenientSdk"/>), missing depth data (except S8), or missing stencil
    /// data for S8 / DF32_S8 / DF32M_S8. Nothing is written when it fails.</summary>
    [Hle]
    int sceGxmDepthStencilSurfaceInit(uint surface, uint format, uint surfaceType, uint strideInSamples, uint depthData, uint stencilData)
    {
        if (surface == 0)
        {
            return ERR_INVALID_POINTER;
        }

        if (!IsDepthStencilFormat(format) || strideInSamples == 0 || (strideInSamples % 32) != 0)
        {
            return ERR_INVALID_VALUE;
        }

        if (((depthData | stencilData) & 0xF) != 0)
        {
            return ERR_INVALID_ALIGNMENT;
        }

        bool knownType = surfaceType == 0 || surfaceType == 0x00011000;
        if (!knownType && !LenientSdk)
        {
            return ERR_INVALID_VALUE;
        }

        if (depthData == 0 && format != DepthStencilFormatS8)
        {
            return ERR_INVALID_VALUE;
        }

        if (stencilData == 0 && DepthStencilFormatNeedsStencil(format))
        {
            return ERR_INVALID_VALUE;
        }

        uint taf = ((surfaceType >> 12) & 0x11) | 0x100 | ((format >> 12) & 0x7EEE);
        // libgxm 3.74: type | 0x100000 | format | stride field; bit 0 stays clear (Vita3K's struct sets an "unk1" there)
        uint w0 = (((strideInSamples >> 5) - 1) & 0xFF) << 3 | (taf << 12);
        GuestMemory.W32(surface, w0);
        GuestMemory.W32(surface + 4, depthData);
        GuestMemory.W32(surface + 8, stencilData);
        GuestMemory.Write(surface + 12, 1.0f);
        GuestMemory.W32(surface + 16, (1u << 8) | (1u << 9));
        return 0;
    }

    [Hle]
    int sceGxmDepthStencilSurfaceInitDisabled(uint surface)
    {
        GuestMemory.Fill(surface, 0, 20);
        GuestMemory.Write(surface + 12, 1.0f);
        GuestMemory.W32(surface + 16, (1u << 8) | (1u << 9));
        return 0;
    }

    [Hle] uint sceGxmDepthStencilSurfaceGetForceLoadMode(uint s) => (GuestMemory.R32(s) & 2) != 0 ? 2u : 0u;
    [Hle] uint sceGxmDepthStencilSurfaceGetForceStoreMode(uint s) => (GuestMemory.R32(s) & 4) != 0 ? 4u : 0u;
    [Hle] void sceGxmDepthStencilSurfaceSetForceLoadMode(uint s, uint mode) { uint w = GuestMemory.R32(s) & ~2u; GuestMemory.W32(s, w | (mode != 0 ? 2u : 0)); }
    [Hle] void sceGxmDepthStencilSurfaceSetForceStoreMode(uint s, uint mode) { uint w = GuestMemory.R32(s) & ~4u; GuestMemory.W32(s, w | (mode != 0 ? 4u : 0)); }
    [Hle] float sceGxmDepthStencilSurfaceGetBackgroundDepth(uint s) => GuestMemory.Read<float>(s + 12);
    [Hle] void sceGxmDepthStencilSurfaceSetBackgroundDepth(uint s, float depth) => GuestMemory.Write(s + 12, depth);
    [Hle] uint sceGxmDepthStencilSurfaceGetBackgroundStencil(uint s) => GuestMemory.R32(s + 16) & 0xFF;
    [Hle] void sceGxmDepthStencilSurfaceSetBackgroundStencil(uint s, uint v) { uint w = GuestMemory.R32(s + 16) & ~0xFFu; GuestMemory.W32(s + 16, w | (v & 0xFF)); }
    [Hle] bool sceGxmDepthStencilSurfaceGetBackgroundMask(uint s) => (GuestMemory.R32(s + 16) & 0x100) != 0;
    [Hle] void sceGxmDepthStencilSurfaceSetBackgroundMask(uint s, bool m) { uint w = GuestMemory.R32(s + 16) & ~0x100u; GuestMemory.W32(s + 16, w | (m ? 0x100u : 0)); }
    [Hle] bool sceGxmDepthStencilSurfaceIsEnabled(uint s) => ((GuestMemory.R32(s) >> 12) & 0x7EEE) != 0;
    [Hle(ReturnsValue = true)] uint sceGxmDepthStencilSurfaceGetFormat(uint s) => ((GuestMemory.R32(s) >> 12) & 0x7EEE) << 12;
    [Hle] uint sceGxmDepthStencilSurfaceGetStrideInSamples(uint s) => (((GuestMemory.R32(s) >> 3) & 0xFF) + 1) << 5;

    const uint DepthStencilFormatMask = 0x07EEE000;

    static DepthSurfaceInfo? ReadDepthSurface(uint s)
    {
        if (s == 0)
        {
            return null;
        }

        uint depthData = GuestMemory.R32(s + 4);
        uint stencilData = GuestMemory.R32(s + 8);
        return SceneDepthSurface(new DepthSurfaceKey(GuestMemory.R32(s), depthData, stencilData, depthData, stencilData, GuestMemory.R32(s + 12), GuestMemory.R32(s + 16)));
    }

    /// <summary>Control-word bits libgxm's sceGxmBeginSceneEx takes from the load surface (FW 3.74): the force-load bit,
    /// the load side of the format (bits 12-15, 21-23); the rest, the force-store bit included, comes from the store
    /// surface.</summary>
    const uint LoadSurfaceControlBits = 0x00E0F002;

    /// <summary>
    /// The scene surface of sceGxmBeginSceneEx (libgxm, FW 3.74): both surfaces enabled or both disabled, the same
    /// stride, and the store surface's format stores every component (depth, stencil) the load surface loads. The
    /// control word merges the load surface's load bits with the store surface's other bits; the scene loads from the
    /// load surface's memory with its background, and stores to the store surface's memory. Null when both are
    /// disabled; <paramref name="valid"/> is false when the pair is rejected (SCE_GXM_ERROR_INVALID_VALUE).
    /// </summary>
    static DepthSurfaceInfo? ReadDepthSurfacePair(uint load, uint store, out bool valid)
    {
        valid = true;
        bool loadEnabled = load != 0 && (GuestMemory.R32(load) & DepthStencilFormatMask) != 0;
        bool storeEnabled = store != 0 && (GuestMemory.R32(store) & DepthStencilFormatMask) != 0;
        if (!loadEnabled && !storeEnabled)
        {
            return null;
        }

        uint loadWord = loadEnabled ? GuestMemory.R32(load) : 0;
        uint storeWord = storeEnabled ? GuestMemory.R32(store) : 0;
        // load-side components (bits 13-15) must be stored by the store surface (its bits 17-19)
        bool componentsStored = (((loadWord >> 13) & 7) & ~((storeWord >> 17) & 7)) == 0;
        if (!loadEnabled || !storeEnabled || !componentsStored || DepthStride(loadWord) != DepthStride(storeWord))
        {
            valid = false;
            return null;
        }

        uint controlWord = (storeWord & ~LoadSurfaceControlBits) | (loadWord & LoadSurfaceControlBits);
        return SceneDepthSurface(new DepthSurfaceKey(controlWord, GuestMemory.R32(store + 4), GuestMemory.R32(store + 8), GuestMemory.R32(load + 4),
            GuestMemory.R32(load + 8), GuestMemory.R32(load + 12), GuestMemory.R32(load + 16)));
    }

    static uint DepthStride(uint controlWord) => (((controlWord >> 3) & 0xFF) + 1) << 5;

    static DepthSurfaceInfo? SceneDepthSurface(DepthSurfaceKey key)
    {
        uint format = key.ControlWord & DepthStencilFormatMask;
        if (format == 0)
        {
            return null;
        }

        lock (DepthSurfaces)
        {
            if (DepthSurfaces.TryGetValue(key, out DepthSurfaceInfo? shared))
            {
                return shared;
            }

            if (DepthSurfaces.Count >= 256)
            {
                DepthSurfaces.Clear();
            }

            uint word = key.ControlWord;
            return DepthSurfaces[key] = new DepthSurfaceInfo(key.DepthData, key.StencilData, DepthStride(word), format, word & 0x00011000,
                BitConverter.UInt32BitsToSingle(key.BackgroundDepthBits), (byte)(key.BackgroundControl & 0xFF), (word & 2) != 0, (word & 4) != 0)
            {
                LoadDepthData = key.LoadDepthData,
                LoadStencilData = key.LoadStencilData,
            };
        }
    }

    // =========================================================== scenes

    void SetDefaultRegionClipAndViewport(GxmContext c, uint xMax, uint yMax)
    {
        c.SyncGuestState();
        ref var s = ref c.State;
        s.VpOffX = 0.5f * (1.0f + xMax);
        s.VpOffY = 0.5f * (1.0f + yMax);
        s.VpOffZ = 0.5f;
        s.VpScaleX = 0.5f * (1.0f + xMax);
        s.VpScaleY = -0.5f * (1.0f + yMax);
        s.VpScaleZ = 0.5f;
        s.RegionClipMode = 2;
        s.ClipMinX = 0; s.ClipMinY = 0; s.ClipMaxX = (int)xMax; s.ClipMaxY = (int)yMax;
        c.PublishGuestState();
    }

    /// <summary>Scene flags libgxm 3.74's sceGxmBeginScene and sceGxmBeginSceneEx take (bits 0-3); any other bit is
    /// SCE_GXM_ERROR_INVALID_VALUE. The old _sceGxmBeginScene does not check them.</summary>
    const uint SceneFlagsMask = 0xF;

    [Hle]
    int sceGxmBeginScene(uint ctx, uint flags, uint renderTarget, uint validRegion, uint vertexSync, uint fragmentSync, uint colorSurface, uint depthStencil)
        => BeginScene(ctx, flags & ~SceneFlagsMask, renderTarget, validRegion, vertexSync, fragmentSync, colorSurface, ReadDepthSurface(depthStencil), depthValid: true);

    /// <summary>A scene that loads its depth/stencil from one surface and stores it to another (libgxm, FW 3.74): the
    /// force-load bit and the background of the load surface, the force-store bit of the store surface
    /// (<see cref="ReadDepthSurfacePair"/>).</summary>
    [Hle]
    int sceGxmBeginSceneEx(uint ctx, uint flags, uint renderTarget, uint validRegion, uint vertexSync, uint fragmentSync, uint colorSurface,
        uint loadDepthStencil, uint storeDepthStencil)
    {
        DepthSurfaceInfo? depth = ReadDepthSurfacePair(loadDepthStencil, storeDepthStencil, out bool depthValid);
        return BeginScene(ctx, flags & ~SceneFlagsMask, renderTarget, validRegion, vertexSync, fragmentSync, colorSurface, depth, depthValid);
    }

    /// <summary>
    /// The scene start of sceGxmBeginScene, sceGxmBeginSceneEx and the old _sceGxmBeginScene, with libgxm 3.74's checks
    /// in its order: a NULL (here also an unknown) context is SCE_GXM_ERROR_INVALID_POINTER; a deferred context or
    /// <paramref name="badFlags"/> (scene flags outside bits 0-3) SCE_GXM_ERROR_INVALID_VALUE; a NULL render target or
    /// any vertex sync object (the hardware has none) SCE_GXM_ERROR_INVALID_POINTER; a context already in a scene
    /// SCE_GXM_ERROR_WITHIN_SCENE; then the surfaces (SCE_GXM_ERROR_INVALID_VALUE), the render target the GPU driver
    /// does not know (SCE_GXM_ERROR_DRIVER), and last the surfaces against the target (<see cref="CheckSceneSurfaces"/>).
    /// </summary>
    int BeginScene(uint ctx, uint badFlags, uint renderTarget, uint validRegion, uint vertexSync, uint fragmentSync, uint colorSurface,
        DepthSurfaceInfo? depth, bool depthValid)
    {
        GxmContext? c = Ctx(ctx);
        if (c == null)
        {
            return ERR_INVALID_POINTER;
        }

        if (c.Deferred || badFlags != 0)
        {
            return ERR_INVALID_VALUE;
        }

        if (renderTarget == 0 || vertexSync != 0)
        {
            return ERR_INVALID_POINTER;
        }

        if (c.InScene)
        {
            return ERR_WITHIN_SCENE;
        }

        // an enabled colour surface without memory: refused from SDK 3.10 on; before it, NULL data is a disabled
        // surface (ColorSurfaceEnabledByDataSdkLimit). Checked before the depth/stencil surface, as in libgxm.
        bool colorEnabled = colorSurface != 0 && ColorSurfaceEnabled(colorSurface);
        if (colorEnabled && GuestMemory.R32(colorSurface + 16) == 0)
        {
            return ERR_INVALID_VALUE;
        }

        if (!depthValid)
        {
            return ERR_INVALID_VALUE;
        }

        // libgxm (FW 3.74: sceGxmBeginScene, sceGxmBeginSceneEx and the old _sceGxmBeginScene) refuses a scene with
        // nothing to render to: a disabled (or NULL) colour surface and a disabled (or NULL) depth/stencil surface
        ColorSurfaceInfo? color = colorEnabled ? ReadColorSurface(colorSurface) : null;
        if (color == null && depth == null)
        {
            return ERR_INVALID_VALUE;
        }

        // the render target is a GPU driver object: libgxm asks the driver for it only after the surfaces
        if (!_renderTargets.TryGetValue(renderTarget, out GxmRenderTarget? rt))
        {
            return ERR_DRIVER;
        }

        int surfacesError = CheckSceneSurfaces(rt, validRegion, colorEnabled ? colorSurface : 0, depth, out uint xMax, out uint yMax);
        if (surfacesError != 0)
        {
            return surfacesError;
        }

        c.InScene = true;
        c.RenderTarget = rt;
        // the thread recording scenes (Android: moved to the fast cores while it does, VITASHARP_ANDROID_GXM_THREAD)
        Util.GpuSubmitterThread.SceneBegan(Kernel.GuestThread.Current?.HostTid ?? 0);
        c.FragmentSyncObject = fragmentSync;
        SetDefaultRegionClipAndViewport(c, xMax, yMax);
        DisplayHold? hold = WaitForDisplayRelease(fragmentSync);
        if (hold != null)
        {
            _lastHold = hold;
            _lastHoldGeneration = hold.Generation;
        }

        if (_sceneGate is { } stale)
        {
            EndSceneGate(stale);
        }

        _sceneGate = NewSceneGate();
        var begin = new BeginSceneCommand
        {
            Width = rt.Width, Height = rt.Height, Multisample = rt.MultisampleMode,
            Color = color,
            Depth = depth,
            YuvProfiles = new GxmYuvProfiles(c.YuvProfile[0], c.YuvProfile[1]),
        };
        // the transfers waiting on this scene's surfaces get their verdict (F8 "Transfers into surfaces")
        uint colorBytes = color != null ? (ColorFormatTable(color.ColorFormat & 0xF1800000).BitsPerPixel + 7u) / 8u : 0u;
        SurfaceTransfers.NoteScene(begin, colorBytes);
        Gpu.Submit(begin);
        return 0;
    }

    /// <summary>libgxm 3.74 sets bit 10 of its compatibility word for programs built with an SDK before 2.00: their
    /// depth/stencil stride only has to cover the valid region's width, not that width rounded up to 32 samples.</summary>
    const uint UnalignedDepthStrideSdkLimit = 0x02000000;

    /// <summary>
    /// The checks sceGxmBeginScene, sceGxmBeginSceneEx and _sceGxmBeginScene make once the GPU driver gave the render
    /// target (libgxm, FW 3.74), in its order: a 2X multisample target takes only a colour surface with the MSAA
    /// downscale mode (SCE_GXM_ERROR_UNSUPPORTED); the valid region { xMax, yMax } lies inside the target; the enabled
    /// colour surface covers it (its size in target pixels: twice its size with downscale and no multisampling, its
    /// size over the sample counts for a multisampled surface without downscale); the enabled depth/stencil surface's
    /// stride in samples covers the region's width (rounded up to 32, before SDK 2.00 not) times the horizontal sample
    /// count. Each other failure is SCE_GXM_ERROR_INVALID_VALUE. <paramref name="colorSurface"/> is 0 when the scene
    /// has no enabled colour surface.
    /// </summary>
    int CheckSceneSurfaces(GxmRenderTarget rt, uint validRegion, uint colorSurface, DepthSurfaceInfo? depth, out uint xMax, out uint yMax)
    {
        // the driver's sample grid: 2X is one sample across and two down, 4X two by two, anything else one
        uint samplesX = rt.MultisampleMode == 2 ? 2u : 1u;
        uint samplesY = rt.MultisampleMode is 1 or 2 ? 2u : 1u;
        bool downscale = colorSurface != 0 && sceGxmColorSurfaceGetScaleModeThroughEntry(colorSurface) == 1;
        if (colorSurface != 0 && samplesX == 1 && samplesY == 2 && !downscale)
        {
            xMax = yMax = 0;
            return ERR_UNSUPPORTED;
        }

        xMax = rt.Width - 1u;
        yMax = rt.Height - 1u;
        if (validRegion != 0)
        {
            xMax = GuestMemory.R32(validRegion);
            yMax = GuestMemory.R32(validRegion + 4);
            if (xMax >= rt.Width || yMax >= rt.Height)
            {
                return ERR_INVALID_VALUE;
            }
        }

        if (colorSurface != 0)
        {
            uint width = GuestMemory.R32(colorSurface + 4);
            uint height = GuestMemory.R32(colorSurface + 8);
            if ((samplesX >= 2 || samplesY >= 2) && !downscale)
            {
                width /= samplesX;
                height /= samplesY;
            }
            else if (samplesX == 1 && samplesY == 1 && downscale)
            {
                width <<= 1;
                height <<= 1;
            }

            if (width < xMax + 1 || height < yMax + 1)
            {
                return ERR_INVALID_VALUE;
            }
        }

        if (depth != null)
        {
            uint rowSamples = MainModuleSdkVersion() < UnalignedDepthStrideSdkLimit ? xMax + 1 : (xMax + 0x20) & ~0x1Fu;
            if (depth.StrideInSamples < samplesX * rowSamples)
            {
                return ERR_INVALID_VALUE;
            }
        }

        return 0;
    }

    static (uint, uint)? ReadNotification(uint p) => p == 0 ? null : (GuestMemory.R32(p), GuestMemory.R32(p + 4));

    [Hle]
    int sceGxmEndScene(uint ctx, uint vertexNotification, uint fragmentNotification)
    {
        var c = Ctx(ctx);
        if (c == null) return ERR_INVALID_POINTER;
        if (c.Deferred) return ERR_INVALID_VALUE;
        if (!c.InScene) return ERR_NOT_WITHIN_SCENE;
        c.InScene = false;
        UniformArena.EndLease(); // the scene's draws took their uniform slices from this thread's lease
        // exact-size array (no list per scene): vertex notification first, then fragment
        var vn = ReadNotification(vertexNotification) is { } v && v.Item1 != 0 ? v : ((uint, uint)?)null;
        var fn = ReadNotification(fragmentNotification) is { } f && f.Item1 != 0 ? f : ((uint, uint)?)null;
        (uint, uint)[] notifications = (vn, fn) switch
        {
            ({ } a, { } b) => [a, b],
            ({ } a, null) => [a],
            (null, { } b) => [b],
            _ => [],
        };
        // the hardware gets the scene now: its draws' uniform buffers can be read from here on
        if (_sceneGate is { } ended) EndSceneGate(ended);
        _sceneGate = null;
        long seq = Gpu.Submit(new EndSceneCommand { Notifications = notifications });
        MarkRendered(c.FragmentSyncObject);
        // keep the guest at most a few scenes ahead of the GPU worker
        Gpu.WaitFor(seq - 4096, GpuQueue.GuestWait.Throttle);
        if (Gpu.Pending > 20000) Gpu.WaitFor(seq - 2000, GpuQueue.GuestWait.Throttle);
        return 0;
    }

    /// <summary>
    /// sceGxmMidSceneFlush (libgxm, FW 3.74): kicks only the scene's vertex work so far (its submission flags carry no
    /// fragment work), so the vertex rings can be reused and the draws before it may read their buffers; the colour
    /// and depth/stencil surfaces are neither stored nor reloaded, and the scene's pixels stay on chip until
    /// sceGxmEndScene. Flags other than SCE_GXM_MIDSCENE_PRESERVE_DEFAULT_UNIFORM_BUFFERS, a deferred context or a
    /// vertex sync object are refused, and so is a context outside a scene.
    /// </summary>
    [Hle]
    int sceGxmMidSceneFlush(uint ctx, uint flags, uint vertexSync, uint vertexNotification)
    {
        if (Ctx(ctx) is not null && (flags & ~1u) != 0)
        {
            return ERR_INVALID_VALUE;
        }

        return MidSceneFlush(ctx, vertexSync, vertexNotification);
    }

    /// <summary>The old SDK's entry: the same flush, with the flags masked to the preserve bit instead of checked.</summary>
    [Hle]
    int _sceGxmMidSceneFlush(uint ctx, uint flags, uint vertexSync, uint vertexNotification) => MidSceneFlush(ctx, vertexSync, vertexNotification);

    int MidSceneFlush(uint ctx, uint vertexSync, uint vertexNotification)
    {
        GxmContext? c = Ctx(ctx);
        if (c == null)
        {
            return ERR_INVALID_POINTER;
        }

        if (c.Deferred)
        {
            return ERR_INVALID_VALUE;
        }

        if (vertexSync != 0)
        {
            return ERR_INVALID_POINTER;
        }

        if (!c.InScene)
        {
            return ERR_NOT_WITHIN_SCENE;
        }

        // the vertex work so far goes to the hardware: the draws before the flush may read their buffers now
        if (_sceneGate is { } gate)
        {
            EndSceneGate(gate);
            _sceneGate = NewSceneGate();
        }
        Gpu.Submit(new MidSceneFlushCommand());
        if (ReadNotification(vertexNotification) is { } notification && notification.Item1 != 0)
        {
            Gpu.Notify(notification.Item1, notification.Item2);
        }

        return 0;
    }

    /// <summary>Vertex barrier inside a scene (Vita3K: a mid-scene flush without notification). The GPU queue already runs
    /// in order, so only the validation remains.</summary>
    [Hle]
    int sceGxmVertexFence(uint ctx)
    {
        if (Ctx(ctx) is not { } c) return ERR_INVALID_POINTER;
        if (c.Deferred) return ERR_INVALID_VALUE;
        return c.InScene ? 0 : ERR_NOT_WITHIN_SCENE;
    }

    [Hle] int sceGxmFinish(uint ctx) { GpuFinish(); return 0; }
    [Hle] int sceGxmTransferFinish() { GpuFinish(); return 0; }

    /// <summary>Waits until every submitted GPU operation completed and its results are in guest memory.</summary>
    void GpuFinish() => Gpu.WaitFor(Gpu.Submit(new FinishCommand()), GpuQueue.GuestWait.Finish);

    [Hle]
    int sceGxmNotificationWait(uint notification)
    {
        if (notification == 0) return ERR_INVALID_POINTER;
        uint addr = GuestMemory.R32(notification), value = GuestMemory.R32(notification + 4);
        if (GuestMemory.R32(addr) != value)
        {
            using var blocked = Scheduler.Block();
            using var ledger = FrameLedger.Time(FrameLedger.Cat.GuestGpuWait);
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            lock (Gpu.NotificationLock)
            {
                while (GuestMemory.R32(addr) != value && Emu.Running)
                    Monitor.Wait(Gpu.NotificationLock, 50);
            }
            GpuQueue.CountGuestWait(GpuQueue.GuestWait.Notification, t0);
        }
        return 0;
    }

    /// <summary>VITASHARP_DISPLAY_SYNC=0 turns off the fragment sync object wait below (A/B; on by default since
    /// 10/11/2026: without it Dragon's Crown re-rendered a back buffer still queued for display, and the display showed
    /// the newer picture early and the older one again after it, a flicker in every fade).</summary>
    static readonly bool DisplaySync = Environment.GetEnvironmentVariable(EnvVars.DisplaySync) != "0"; // "trace" also logs the waits

    /// <summary>
    /// The fragment sync object of sceGxmBeginScene: on the hardware the GPU does not render a scene into a colour
    /// buffer while the display queue still shows it (or has it queued); the scene starts once the flip away from that
    /// buffer happened. The wait is GPU-side, as on the Vita: the worker holds the scene (and everything after it, in
    /// GPU order) until the display thread released the buffer, so the scene's notifications are written no earlier than
    /// on the hardware. The guest thread does not block. Without it the notifications of a scene came a whole display
    /// period early (Jak and Daxter Collection's menu decoded the next MJPEG frame into a texture still to be drawn).
    /// </summary>
    static readonly bool TraceDisplaySync = Environment.GetEnvironmentVariable(EnvVars.DisplaySync) == "trace";
    static long _syncWaits;

    /// <summary>Sync object waits of sceGxmBeginScene that ended on the 250 ms limit instead of the flip (tests).</summary>
    internal static int SyncTimeouts;

    /// <summary>
    /// After a scene that rendered into a display buffer (its fragment sync object): a fence there, which the display
    /// queue entry showing the buffer waits for (<see cref="GxmSyncObject.RenderedFence"/>). libgxm's display queue
    /// waits for the new buffer's sync object, i.e. the scenes into that buffer, not for every command submitted before
    /// the entry: with the queue tail, a scene the game began into the other buffer before it queued this one (its
    /// sync wait needs this very entry's flip) sat in front of the entry's fence, and the GPU worker and the display
    /// thread waited on each other until the 250 ms limit (Wipeout 2048 under load, 0.3-1.4 s stalls).
    /// </summary>
    void MarkRendered(uint fragmentSync)
    {
        if (!DisplaySync || fragmentSync == 0 || !_syncObjects.TryGetValue(fragmentSync, out GxmSyncObject? s))
        {
            return;
        }

        GpuQueue.Fence fence = Gpu.SubmitFence(_earlyAuto?.Early ?? DisplayEarlySignal);
        lock (s)
        {
            s.RenderedFence = fence;
        }
    }

    /// <summary>A transfer naming a sync object writes the buffer after its last scene: the display entry falls back to
    /// waiting for everything submitted before it.</summary>
    void MarkTransferred(uint syncObject)
    {
        if (syncObject == 0 || !_syncObjects.TryGetValue(syncObject, out GxmSyncObject? s))
        {
            return;
        }

        lock (s)
        {
            s.RenderedFence = null;
        }
    }

    /// <summary>Holds the GPU worker until the display releases the scene's colour buffer; the hold (null: no wait).</summary>
    internal DisplayHold? WaitForDisplayRelease(uint fragmentSync)
    {
        if (!DisplaySync || fragmentSync == 0 || !_syncObjects.TryGetValue(fragmentSync, out var s))
        {
            return null;
        }

        long target;
        lock (s)
        {
            target = s.Queued;
            if (s.Released >= target)
            {
                return null;
            }
        }

        // the waits the worker passed are reused (it passes them in submission order): a hold, its command and two
        // closures per held scene were most of sceGxmBeginScene's allocations in gameplay (God of War)
        while (_displayWaitsInFlight.TryPeek(out DisplayReleaseWait? oldest) && oldest.Hold.Done)
        {
            _freeDisplayWaits.Push(_displayWaitsInFlight.Dequeue());
        }

        if (!_freeDisplayWaits.TryPop(out DisplayReleaseWait? wait))
        {
            wait = new DisplayReleaseWait(this);
            Interlocked.Increment(ref s_displayWaitsMade);
        }

        wait.Hold.Reuse();
        wait.Sync = s;
        wait.Target = target;
        _displayWaitsInFlight.Enqueue(wait);
        Gpu.Submit(wait.Command);
        return wait.Hold;
    }

    /// <summary>
    /// One display-release wait of the GPU worker (<see cref="WaitForDisplayRelease"/>): the hold, the command that
    /// runs the wait and its delegates are made once and reused for later holds once the worker passed this one, so a
    /// held scene allocates nothing.
    /// </summary>
    sealed class DisplayReleaseWait : GpuQueue.IWaitSubject
    {
        readonly Gxm _gxm;
        readonly Func<bool> _released;
        public readonly DisplayHold Hold = new();
        public readonly CallbackCommand Command;
        public GxmSyncObject Sync = null!;
        public long Target;
        HoldTime _waited;

        public DisplayReleaseWait(Gxm gxm)
        {
            _gxm = gxm;
            _released = Released;
            Command = new CallbackCommand { Action = Run, Ready = _released };
        }

        bool Released() => Interlocked.Read(ref Sync.Released) >= Target || !_gxm.Emu.Running;

        /// <summary>Hang reports: the buffer the held scene renders into and how far the display got.</summary>
        public string DescribeWait() => $"sync object 0x{Sync.Handle:X8} to leave the display (sceGxmBeginScene's fragment sync object: displays released {Interlocked.Read(ref Sync.Released)}, the scene needs {Target}; {_waited.StoppedMs:F0} ms with the game stopped by the host not counted)";

        /// <summary>GPU worker: waits for the display to release the buffer, then passes the hold.</summary>
        void Run()
        {
            GxmSyncObject sync = Sync;
            long target = Target;
            // a flip takes a few vblanks; a buffer that never leaves the screen must not hang the GPU
            long w0 = System.Diagnostics.Stopwatch.GetTimestamp();
            // (the worker already waited that long with the process's commands put aside: CallbackCommand.ReadyExpired)
            int timeoutMs = Command.ReadyExpired ? 0 : _gxm.Gpu.DisplayHoldTimeoutMs;
            _waited = Command.ReadyExpired ? Command.ReadyWaited : HoldTime.Start();
            Command.ReadyExpired = false;
            bool ok = _gxm.Gpu.WorkerWait(_released, sync, timeoutMs, this, ref _waited);
            GpuQueue.CountDisplayHold(w0);
            if (TraceDisplaySync && ++_syncWaits % 30 == 1)
            {
                Log.Info($"[display-sync] wait {_syncWaits}: sync 0x{sync.Handle:X8} {System.Diagnostics.Stopwatch.GetElapsedTime(w0).TotalMilliseconds:F1} ms");
            }

            if (!ok)
            {
                Interlocked.Increment(ref SyncTimeouts);
                Log.WarnOnce("gxm-sync-timeout", $"sceGxmBeginScene: sync object 0x{sync.Handle:X8} still displayed after {_gxm.Gpu.DisplayHoldTimeoutMs} ms, without the {_waited.StoppedMs:F0} ms the host had the game stopped (display {sync.Released}/{target}); rendering anyway");
            }

            Hold.Release(); // the last access: from here on the guest may reuse this wait
        }
    }

    static long s_displayWaitsMade;

    /// <summary>PERF held scenes: display-release waits made (each is reused for later holds once the worker passed it).</summary>
    internal static long DisplayWaitsMade => Interlocked.Read(ref s_displayWaitsMade);

    /// <summary>Tests: the sync object of <paramref name="handle"/>.</summary>
    internal GxmSyncObject? SyncObjectForTests(uint handle) => _syncObjects.TryGetValue(handle, out GxmSyncObject? syncObject) ? syncObject : null;

    /// <summary>Display-release waits submitted, oldest first, and the ones the worker passed (guest thread only).</summary>
    [VitaSharp.Core.SaveState.SnapshotIgnore] readonly Queue<DisplayReleaseWait> _displayWaitsInFlight = new();
    [VitaSharp.Core.SaveState.SnapshotIgnore] readonly Stack<DisplayReleaseWait> _freeDisplayWaits = new();

    /// <summary>The last display-release hold submitted (the worker passes the holds in order: once it is done, so are
    /// the earlier ones), and its use (holds are reused).</summary>
    [VitaSharp.Core.SaveState.SnapshotIgnore] DisplayHold? _lastHold;
    [VitaSharp.Core.SaveState.SnapshotIgnore] int _lastHoldGeneration;
    [VitaSharp.Core.SaveState.SnapshotIgnore] List<DrawCommand>? _spareHeldDraws;

    /// <summary>A scene gate, queued behind the last hold when the worker has not passed it.</summary>
    SceneGate NewSceneGate()
    {
        var gate = new SceneGate();
        if (_lastHold is { } hold && !hold.Passed(_lastHoldGeneration))
        {
            gate.Hold = hold;
            gate.HoldGeneration = _lastHoldGeneration;
        }
        else
        {
            _lastHold = null;
        }

        return gate;
    }

    /// <summary>
    /// The kick of a scene whose draws are queued behind a display-release hold the worker has not passed: the vertex
    /// phase runs now on the console, so the draws' geometry and bound uniform buffers are copied now, before the game
    /// can reuse the memory (PSVitaAlive's vita2d pool: draws read the next frame's vertices, triangles shot out of the
    /// screen's corner and parts of the keyboard were missing). Under the hold's lock, so the worker runs none of them
    /// meanwhile.
    /// </summary>
    internal void SnapshotHeldDraws(SceneGate gate)
    {
        if (gate.HeldDraws is not { } draws)
        {
            return;
        }

        gate.HeldDraws = null;
        if (gate.Hold is { } hold)
        {
            long asked = System.Diagnostics.Stopwatch.GetTimestamp();
            lock (hold.Lock)
            {
                long start = System.Diagnostics.Stopwatch.GetTimestamp();
                Interlocked.Add(ref DrawCopyStats.LockTicks, start - asked);
                if (!hold.Passed(gate.HoldGeneration))
                {
                    Interlocked.Increment(ref DrawCopyStats.HeldKicks);
                    HeldKickShare share = Gpu.HeldKickShare;
                    // shared only with a worker waiting in the queue, with a chunk copy installed (none with
                    // VITASHARP_UB_LATE=0), and not for a scene the game flushed before (sceGxmMidSceneFlush): its split
                    // slots go through CopySplit's shared table, which one thread at a time may use. On the serial path
                    // that thread is this one alone because the worker, held, runs no draw until the hold is passed
                    if (HeldKickShare.Enabled && HeldKickShare.CopyChunk != null && share.WorkerWaiting && !gate.SceneEnded && draws.Count > HeldKickShare.ChunkDraws)
                    {
                        if (share.TryRun(draws, s_takeGeometry, out int chunks, out int workerChunks, out long waitTicks))
                        {
                            Interlocked.Add(ref DrawCopyStats.HeldChunks, chunks);
                            Interlocked.Add(ref DrawCopyStats.HeldWorkerChunks, workerChunks);
                            Interlocked.Add(ref DrawCopyStats.HeldGuestWaitTicks, waitTicks);
                        }
                        else
                        {
                            CopyHeldUniforms(draws);
                            GeometrySnapshot.Take(draws);
                        }
                    }
                    else
                    {
                        CopyHeldUniforms(draws);
                        Interlocked.Add(ref DrawCopyStats.UniformTicks[DrawCopyStats.HeldKick], System.Diagnostics.Stopwatch.GetTimestamp() - start);
                        GeometrySnapshot.Take(draws);
                    }

                    Interlocked.Add(ref DrawCopyStats.HeldKickTicks, System.Diagnostics.Stopwatch.GetTimestamp() - start);
                }
            }
        }

        draws.Clear();
        _spareHeldDraws = draws;
    }
    /// <summary>The geometry part of a shared kick (<see cref="HeldKickShare.TryRun"/>), made once.</summary>
    static readonly Action<List<DrawCommand>> s_takeGeometry = static draws => GeometrySnapshot.Take(draws);

    static readonly bool DisplayQueueStrict = Environment.GetEnvironmentVariable(EnvVars.DisplayQueueStrict) == "1";
    static readonly bool DisplayQueueLoose = Environment.GetEnvironmentVariable(EnvVars.DisplayQueueStrict) == "0";

    static readonly string? DisplayEarlyMode = Environment.GetEnvironmentVariable(EnvVars.DisplayEarlySignal);
    static readonly bool DisplayEarlySignal = DisplayEarlyMode == "1";
    /// <summary><see cref="EnvVars.DisplayEarlySignal"/>=auto: the flip callback's signal is chosen from measured frame
    /// times (<see cref="AdaptiveEarlySignal"/>); null otherwise.</summary>
    readonly AdaptiveEarlySignal? _earlyAuto = DisplayEarlyMode == "auto" ? new AdaptiveEarlySignal() : null;
    [SnapshotMissing] // states of builds before it: no entry measured yet (the next one starts the measure)
    long _lastDisplayEntry;

    [Hle]
    int sceGxmDisplayQueueAddEntry(uint oldBuffer, uint newBuffer, uint callbackData)
    {
        if (oldBuffer == 0 || newBuffer == 0) return ERR_INVALID_POINTER;
        if (_displayQueue == null) return ERR_UNINITIALIZED;
        long inputReadUs = Input.InputLatency.LastReadUs; // before any wait here
        EndFrameGates();
        if (UbAudit) AuditFrameEnd();
        long tq = System.Diagnostics.Stopwatch.GetTimestamp();
        bool waitsForTheCallback = WaitsForTheCallback;
        if (waitsForTheCallback)
        {
            // libgxm waits first and reads the callback data after the wait
            WaitForTheCallback();
        }

        uint size = Math.Max(_displayDataSize, 4);
        uint copy = Emu.Memory.Alloc(size, "gxm display data", MemoryRegion.User, 16);
        if (callbackData != 0) GuestMemory.Copy(copy, callbackData, _displayDataSize);
        bool early = _earlyAuto?.Early ?? DisplayEarlySignal;
        if (!waitsForTheCallback)
        {
            // VITASHARP_DISPLAY_QUEUE_STRICT=1 (A/B): at most displayQueueMaxPendingCount entries queued or being flipped,
            // as in Vita3K; by default a pending count of 2 or 3 allows one more entry, the one blocked in the queue below
            tq = System.Diagnostics.Stopwatch.GetTimestamp();
            using (Scheduler.Block()) using (FrameLedger.Time(FrameLedger.Cat.GuestGpuWait))
                lock (_displayLock)
                {
                    while (DisplayQueueStrict && _displayPending >= _displayMaxInFlight && Emu.Running) Monitor.Wait(_displayLock, 50);
                    _displayPending++;
                }
        }

        GpuQueue.CountGuestWait(GpuQueue.GuestWait.DisplayQueue, tq);
        // the queue has pendingCount-1 slots: when the render thread runs ahead it blocks here until the display thread
        // flips, and that wait must not hold an emulated core (it starved every lower-priority thread, e.g. God of
        // War's Bink audio thread, making the video audio port restart every 100 ms)
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        GxmSyncObject? oldSync = DisplaySync ? _syncObjects.GetValueOrDefault(oldBuffer) : null;
        long oldDisplays = 0;
        if (oldSync != null) lock (oldSync) oldDisplays = oldSync.Queued;
        // the entry waits for the scenes into the new buffer (its sync object); without them known, for all the work so far
        GpuQueue.Fence? rendered = null;
        if (DisplaySync && _syncObjects.GetValueOrDefault(newBuffer) is { } newSync)
        {
            lock (newSync)
            {
                newSync.Queued++;
                rendered = newSync.RenderedFence;
                newSync.RenderedFence = null;
            }
        }
        // a full queue waits for the display thread; when the process is being stopped (a LoadExec the host started, the
        // shell ending it) that thread has already ended and nobody takes the entry: the wait ends with the thread's stop
        var item = (copy, rendered ?? Gpu.SubmitFence(early), oldSync, oldDisplays, inputReadUs);
        using (Scheduler.Block()) using (FrameLedger.Time(FrameLedger.Cat.GuestGpuWait))
            _displayQueue.TryAdd(item, () => GuestThread.Current?.Core.StopRequested != true);
        GpuQueue.CountGuestWait(GpuQueue.GuestWait.DisplayQueue, t0);
        if (_earlyAuto != null) FeedEarlyAuto(tq);
        return 0;
    }

    /// <summary>
    /// sceGxmDisplayQueueAddEntry with a pending count of 1 (<see cref="WaitsForTheCallback"/>): takes the pending slot
    /// once the previous entry's callback has returned, as libgxm 3.74 does (0x8100B578: while write - read equals the
    /// count, sceKernelWaitEventFlag(Complete, 1, OR | CLEAR_PAT); the display thread moves the read index after the
    /// callback and sets the flag). The calling thread waits in the thread manager, like any event flag wait: no lock
    /// held, its core free, threads of any priority run meanwhile, and the thread's stop ends the wait.
    /// </summary>
    void WaitForTheCallback()
    {
        long start = 0;
        while (true)
        {
            lock (_displayLock)
            {
                if (_displayPending < _displayMaxInFlight)
                {
                    _displayPending++;
                    break;
                }
            }

            if (start == 0)
            {
                start = System.Diagnostics.Stopwatch.GetTimestamp();
            }

            int waited;
            using (FrameLedger.Time(FrameLedger.Cat.GuestGpuWait))
            {
                waited = _displayComplete.WaitFlag(1, EventFlag.WaitOr | EventFlag.WaitClearPat, default, default);
            }

            if (waited != SceError.OK)
            {
                Log.Warn($"sceGxmDisplayQueueAddEntry: the wait for the display callback ended with 0x{waited:X8}");
                lock (_displayLock)
                {
                    _displayPending++;
                }

                break;
            }
        }

        if (start != 0)
        {
            GpuQueue.CountDisplayCallbackWait(ProcessScope.CurrentPid, System.Diagnostics.Stopwatch.GetTimestamp() - start);
        }
    }

    /// <summary>One frame for <see cref="AdaptiveEarlySignal"/>: the interval between entries and the time the game was
    /// blocked in this one (the pending-count wait and the queue wait).</summary>
    void FeedEarlyAuto(long tq)
    {
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        double tick = 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        lock (_earlyAuto!)
        {
            long last = _lastDisplayEntry;
            _lastDisplayEntry = now;
            if (last == 0) return;
            _earlyAuto.OnFrame((now - last) * tick, (now - tq) * tick, out bool changed);
            // early must not make the game flip faster than the completion signal did (AdaptiveEarlySignal.HoldVblanks)
            FrameRate.EarlyHold = _earlyAuto.HoldVblanks;
            if (changed) Log.Info($"[early-auto] {_earlyAuto.State}: {_earlyAuto.LastDecision}");
        }
    }

    [Hle]
    int sceGxmDisplayQueueFinish()
    {
        using var blocked = Scheduler.Block();
        lock (_displayLock)
            while (_displayPending > 0 && Emu.Running) Monitor.Wait(_displayLock, 50);
        return 0;
    }

    // =========================================================== state setters

    /// <summary>F8 (PERF hle calls): calls of the binding setters' C# versions (sceGxmSetVertexStream,
    /// sceGxmSet{Vertex,Fragment}UniformBuffer, sceGxmSetFragmentTexture) that stored a binding, since the start.</summary>
    public static long BindingSetterHleCalls;

    [Hle(Cost = HleCost.UserCall)] void sceGxmSetVertexProgram(uint ctx, uint vp) { if (Ctx(ctx) is { } c) Edit(c, _vertexPrograms.GetValueOrDefault(vp), static (c, p) => c.VertexProgram = p); }
    [Hle(Cost = HleCost.UserCall)] void sceGxmSetFragmentProgram(uint ctx, uint fp) { if (Ctx(ctx) is { } c) Edit(c, _fragmentPrograms.GetValueOrDefault(fp), static (c, p) => c.FragmentProgram = p); }

    [Hle(Cost = HleCost.UserCall)]
    int sceGxmSetVertexStream(uint ctx, uint index, uint data)
    {
        var c = Ctx(ctx);
        if (c == null || data == 0) return ERR_INVALID_POINTER;
        if (index >= 16) return ERR_INVALID_VALUE;
        BindingSetterHleCalls++;
        c.SetStream(index, data);
        return 0;
    }

    [Hle(Cost = HleCost.UserCall)]
    int sceGxmSetFragmentTexture(uint ctx, uint index, uint texture)
    {
        var c = Ctx(ctx);
        if (c == null || texture == 0) return ERR_INVALID_POINTER;
        if (index >= 16) return ERR_INVALID_VALUE;
        BindingSetterHleCalls++;
        c.SetFragmentTexture(index, GxmTextureDesc.Read(texture));
        return 0;
    }

    [Hle(Cost = HleCost.UserCall)]
    [Hle(Nid = 0x16C9D339, Library = "SceGxm", Cost = HleCost.UserCall)] // _sceGxmSetVertexTexture (old SDK)
    int sceGxmSetVertexTexture(uint ctx, uint index, uint texture)
    {
        var c = Ctx(ctx);
        if (c == null || texture == 0) return ERR_INVALID_POINTER;
        if (index >= 16) return ERR_INVALID_VALUE;
        c.VertexTextures[index] = GxmTextureDesc.Read(texture);
        return 0;
    }

    [Hle(Cost = HleCost.UserCall)]
    int sceGxmSetVertexUniformBuffer(uint ctx, uint index, uint data)
    {
        var c = Ctx(ctx);
        if (c == null || data == 0) return ERR_INVALID_POINTER;
        if (index >= 14) return ERR_INVALID_VALUE;
        BindingSetterHleCalls++;
        c.SetUniformBuffer(fragment: false, index, data);
        return 0;
    }

    [Hle(Cost = HleCost.UserCall)]
    int sceGxmSetFragmentUniformBuffer(uint ctx, uint index, uint data)
    {
        var c = Ctx(ctx);
        if (c == null || data == 0) return ERR_INVALID_POINTER;
        if (index >= 14) return ERR_INVALID_VALUE;
        BindingSetterHleCalls++;
        c.SetUniformBuffer(fragment: true, index, data);
        return 0;
    }

    [Hle(Cost = HleCost.UserCall)] int sceGxmSetVertexDefaultUniformBuffer(uint ctx, uint data) { if (Ctx(ctx) is { } c) c.VertexUniformBuffers[14] = data; return 0; }
    [Hle(Cost = HleCost.UserCall)] int sceGxmSetFragmentDefaultUniformBuffer(uint ctx, uint data) { if (Ctx(ctx) is { } c) c.FragmentUniformBuffers[14] = data; return 0; }

    [Hle(Cost = HleCost.UserCall)]
    int sceGxmReserveVertexDefaultUniformBuffer(uint ctx, Ptr<uint> outBuf)
    {
        var c = Ctx(ctx);
        if (c == null || outBuf.Address == 0) return ERR_INVALID_POINTER;
        c.SyncGuestState(); // the program guest code bound
        uint size = (c.VertexProgram?.Info.Program.DefaultUniformBufferCount ?? 0) * 4;
        if (size == 0) { outBuf.Value = 0; c.VertexUniformBuffers[14] = 0; return 0; }
        c.VertexRingUsed = (c.VertexRingUsed + 3) & ~3u;
        if (c.VertexRingUsed + size > c.VertexRingSize)
        {
            if (c.Deferred && c.VertexCallback != 0)
            {
                uint mem = CallMemoryCallback(c, c.VertexCallback, Math.Max(size, RingCallbackRequest), out uint got);
                if (mem == 0) return ERR_RESERVE_FAILED;
                c.VertexRing = mem; c.VertexRingSize = got;
            }
            c.VertexRingUsed = 0;
        }
        uint p = c.VertexRing + c.VertexRingUsed;
        c.VertexDefaultReserved = true;
        c.VertexUniformBuffers[14] = p;
        outBuf.Value = p;
        return 0;
    }

    [Hle(Cost = HleCost.UserCall)]
    int sceGxmReserveFragmentDefaultUniformBuffer(uint ctx, Ptr<uint> outBuf)
    {
        var c = Ctx(ctx);
        if (c == null || outBuf.Address == 0) return ERR_INVALID_POINTER;
        c.SyncGuestState(); // the program guest code bound
        uint size = (c.FragmentProgram?.Info?.Program.DefaultUniformBufferCount ?? 0) * 4;
        if (size == 0) { outBuf.Value = 0; c.FragmentUniformBuffers[14] = 0; return 0; }
        c.FragmentRingUsed = (c.FragmentRingUsed + 3) & ~3u;
        if (c.FragmentRingUsed + size > c.FragmentRingSize)
        {
            if (c.Deferred && c.FragmentCallback != 0)
            {
                uint mem = CallMemoryCallback(c, c.FragmentCallback, Math.Max(size, RingCallbackRequest), out uint got);
                if (mem == 0) return ERR_RESERVE_FAILED;
                c.FragmentRing = mem; c.FragmentRingSize = got;
            }
            c.FragmentRingUsed = 0;
        }
        uint p = c.FragmentRing + c.FragmentRingUsed;
        c.FragmentDefaultReserved = true;
        c.FragmentUniformBuffers[14] = p;
        outBuf.Value = p;
        return 0;
    }

    [Hle(Cost = HleCost.UserCall)] internal void sceGxmSetCullMode(uint ctx, uint mode) { if (Ctx(ctx) is { } c) GuestMemory.Write(c.Handle + GxmContext.CullModeOffset, (byte)mode); }
    [Hle(Cost = HleCost.UserCall)] void sceGxmSetTwoSidedEnable(uint ctx, uint mode) { if (Ctx(ctx) is { } c) Edit(c, mode != 0, static (c, v) => c.State.TwoSided = v); }

    [Hle(Cost = HleCost.UserCall)] internal void sceGxmSetFrontDepthFunc(uint ctx, uint f) { if (Ctx(ctx) is { } c) Edit(c, (byte)(f >> 22), static (c, v) => c.State.Front.DepthFunc = v); }
    [Hle(Cost = HleCost.UserCall)] void sceGxmSetBackDepthFunc(uint ctx, uint f) { if (Ctx(ctx) is { } c) Edit(c, (byte)(f >> 22), static (c, v) => c.State.Back.DepthFunc = v); }
    [Hle(Cost = HleCost.UserCall)] internal void sceGxmSetFrontDepthWriteEnable(uint ctx, uint e) { if (Ctx(ctx) is { } c) Edit(c, e == 0, static (c, v) => c.State.Front.DepthWrite = v); }
    [Hle(Cost = HleCost.UserCall)] internal void sceGxmSetBackDepthWriteEnable(uint ctx, uint e) { if (Ctx(ctx) is { } c) Edit(c, e == 0, static (c, v) => c.State.Back.DepthWrite = v); }
    [Hle(Cost = HleCost.UserCall)] void sceGxmSetFrontFragmentProgramEnable(uint ctx, uint e) { if (Ctx(ctx) is { } c) Edit(c, e == 0, static (c, v) => c.State.Front.FragmentEnabled = v); }
    [Hle(Cost = HleCost.UserCall)] void sceGxmSetBackFragmentProgramEnable(uint ctx, uint e) { if (Ctx(ctx) is { } c) Edit(c, e == 0, static (c, v) => c.State.Back.FragmentEnabled = v); }
    [Hle(Cost = HleCost.UserCall)] internal void sceGxmSetFrontPolygonMode(uint ctx, uint m) { if (Ctx(ctx) is { } c) GuestMemory.Write(c.Handle + GxmContext.FrontPolygonModeOffset, (byte)(m >> 15)); }
    [Hle(Cost = HleCost.UserCall)] internal void sceGxmSetBackPolygonMode(uint ctx, uint m) { if (Ctx(ctx) is { } c) GuestMemory.Write(c.Handle + GxmContext.BackPolygonModeOffset, (byte)(m >> 15)); }
    /// <summary>SCE_GXM_WBUFFER_ENABLED = 0x4000 (not 1).</summary>
    [Hle(Cost = HleCost.UserCall)]
    void sceGxmSetWBufferEnable(uint ctx, uint enable)
    {
        if (Ctx(ctx) is not { } c) return;
        c.State.WBuffer = enable != 0;
        if (enable != 0) Log.WarnOnce("gxm-wbuffer", "sceGxmSetWBufferEnable: W-buffering approximated with Z/W depth");
    }
    /// <summary>SCE_GXM_LINE_FILL_LAST_PIXEL_ENABLED = 0x80000.</summary>
    [Hle(Cost = HleCost.UserCall)] void sceGxmSetFrontLineFillLastPixelEnable(uint ctx, uint e) { if (Ctx(ctx) is { } c) c.State.Front.LineFillLastPixel = e != 0; }
    [Hle(Cost = HleCost.UserCall)] void sceGxmSetBackLineFillLastPixelEnable(uint ctx, uint e) { if (Ctx(ctx) is { } c) c.State.Back.LineFillLastPixel = e != 0; }

    /// <summary>YUV->RGB matrix of the colour space converter <paramref name="index"/> (0/1): BT601 0, BT709 1,
    /// BT601 full range 2, BT709 full range 3. Stored per context; sceGxmBeginScene hands the two to the scene
    /// (<see cref="BeginSceneCommand.YuvProfiles"/>), whose YUV textures the renderer converts with them.
    /// As libgxm 3.74: NULL or unknown context 0x805B0004; a deferred context, index above 1 or profile above 3 (any
    /// profile is taken from programs built with an SDK before 2.50) 0x805B0003; inside a scene 0x805B0007.</summary>
    [Hle(Cost = HleCost.UserCall)]
    int sceGxmSetYuvProfile(uint ctx, uint index, uint profile)
    {
        if (Ctx(ctx) is not { } context)
        {
            return ERR_INVALID_POINTER;
        }

        if (context.Deferred || index > 1 || (profile > 3 && !LenientSdk))
        {
            return ERR_INVALID_VALUE;
        }

        if (context.InScene)
        {
            return ERR_WITHIN_SCENE;
        }

        context.YuvProfile[index] = (byte)profile;
        return 0;
    }
    [Hle(Cost = HleCost.UserCall)] void sceGxmSetFrontPointLineWidth(uint ctx, uint w) { if (Ctx(ctx) is { } c) c.State.Front.PointLineWidth = (byte)w; }
    [Hle(Cost = HleCost.UserCall)] void sceGxmSetBackPointLineWidth(uint ctx, uint w) { if (Ctx(ctx) is { } c) c.State.Back.PointLineWidth = (byte)w; }
    [Hle(Cost = HleCost.UserCall)] void sceGxmSetFrontDepthBias(uint ctx, int factor, int units) { if (Ctx(ctx) is { } c) { c.State.Front.DepthBiasFactor = factor; c.State.Front.DepthBiasUnits = units; } }
    [Hle(Cost = HleCost.UserCall)] void sceGxmSetBackDepthBias(uint ctx, int factor, int units) { if (Ctx(ctx) is { } c) { c.State.Back.DepthBiasFactor = factor; c.State.Back.DepthBiasUnits = units; } }

    static void SetStencil(ref StencilState s, uint func, uint sf, uint df, uint dp, uint compareMask, uint writeMask)
    {
        s.Func = (byte)(func >> 25);
        s.StencilFail = (byte)(sf & 7);
        s.DepthFail = (byte)(df & 7);
        s.DepthPass = (byte)(dp & 7);
        s.CompareMask = (byte)compareMask;
        s.WriteMask = (byte)writeMask;
    }

    [Hle(Cost = HleCost.UserCall)]
    void sceGxmSetFrontStencilFunc(uint ctx, uint func, uint stencilFail, uint depthFail, uint depthPass, uint compareMask, uint writeMask)
    {
        if (Ctx(ctx) is not { } c) return;
        c.SyncGuestState();
        SetStencil(ref c.State.Front.Stencil, func, stencilFail, depthFail, depthPass, compareMask, writeMask);
        if (!c.State.TwoSided) SetStencil(ref c.State.Back.Stencil, func, stencilFail, depthFail, depthPass, compareMask, writeMask);
        c.PublishGuestState();
    }

    [Hle(Cost = HleCost.UserCall)]
    void sceGxmSetBackStencilFunc(uint ctx, uint func, uint stencilFail, uint depthFail, uint depthPass, uint compareMask, uint writeMask)
    {
        if (Ctx(ctx) is not { } c) return;
        c.SyncGuestState();
        SetStencil(ref c.State.Back.Stencil, func, stencilFail, depthFail, depthPass, compareMask, writeMask);
        c.PublishGuestState();
    }

    [Hle(Cost = HleCost.UserCall)] void sceGxmSetFrontStencilRef(uint ctx, uint r) { if (Ctx(ctx) is { } c) Edit(c, (byte)r, static (c, v) => { c.State.Front.Stencil.Ref = v; if (!c.State.TwoSided) c.State.Back.Stencil.Ref = v; }); }
    [Hle(Cost = HleCost.UserCall)] void sceGxmSetBackStencilRef(uint ctx, uint r) { if (Ctx(ctx) is { } c) Edit(c, (byte)r, static (c, v) => c.State.Back.Stencil.Ref = v); }

    [Hle(Cost = HleCost.UserCall)]
    void sceGxmSetViewport(uint ctx, float xOffset, float xScale, float yOffset, float yScale, float zOffset, float zScale)
    {
        if (Ctx(ctx) is not { } c) return;
        c.SyncGuestState();
        ref var s = ref c.State;
        s.VpOffX = xOffset; s.VpScaleX = xScale; s.VpOffY = yOffset; s.VpScaleY = yScale; s.VpOffZ = zOffset; s.VpScaleZ = zScale;
        c.ViewportSet = true;
        c.PublishGuestState();
    }

    [Hle(Cost = HleCost.UserCall)] void sceGxmSetViewportEnable(uint ctx, uint enable) { if (Ctx(ctx) is { } c) Edit(c, enable == 0, static (c, v) => { c.State.ViewportEnabled = v; c.ViewportSet = true; }); }

    [Hle(Cost = HleCost.UserCall)]
    void sceGxmSetRegionClip(uint ctx, uint mode, uint xMin, uint yMin, uint xMax, uint yMax)
    {
        if (Ctx(ctx) is not { } c) return;
        c.SyncGuestState();
        ref var s = ref c.State;
        s.RegionClipMode = (byte)(mode >> 30);
        s.ClipMinX = (int)xMin; s.ClipMinY = (int)yMin; s.ClipMaxX = (int)xMax; s.ClipMaxY = (int)yMax;
        c.RegionClipSet = true;
        c.PublishGuestState();
    }

    [Hle(Cost = HleCost.UserCall)] void sceGxmSetDefaultRegionClipAndViewport(uint ctx, uint xMax, uint yMax) { if (Ctx(ctx) is { } c) { SetDefaultRegionClipAndViewport(c, xMax, yMax); Edit(c, 0, static (c, _) => c.ViewportSet = c.RegionClipSet = true); } }
    // visibility tests: the GPU counts the samples of a draw that pass the depth/stencil tests into a word of the
    // visibility buffer (index * 4 within the per-core stride); games use them for occlusion culling and streaming
    const uint VisibilityOpIncrement = 0, VisibilityAlignment = 16;
    [Hle(Cost = HleCost.UserCall)] void sceGxmSetFrontVisibilityTestEnable(uint ctx, uint e) { if (Ctx(ctx) is { } c) c.VisFrontEnable = e != 0; }
    [Hle(Cost = HleCost.UserCall)] void sceGxmSetBackVisibilityTestEnable(uint ctx, uint e) { if (Ctx(ctx) is { } c) c.VisBackEnable = e != 0; }
    [Hle(Cost = HleCost.UserCall)] void sceGxmSetFrontVisibilityTestIndex(uint ctx, uint i) { if (Ctx(ctx) is { } c) Edit(c, i, static (c, v) => c.VisFrontIndex = v); }
    [Hle(Cost = HleCost.UserCall)] void sceGxmSetBackVisibilityTestIndex(uint ctx, uint i) { if (Ctx(ctx) is { } c) Edit(c, i, static (c, v) => c.VisBackIndex = v); }
    [Hle(Cost = HleCost.UserCall)] void sceGxmSetFrontVisibilityTestOp(uint ctx, uint op) { if (Ctx(ctx) is { } c) c.VisFrontIncrement = op == VisibilityOpIncrement; }
    [Hle(Cost = HleCost.UserCall)] void sceGxmSetBackVisibilityTestOp(uint ctx, uint op) { if (Ctx(ctx) is { } c) c.VisBackIncrement = op == VisibilityOpIncrement; }

    /// <summary>As libgxm 3.74: NULL or unknown context 0x805B0004, a deferred one 0x805B0003, base or stride not
    /// 16-byte aligned 0x805B0005, inside a scene 0x805B0007 (in that order).</summary>
    [Hle(Cost = HleCost.UserCall)]
    int sceGxmSetVisibilityBuffer(uint ctx, uint bufferBase, uint stride)
    {
        if (Ctx(ctx) is not { } context)
        {
            return ERR_INVALID_POINTER;
        }

        if (context.Deferred)
        {
            return ERR_INVALID_VALUE;
        }

        if ((bufferBase & (VisibilityAlignment - 1)) != 0 || (stride & (VisibilityAlignment - 1)) != 0)
        {
            return ERR_INVALID_ALIGNMENT;
        }

        if (context.InScene)
        {
            return ERR_WITHIN_SCENE;
        }

        context.VisBuffer = bufferBase;
        context.VisStride = stride;
        return 0;
    }

    /// <summary>The visibility word of <paramref name="index"/> in the immediate context's buffer (0: no buffer, or the
    /// index is past the per-core stride).</summary>
    static uint VisibilityAddress(GxmContext c, uint index) =>
        c.VisBuffer != 0 && index < Math.Max(c.VisStride / 4, 1) ? c.VisBuffer + index * 4 : 0;

    // =========================================================== draws

    static GuestMemory.Block? _ubBlock;

    /// <summary>Bytes from <paramref name="addr"/> to the end of its memory block (uint.MaxValue when unknown).</summary>
    static uint BlockBytesLeft(uint addr)
    {
        var b = _ubBlock;
        if (b == null || addr < b.Address || addr - b.Address >= b.Size)
        {
            b = GuestMemory.Instance?.FindBlock(addr);
            if (b == null) return uint.MaxValue;
            _ubBlock = b;
        }
        return b.Address + b.Size - addr;
    }

    /// <summary>
    /// The hardware reads a draw's uniform buffers when the GPU runs the scene (after sceGxmEndScene), not at the draw
    /// call, and games may still fill a buffer after issuing the draw: FIFA 13 writes a player's shadow bone palette
    /// (buffer 1) late, so a copy taken at the draw call sometimes held a half-written palette and a vertex shot out as
    /// a one-frame dark wedge. So the buffers the game binds (0-13) are copied once, by the GPU worker just before it
    /// executes the draw; only the default uniform buffer (14) is copied at the draw call, because it is a ring the
    /// game fills right before each draw and reuses after it (a late read could see a later draw's data).
    /// VITASHARP_UB_LATE=0 copies everything at the draw call (A/B).
    /// The worker runs a draw as soon as it is queued, often before the game is done with the palette, so it waits for
    /// the scene's end first (<see cref="SceneGate"/>; VITASHARP_UB_SCENE_END=0 copies as soon as the worker gets the draw).
    /// </summary>
    static readonly bool UbLate = Environment.GetEnvironmentVariable(EnvVars.UbLate) != "0";
    /// <summary>VITASHARP_UB_ZERO=full: the old whole-slice clear per draw (A/B).</summary>
    static readonly bool UbZeroFull = Environment.GetEnvironmentVariable(EnvVars.UbZero) == "full";
    static readonly bool UbAtSceneEnd = Environment.GetEnvironmentVariable(EnvVars.UbSceneEnd) != "0";
    /// <summary>VITASHARP_UB_SCENE_END=frame: the gates of a frame's scenes open at its display-queue entry (the flip),
    /// not at each scene's end, for games that fill buffers after sceGxmEndScene (the hardware runs the scene later).</summary>
    static readonly bool UbGateFrame = (Environment.GetEnvironmentVariable(EnvVars.UbSceneEnd) ?? "").Contains("frame");
    /// <summary>The open scene of the immediate context (null outside a scene).</summary>
    [VitaSharp.Core.SaveState.SnapshotIgnore] SceneGate? _sceneGate;
    /// <summary>Frame mode: the gates of the scenes ended since the last display-queue entry.</summary>
    [VitaSharp.Core.SaveState.SnapshotIgnore] readonly List<SceneGate> _frameGates = [];

    /// <summary>The guest ended or flushed a scene: opens its gate, or in frame mode keeps it closed until the flip.</summary>
    void EndSceneGate(SceneGate gate)
    {
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        SnapshotHeldDraws(gate);
        long sweep = System.Diagnostics.Stopwatch.GetTimestamp();
        gate.TakeSweep();
        long done = System.Diagnostics.Stopwatch.GetTimestamp();
        Interlocked.Increment(ref DrawCopyStats.SceneEnds);
        Interlocked.Add(ref DrawCopyStats.SweepTicks, done - sweep);
        Interlocked.Add(ref DrawCopyStats.SceneEndTicks, done - start);
        if (UbAudit) AuditSceneEnd();
        if (!UbGateFrame) { gate.End(); return; }
        gate.MarkSceneEnded();
        lock (_frameGates) _frameGates.Add(gate);
    }

    /// <summary>The frame's display-queue entry: every scene of the frame may be read by the hardware now.</summary>
    void EndFrameGates()
    {
        if (!UbGateFrame) return;
        lock (_frameGates)
        {
            foreach (var g in _frameGates) g.End();
            _frameGates.Clear();
        }
    }

    // ---- VITASHARP_UB_SCENE_END=audit: does the game still write a draw's vertex uniform buffers after the scene ended?
    // Measured on the guest side, independent of how far behind the GPU worker is: every 4th draw's bound buffers are
    // hashed at the draw call, at its scene's end (sceGxmEndScene / MidSceneFlush), at the frame's display-queue entry
    // and at the next one (where a buffer reused for the next frame changes legitimately).
    static readonly bool UbAudit = (Environment.GetEnvironmentVariable(EnvVars.UbSceneEnd) ?? "").Contains("audit");
    sealed class UbAuditEntry((uint Addr, int Size)[] slots, ulong vs, uint atDraw)
    {
        public readonly (uint Addr, int Size)[] Slots = slots;
        public readonly ulong Vs = vs;
        public readonly uint AtDraw = atDraw;
        public uint AtSceneEnd, AtFlip;
    }
    [VitaSharp.Core.SaveState.SnapshotIgnore] readonly List<UbAuditEntry> _auditScene = [], _auditFrame = [];
    [VitaSharp.Core.SaveState.SnapshotIgnore] List<UbAuditEntry> _auditPrev = [];
    /// <summary>Per vertex program: sampled, changed between the draw and its scene's end, between the scene's end and the
    /// frame's flip, between that flip and the next one.</summary>
    static readonly Dictionary<ulong, long[]> _ubAuditStats = [];
    static long _ubAuditTotal;
    int _ubAuditSkip;

    static (uint Addr, int Size)[] AuditSlots(GxmProgramInfo info, uint[] buffers, int dataLen)
    {
        var list = new List<(uint, int)>();
        foreach (var slot in info.UniformSlots)
        {
            if (slot.Mapped || slot.GuestIndex >= 14) continue;
            uint addr = buffers[slot.GuestIndex];
            if (addr == 0) continue;
            int size = Math.Min(SlotCopySize(info, slot, addr, buffers), dataLen - slot.ByteOffset);
            if (size > 0) list.Add((addr, size));
        }
        return list.ToArray();
    }

    static uint AuditHash((uint Addr, int Size)[] slots)
    {
        uint h = 0;
        foreach (var (a, n) in slots) h = h * 31 ^ System.IO.Hashing.XxHash32.HashToUInt32(GuestMemory.ReadSpan(a, n));
        return h;
    }

    /// <summary>Draw call of the immediate context.</summary>
    void AuditDraw(GxmVertexProgram vp, uint[] vUbs, int vertexUniformsLength)
    {
        if (vertexUniformsLength == 0 || (++_ubAuditSkip & 3) != 0) return;
        var slots = AuditSlots(vp.Info, vUbs, vertexUniformsLength);
        if (slots.Length == 0) return;
        lock (_auditScene) _auditScene.Add(new UbAuditEntry(slots, vp.Info.Program.Hash, AuditHash(slots)));
    }

    /// <summary>The scene ended or was flushed.</summary>
    void AuditSceneEnd()
    {
        lock (_auditScene)
        {
            foreach (var e in _auditScene) e.AtSceneEnd = AuditHash(e.Slots);
            _auditFrame.AddRange(_auditScene);
            _auditScene.Clear();
        }
    }

    /// <summary>The frame's display-queue entry.</summary>
    void AuditFrameEnd()
    {
        List<UbAuditEntry> frame;
        lock (_auditScene) { frame = [.. _auditFrame]; _auditFrame.Clear(); }
        foreach (var e in frame) e.AtFlip = AuditHash(e.Slots);
        lock (_ubAuditStats)
        {
            foreach (var e in _auditPrev)
            {
                if (!_ubAuditStats.TryGetValue(e.Vs, out var s)) _ubAuditStats[e.Vs] = s = new long[4];
                s[0]++;
                if (e.AtSceneEnd != e.AtDraw) s[1]++;
                if (e.AtFlip != e.AtSceneEnd) s[2]++;
                if (AuditHash(e.Slots) != e.AtFlip) s[3]++;
            }
            long before = _ubAuditTotal;
            _ubAuditTotal += _auditPrev.Count;
            if (before > 0 && BitOperations.Log2((ulong)before) != BitOperations.Log2((ulong)_ubAuditTotal) && _ubAuditTotal >= 4096) Log.Info(UbAuditReport()!);
        }
        _auditPrev = frame;
    }

    /// <summary>The audit's totals and the vertex programs whose buffers changed most after their scene (null when off).</summary>
    public static string? UbAuditReport()
    {
        if (!UbAudit) return null;
        lock (_ubAuditStats)
        {
            long[] t = new long[4];
            foreach (var s in _ubAuditStats.Values) for (int i = 0; i < 4; i++) t[i] += s[i];
            var sb = new System.Text.StringBuilder();
            sb.Append($"[gpu] uniform audit: {t[0]} draws sampled (1 in 4): vertex uniform buffers rewritten between the draw and its scene's end {t[1]}, between the scene's end and the frame's flip {t[2]}, between that flip and the next {t[3]}; slot copies the old clamp (any bound index) would have cut short {UbClampSaved} ({UbClampSavedBytes / 1024} KB)");
            foreach (var (vs, s) in _ubAuditStats.OrderByDescending(kv => kv.Value[2]).Take(6))
                if (s[1] + s[2] + s[3] > 0) sb.Append($"\n  vs {vs:X16}: {s[0]} sampled, {s[1]} / {s[2]} / {s[3]}");
            return sb.ToString();
        }
    }

    /// <summary>Bytes of a uniform slot copied from <paramref name="addr"/>: the slot size, cut at the next bound buffer
    /// and, for large "unknown size" buffers, at the end of the allocation.</summary>
    /// <summary>VITASHARP_UB_CLAMP=all (A/B): a slot's copy also stops at buffers bound at indices the program does not
    /// read (left over from earlier draws), as before. Croixleur's SKIP symbol lost its colour in every other frame.</summary>
    static readonly bool UbClampAll = Environment.GetEnvironmentVariable(EnvVars.UbClamp) == "all";
    /// <summary>VITASHARP_UB_SCENE_END=audit: slot copies the old rule (any bound index) would have cut short, and the bytes.</summary>
    static long UbClampSaved, UbClampSavedBytes;

    static int SlotCopySize(GxmProgramInfo info, UniformBufferSlot slot, uint addr, uint[] buffers)
    {
        int size = slot.ByteSize;
        // large "unknown size" buffers: don't run past the next buffer the program reads (an index it does not use keeps
        // whatever an earlier draw bound there, which says nothing about this buffer's end)
        if (UbClampAll)
        {
            foreach (var other in buffers)
                if (other > addr && other - addr < size) size = (int)(other - addr);
        }
        else
        {
            foreach (var s in info.UniformSlots)
            {
                uint other = buffers[Math.Min(s.GuestIndex, 14)];
                if (other > addr && other - addr < size) size = (int)(other - addr);
            }
            if (UbAudit)
            {
                int old = slot.ByteSize;
                foreach (var other in buffers)
                    if (other > addr && other - addr < old) old = (int)(other - addr);
                if (old < size) { Interlocked.Increment(ref UbClampSaved); Interlocked.Add(ref UbClampSavedBytes, size - old); }
            }
        }
        // ...nor past the end of the allocation (unbounded buffers may sit at the end of a block)
        if (size >= ProgramInput.MaxUbInFloat * 4) size = (int)Math.Min((uint)size, BlockBytesLeft(addr));
        return size;
    }

    /// <summary>Profiling: bytes of uniform buffers copied into draw commands (racy, one counter for all threads).</summary>
    public static long UniformBytesCopied;

    /// <summary>Gathers the draw's uniform buffers into <paramref name="data"/>, the DataBytes-long slice at
    /// <paramref name="chunkOffset"/> of <paramref name="chunk"/>, and returns the byte count. Every byte of a slot is
    /// written: the buffer's bytes, then zeros for the rest of the slot (a shorter copy, a slot without a buffer, a
    /// mapped slot's header before the renderer fills it). Bound slots (0-13) with <paramref name="deferBound"/> are
    /// left to <see cref="CopySlots"/>. Split slots (<see cref="UniformBufferSlot.Split"/>) go to slices of their own
    /// (<paramref name="d"/>, stage index <paramref name="stage"/>: 0 vertex, 2 fragment). With VITASHARP_UB_ZERO=recycle
    /// the slice is zero already and only the copied bytes are written (and marked, for the arena to clear).</summary>
    static int CopyUniforms(GxmProgramInfo info, uint[] buffers, Span<byte> data, UniformChunk? chunk, int chunkOffset, DrawCommand d, int stage, bool deferBound = false)
    {
        if (info.UniformBytes == 0) return 0;
        foreach (var slot in info.UniformSlots)
        {
            if (slot.Mapped)
            {
                // the renderer writes its header
                if (UniformArena.ZeroOnRecycle) chunk!.MarkWritten(chunkOffset + slot.DataOffset, 16);
                else data.Slice(slot.DataOffset, Math.Min(16, data.Length - slot.DataOffset)).Clear();
                continue;
            }
            if (deferBound && slot.GuestIndex < 14) continue; // copied by the GPU worker (CopyLateUniforms)
            uint idx = Math.Min(slot.GuestIndex, 14);
            uint addr = buffers[idx];
            int size = addr == 0 ? 0 : SlotCopySize(info, slot, addr, buffers);
            if (slot.IsSplit) CopySplit(d, stage + slot.Split, slot, addr, size, share: false);
            else WriteSlot(slot.DataOffset, slot.ByteSize, addr, size, data, chunk, chunkOffset);
        }
        return info.DataBytes;
    }

    /// <summary>GPU worker, before the draw executes: copies the draw's bound (non-default) uniform buffers.</summary>
    internal static void CopyLateUniforms(DrawCommand d)
    {
        if (!d.UniformsLate) return;
        long start = DrawCopyStats.BeginWorker();
        CopyLateUniforms(d, UbReuse ? WorkerBlocks(d) : null, DrawCopyStats.Worker);
        DrawCopyStats.EndWorker(start);
    }

    /// <summary>The draw's bound uniform buffers, each stage from <paramref name="blocks"/> when the stage's last block
    /// there has the same bytes (null: always a copy of its own). The split slots lie outside the block and the reuse does
    /// not compare them, so every draw gets its own: Killzone draws the two detail levels of a model with one bone palette
    /// and an instance buffer each, and the second one lost its matrices (the body vanished during the change).</summary>
    static void CopyLateUniforms(DrawCommand d, UniformBlockCache? blocks, int path)
    {
        GxmProgramInfo vertexInfo = d.VertexProgram.Info;
        bool vertexReused = blocks != null && blocks.Vertex.Reuse(d, vertexInfo, path);
        CopySlots(vertexInfo, d.VertexUniformAddrs, d.VertexUniformSpan, d.UniformChunk, d.VertexUniformsOffset, d, 0, path, vertexReused);

        if (d.FragmentProgram.Info is { } fragmentInfo)
        {
            bool fragmentReused = blocks != null && blocks.Fragment.Reuse(d, fragmentInfo, path);
            CopySlots(fragmentInfo, d.FragmentUniformAddrs, d.FragmentUniformSpan, d.UniformChunk, d.FragmentUniformsOffset, d, 2, path, fragmentReused);
        }

        DrawCopyStats.CountMissingSplits(d);
    }

    /// <summary>Copies the bound buffers' slots (index 0-13) of a draw whose CopyUniforms deferred them (every byte of
    /// the slot is written, as there). The split slots of a draw whose scene the guest ended share one copy per buffer
    /// with the scene's other draws (<see cref="CopySplit"/>). With <paramref name="splitOnly"/> the stage reads another
    /// draw's block, which must not be written: only the split slots are copied.</summary>
    static void CopySlots(GxmProgramInfo info, uint[] buffers, Span<byte> data, UniformChunk? chunk, int chunkOffset, DrawCommand d, int stage, int path, bool splitOnly)
    {
        if (info.UniformBytes == 0) return;
        bool share = UbShare && d.Scene is { SceneEnded: true };
        foreach (var slot in info.UniformSlots)
        {
            if (slot.Mapped || slot.GuestIndex >= 14) continue;
            uint addr = buffers[slot.GuestIndex];
            if (slot.IsSplit)
            {
                int n = addr == 0 ? 0 : SlotCopySize(info, slot, addr, buffers);
                CopySplit(d, stage + slot.Split, slot, addr, n, share, path);
                if (UbStats && n > 0) UbStat(addr, n, slot.ByteSize);
                continue;
            }

            if (splitOnly)
            {
                continue;
            }

            int size = addr == 0 ? 0 : Math.Min(SlotCopySize(info, slot, addr, buffers), data.Length - slot.DataOffset);
            WriteSlot(slot.DataOffset, slot.ByteSize, addr, size, data, chunk, chunkOffset, path);
            if (UbStats && size > 0) UbStat(addr, size, slot.ByteSize);
        }
        if (UbZeroCheck && !splitOnly && data.Length > 0) CheckPoison(info, data);
    }

    /// <summary>
    /// VITASHARP_UB_SHARE (default on where the renderer binds split slots; 0 = off): the draws of a scene the guest
    /// ended that bind the same large buffer (a bone palette, a constants array) read one copy of it instead of a copy
    /// each. Killzone and F1 2011 bind the same 16 KB buffers in many draws: 66-86% of the ~13-20 MB of uniform copies
    /// per frame were repeats. Only after the scene's end (the hardware reads the buffers when it runs the scene), so
    /// every draw of the scene sees the memory as it was then.
    /// </summary>
    static readonly bool UbShare = Environment.GetEnvironmentVariable(EnvVars.UbShare) != "0";
    static readonly Dictionary<(uint Addr, int Size, int SlotBytes), (UniformChunk Chunk, int Offset)> _shared = new();
    static SceneGate? _sharedScene;
    /// <summary>Profiling: uniform bytes split slots read from a copy another draw of the scene made.</summary>
    public static long UniformBytesShared;

    /// <summary>Split slot <paramref name="i"/> of the draw: a slot-sized arena slice holding the buffer's bytes (zeros
    /// after <paramref name="size"/>), shared within the scene with <paramref name="share"/>. GPU worker or guest thread
    /// (the guest only without sharing).</summary>
    static void CopySplit(DrawCommand d, int i, UniformBufferSlot slot, uint addr, int size, bool share, int path = -1)
    {
        size = Math.Max(0, Math.Min(size, slot.ByteSize));
        var key = (addr, size, slot.ByteSize);
        if (share)
        {
            if (!ReferenceEquals(_sharedScene, d.Scene) || _shared.Count >= 4096) ClearShared(d.Scene);
            if (_shared.TryGetValue(key, out var e))
            {
                d.SetSplit(i, e.Chunk, e.Offset, slot.ByteSize);
                UniformBytesShared += size;
                if (path >= 0)
                {
                    DrawCopyStats.Reused[path] += slot.ByteSize;
                }

                return;
            }
        }
        var c = UniformArena.Rent(slot.ByteSize, out int off, clear: false);
        WriteSlot(0, slot.ByteSize, addr, size, c.Span.Slice(off, slot.ByteSize), c, off, path);
        d.SetSplit(i, c, off, slot.ByteSize);
        if (share) _shared[key] = (c, off); // keeps the rent's reference until the scene changes
        else UniformArena.Release(c);
    }

    static void ClearShared(SceneGate? scene)
    {
        foreach (var (c, _) in _shared.Values) UniformArena.Release(c);
        _shared.Clear();
        _sharedScene = scene;
    }

    /// <summary>Copies <paramref name="size"/> bytes of the buffer at <paramref name="addr"/> into the slot of
    /// <paramref name="slotBytes"/> bytes at <paramref name="at"/> and zeroes the rest of it. The arena's chunks are not
    /// cleared when recycled (UniformArena.ZeroOnRecycle): zeroing only what a slot does not copy is far less than
    /// clearing every copied byte again (Killzone: ~13 MB of bone palettes copied a frame, all but ~0.3 MB of the slots).</summary>
    internal static void WriteSlot(int at, int slotBytes, uint addr, int size, Span<byte> data, UniformChunk? chunk, int chunkOffset, int path = -1)
    {
        slotBytes = Math.Min(slotBytes, data.Length - at);
        if (slotBytes <= 0) return;
        size = Math.Max(0, Math.Min(size, slotBytes));
        if (size > 0)
        {
            FastCopy.Copy(GuestMemory.ReadSpan(addr, size), data.Slice(at, size));
            UniformBytesCopied += size;
            if (path >= 0)
            {
                DrawCopyStats.Copied[path] += size;
            }
        }
        if (UniformArena.ZeroOnRecycle) { if (size > 0) chunk?.MarkWritten(chunkOffset + at, size); }
        else if (size < slotBytes)
        {
            data.Slice(at + size, slotBytes - size).Clear();
            UniformTailBytesZeroed += slotBytes - size;
            if (path >= 0)
            {
                DrawCopyStats.Zeroed[path] += slotBytes - size;
            }
        }
    }

    /// <summary>Profiling: bytes of uniform slots zeroed after a shorter copy (or without a buffer).</summary>
    public static long UniformTailBytesZeroed;

    /// <summary>VITASHARP_UB_ZERO=check: every rented slice starts filled with a marker word, and a slice that still holds
    /// one when the draw executes (a byte no copy or zeroing wrote) is reported.</summary>
    internal static readonly bool UbZeroCheck = Environment.GetEnvironmentVariable(EnvVars.UbZero) == "check";
    internal const uint PoisonWord = 0x7F8DB3A1; // a NaN pattern: 0xDEADBEEF is in Killzone's memory (allocator fill)
    public static long UbZeroCheckDraws, UbZeroCheckBad;

    static void CheckPoison(GxmProgramInfo info, Span<byte> data)
    {
        var words = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(data);
        Interlocked.Increment(ref UbZeroCheckDraws);
        for (int i = 0; i < words.Length; i++)
        {
            if (words[i] != PoisonWord) continue;
            Interlocked.Increment(ref UbZeroCheckBad);
            Log.WarnOnce($"ubcheck-{info.Program.Hash:X16}", $"[gpu] uniform check: program {info.Program.Hash:X16} word {i} of {words.Length} was not written");
            return;
        }
    }


    /// <summary>VITASHARP_UB_STATS=1 (diagnostic, PERF ubstats): what the late uniform copies are, from
    /// VITASHARP_WORKER_PROF_FROM on: bytes per frame, the part a range already copied this frame with the same content
    /// would cover (one copy per frame), and the part equal to the range's previous copy in an earlier frame.</summary>
    internal static readonly bool UbStats = Environment.GetEnvironmentVariable(EnvVars.UbStats) == "1";
    static readonly Dictionary<(uint, int), (long Frame, ulong Hash)> _ubStatSeen = new();
    static long _ubStatFrames, _ubStatCopies, _ubStatBytes, _ubStatSameFrameBytes, _ubStatStaticBytes, _ubStatBigBytes, _ubStatDeclared;
    static long _ubStatFrame = -1;
    static readonly SortedDictionary<int, long> _ubStatSizes = new();

    static void UbStat(uint addr, int size, int declared)
    {
        long f = Display.FramesPresented;
        if (f < SessionReport.ThreadMarkFrom) return;
        ulong h = System.IO.Hashing.XxHash3.HashToUInt64(GuestMemory.ReadSpan(addr, size));
        lock (_ubStatSeen)
        {
            if (f != _ubStatFrame) { _ubStatFrame = f; _ubStatFrames++; }
            _ubStatCopies++; _ubStatBytes += size; _ubStatDeclared += declared;
            if (size > 4096) _ubStatBigBytes += size;
            int b = 1 << Math.Min(16, BitOperations.Log2((uint)size) + 1);
            _ubStatSizes[b] = _ubStatSizes.GetValueOrDefault(b) + size;
            if (_ubStatSeen.TryGetValue((addr, size), out var prev) && prev.Hash == h)
            {
                if (prev.Frame == f) _ubStatSameFrameBytes += size;
                else _ubStatStaticBytes += size;
            }
            _ubStatSeen[(addr, size)] = (f, h);
        }
    }

    public static string? UbStatReport()
    {
        if (!UbStats || _ubStatFrames == 0) return null;
        double n = _ubStatFrames;
        lock (_ubStatSeen)
            return $"PERF ubstats ({_ubStatFrames} frames): {_ubStatCopies / n:F0} copies/frame, {_ubStatBytes / 1024 / n:F0} KB/frame (slots declare {_ubStatDeclared / 1024 / n:F0} KB); " +
                $"already copied this frame with the same content {_ubStatSameFrameBytes / 1024 / n:F0} KB/frame; same as the range's copy in an earlier frame {_ubStatStaticBytes / 1024 / n:F0} KB/frame; " +
                $"slots over 4 KB {_ubStatBigBytes / 1024 / n:F0} KB/frame; ranges {_ubStatSeen.Count}; bytes by size (<=):" +
                string.Concat(_ubStatSizes.Select(kv => $" {kv.Key}:{kv.Value / 1024 / n:F0}K"));
    }

    /// <summary>Debug (env VITASHARP_BT_DRAW=indexCount): logs a guest backtrace for every draw with that index count,
    /// to find the game code that issues a given mesh.</summary>
    static readonly uint BtDrawIndexCount = uint.TryParse(Environment.GetEnvironmentVariable(EnvVars.BtDraw), out var btd) ? btd : 0;

    static unsafe void LogDrawBacktrace(GxmVertexProgram vp, GxmFragmentProgram fp, uint indexData, uint indexCount)
    {
        var t = Kernel.GuestThread.Current;
        if (t == null) return;
        var s = t.Core.State;
        Log.Info($"BT DRAW f{Display.FramesPresented} [{t.Name}] vp={vp.Handle:X8} fp={fp.Handle:X8} idx={indexData:X8}x{indexCount} lr={s->R[14]:X8} {t.Backtrace(s)}");
    }

    static void LogDrawUniforms(GxmVertexProgram vp, ReadOnlySpan<byte> data)
    {
        var sb = new System.Text.StringBuilder($"BT DRAW f{Display.FramesPresented} vp={vp.Handle:X8} executed, vertex uniforms:");
        for (int i = 0; i + 4 <= data.Length && i < 64 * 4; i += 4)
            sb.Append(' ').Append(BitConverter.ToSingle(data.Slice(i, 4)).ToString("G6", System.Globalization.CultureInfo.InvariantCulture));
        Log.Info(sb.ToString());
    }

    int Draw(GxmContext c, GxmVertexProgram? vp, GxmFragmentProgram? fp, uint[] vUbs, uint[] fUbs, GxmTextureDesc[] vTex, GxmTextureDesc[] fTex,
        uint[] streams, uint primType, uint indexType, uint indexData, uint indexCount, uint instanceCount, ref DrawStageTimer timer)
    {
        if (c.Deferred) { if (!c.InCommandList) return ERR_NOT_WITHIN_COMMAND_LIST; }
        else if (!c.InScene) return ERR_NOT_WITHIN_SCENE;
        if (vp == null || fp == null) return ERR_NULL_PROGRAM;
        if (indexData == 0) return ERR_INVALID_POINTER;
        if (BtDrawIndexCount != 0 && indexCount == BtDrawIndexCount) LogDrawBacktrace(vp, fp, indexData, indexCount);
        // visibility test (front state; the back state applies when only it is enabled)
        bool front = c.VisFrontEnable, back = c.VisBackEnable;
        bool visEnabled = front || back;
        uint visIndex = front ? c.VisFrontIndex : c.VisBackIndex;
        bool visIncrement = front ? c.VisFrontIncrement : c.VisBackIncrement;
        if (c.Deferred)
        {
            // a deferred context has no visibility buffer of its own (sceGxmSetVisibilityBuffer is immediate-only):
            // the draw keeps the index and op, and the buffer of the immediate context that executes the list is used
            int r = RecordDraw(c, vp, fp, vUbs, fUbs, vTex, fTex, streams, primType, indexType, indexData, indexCount, instanceCount,
                visEnabled, visIndex, visIncrement);
            if (r != 0) return r;
        }
        else
        {
            uint visAddress = visEnabled ? VisibilityAddress(c, visIndex) : 0;
            SubmitDraw(in c.State, vp, fp, vUbs, fUbs, vTex, fTex, streams, primType, indexType, indexData, indexCount, instanceCount, visAddress, visIncrement, ref timer);
        }

        if (c.VertexDefaultReserved)
        {
            c.VertexRingUsed += vp.Info.Program.DefaultUniformBufferCount * 4;
            c.VertexDefaultReserved = false;
        }
        if (c.FragmentDefaultReserved)
        {
            c.FragmentRingUsed += (fp.Info?.Program.DefaultUniformBufferCount ?? 0) * 4;
            c.FragmentDefaultReserved = false;
        }
        return 0;
    }

    void SubmitDraw(in DrawState state, GxmVertexProgram vp, GxmFragmentProgram fp, uint[] vUbs, uint[] fUbs, GxmTextureDesc[] vTex,
        GxmTextureDesc[] fTex, uint[] streams, uint primType, uint indexType, uint indexData, uint indexCount, uint instanceCount,
        uint visAddress, bool visIncrement, ref DrawStageTimer timer)
    {
        timer.End(DrawStage.State);
        var cmd = Gpu.RentDraw();
        timer.EndPart(DrawCommandPart.Rent);
        cmd.VertexProgram = vp;
        cmd.FragmentProgram = fp;
        if (GcRefWrites.Enabled)
        {
            GcRefWrites.Note(GcRefWrites.Site.DrawFields, cmd);
            GcRefWrites.Note(GcRefWrites.Site.DrawFields, cmd);
        }

        cmd.State = state;
        timer.EndPart(DrawCommandPart.State);
        timer.End(DrawStage.Command);
        // one zero-filled arena slice holds both stages' uniform blocks until the GPU worker executed the draw
        int vBytes = vp.Info.DataBytes, fBytes = fp.Info?.DataBytes ?? 0, vAligned = UniformArena.Align(vBytes);
        // the chunk spans are heap memory a renderer frees when it ends: taken and used only inside the scope
        using (UniformArena.Access())
        {
            if (vBytes + fBytes > 0)
            {
                // the slice is zero (UniformArena); CopyUniforms writes the buffers' bytes and marks them. From the
                // thread's lease: one arena lock per lease or scene, not per draw (FIFA 13 on the phone)
                var chunk = cmd.UniformChunk = UniformArena.RentLeased(vAligned + fBytes, out int off);
                GcRefWrites.Note(GcRefWrites.Site.DrawFields, cmd);
                cmd.VertexUniformsOffset = off;
                cmd.FragmentUniformsOffset = off + vAligned;
                if (UbZeroFull) { chunk.Span.Slice(off, vAligned + fBytes).Clear(); chunk.MarkWritten(off, vAligned + fBytes); }
                else if (UbZeroCheck) System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(chunk.Span.Slice(off, vAligned + fBytes)).Fill(PoisonWord);
            }
            var uniforms = cmd.UniformChunk is { } uc ? uc.Span : default;
            cmd.UniformsLate = UbLate && GpuQueue.LateUniformCopy != null;
            cmd.Gate = cmd.UniformsLate && UbAtSceneEnd ? _sceneGate : null;
            cmd.Scene = _sceneGate;
            if (GcRefWrites.Enabled && _sceneGate != null)
            {
                GcRefWrites.Note(GcRefWrites.Site.SceneGate, cmd);
                if (cmd.Gate != null)
                {
                    GcRefWrites.Note(GcRefWrites.Site.SceneGate, cmd);
                }
            }

            timer.EndPart(DrawUniformPart.Arena);
            cmd.VertexUniformsLength = CopyUniforms(vp.Info, vUbs, uniforms.Slice(cmd.VertexUniformsOffset, vBytes), cmd.UniformChunk, cmd.VertexUniformsOffset, cmd, 0, cmd.UniformsLate);
            cmd.FragmentUniformsLength = fp.Info != null ? CopyUniforms(fp.Info, fUbs, uniforms.Slice(cmd.FragmentUniformsOffset, fBytes), cmd.UniformChunk, cmd.FragmentUniformsOffset, cmd, 2, cmd.UniformsLate) : 0;
            timer.EndPart(DrawUniformPart.Copy);
            if (UbZeroCheck && !cmd.UniformsLate && cmd.UniformChunk != null)
            {
                CheckPoison(vp.Info, uniforms.Slice(cmd.VertexUniformsOffset, vBytes));
                if (fp.Info != null) CheckPoison(fp.Info, uniforms.Slice(cmd.FragmentUniformsOffset, fBytes));
            }
            if (UbAudit) AuditDraw(vp, vUbs, cmd.VertexUniformsLength);
            if (BtDrawIndexCount != 0 && indexCount == BtDrawIndexCount) LogDrawUniforms(vp, uniforms.Slice(cmd.VertexUniformsOffset, vBytes));
        }
        if (UbReuse && cmd.UniformsLate)
        {
            cmd.VertexDefaultContent = DefaultContent(vp.Info, vUbs, ref t_vertexDefault);
            cmd.FragmentDefaultContent = fp.Info != null ? DefaultContent(fp.Info, fUbs, ref t_fragmentDefault) : 0;
        }

        timer.EndPart(DrawUniformPart.Default);
        timer.End(DrawStage.Uniforms);
        vUbs.AsSpan(0, Math.Min(vUbs.Length, 15)).CopyTo(cmd.VertexUniformAddrs);
        fUbs.AsSpan(0, Math.Min(fUbs.Length, 15)).CopyTo(cmd.FragmentUniformAddrs);
        cmd.PrimitiveType = (byte)(primType >> 26);
        cmd.Index32 = indexType != 0;
        cmd.IndexAddress = indexData;
        cmd.IndexCount = indexCount;
        cmd.InstanceCount = Math.Max(instanceCount, 1);
        if (visAddress != 0)
        {
            cmd.VisAddress = visAddress;
            cmd.VisIncrement = visIncrement;
        }
        timer.EndPart(DrawCommandPart.Addresses);
        vTex.CopyTo(cmd.VertexTextures, 0);
        fTex.CopyTo(cmd.FragmentTextures, 0);
        timer.EndPart(DrawCommandPart.Textures);
        streams.CopyTo(cmd.Streams, 0);
        timer.EndPart(DrawCommandPart.Streams);
        KeepHeldDraw(_sceneGate, cmd);
        timer.EndPart(DrawCommandPart.Held);
        timer.End(DrawStage.Command);
        Gpu.SubmitTimed(cmd, ref timer);
    }

    /// <summary>A draw of a scene held behind a display release is kept for the scene's kick.</summary>
    void KeepHeldDraw(SceneGate? scene, DrawCommand cmd)
    {
        if (scene is { Hold.Done: false } held)
        {
            // queued behind a display-release hold: its geometry is copied at the scene's kick (SnapshotHeldDraws)
            if (held.HeldDraws == null)
            {
                held.HeldDraws = _spareHeldDraws ?? [];
                _spareHeldDraws = null;
            }

            held.HeldDraws.Add(cmd);
        }
    }

    // =========================================================== deferred contexts / command lists
    // A deferred context records draw "recipes" (state, programs, textures, streams, uniform buffer addresses) between
    // sceGxmBeginCommandList and sceGxmEndCommandList; sceGxmExecuteCommandList replays them inside the scene of an
    // immediate context, reading the uniform data at that point. VDM memory is accounted only so callbacks and list
    // lifetimes look like the hardware's (bytes per recorded draw unconfirmed).

    const uint VdmCostPerDraw = 64, VdmCallbackRequest = 1024, RingCallbackRequest = 4096, DeferredMinBufferSize = 1024;
    const uint CommandListMagic = 0x4C435356; // "VSCL"
    const int MaxCommandLists = 8192;
    readonly Dictionary<uint, RecordedCommandList> _commandLists = new();
    uint _nextCommandListId = 1;
    long _commandListClock;

    /// <summary>Drops the recorded lists of <paramref name="ctx"/> whose VDM memory overlaps [start, end) (every list of
    /// the context with <paramref name="all"/>). Runs on every sceGxmEndCommandList (several per frame): a plain loop, no LINQ
    /// enumerator, closure or id list allocated; removing while enumerating is allowed by Dictionary (.NET Core 3.0+).
    /// The caller holds the <see cref="_commandLists"/> lock.</summary>
    void RemoveCommandLists(uint ctx, bool all, uint start, uint end)
    {
        foreach (KeyValuePair<uint, RecordedCommandList> entry in _commandLists)
        {
            RecordedCommandList list = entry.Value;
            if (list.Owner == ctx && (all || (list.VdmStart < end && start < list.VdmEnd)))
            {
                _commandLists.Remove(entry.Key);
            }
        }
    }
    /// <summary>Id written for a list without draws: executing it does nothing, and it takes no table entry.</summary>
    const uint EmptyCommandListId = 0;

    /// <summary>Calls a deferred-context memory callback: void *cb(void *data, SceSize requested, SceSize *size).</summary>
    static uint CallMemoryCallback(GxmContext c, uint cb, uint requested, out uint size)
    {
        size = 0;
        if (cb == 0 || GuestThread.Current is not { } t) return 0;
        GuestMemory.W32(c.SizeScratch, 0);
        uint mem = (uint)t.CallGuest(cb, c.CallbackData, requested, c.SizeScratch);
        size = GuestMemory.R32(c.SizeScratch);
        return mem;
    }

    /// <summary>Accounts VDM space for a recorded draw, asking the VDM callback for a new block when the current one is
    /// full (the list then spans from its start to the end of the old block plus the new one).</summary>
    int ConsumeVdm(GxmContext c, uint bytes)
    {
        if (c.VdmUsed + bytes <= c.VdmBufferSize) { c.VdmUsed += bytes; return 0; }
        if (c.VdmCallback != 0)
        {
            uint mem = CallMemoryCallback(c, c.VdmCallback, Math.Max(VdmCallbackRequest, bytes), out uint size);
            if (mem == 0) return ERR_RESERVE_FAILED;
            c.VdmBuffer = mem; c.VdmBufferSize = size; c.VdmUsed = Math.Min(bytes, size);
            return 0;
        }
        c.VdmUsed = Math.Min(bytes, c.VdmBufferSize); // no callback: the ring wraps
        return 0;
    }

    int RecordDraw(GxmContext c, GxmVertexProgram vp, GxmFragmentProgram fp, uint[] vUbs, uint[] fUbs, GxmTextureDesc[] vTex,
        GxmTextureDesc[] fTex, uint[] streams, uint primType, uint indexType, uint indexData, uint indexCount, uint instanceCount,
        bool visEnabled, uint visIndex, bool visIncrement)
    {
        int r = ConsumeVdm(c, VdmCostPerDraw);
        if (r != 0) return r;
        var d = new DrawRecipe
        {
            Vp = vp, Fp = fp, State = c.State,
            PrimType = primType, IndexType = indexType, IndexData = indexData, IndexCount = indexCount, InstanceCount = instanceCount,
            VisEnabled = visEnabled, VisIndex = visIndex, VisIncrement = visIncrement, ViewportSet = c.ViewportSet, RegionClipSet = c.RegionClipSet,
        };
        vUbs.AsSpan(0, Math.Min(vUbs.Length, 15)).CopyTo(d.VUbs);
        fUbs.AsSpan(0, Math.Min(fUbs.Length, 15)).CopyTo(d.FUbs);
        vTex.CopyTo(d.VTex, 0);
        fTex.CopyTo(d.FTex, 0);
        streams.CopyTo(d.Streams, 0);
        c.Recording!.Add(d);
        return 0;
    }

    [Hle]
    int sceGxmCreateDeferredContext(uint p, Ptr<uint> outContext)
    {
        if (p == 0 || outContext.IsNull) return ERR_INVALID_POINTER;
        uint hostMem = GuestMemory.R32(p);
        uint h = hostMem != 0 ? (hostMem + 7) & ~7u : AllocObj(64, "SceGxmDeferredContext");
        var c = new GxmContext
        {
            Handle = h, Deferred = true,
            VdmCallback = GuestMemory.R32(p + 0x08), VertexCallback = GuestMemory.R32(p + 0x0C),
            FragmentCallback = GuestMemory.R32(p + 0x10), CallbackData = GuestMemory.R32(p + 0x14),
            VdmBuffer = GuestMemory.R32(p + 0x18), VdmBufferSize = GuestMemory.R32(p + 0x1C),
            VertexRing = GuestMemory.R32(p + 0x20), VertexRingSize = GuestMemory.R32(p + 0x24),
            FragmentRing = GuestMemory.R32(p + 0x28), FragmentRingSize = GuestMemory.R32(p + 0x2C),
            SizeScratch = Emu.Memory.Alloc(16, "SceGxmDeferredContext size", MemoryRegion.User, 16),
        };
        c.PrecomputedVertexState = c.PrecomputedFragmentState = 0; // they live in the (game-provided) host memory
        GuestMemory.W32(h + GxmContext.CullModeOffset, 0);            // cull and polygon modes too
        _contexts[h] = c;
        outContext.Value = h;
        return 0;
    }

    GxmContext? DeferredCtx(uint ctx, out int error)
    {
        var c = Ctx(ctx);
        error = c == null ? ERR_INVALID_POINTER : !c.Deferred ? ERR_INVALID_VALUE : 0;
        return error == 0 ? c : null;
    }

    [Hle]
    int sceGxmDestroyDeferredContext(uint ctx)
    {
        if (DeferredCtx(ctx, out int err) is not { } c) return err;
        if (c.InCommandList) return ERR_WITHIN_COMMAND_LIST;
        _contexts.TryRemove(ctx, out _);
        lock (_commandLists)
        {
            RemoveCommandLists(ctx, true, 0, 0);
        }

        if (c.SizeScratch != 0) Emu.Memory.Free(c.SizeScratch);
        return 0;
    }

    [Hle]
    int sceGxmBeginCommandList(uint ctx)
    {
        if (DeferredCtx(ctx, out int err) is not { } c) return err;
        if (c.InCommandList) return ERR_WITHIN_COMMAND_LIST;
        // The vertex/fragment rings are NOT rewound here: the default uniform buffers a list reserves are read when the
        // list executes, so lists recorded back to back on one context (and executed later) need their own memory.
        // Rewinding at every begin made each list overwrite the uniforms of the lists before it: Tearaway records
        // several per context per frame and drew them with each other's matrices (objects and panels flickering).
        // The rings start over only when the game sets new buffers or the memory callback hands out a new block.
        if (c.VertexRing == 0 && c.VertexCallback != 0)
        {
            uint mem = CallMemoryCallback(c, c.VertexCallback, RingCallbackRequest, out uint size);
            if (mem == 0) return ERR_RESERVE_FAILED;
            c.VertexRing = mem; c.VertexRingSize = size;
        }
        if (c.FragmentRing == 0 && c.FragmentCallback != 0)
        {
            uint mem = CallMemoryCallback(c, c.FragmentCallback, RingCallbackRequest, out uint size);
            if (mem == 0) return ERR_RESERVE_FAILED;
            c.FragmentRing = mem; c.FragmentRingSize = size;
        }
        if ((c.VdmBuffer == 0 || c.VdmUsed >= c.VdmBufferSize) && c.VdmCallback != 0)
        {
            uint mem = CallMemoryCallback(c, c.VdmCallback, VdmCallbackRequest, out uint size);
            if (mem == 0) return ERR_RESERVE_FAILED;
            c.VdmBuffer = mem; c.VdmBufferSize = size; c.VdmUsed = 0;
        }
        c.InCommandList = true;
        Edit(c, 0, static (c, _) => c.ViewportSet = c.RegionClipSet = false);
        c.VdmListStart = c.VdmBuffer + c.VdmUsed;
        c.Recording = new List<DrawRecipe>();
        return 0;
    }

    [Hle]
    int sceGxmEndCommandList(uint ctx, uint list)
    {
        if (list == 0) return ERR_INVALID_POINTER;
        if (DeferredCtx(ctx, out int err) is not { } c) return err;
        if (!c.InCommandList) return ERR_NOT_WITHIN_COMMAND_LIST;
        UniformArena.EndLease(); // a thread that records lists may never end a scene
        uint start = c.VdmListStart, end = c.VdmBuffer + c.VdmUsed;
        if (end < start || end - start > c.VdmBufferSize) start = c.VdmBuffer; // the list moved to a new VDM block
        uint id = EmptyCommandListId;
        lock (_commandLists)
        {
            // the VDM memory of older lists of this context that this one overwrote was reused: they are gone
            if (end > start)
            {
                RemoveCommandLists(ctx, false, start, end);
            }

            // lists without draws (common: Tearaway ends several per frame) need no record and never fill the table
            if (c.Recording!.Count > 0)
            {
                if (_commandLists.Count >= MaxCommandLists)
                {
                    // least recently used, not oldest: a precomputed list recorded once and executed every frame stays
                    Log.WarnOnce("gxm-cmdlists", "sceGxmEndCommandList: too many live command lists, dropping the least recently used");
                    uint victim = 0;
                    long best = long.MaxValue;
                    foreach (var l in _commandLists.Values)
                        if (l.LastUse < best) { best = l.LastUse; victim = l.Id; }
                    _commandLists.Remove(victim);
                }
                id = _nextCommandListId++;
                if (id == EmptyCommandListId) id = _nextCommandListId++;
                _commandLists[id] = new RecordedCommandList
                {
                    Id = id, Owner = ctx, Draws = c.Recording.ToArray(), VdmStart = start, VdmEnd = end, LastUse = ++_commandListClock,
                };
            }
        }
        GuestMemory.Fill(list, 0, 32);
        GuestMemory.W32(list, CommandListMagic);
        GuestMemory.W32(list + 4, id);
        GuestMemory.W32(list + 8, ctx);
        c.InCommandList = false;
        c.Recording = null;
        return 0;
    }

    [Hle]
    int sceGxmExecuteCommandList(uint ctx, uint list)
    {
        var c = Ctx(ctx);
        if (c == null || list == 0) return ERR_INVALID_POINTER;
        if (c.Deferred) return ERR_INVALID_VALUE;
        if (!c.InScene) return ERR_NOT_WITHIN_SCENE;
        if (GuestMemory.R32(list) != CommandListMagic) return ERR_INVALID_POINTER;
        uint listId = GuestMemory.R32(list + 4);
        if (listId == EmptyCommandListId) return 0;
        RecordedCommandList? rec;
        lock (_commandLists)
        {
            if (_commandLists.TryGetValue(listId, out rec)) rec.LastUse = ++_commandListClock;
        }
        if (rec == null) return ERR_INVALID_POINTER;
        c.SyncGuestState();
        foreach (var d in rec.Draws)
        {
            // viewport and region clip come from the executing scene unless the deferred context set them itself
            var st = d.State;
            ref readonly var im = ref c.State;
            if (!d.ViewportSet)
            {
                st.ViewportEnabled = im.ViewportEnabled;
                st.VpOffX = im.VpOffX; st.VpOffY = im.VpOffY; st.VpOffZ = im.VpOffZ;
                st.VpScaleX = im.VpScaleX; st.VpScaleY = im.VpScaleY; st.VpScaleZ = im.VpScaleZ;
            }
            if (!d.RegionClipSet)
            {
                st.RegionClipMode = im.RegionClipMode;
                st.ClipMinX = im.ClipMinX; st.ClipMinY = im.ClipMinY; st.ClipMaxX = im.ClipMaxX; st.ClipMaxY = im.ClipMaxY;
            }
            DrawStageTimer untimed = default; // the line is about the draw calls
            SubmitDraw(in st, d.Vp, d.Fp, d.VUbs, d.FUbs, d.VTex, d.FTex, d.Streams, d.PrimType, d.IndexType, d.IndexData, d.IndexCount,
                d.InstanceCount, d.VisEnabled ? VisibilityAddress(c, d.VisIndex) : 0, d.VisIncrement, ref untimed);
        }
        if (Gpu.Pending > 20000) Gpu.WaitFor(Gpu.Submitted - 2000);
        return 0;
    }

    [Hle]
    int sceGxmGetDeferredContextVdmBuffer(uint ctx, Ptr<uint> mem)
    {
        if (mem.IsNull) return ERR_INVALID_POINTER;
        if (DeferredCtx(ctx, out int err) is not { } c) return err;
        if (c.InCommandList) return ERR_WITHIN_COMMAND_LIST;
        mem.Value = c.VdmBuffer;
        return 0;
    }

    [Hle(Cost = HleCost.UserCall)]
    int sceGxmSetDeferredContextVdmBuffer(uint ctx, uint mem, uint size)
    {
        if (DeferredCtx(ctx, out int err) is not { } c) return err;
        if (c.InCommandList) return ERR_WITHIN_COMMAND_LIST;
        c.VdmBuffer = mem; c.VdmBufferSize = size; c.VdmUsed = 0;
        return 0;
    }

    [Hle]
    int sceGxmGetDeferredContextVertexBuffer(uint ctx, Ptr<uint> mem)
    {
        if (mem.IsNull) return ERR_INVALID_POINTER;
        if (DeferredCtx(ctx, out int err) is not { } c) return err;
        if (c.InCommandList) return ERR_WITHIN_COMMAND_LIST;
        mem.Value = c.VertexRing;
        return 0;
    }

    [Hle(Cost = HleCost.UserCall)]
    int sceGxmSetDeferredContextVertexBuffer(uint ctx, uint mem, uint size)
    {
        if (DeferredCtx(ctx, out int err) is not { } c) return err;
        if (c.InCommandList) return ERR_WITHIN_COMMAND_LIST;
        if ((size != 0 && size < DeferredMinBufferSize) || (mem != 0 && size == 0)) return ERR_INVALID_VALUE;
        c.VertexRing = mem; c.VertexRingSize = size; c.VertexRingUsed = 0;
        return 0;
    }

    [Hle]
    int sceGxmGetDeferredContextFragmentBuffer(uint ctx, Ptr<uint> mem)
    {
        if (mem.IsNull) return ERR_INVALID_POINTER;
        if (DeferredCtx(ctx, out int err) is not { } c) return err;
        if (c.InCommandList) return ERR_WITHIN_COMMAND_LIST;
        mem.Value = c.FragmentRing;
        return 0;
    }

    [Hle(Cost = HleCost.UserCall)]
    int sceGxmSetDeferredContextFragmentBuffer(uint ctx, uint mem, uint size)
    {
        if (DeferredCtx(ctx, out int err) is not { } c) return err;
        if (c.InCommandList) return ERR_WITHIN_COMMAND_LIST;
        if ((size != 0 && size < DeferredMinBufferSize) || (mem != 0 && size == 0)) return ERR_INVALID_VALUE;
        c.FragmentRing = mem; c.FragmentRingSize = size; c.FragmentRingUsed = 0;
        return 0;
    }

    [Hle]
    int sceGxmDraw(uint ctx, uint primType, uint indexType, uint indexData, uint indexCount)
    {
        GuestThread.NoteGpuDraw(); // the watchdog tells a drawing thread from a spinning one
        var c = Ctx(ctx);
        if (c == null) return ERR_INVALID_POINTER;
        return DrawImmediate(c, primType, indexType, indexData, indexCount, 1);
    }

    [Hle]
    int sceGxmDrawInstanced(uint ctx, uint primType, uint indexType, uint indexData, uint indexCount, uint indexWrap)
    {
        GuestThread.NoteGpuDraw(); // the watchdog tells a drawing thread from a spinning one
        var c = Ctx(ctx);
        if (c == null) return ERR_INVALID_POINTER;
        if (indexWrap == 0 || indexCount % indexWrap != 0) return ERR_INVALID_VALUE;
        return DrawImmediate(c, primType, indexType, indexData, indexWrap, indexCount / indexWrap);
    }

    /// <summary>sceGxmDraw/sceGxmDrawInstanced: the context's programs and streams. The uniform buffers and textures
    /// come from the precomputed vertex/fragment state when one is set (sceGxmSetPrecomputed*State), as for
    /// sceGxmDrawPrecomputed: the state replaces the context's vertex/fragment state for every kind of draw until it is
    /// set back to NULL. WRC 4 writes each object's uniforms into the default uniform buffer of its precomputed state
    /// and draws with sceGxmDraw; reading the context's buffers instead gave the sky and terrain the last reserved
    /// ring block (a stale matrix: flat full-screen colours).</summary>
    int DrawImmediate(GxmContext c, uint primType, uint indexType, uint indexData, uint indexCount, uint instanceCount)
    {
        DrawStageTimer timer = DrawStageStats.Begin(precomputed: false);
        c.SyncGuestState(); // programs and state written by guest code
        timer.EndPart(DrawStatePart.Context);
        ImmediateDrawState(c, out var vUbs, out var fUbs, out var vTex, out var fTex);
        timer.EndPart(DrawStatePart.Tables);
        return Draw(c, c.VertexProgram, c.FragmentProgram, vUbs, fUbs, vTex, fTex, c.Streams, primType, indexType, indexData, indexCount, instanceCount, ref timer);
    }

    /// <summary>The uniform buffers and textures an immediate draw uses (see <see cref="DrawImmediate"/>).</summary>
    internal static unsafe void ImmediateDrawState(GxmContext c, out uint[] vUbs, out uint[] fUbs, out GxmTextureDesc[] vTex, out GxmTextureDesc[] fTex)
    {
        vUbs = c.VertexUniformBuffers; fUbs = c.FragmentUniformBuffers;
        vTex = c.VertexTextures; fTex = c.FragmentTextures;
        byte* memory = GuestMemory.Base;
        uint vertexState = GuestMemory.ReadAt<uint>(memory, c.Handle + GxmContext.PrecomputedVertexStateOffset);
        uint fragmentState = GuestMemory.ReadAt<uint>(memory, c.Handle + GxmContext.PrecomputedFragmentStateOffset);
        if (vertexState != 0)
        {
            vUbs = c.PreVertexUbs; vTex = c.PreVertexTextures;
            ReadStateArrays(memory, vertexState, c.VertexUniformBuffers, c.VertexTextures, vUbs, vTex);
        }
        if (fragmentState != 0)
        {
            fUbs = c.PreFragmentUbs; fTex = c.PreFragmentTextures;
            ReadStateArrays(memory, fragmentState, c.FragmentUniformBuffers, c.FragmentTextures, fUbs, fTex);
        }
    }

    // ---- precomputed state (layouts are ours; the guest only allocates them)
    // draw: program@0 type@4 streams@8 streamCount@12 indexFormat@16 indexData@20 vertexCount@24 instanceCount@28
    // vertex/fragment state: program@0 textures@4 textureCount@8(u16) bufferCount@10(u16) uniformBuffers@12

    static int TextureCount(GxmProgramInfo? info) => info == null ? 0 : 32 - BitOperations.LeadingZeroCount(info.TexturesUsed);
    static int BufferCount(GxmProgramInfo? info) => info == null || info.UniformSlots.Count == 0 ? 0 : (int)info.UniformSlots.Max(s => Math.Min(s.GuestIndex, 14)) + 1;

    static uint StateSize(int buffers, int textures) { uint s = (uint)(buffers * 4 + textures * 16); return s > 0 ? s : 8; }

    [Hle]
    uint sceGxmGetPrecomputedDrawSize(uint vp)
    {
        if (!_vertexPrograms.TryGetValue(vp, out var v)) return 0;
        int max = v.Attributes.Length == 0 ? -1 : v.Attributes.Max(a => (int)a.StreamIndex);
        return (uint)((max + 1) * 4);
    }

    [Hle] uint sceGxmGetPrecomputedVertexStateSize(uint vp) => _vertexPrograms.TryGetValue(vp, out var v) ? StateSize(BufferCount(v.Info), TextureCount(v.Info)) : 8;
    [Hle] uint sceGxmGetPrecomputedFragmentStateSize(uint fp) => _fragmentPrograms.TryGetValue(fp, out var f) ? StateSize(BufferCount(f.Info), TextureCount(f.Info)) : 8;

    [Hle]
    int sceGxmPrecomputedDrawInit(uint state, uint vp, uint extra)
    {
        if (state == 0 || vp == 0 || extra == 0) return ERR_INVALID_POINTER;
        if ((extra & 0xF) != 0) return ERR_INVALID_ALIGNMENT;
        GuestMemory.Fill(state, 0, 32);
        GuestMemory.W32(state, vp);
        GuestMemory.W32(state + 8, extra);
        int max = _vertexPrograms.TryGetValue(vp, out var v) && v.Attributes.Length > 0 ? v.Attributes.Max(a => a.StreamIndex) : 0;
        GuestMemory.Write(state + 12, (ushort)(max + 1));
        GuestMemory.W32(state + 28, 1);
        return 0;
    }

    [Hle(Cost = HleCost.UserCall)]
    int sceGxmPrecomputedDrawSetAllVertexStreams(uint state, uint streams)
    {
        if (state == 0 || streams == 0) return ERR_INVALID_POINTER;
        uint dst = GuestMemory.R32(state + 8);
        uint n = GuestMemory.Read<ushort>(state + 12);
        GuestMemory.Copy(dst, streams, n * 4);
        return 0;
    }

    [Hle(Cost = HleCost.UserCall)]
    int sceGxmPrecomputedDrawSetVertexStream(uint state, uint index, uint data)
    {
        // Same validation as Vita3K: the index is checked against the hardware limit, not the program's stream count.
        if (state == 0) return ERR_INVALID_POINTER;
        if (index >= 16) return ERR_INVALID_VALUE;
        if (data == 0) return ERR_INVALID_POINTER;
        // Streams the vertex program does not read have no slot in the extra data (sized by sceGxmGetPrecomputedDrawSize).
        if (index < GuestMemory.Read<ushort>(state + 12)) GuestMemory.W32(GuestMemory.R32(state + 8) + index * 4, data);
        return 0;
    }

    [Hle(Cost = HleCost.UserCall)]
    int sceGxmPrecomputedDrawSetParams(uint state, uint primType, uint indexType, uint indexData, uint indexCount)
    {
        if (state == 0 || indexData == 0) return ERR_INVALID_POINTER;
        GuestMemory.W32(state + 4, primType);
        GuestMemory.W32(state + 16, indexType);
        GuestMemory.W32(state + 20, indexData);
        GuestMemory.W32(state + 24, indexCount);
        GuestMemory.W32(state + 28, 1);
        return 0;
    }

    [Hle(Cost = HleCost.UserCall)]
    int sceGxmPrecomputedDrawSetParamsInstanced(uint state, uint primType, uint indexType, uint indexData, uint indexCount, uint indexWrap)
    {
        if (state == 0 || indexData == 0) return ERR_INVALID_POINTER;
        if (indexWrap == 0) return ERR_INVALID_VALUE;
        GuestMemory.W32(state + 4, primType);
        GuestMemory.W32(state + 16, indexType);
        GuestMemory.W32(state + 20, indexData);
        GuestMemory.W32(state + 24, indexWrap);
        GuestMemory.W32(state + 28, indexCount / indexWrap);
        return 0;
    }

    int PrecomputedStateInit(uint state, uint program, uint extra, GxmProgramInfo? info)
    {
        if (state == 0 || program == 0 || extra == 0) return ERR_INVALID_POINTER;
        if ((extra & 0xF) != 0) return ERR_INVALID_ALIGNMENT;
        int tc = TextureCount(info), bc = BufferCount(info);
        GuestMemory.W32(state, program);
        GuestMemory.W32(state + 4, extra);
        GuestMemory.Write(state + 8, (ushort)tc);
        GuestMemory.Write(state + 10, (ushort)bc);
        GuestMemory.W32(state + 12, extra + (uint)tc * 16);
        GuestMemory.Fill(extra, 0, (uint)(tc * 16 + bc * 4));
        return 0;
    }

    [Hle] int sceGxmPrecomputedVertexStateInit(uint state, uint vp, uint extra) => PrecomputedStateInit(state, vp, extra, _vertexPrograms.GetValueOrDefault(vp)?.Info);
    [Hle] int sceGxmPrecomputedFragmentStateInit(uint state, uint fp, uint extra) => PrecomputedStateInit(state, fp, extra, _fragmentPrograms.GetValueOrDefault(fp)?.Info);

    /// <summary>Only an index past the hardware limit (SCE_GXM_MAX_TEXTURE_UNITS) is INVALID_VALUE. An index the
    /// program does not sample is accepted and ignored, as in Vita3K: the state has no slot for it. Persona 4 Golden's
    /// libgmq sets texture unit 4 on every material state and asserts on any error.</summary>
    static int PrecomputedSetTexture(uint state, uint index, uint texture)
    {
        if (state == 0) return ERR_INVALID_POINTER;
        if (index >= 16) return ERR_INVALID_VALUE;
        if (texture == 0) return ERR_INVALID_POINTER;
        if (index < GuestMemory.Read<ushort>(state + 8)) GuestMemory.Copy(GuestMemory.R32(state + 4) + index * 16, texture, 16);
        return 0;
    }

    static int PrecomputedSetAllTextures(uint state, uint textures)
    {
        if (state == 0 || textures == 0) return ERR_INVALID_POINTER;
        GuestMemory.Copy(GuestMemory.R32(state + 4), textures, GuestMemory.Read<ushort>(state + 8) * 16u);
        return 0;
    }

    /// <summary>Same rule as <see cref="PrecomputedSetTexture"/>: INVALID_VALUE only past SCE_GXM_MAX_UNIFORM_BUFFERS (14);
    /// a buffer the program does not use is accepted and ignored.</summary>
    static int PrecomputedSetUniformBuffer(uint state, uint index, uint data)
    {
        if (state == 0) return ERR_INVALID_POINTER;
        if (index >= 14) return ERR_INVALID_VALUE;
        if (data == 0) return ERR_INVALID_POINTER;
        if (index < GuestMemory.Read<ushort>(state + 10)) GuestMemory.W32(GuestMemory.R32(state + 12) + index * 4, data);
        return 0;
    }

    /// <summary>sceGxmPrecomputed*StateSetAllUniformBuffers(state, const void *const *bufferDataArray): the 14 non-default buffers.</summary>
    static int PrecomputedSetAllUniformBuffers(uint state, uint array)
    {
        if (state == 0 || array == 0) return ERR_INVALID_POINTER;
        uint n = Math.Min(GuestMemory.Read<ushort>(state + 10), 14u), dst = GuestMemory.R32(state + 12);
        for (uint i = 0; i < n; i++) GuestMemory.W32(dst + i * 4, GuestMemory.R32(array + i * 4));
        return 0;
    }

    [Hle(Cost = HleCost.UserCall)] int sceGxmPrecomputedVertexStateSetAllUniformBuffers(uint s, uint a) => PrecomputedSetAllUniformBuffers(s, a);
    [Hle(Cost = HleCost.UserCall)] int sceGxmPrecomputedFragmentStateSetAllUniformBuffers(uint s, uint a) => PrecomputedSetAllUniformBuffers(s, a);
    /// <summary>No type check: the raw field + 1, even for linear strided textures where those bits belong to the stride.</summary>
    [Hle(Cost = HleCost.UserCall)] uint sceGxmTextureGetMipmapCountUnsafe(uint tex) => (((GuestMemory.R32(tex) >> 17) & 0xF) + 1) & 0xF;

    static int PrecomputedSetDefaultUniformBuffer(uint state, uint data)
    {
        if (state == 0 || data == 0) return ERR_INVALID_POINTER;
        uint n = GuestMemory.Read<ushort>(state + 10);
        if (n < 15) return 0;
        GuestMemory.W32(GuestMemory.R32(state + 12) + 14 * 4, data);
        return 0;
    }

    // 0x1625D348: old-SDK NID of the same function (Uncharted imports it instead of 0x6A29EB06; its call sites pick
    // it for non-fragment precomputed states right next to sceGxmPrecomputedFragmentStateSetTexture).
    [Hle(Cost = HleCost.UserCall)]
    [Hle(Nid = 0x1625D348, Library = "SceGxm", Cost = HleCost.UserCall)]
    int sceGxmPrecomputedVertexStateSetTexture(uint s, uint i, uint t) => PrecomputedSetTexture(s, i, t);
    [Hle(Cost = HleCost.UserCall)] int sceGxmPrecomputedFragmentStateSetTexture(uint s, uint i, uint t) => PrecomputedSetTexture(s, i, t);
    // 0x8FF68274: old-SDK NID of the same function, the 0x1625D348 counterpart (Wipeout 2048 imports it). In
    // libgxm_es4 3.74 it fills the vertex state's texture words from the array exactly like 0xC40C9127, only without
    // that NID's per-texture validation: a null state or array is INVALID_POINTER, anything else succeeds.
    [Hle(Cost = HleCost.UserCall)]
    [Hle(Nid = 0x8FF68274, Library = "SceGxm", Cost = HleCost.UserCall)]
    int sceGxmPrecomputedVertexStateSetAllTextures(uint s, uint t) => PrecomputedSetAllTextures(s, t);
    [Hle(Cost = HleCost.UserCall)] int sceGxmPrecomputedFragmentStateSetAllTextures(uint s, uint t) => PrecomputedSetAllTextures(s, t);
    [Hle(Cost = HleCost.UserCall)] int sceGxmPrecomputedVertexStateSetUniformBuffer(uint s, uint i, uint d) => PrecomputedSetUniformBuffer(s, i, d);
    [Hle(Cost = HleCost.UserCall)] int sceGxmPrecomputedFragmentStateSetUniformBuffer(uint s, uint i, uint d) => PrecomputedSetUniformBuffer(s, i, d);
    [Hle(Cost = HleCost.UserCall)] int sceGxmPrecomputedVertexStateSetDefaultUniformBuffer(uint s, uint d) => PrecomputedSetDefaultUniformBuffer(s, d);
    [Hle(Cost = HleCost.UserCall)] int sceGxmPrecomputedFragmentStateSetDefaultUniformBuffer(uint s, uint d) => PrecomputedSetDefaultUniformBuffer(s, d);
    [Hle(Cost = HleCost.UserCall)] uint sceGxmPrecomputedVertexStateGetDefaultUniformBuffer(uint s) => GuestMemory.Read<ushort>(s + 10) >= 15 ? GuestMemory.R32(GuestMemory.R32(s + 12) + 56) : 0;
    [Hle(Cost = HleCost.UserCall)] uint sceGxmPrecomputedFragmentStateGetDefaultUniformBuffer(uint s) => GuestMemory.Read<ushort>(s + 10) >= 15 ? GuestMemory.R32(GuestMemory.R32(s + 12) + 56) : 0;

    [Hle(Cost = HleCost.UserCall)] void sceGxmSetPrecomputedVertexState(uint ctx, uint state) { if (Ctx(ctx) is { } c) c.PrecomputedVertexState = state; }
    [Hle(Cost = HleCost.UserCall)] void sceGxmSetPrecomputedFragmentState(uint ctx, uint state) { if (Ctx(ctx) is { } c) c.PrecomputedFragmentState = state; }

    /// <summary>One stage's bindings under a precomputed state, read from guest memory at every draw (the game rewrites them):
    /// the state's entries, and the context's for the ones the state does not have. Each is written once.</summary>
    /// <param name="memory">The thread's <see cref="GuestMemory.Base"/>, looked up once per draw.</param>
    static unsafe void ReadStateArrays(byte* memory, uint state, uint[] contextBuffers, GxmTextureDesc[] contextTextures, uint[] buffers, GxmTextureDesc[] textures)
    {
        int textureCount = Math.Min((int)GuestMemory.ReadAt<ushort>(memory, state + 8), textures.Length);
        int bufferCount = Math.Min((int)GuestMemory.ReadAt<ushort>(memory, state + 10), buffers.Length);
        new ReadOnlySpan<GxmTextureDesc>(memory + GuestMemory.ReadAt<uint>(memory, state + 4), textureCount).CopyTo(textures);
        new ReadOnlySpan<uint>(memory + GuestMemory.ReadAt<uint>(memory, state + 12), bufferCount).CopyTo(buffers);
        contextTextures.AsSpan(textureCount).CopyTo(textures.AsSpan(textureCount));
        contextBuffers.AsSpan(bufferCount).CopyTo(buffers.AsSpan(bufferCount));
    }

    [Hle]
    unsafe int sceGxmDrawPrecomputed(uint ctx, uint draw)
    {
        GuestThread.NoteGpuDraw(); // the watchdog tells a drawing thread from a spinning one
        var c = Ctx(ctx);
        if (c == null || draw == 0) return ERR_INVALID_POINTER;
        if (!c.Deferred && !c.InScene) return ERR_NOT_WITHIN_SCENE;
        DrawStageTimer timer = DrawStageStats.Begin(precomputed: true);
        c.SyncGuestState(); // programs and state written by guest code
        byte* memory = GuestMemory.Base; // looked up once: a draw reads ~20 words of guest memory here
        uint vertexState = GuestMemory.ReadAt<uint>(memory, c.Handle + GxmContext.PrecomputedVertexStateOffset);
        uint fragmentState = GuestMemory.ReadAt<uint>(memory, c.Handle + GxmContext.PrecomputedFragmentStateOffset);
        timer.EndPart(DrawStatePart.Context);
        GxmVertexProgram? vp = c.VertexProgram;
        GxmFragmentProgram? fp = c.FragmentProgram;
        if (vertexState != 0)
        {
            vp = _vertexPrograms.GetValueOrDefault(GuestMemory.ReadAt<uint>(memory, vertexState)) ?? vp;
        }

        if (fragmentState != 0)
        {
            fp = _fragmentPrograms.GetValueOrDefault(GuestMemory.ReadAt<uint>(memory, fragmentState)) ?? fp;
        }

        vp = _vertexPrograms.GetValueOrDefault(GuestMemory.ReadAt<uint>(memory, draw)) ?? vp;
        timer.EndPart(DrawStatePart.Programs);
        // Draw copies the bindings into the pooled command: no arrays cloned per draw
        uint[] vUbs = c.VertexUniformBuffers, fUbs = c.FragmentUniformBuffers;
        GxmTextureDesc[] vTex = c.VertexTextures, fTex = c.FragmentTextures;
        if (vertexState != 0)
        {
            ReadStateArrays(memory, vertexState, vUbs, vTex, c.PreVertexUbs, c.PreVertexTextures);
            vUbs = c.PreVertexUbs;
            vTex = c.PreVertexTextures;
        }

        if (fragmentState != 0)
        {
            ReadStateArrays(memory, fragmentState, fUbs, fTex, c.PreFragmentUbs, c.PreFragmentTextures);
            fUbs = c.PreFragmentUbs;
            fTex = c.PreFragmentTextures;
        }

        var streams = c.StreamScratch; // per context, copied into the pooled draw command
        int streamCount = Math.Min((int)GuestMemory.ReadAt<ushort>(memory, draw + 12), streams.Length);
        new ReadOnlySpan<uint>(memory + GuestMemory.ReadAt<uint>(memory, draw + 8), streamCount).CopyTo(streams);
        streams.AsSpan(streamCount).Clear();
        timer.EndPart(DrawStatePart.Tables);
        return Draw(c, vp, fp, vUbs, fUbs, vTex, fTex, streams, GuestMemory.ReadAt<uint>(memory, draw + 4), GuestMemory.ReadAt<uint>(memory, draw + 16),
            GuestMemory.ReadAt<uint>(memory, draw + 20), GuestMemory.ReadAt<uint>(memory, draw + 24), GuestMemory.ReadAt<uint>(memory, draw + 28), ref timer);
    }

    // =========================================================== programs

    [Hle] int sceGxmProgramCheck(uint program) => program == 0 ? ERR_INVALID_POINTER : GuestMemory.R32(program) == 0x00505847 ? 0 : ERR_INVALID_VALUE;
    [Hle] uint sceGxmProgramGetSize(uint program) => GuestMemory.R32(program + 8);
    [Hle] uint sceGxmProgramGetType(uint program) => GuestMemory.R32(program + 0x14) & 1;
    [Hle] bool sceGxmProgramIsNativeColorUsed(uint program) => (GuestMemory.R32(program + 0x14) & GxpProgram.FlagNativeColorUsed) != 0;
    [Hle] bool sceGxmProgramIsDiscardUsed(uint program) => (GuestMemory.R32(program + 0x14) & GxpProgram.FlagDiscardUsed) != 0;
    [Hle] bool sceGxmProgramIsDepthReplaceUsed(uint program) => (GuestMemory.R32(program + 0x14) & GxpProgram.FlagDepthUsed) != 0;
    [Hle] bool sceGxmProgramIsSpriteCoordUsed(uint program) => (GuestMemory.R32(program + 0x14) & GxpProgram.FlagSpriteCoordUsed) != 0;
    [Hle] bool sceGxmProgramIsFragColorUsed(uint program) => (GuestMemory.R32(program + 0x14) & GxpProgram.FlagFragColorUsed) != 0;
    [Hle] uint sceGxmProgramGetDefaultUniformBufferSize(uint program) => GuestMemory.R32(program + 0x64) * 4;
    [Hle] uint sceGxmProgramGetParameterCount(uint program) => GuestMemory.R32(program + 0x24);

    /// <summary>True when both GXP blobs are identical (same size at +8 and same bytes).</summary>
    [Hle]
    bool sceGxmProgramIsEquivalent(uint a, uint b)
    {
        if (a == 0 || b == 0) return false;
        if (a == b) return true;
        uint size = GuestMemory.R32(a + 8);
        if (size != GuestMemory.R32(b + 8) || size > 16 * 1024 * 1024) return false;
        return GuestMemory.Span(a, (int)size).SequenceEqual(GuestMemory.Span(b, (int)size));
    }

    /// <summary>SceGxmFragmentProgramInputs mask of the varyings a fragment program reads: POSITION 1, FOG 2, COLOR0 4,
    /// COLOR1 8, TEXCOORD0..9 0x10..0x2000, SPRITECOORD 0x4000. Each fragment attribute descriptor names up to two
    /// resources, one in the low nibble of its info word and one in bits 12-15 (0xF = unused).</summary>
    internal static uint FragmentProgramInputs(GxpProgram p)
    {
        if (!p.IsFragment) return 0;
        uint mask = 0;
        foreach (var d in p.FragmentAttributeDescriptors())
        {
            uint info = d.AttributeInfo;
            uint lo = info & 0xF;
            if (lo != 0xF)
            {
                if ((info & 0x400) != 0) mask |= 1u << 14;
                else if (lo <= 9) mask |= 1u << (int)(4 + lo);
            }
            uint hi = (info >> 12) & 0xF;
            if (hi != 0xF)
            {
                if ((info & 0x40000000) != 0) mask |= 1u << 14;
                else if (hi <= 9) mask |= 1u << (int)(4 + hi);
                else mask |= hi switch { 0xA => 1u << 2, 0xB => 1u << 3, 0xC => 1u << 1, 0xD => 1u, _ => 0u };
            }
        }
        return mask;
    }

    [Hle] uint sceGxmProgramGetFragmentProgramInputs(uint program) => program == 0 ? 0 : FragmentProgramInputs(GxmProgramInfo.Get(program).Program);

    /// <summary>SceGxmPassType of a patched fragment program: MASK_UPDATE 0x06000000, DEPTH_REPLACE 0x0A000000, DISCARD
    /// 0x04000000, TRANSLUCENT 0x02000000 (blending on), OPAQUE 0. The precedence among them is not confirmed (most
    /// restrictive first).</summary>
    [Hle]
    uint sceGxmFragmentProgramGetPassType(uint fp)
    {
        if (!_fragmentPrograms.TryGetValue(fp, out var f)) return 0;
        if (f.IsMaskUpdate) return 0x06000000;
        var p = f.Info?.Program;
        if (p != null && (p.Flags & GxpProgram.FlagDepthUsed) != 0) return 0x0A000000;
        if (p != null && (p.Flags & GxpProgram.FlagDiscardUsed) != 0) return 0x04000000;
        if (f.Blend is { } b && !(b.ColorFunc == 0 && b.AlphaFunc == 0) && !(b.ColorSrc == 1 && b.ColorDst == 0 && b.AlphaSrc == 1 && b.AlphaDst == 0))
            return 0x02000000;
        return 0;
    }

    [Hle]
    uint sceGxmProgramGetParameter(uint program, uint index)
    {
        var ps = GxmProgramInfo.Get(program).Program.Parameters;
        return index < ps.Count ? program + ps[(int)index].Offset : 0;
    }

    /// <summary>The parameter named by the guest string at <paramref name="name"/>, compared in guest memory: games look
    /// their uniforms up by name every frame, and the managed copy of each name was the largest allocation of Dead
    /// Space's gameplay on the phone (15-36 KB per frame).</summary>
    [Hle]
    internal uint sceGxmProgramFindParameterByName(uint program, uint name)
    {
        if (program == 0)
        {
            return 0;
        }

        IReadOnlyList<GxpParameter> parameters = GxmProgramInfo.Get(program).Program.Parameters;
        for (int i = 0; i < parameters.Count; i++)
        {
            GxpParameter parameter = parameters[i];
            if (GuestMemory.CStringEquals(name, parameter.RawName))
            {
                return program + parameter.Offset;
            }
        }

        return 0;
    }

    // SceGxmProgramParameter (vita-headers psp2/gxm.h, Vita3K gxm/types.h): +4 category:4 type:4, +5 components:4
    // container:4, +6 semantic (SceGxmParameterSemantic; 0 = NONE for everything but vertex attributes), +7 semantic
    // index (low nibble; bit 4 marks a cube sampler). The `_`-prefixed exports are the old-SDK NIDs of the same
    // functions (Vita3K forwards them unchanged); Ninja Gaiden Sigma Plus and Gravity Rush import those.
    [Hle]
    [Hle(Nid = 0x7FFFDD7A, Library = "SceGxm")]
    internal uint sceGxmProgramFindParameterBySemantic(uint program, uint semantic, uint index)
    {
        if (program == 0 || semantic == 0)
        {
            return 0;
        }

        // indexed, not foreach: the list's enumerator through IReadOnlyList is a boxed allocation per call
        IReadOnlyList<GxpParameter> parameters = GxmProgramInfo.Get(program).Program.Parameters;
        for (int i = 0; i < parameters.Count; i++)
        {
            GxpParameter parameter = parameters[i];
            if (parameter.Category == ParamCategory.Attribute && parameter.Semantic == semantic && (parameter.SemanticIndex & 0xF) == index)
            {
                return program + parameter.Offset;
            }
        }

        return 0;
    }

    [Hle]
    uint sceGxmProgramParameterGetIndex(uint program, uint param)
    {
        uint pbase = program + 0x28 + GuestMemory.R32(program + 0x28);
        return (param - pbase) / 16;
    }

    [Hle] uint sceGxmProgramParameterGetName(uint param) => param == 0 ? 0 : (uint)(param + (int)GuestMemory.R32(param));
    [Hle] uint sceGxmProgramParameterGetCategory(uint param) => GuestMemory.Read<byte>(param + 4) & 0xFu;
    [Hle] uint sceGxmProgramParameterGetType(uint param) => (uint)GuestMemory.Read<byte>(param + 4) >> 4;
    [Hle] uint sceGxmProgramParameterGetComponentCount(uint param) => GuestMemory.Read<byte>(param + 5) & 0xFu;
    [Hle] uint sceGxmProgramParameterGetContainerIndex(uint param) => (uint)GuestMemory.Read<byte>(param + 5) >> 4;
    [Hle]
    [Hle(Nid = 0xAAFD61D5, Library = "SceGxm")]
    uint sceGxmProgramParameterGetSemantic(uint param) => (GuestMemory.Read<byte>(param + 4) & 0xF) == 0 ? GuestMemory.Read<byte>(param + 6) : 0u;
    [Hle] uint sceGxmProgramParameterGetSemanticIndex(uint param) => GuestMemory.Read<byte>(param + 7) & 0xFu;
    [Hle] uint sceGxmProgramParameterGetArraySize(uint param) => GuestMemory.R32(param + 8);
    [Hle] uint sceGxmProgramParameterGetResourceIndex(uint param) => GuestMemory.R32(param + 12);
    [Hle] bool sceGxmProgramParameterIsSamplerCube(uint param) => ((GuestMemory.Read<byte>(param + 7) >> 4) & 1) != 0;

    [Hle]
    bool sceGxmProgramParameterIsRegFormat(uint program, uint param)
    {
        if ((GuestMemory.Read<byte>(param + 4) & 0xF) != 0) return false;
        var prog = GxmProgramInfo.Get(program).Program;
        return ((prog.UntypedPaRegs >> (int)GuestMemory.R32(param + 12)) & 1) != 0;
    }

    [Hle]
    uint sceGxmProgramGetVertexProgramOutputs(uint program) => (uint)GxmProgramInfo.Get(program).Program.VertexOutputs(out _);

    [Hle]
    int sceGxmProgramGetOutputRegisterFormat(uint program, Ptr<uint> type, Ptr<uint> componentCount)
    {
        var p = GxmProgramInfo.Get(program).Program;
        if (!p.IsFragment) return ERR_INVALID_VALUE;
        type.TrySet((uint)p.OutputParamType);
        componentCount.TrySet(p.OutputCompCount);
        return 0;
    }

    [Hle] uint sceGxmVertexProgramGetProgram(uint vp) => _vertexPrograms.TryGetValue(vp, out var v) ? v.Info.Address : 0;
    [Hle] uint sceGxmFragmentProgramGetProgram(uint fp) => _fragmentPrograms.TryGetValue(fp, out var f) ? f.Info?.Address ?? 0 : 0;
    [Hle] bool sceGxmFragmentProgramIsEnabled(uint fp) => _fragmentPrograms.TryGetValue(fp, out var f) && f.Info != null && !f.IsMaskUpdate;

    [Hle(Cost = HleCost.UserCall)]
    int sceGxmSetUniformDataF(uint buffer, uint param, uint componentOffset, uint componentCount, uint source)
    {
        if (buffer == 0 || param == 0 || source == 0) return ERR_INVALID_POINTER;
        byte b4 = GuestMemory.Read<byte>(param + 4), b5 = GuestMemory.Read<byte>(param + 5);
        if ((b4 & 0xF) != 1) return ERR_INVALID_VALUE;
        var type = (ParamType)(b4 >> 4);
        int compCountParam = b5 & 0xF;
        uint arraySize = GuestMemory.R32(param + 8), resIndex = GuestMemory.R32(param + 12);
        int compSize = type switch { ParamType.F32 or ParamType.U32 or ParamType.S32 => 4, ParamType.F16 or ParamType.U16 or ParamType.S16 => 2, _ => 1 };
        bool isFloat = type is ParamType.F32 or ParamType.F16;

        void WriteComp(uint dst, float v)
        {
            switch (type)
            {
                case ParamType.F32: GuestMemory.Write(dst, v); break;
                case ParamType.F16: GuestMemory.Write(dst, BitConverter.HalfToUInt16Bits((Half)v)); break;
                case ParamType.U32: GuestMemory.Write(dst, (uint)v); break;
                case ParamType.S32: GuestMemory.Write(dst, (int)v); break;
                case ParamType.U16: GuestMemory.Write(dst, (ushort)v); break;
                case ParamType.S16: GuestMemory.Write(dst, (short)v); break;
                case ParamType.U8: GuestMemory.Write(dst, (byte)v); break;
                case ParamType.S8: GuestMemory.Write(dst, (sbyte)v); break;
                default: GuestMemory.Write(dst, v); break;
            }
        }

        if (arraySize == 1 || compCountParam == 1)
        {
            if (compCountParam == 1) compSize = 4;
            uint dst = buffer + resIndex * 4 + componentOffset * (uint)compSize;
            for (uint i = 0; i < componentCount; i++) WriteComp(dst + i * (uint)compSize, GuestMemory.Read<float>(source + i * 4));
            return 0;
        }
        int size = compCountParam * compSize;
        int align = isFloat ? ((size & 7) != 0 ? 8 - (size & 7) : 0) : ((size & 3) != 0 ? 4 - (size & 3) : 0);
        int vecStart = (int)componentOffset / compCountParam;
        int cursor = (int)componentOffset % compCountParam;
        uint d = buffer + resIndex * 4 + (uint)(vecStart * (size + align) + cursor * compSize);
        int remainInElem = compCountParam - cursor;
        int left = (int)componentCount;
        uint s = source;
        while (left > 0)
        {
            int n = Math.Min(remainInElem, left);
            for (int i = 0; i < n; i++) WriteComp(d + (uint)(i * compSize), GuestMemory.Read<float>(s + (uint)i * 4));
            d += (uint)(compSize * remainInElem + align);
            s += (uint)n * 4;
            left -= n;
            remainInElem = compCountParam;
        }
        return 0;
    }

    // =========================================================== shader patcher

    [Hle]
    int sceGxmShaderPatcherCreate(uint p, Ptr<uint> outPatcher)
    {
        if (p == 0 || outPatcher.Address == 0) return ERR_INVALID_POINTER;
        uint h = AllocObj(64, "SceGxmShaderPatcher");
        var sp = new GxmShaderPatcher
        {
            Handle = h,
            UserData = GuestMemory.R32(p), HostAlloc = GuestMemory.R32(p + 4), HostFree = GuestMemory.R32(p + 8),
            BufferAlloc = GuestMemory.R32(p + 12), BufferFree = GuestMemory.R32(p + 16), BufferMem = GuestMemory.R32(p + 20), BufferMemSize = GuestMemory.R32(p + 24),
            VertexUsseAlloc = GuestMemory.R32(p + 28), VertexUsseFree = GuestMemory.R32(p + 32), VertexUsseMem = GuestMemory.R32(p + 36), VertexUsseMemSize = GuestMemory.R32(p + 40),
            FragmentUsseAlloc = GuestMemory.R32(p + 48), FragmentUsseFree = GuestMemory.R32(p + 52), FragmentUsseMem = GuestMemory.R32(p + 56), FragmentUsseMemSize = GuestMemory.R32(p + 60),
        };
        _patchers[h] = sp;
        outPatcher.Value = h;
        return 0;
    }

    [Hle] int sceGxmShaderPatcherDestroy(uint patcher) { _patchers.TryRemove(patcher, out _); return 0; }
    [Hle] uint sceGxmShaderPatcherGetUserData(uint patcher) => _patchers.TryGetValue(patcher, out var p) ? p.UserData : 0;
    [Hle] int sceGxmShaderPatcherSetUserData(uint patcher, uint data) { if (_patchers.TryGetValue(patcher, out var p)) p.UserData = data; return 0; }

    [Hle]
    int sceGxmShaderPatcherRegisterProgram(uint patcher, uint program, Ptr<uint> outId)
    {
        if (!_patchers.TryGetValue(patcher, out var sp) || program == 0 || outId.Address == 0)
        {
            return ERR_INVALID_POINTER;
        }

        uint id = AllocPatcherHandle();
        GuestMemory.W32(id, program);
        lock (sp)
        {
            sp.Registered[id] = program;
        }

        GxmProgramInfo info = GxmProgramInfo.Get(program);
        if (DebugMode.Enabled)
        {
            // with the "program load" lines of the renderer: how long before its creation and first draw a game registers a program
            Log.Info($"[dbg] program register: shader {info.Program.Hash:X16} {(info.Program.IsVertex ? "vertex" : "fragment")}");
        }

        outId.Value = id;
        return 0;
    }

    [Hle]
    int sceGxmShaderPatcherUnregisterProgram(uint patcher, uint id)
    {
        if (!_patchers.TryGetValue(patcher, out var sp)) return ERR_INVALID_POINTER;
        lock (sp) sp.Registered.Remove(id);
        return 0;
    }

    [Hle] int sceGxmShaderPatcherForceUnregisterProgram(uint patcher, uint id) => sceGxmShaderPatcherUnregisterProgramThroughEntry(patcher, id);
    [Hle] uint sceGxmShaderPatcherGetProgramFromId(uint id) => id == 0 ? 0 : GuestMemory.R32(id);

    [Hle]
    int sceGxmShaderPatcherCreateVertexProgram(uint patcher, uint programId, uint attributes, uint attributeCount, uint streams, uint streamCount, Ptr<uint> outVp)
    {
        if (!_patchers.TryGetValue(patcher, out var sp) || programId == 0 || outVp.Address == 0) return ERR_INVALID_POINTER;
        uint program = GuestMemory.R32(programId);
        // key = program + XxHash64 of the raw attribute and stream records (same value as hashing them in sequence);
        // games re-create the same vertex program every frame, so the descriptors are only built on a cache miss
        int attrBytes = (int)attributeCount * 8, streamBytes = (int)streamCount * 4;
        Span<byte> raw = attrBytes + streamBytes <= 1024 ? stackalloc byte[attrBytes + streamBytes] : new byte[attrBytes + streamBytes];
        if (attributeCount > 0) GuestMemory.Span(attributes, attrBytes).CopyTo(raw);
        if (streamCount > 0) GuestMemory.Span(streams, streamBytes).CopyTo(raw[attrBytes..]);
        var key = (program, System.IO.Hashing.XxHash64.HashToUInt64(raw));
        GxmVertexProgram created;
        lock (sp)
        {
            if (sp.VertexCache.TryGetValue(key, out var cached) && _vertexPrograms.ContainsKey(cached.Handle))
            {
                cached.RefCount++;
                outVp.Value = cached.Handle;
                return 0;
            }
            var attrs = new GxmVertexAttribute[attributeCount];
            for (uint i = 0; i < attributeCount; i++)
            {
                uint a = attributes + i * 8;
                attrs[i] = new GxmVertexAttribute(GuestMemory.Read<ushort>(a), GuestMemory.Read<ushort>(a + 2), GuestMemory.Read<byte>(a + 4),
                    GuestMemory.Read<byte>(a + 5), GuestMemory.Read<ushort>(a + 6));
            }
            var strs = new GxmVertexStream[streamCount];
            for (uint i = 0; i < streamCount; i++)
                strs[i] = new GxmVertexStream(GuestMemory.Read<ushort>(streams + i * 4), GuestMemory.Read<ushort>(streams + i * 4 + 2));
            uint h = AllocPatcherHandle();
            GuestMemory.W32(h + 4, program);
            var vp = new GxmVertexProgram { Handle = h, Info = GxmProgramInfo.Get(program), Attributes = attrs, Streams = strs };
            _vertexPrograms[h] = vp;
            sp.VertexCache[key] = vp;
            outVp.Value = h;
            created = vp;
        }
        // a new object only (games re-create the same vertex program every frame and get the cached one)
        CompileAheadBackend?.VertexProgramCreated(created);
        return 0;
    }

    [Hle]
    int sceGxmShaderPatcherCreateFragmentProgram(uint patcher, uint programId, uint outputFormat, uint multisampleMode, uint blendInfo, uint vertexProgram, Ptr<uint> outFp)
    {
        if (!_patchers.TryGetValue(patcher, out var sp) || programId == 0 || outFp.Address == 0) return ERR_INVALID_POINTER;
        uint program = GuestMemory.R32(programId);
        var blend = GxmBlendInfoReader.Read(blendInfo);
        ulong blendKey = blendInfo == 0 ? ulong.MaxValue : GuestMemory.R32(blendInfo);
        var key = (program, outputFormat, multisampleMode, blendKey, vertexProgram);
        GxmFragmentProgram? created = null;
        lock (sp)
        {
            if (sp.FragmentCache.TryGetValue(key, out var cached) && _fragmentPrograms.ContainsKey(cached.Handle))
            {
                cached.RefCount++;
                outFp.Value = cached.Handle;
                return 0;
            }
            uint h = AllocPatcherHandle();
            GuestMemory.W32(h + 4, program);
            var fp = new GxmFragmentProgram
            {
                Handle = h, Info = GxmProgramInfo.Get(program), Blend = blend, OutputFormat = outputFormat, MultisampleMode = multisampleMode,
            };
            _fragmentPrograms[h] = fp;
            sp.FragmentCache[key] = fp;
            outFp.Value = h;
            created = fp;
        }
        if (created != null)
        {
            CompileAheadBackend?.FragmentProgramCreated(created, GxmProgramInfo.Parsed(vertexProgram));
        }

        return 0;
    }

    /// <summary>
    /// sceGxmShaderPatcherCreateFragmentProgramForGles(patcher, programId, outputFormat, multisampleMode, blendInfo,
    /// vertexProgram, texcoordRemap, outFp): the fragment program creation libGLES uses, with an optional 10-byte table
    /// (null = none) that makes fragment texture coordinate i read the vertex program's coordinate texcoordRemap[i].
    /// NULL patcher, programId or outFp is SCE_GXM_ERROR_INVALID_POINTER, a remap entry of 10 or more (like an output
    /// format above 8 or a multisample mode above 2) SCE_GXM_ERROR_INVALID_VALUE. Without a remap, or with the identity
    /// one, it is sceGxmShaderPatcherCreateFragmentProgram; a program with another remap is its own object carrying
    /// the remap, which the renderer applies in the draw's vertex shader (ShaderHints.TexcoordRemap: location 4 + i
    /// gets the vertex program's coordinate remap[i]).
    /// </summary>
    [Hle]
    int sceGxmShaderPatcherCreateFragmentProgramForGles(uint patcher, uint programId, uint outputFormat, uint multisampleMode, uint blendInfo,
        uint vertexProgram, uint texcoordRemap, Ptr<uint> outFp)
    {
        if (patcher == 0 || programId == 0 || outFp.Address == 0)
        {
            return ERR_INVALID_POINTER;
        }

        if (outputFormat > 8 || multisampleMode > 2)
        {
            return ERR_INVALID_VALUE;
        }

        ulong remap = 0;
        if (texcoordRemap != 0)
        {
            Span<byte> table = stackalloc byte[GxmTexcoordRemap.Length];
            for (int i = 0; i < GxmTexcoordRemap.Length; i++)
            {
                table[i] = GuestMemory.Read<byte>(texcoordRemap + (uint)i);
                if (table[i] >= GxmTexcoordRemap.Length)
                {
                    return ERR_INVALID_VALUE;
                }
            }

            remap = GxmTexcoordRemap.Pack(table);
        }

        if (remap == 0)
        {
            return sceGxmShaderPatcherCreateFragmentProgramThroughEntry(patcher, programId, outputFormat, multisampleMode, blendInfo, vertexProgram, outFp);
        }

        if (!_patchers.ContainsKey(patcher))
        {
            return ERR_INVALID_POINTER;
        }

        uint program = GuestMemory.R32(programId);
        uint handle = AllocPatcherHandle();
        GuestMemory.W32(handle + 4, program);
        _fragmentPrograms[handle] = new GxmFragmentProgram
        {
            Handle = handle, Info = GxmProgramInfo.Get(program), Blend = GxmBlendInfoReader.Read(blendInfo), OutputFormat = outputFormat,
            MultisampleMode = multisampleMode, TexcoordRemap = remap,
        };
        _texcoordRemaps[handle] = remap;
        outFp.Value = handle;
        CompileAheadBackend?.FragmentProgramCreated(_fragmentPrograms[handle], GxmProgramInfo.Parsed(vertexProgram));
        return 0;
    }

    /// <summary>The remap of each live ForGles fragment program with one (by handle): saved with the state (the
    /// programs themselves are in the hand-written part, whose layout older states still have), put back on the
    /// programs after a load.</summary>
    [SnapshotMissing] // states of builds before it: their translator ignored the remap, as the identity does
    readonly ConcurrentDictionary<uint, ulong> _texcoordRemaps = new();

    [Hle]
    int sceGxmShaderPatcherCreateMaskUpdateFragmentProgram(uint patcher, Ptr<uint> outFp)
    {
        if (outFp.Address == 0) return ERR_INVALID_POINTER;
        uint h = AllocPatcherHandle();
        _fragmentPrograms[h] = new GxmFragmentProgram { Handle = h, Info = null!, IsMaskUpdate = true };
        outFp.Value = h;
        return 0;
    }

    [Hle]
    int sceGxmShaderPatcherReleaseVertexProgram(uint patcher, uint vp)
    {
        if (_vertexPrograms.TryGetValue(vp, out var v) && --v.RefCount <= 0) _vertexPrograms.TryRemove(vp, out _);
        return 0;
    }

    [Hle]
    int sceGxmShaderPatcherReleaseFragmentProgram(uint patcher, uint fp)
    {
        if (_fragmentPrograms.TryGetValue(fp, out var f) && --f.RefCount <= 0)
        {
            _fragmentPrograms.TryRemove(fp, out _);
            _texcoordRemaps.TryRemove(fp, out _);
        }

        return 0;
    }

    [Hle] int sceGxmShaderPatcherAddRefVertexProgram(uint patcher, uint vp) { if (_vertexPrograms.TryGetValue(vp, out var v)) v.RefCount++; return 0; }
    [Hle] int sceGxmShaderPatcherAddRefFragmentProgram(uint patcher, uint fp) { if (_fragmentPrograms.TryGetValue(fp, out var f)) f.RefCount++; return 0; }

    [Hle]
    int sceGxmShaderPatcherGetVertexProgramRefCount(uint patcher, uint vp, Ptr<uint> count)
    {
        count.TrySet(_vertexPrograms.TryGetValue(vp, out var v) ? (uint)v.RefCount : 0);
        return 0;
    }

    [Hle]
    int sceGxmShaderPatcherGetFragmentProgramRefCount(uint patcher, uint fp, Ptr<uint> count)
    {
        count.TrySet(_fragmentPrograms.TryGetValue(fp, out var f) ? (uint)f.RefCount : 0);
        return 0;
    }

    [Hle] uint sceGxmShaderPatcherGetHostMemAllocated(uint patcher) => 0;
    [Hle] uint sceGxmShaderPatcherGetBufferMemAllocated(uint patcher) => 0;
    [Hle] uint sceGxmShaderPatcherGetVertexUsseMemAllocated(uint patcher) => 0;
    [Hle] uint sceGxmShaderPatcherGetFragmentUsseMemAllocated(uint patcher) => 0;

    // =========================================================== textures

    static void InitTexture(uint tex, uint data, uint format, uint width, uint height, uint mipCount, uint type)
    {
        uint mip = (mipCount - 1) & 0xF;
        uint w0 = (2u << 3) | (2u << 6) | (mip << 17) | (31u << 21) | (((format >> 31) & 1) << 31); // clamp/clamp, lod bias 31
        uint w1;
        if (type is TexSwizzled or TexCube)
            w1 = (uint)(BitOperations.Log2(Math.Max(height, 1)) & 0xF) | ((uint)(BitOperations.Log2(Math.Max(width, 1)) & 0xF) << 16);
        else
            w1 = ((height - 1) & 0xFFF) | (((width - 1) & 0xFFF) << 12);
        w1 |= ((format >> 24) & 0x1F) << 24 | (type >> 29) << 29;
        uint w2 = data & ~3u;
        uint w3 = (((format >> 12) & 7) << 28) | (1u << 31);
        GuestMemory.W32(tex, w0);
        GuestMemory.W32(tex + 4, w1);
        GuestMemory.W32(tex + 8, w2);
        GuestMemory.W32(tex + 12, w3);
    }

    static int TexInit(uint tex, uint data, uint format, uint width, uint height, uint mipCount, uint type, bool pow2)
    {
        if (tex == 0) return ERR_INVALID_POINTER;
        if (width > 4096 || height > 4096 || mipCount > 13) return ERR_INVALID_VALUE;
        if (pow2 && (width == 0 || height == 0 || !BitOperations.IsPow2(width) || !BitOperations.IsPow2(height))) return ERR_INVALID_ALIGNMENT;
        // libgxm 3.74 stores (mipCount - 1) & 0xF: a mip count of 0 is the raw 0xF ("no mip chain"), whose levels
        // and cube faces are packed without the mip chain the hardware reserves for a raw count of 0..12
        // (TextureLayout.CubeFaceStride)
        InitTexture(tex, data, format, width, height, mipCount, type);
        return 0;
    }

    [Hle] int sceGxmTextureInitSwizzled(uint t, uint d, uint f, uint w, uint h, uint m) => TexInit(t, d, f, w, h, m, TexSwizzled, true);
    [Hle] int sceGxmTextureInitSwizzledArbitrary(uint t, uint d, uint f, uint w, uint h, uint m) => TexInit(t, d, f, w, h, m, TexSwizzledArbitrary, false);
    [Hle] int sceGxmTextureInitLinear(uint t, uint d, uint f, uint w, uint h, uint m) => TexInit(t, d, f, w, h, m, TexLinear, false);
    [Hle] int sceGxmTextureInitTiled(uint t, uint d, uint f, uint w, uint h, uint m) => TexInit(t, d, f, w, h, m, TexTiled, false);
    [Hle] int sceGxmTextureInitCube(uint t, uint d, uint f, uint w, uint h, uint m) => TexInit(t, d, f, w, h, m, TexCube, true);
    [Hle] int sceGxmTextureInitCubeArbitrary(uint t, uint d, uint f, uint w, uint h, uint m) => TexInit(t, d, f, w, h, m, TexCubeArbitrary, false);

    [Hle]
    int sceGxmTextureInitLinearStrided(uint tex, uint data, uint format, uint width, uint height, uint byteStride)
    {
        if (tex == 0) return ERR_INVALID_POINTER;
        if (width > 4096 || height > 4096) return ERR_INVALID_VALUE;
        if ((byteStride & 3) != 0) return ERR_INVALID_ALIGNMENT;
        if (byteStride < 4 || byteStride > 131072) return ERR_INVALID_VALUE;
        uint w0 = EncodeStride((2u << 3) | (2u << 6) | (((format >> 31) & 1) << 31), byteStride);
        uint w1 = ((height - 1) & 0xFFF) | (((width - 1) & 0xFFF) << 12) | (((format >> 24) & 0x1F) << 24) | ((TexLinearStrided >> 29) << 29);
        GuestMemory.W32(tex, w0);
        GuestMemory.W32(tex + 4, w1);
        GuestMemory.W32(tex + 8, data & ~3u);
        GuestMemory.W32(tex + 12, (((format >> 12) & 7) << 28) | (1u << 31));
        return 0;
    }

    static bool IsStrided(uint tex) => (GuestMemory.R32(tex + 4) >> 29) == (TexLinearStrided >> 29);

    /// <summary>Linear strided byte stride, as s = stride/4 - 1 spread over word 0: bit 9, bits 10-11, 17-20 and 21-26.</summary>
    const uint StrideBitsMask = (1u << 9) | (3u << 10) | (0xFu << 17) | (0x3Fu << 21);

    static uint EncodeStride(uint w0, uint byteStride)
    {
        uint s = (byteStride >> 2) - 1;
        return (w0 & ~StrideBitsMask) | ((s & 1) << 9) | (((s >> 1) & 3) << 10) | (((s >> 3) & 0xF) << 17) | (((s >> 7) & 0x3F) << 21);
    }

    [Hle(Cost = HleCost.UserCall)]
    int sceGxmTextureSetStride(uint tex, uint byteStride)
    {
        if (tex == 0) return ERR_INVALID_POINTER;
        if (!IsStrided(tex)) return ERR_UNSUPPORTED;
        if ((byteStride & 3) != 0) return ERR_INVALID_ALIGNMENT;
        if (byteStride < 4 || byteStride > 131072) return ERR_INVALID_VALUE;
        GuestMemory.W32(tex, EncodeStride(GuestMemory.R32(tex), byteStride));
        return 0;
    }

    static int SetBits(uint addr, int shift, int bits, uint value)
    {
        if (addr == 0) return ERR_INVALID_POINTER;
        uint mask = ((1u << bits) - 1) << shift;
        uint w = GuestMemory.R32(addr);
        GuestMemory.W32(addr, (w & ~mask) | ((value << shift) & mask));
        return 0;
    }

    [Hle(Cost = HleCost.UserCall)] uint sceGxmTextureGetData(uint tex) => GuestMemory.R32(tex + 8) & ~3u;
    [Hle(Cost = HleCost.UserCall)] int sceGxmTextureSetData(uint tex, uint data) => SetBits(tex + 8, 2, 30, data >> 2);
    [Hle(Cost = HleCost.UserCall)] int sceGxmTextureSetMagFilter(uint tex, uint f) => SetBits(tex, 12, 2, f);
    [Hle(Cost = HleCost.UserCall)] int sceGxmTextureSetMinFilter(uint tex, uint f) => IsStrided(tex) ? 0 : SetBits(tex, 10, 2, f);
    [Hle(Cost = HleCost.UserCall)] int sceGxmTextureSetMipFilter(uint tex, uint f) => IsStrided(tex) ? 0 : SetBits(tex, 9, 1, f != 0 ? 1u : 0);
    [Hle(Cost = HleCost.UserCall)] internal int sceGxmTextureSetUAddrMode(uint tex, uint m) => SetBits(tex, 6, 3, m);
    [Hle(Cost = HleCost.UserCall)] internal int sceGxmTextureSetVAddrMode(uint tex, uint m) => SetBits(tex, 3, 3, m);
    [Hle(Cost = HleCost.UserCall)] int sceGxmTextureSetUAddrModeSafe(uint tex, uint m) => tex != 0 && IsStrided(tex) ? 0 : SetBits(tex, 6, 3, m);
    [Hle(Cost = HleCost.UserCall)] int sceGxmTextureSetVAddrModeSafe(uint tex, uint m) => tex != 0 && IsStrided(tex) ? 0 : SetBits(tex, 3, 3, m);
    /// <summary>Linear strided textures do not support address modes: they read as CLAMP (2).</summary>
    [Hle(Cost = HleCost.UserCall)] uint sceGxmTextureGetUAddrModeSafe(uint tex) => IsStrided(tex) ? 2u : (GuestMemory.R32(tex) >> 6) & 7;
    [Hle(Cost = HleCost.UserCall)] uint sceGxmTextureGetVAddrModeSafe(uint tex) => IsStrided(tex) ? 2u : (GuestMemory.R32(tex) >> 3) & 7;
    [Hle(Cost = HleCost.UserCall)] int sceGxmTextureSetLodBias(uint tex, uint bias) => IsStrided(tex) ? 0 : SetBits(tex, 21, 6, bias);
    [Hle(Cost = HleCost.UserCall)] int sceGxmTextureSetLodMin(uint tex, uint lodMin) { if (IsStrided(tex)) return 0; int r = SetBits(tex + 8, 0, 2, (lodMin >> 2) & 3); return r != 0 ? r : SetBits(tex + 12, 26, 2, lodMin & 3); }
    [Hle(Cost = HleCost.UserCall)] uint sceGxmTextureGetLodMin(uint tex) => IsStrided(tex) ? 0 : GxmTextureDesc.Read(tex).LodMin;
    [Hle(Cost = HleCost.UserCall)] int sceGxmTextureSetGammaMode(uint tex, uint mode) => SetBits(tex, 27, 2, mode >> 27);
    [Hle(Cost = HleCost.UserCall)] uint sceGxmTextureGetGammaMode(uint tex) => ((GuestMemory.R32(tex) >> 27) & 3) << 27;
    [Hle(Cost = HleCost.UserCall)] int sceGxmTextureSetPalette(uint tex, uint data) => SetBits(tex + 12, 0, 26, data >> 6);
    [Hle(Cost = HleCost.UserCall)] int sceGxmTextureSetNormalizeMode(uint tex, uint mode) => SetBits(tex + 12, 31, 1, mode >> 31);
    [Hle(Cost = HleCost.UserCall)] uint sceGxmTextureGetNormalizeMode(uint tex) => GuestMemory.R32(tex + 12) & 0x80000000;
    [Hle(Cost = HleCost.UserCall)] uint sceGxmTextureGetPalette(uint tex) => (GuestMemory.R32(tex + 12) & 0x03FFFFFF) << 6;
    [Hle(ReturnsValue = true, Cost = HleCost.UserCall)] uint sceGxmTextureGetFormat(uint tex) => GxmTextureDesc.Read(tex).Format;
    [Hle(ReturnsValue = true, Cost = HleCost.UserCall)] uint sceGxmTextureGetType(uint tex) => GuestMemory.R32(tex + 4) & 0xE0000000;
    [Hle(Cost = HleCost.UserCall)] uint sceGxmTextureGetWidth(uint tex) => GxmTextureDesc.Read(tex).Width;
    [Hle(Cost = HleCost.UserCall)] uint sceGxmTextureGetHeight(uint tex) => GxmTextureDesc.Read(tex).Height;
    /// <summary>
    /// libgxm 3.74: 0 for a linear strided texture (those bits hold the stride), else (raw field + 1) &amp; 0xF, so the
    /// "no mip chain" field 0xF of a texture made with mip count 0 reads back as 0. Not <see cref="GxmTextureDesc.MipCount"/>,
    /// which is the level count the renderer uploads (at least 1).
    /// </summary>
    [Hle(Cost = HleCost.UserCall)]
    uint sceGxmTextureGetMipmapCount(uint tex)
    {
        if ((GuestMemory.R32(tex + 4) & 0xE0000000) == GxmTextureDesc.TypeLinearStrided)
        {
            return 0;
        }

        return (((GuestMemory.R32(tex) >> 17) & 0xF) + 1) & 0xF;
    }
    [Hle(Cost = HleCost.UserCall)] uint sceGxmTextureGetStride(uint tex) => IsStrided(tex) ? GxmTextureDesc.Read(tex).StrideBytes : 0;
    [Hle(Cost = HleCost.UserCall)] uint sceGxmTextureGetMagFilter(uint tex) => (GuestMemory.R32(tex) >> 12) & 3;
    [Hle(Cost = HleCost.UserCall)] uint sceGxmTextureGetMinFilter(uint tex) => IsStrided(tex) ? 0 : (GuestMemory.R32(tex) >> 10) & 3;
    [Hle(Cost = HleCost.UserCall)] uint sceGxmTextureGetMipFilter(uint tex) => IsStrided(tex) ? 0 : (GuestMemory.R32(tex) >> 9) & 1;
    [Hle(Cost = HleCost.UserCall)] uint sceGxmTextureGetUAddrMode(uint tex) => (GuestMemory.R32(tex) >> 6) & 7;
    [Hle(Cost = HleCost.UserCall)] uint sceGxmTextureGetVAddrMode(uint tex) => (GuestMemory.R32(tex) >> 3) & 7;
    [Hle(Cost = HleCost.UserCall)] uint sceGxmTextureGetLodBias(uint tex) => IsStrided(tex) ? 0 : (GuestMemory.R32(tex) >> 21) & 0x3F;
    [Hle] int sceGxmTextureValidate(uint tex) => tex == 0 ? ERR_INVALID_POINTER : 0;

    [Hle(Cost = HleCost.UserCall)]
    int sceGxmTextureSetFormat(uint tex, uint format)
    {
        if (tex == 0) return ERR_INVALID_POINTER;
        SetBits(tex, 31, 1, format >> 31);
        SetBits(tex + 4, 24, 5, format >> 24);
        SetBits(tex + 12, 28, 3, format >> 12);
        return 0;
    }

    [Hle(Cost = HleCost.UserCall)]
    [Hle(Nid = 0x5A690B60, Library = "SceGxm", Cost = HleCost.UserCall)] // _sceGxmTextureSetWidth (old SDK)
    int sceGxmTextureSetWidth(uint tex, uint width)
    {
        if (tex == 0) return ERR_INVALID_POINTER;
        uint type = GuestMemory.R32(tex + 4) & 0xE0000000;
        return type is TexSwizzled or TexCube ? SetBits(tex + 4, 16, 4, (uint)BitOperations.Log2(Math.Max(width, 1))) : SetBits(tex + 4, 12, 12, width - 1);
    }

    [Hle(Cost = HleCost.UserCall)]
    [Hle(Nid = 0x1B20D5DF, Library = "SceGxm", Cost = HleCost.UserCall)] // _sceGxmTextureSetHeight (old SDK)
    int sceGxmTextureSetHeight(uint tex, uint height)
    {
        if (tex == 0) return ERR_INVALID_POINTER;
        uint type = GuestMemory.R32(tex + 4) & 0xE0000000;
        return type is TexSwizzled or TexCube ? SetBits(tex + 4, 0, 4, (uint)BitOperations.Log2(Math.Max(height, 1))) : SetBits(tex + 4, 0, 12, height - 1);
    }

    [Hle(Cost = HleCost.UserCall)] int sceGxmTextureSetMipmapCount(uint tex, uint count) => IsStrided(tex) ? 0 : SetBits(tex, 17, 4, Math.Min(15u, count - 1));

    // =========================================================== transfers (CPU, in GPU order)

    static int TransferBpp(uint format) => format switch
    {
        0x00000000 => 1,
        0x00010000 or 0x00020000 or 0x00030000 or 0x00040000 or 0x000F0000 => 2,
        0x00050000 => 3,
        0x00070000 or 0x00080000 or 0x00090000 or 0x000A0000 => 2,
        0x00120000 => 8,
        0x00130000 => 16,
        _ => 4,
    };

    static uint TransferOffset(uint x, uint y, uint strideBytes, int bpp, uint type, uint w, uint h) => type switch
    {
        0x00400000 => TextureLayout.Tiled(x, y, strideBytes / (uint)bpp) * (uint)bpp,
        0x00800000 => TextureLayout.Morton(x, y, w, h) * (uint)bpp,
        _ => y * strideBytes + x * (uint)bpp,
    };

    /// <summary>The rectangle a transfer writes in linear memory; a tiled or swizzled destination has no rows (default:
    /// the whole range counts as written).</summary>
    static TransferRows LinearRows(uint type, uint x, uint y, uint width, uint height, int stride, int bpp)
    {
        if (type is 0x00400000 or 0x00800000)
        {
            return default;
        }

        uint strideBytes = (uint)Math.Abs(stride);
        return new TransferRows(y * strideBytes + x * (uint)bpp, width * (uint)bpp, strideBytes, height);
    }

    [Hle]
    int sceGxmTransferCopy(uint width, uint height, uint keyValue, uint keyMask, uint keyMode, uint srcFormat, uint srcType, uint srcAddr,
        uint srcX, uint srcY, int srcStride, uint dstFormat, uint dstType, uint dstAddr, uint dstX, uint dstY, int dstStride,
        uint syncObject, uint syncFlags, uint notification)
    {
        if (srcAddr == 0 || dstAddr == 0) return ERR_INVALID_POINTER;
        MarkTransferred(syncObject);
        int bpp = TransferBpp(srcFormat);
        var notif = ReadNotification(notification);
        SurfaceTransfers.NoteTransfer(SurfaceTransfers.Operation.Copy, srcAddr, srcType, dstAddr, dstType, (uint)Math.Abs(dstStride) * (dstY + height),
            width, height, dstFormat, Display.FramesPresented);
        Gpu.Submit(new CallbackCommand
        {
            WriteAddress = dstAddr, WriteSize = (uint)Math.Abs(dstStride) * (dstY + height),
            WriteRows = LinearRows(dstType, dstX, dstY, width, height, dstStride, bpp),
            ReadAddress = srcAddr, ReadSize = (uint)Math.Abs(srcStride) * (srcY + height),
            Transfer = keyMode == 0 && srcFormat == dstFormat && srcStride > 0 && dstStride > 0
                ? new GpuTransfer(false, srcFormat, (uint)bpp, width, height, srcAddr, srcType, srcX, srcY, (uint)srcStride, dstAddr, dstType, dstX, dstY, (uint)dstStride)
                : null,
            Action = () =>
            {
                for (uint y = 0; y < height; y++)
                    for (uint x = 0; x < width; x++)
                    {
                        uint so = TransferOffset(srcX + x, srcY + y, (uint)Math.Abs(srcStride), bpp, srcType, width, height);
                        uint d = TransferOffset(dstX + x, dstY + y, (uint)Math.Abs(dstStride), bpp, dstType, width, height);
                        if (keyMode != 0 && bpp == 4)
                        {
                            uint v = GuestMemory.R32(srcAddr + so);
                            bool match = (v & keyMask) == keyValue;
                            if ((keyMode == 1 && !match) || (keyMode == 2 && match)) continue;
                        }
                        GuestMemory.Copy(dstAddr + d, srcAddr + so, (uint)bpp);
                    }
            },
        });
        // the notification follows the transfer in GPU order, once earlier results are in memory
        if (notif is { } n && n.Item1 != 0) Gpu.Notify(n.Item1, n.Item2);
        return 0;
    }

    [Hle]
    int sceGxmTransferFill(uint color, uint dstFormat, uint dstAddr, uint dstX, uint dstY, uint width, uint height, int dstStride,
        uint syncObject, uint syncFlags, uint notification)
    {
        if (dstAddr == 0) return ERR_INVALID_POINTER;
        MarkTransferred(syncObject);
        int bpp = TransferBpp(dstFormat);
        var notif = ReadNotification(notification);
        SurfaceTransfers.NoteTransfer(SurfaceTransfers.Operation.Fill, 0, 0, dstAddr, 0, (uint)Math.Abs(dstStride) * (dstY + height),
            width, height, dstFormat, Display.FramesPresented);
        Gpu.Submit(new CallbackCommand
        {
            WriteAddress = dstAddr, WriteSize = (uint)Math.Abs(dstStride) * (dstY + height),
            WriteRows = LinearRows(0, dstX, dstY, width, height, dstStride, bpp),
            Action = () =>
            {
                for (uint y = 0; y < height; y++)
                {
                    uint row = dstAddr + (dstY + y) * (uint)Math.Abs(dstStride) + dstX * (uint)bpp;
                    for (uint x = 0; x < width; x++)
                    {
                        uint a = row + x * (uint)bpp;
                        switch (bpp)
                        {
                            case 1: GuestMemory.Write(a, (byte)color); break;
                            case 2: GuestMemory.Write(a, (ushort)color); break;
                            case 3: GuestMemory.Write(a, (ushort)color); GuestMemory.Write(a + 2, (byte)(color >> 16)); break;
                            default: GuestMemory.W32(a, color); break;
                        }
                    }
                }
            },
        });
        // the notification follows the transfer in GPU order, once earlier results are in memory
        if (notif is { } n && n.Item1 != 0) Gpu.Notify(n.Item1, n.Item2);
        return 0;
    }

    [Hle]
    int sceGxmTransferDownscale(uint srcFormat, uint srcAddr, uint srcX, uint srcY, uint srcWidth, uint srcHeight, int srcStride,
        uint dstFormat, uint dstAddr, uint dstX, uint dstY, int dstStride, uint syncObject, uint syncFlags, uint notification)
    {
        if (srcAddr == 0 || dstAddr == 0) return ERR_INVALID_POINTER;
        MarkTransferred(syncObject);
        int bpp = TransferBpp(srcFormat);
        var notif = ReadNotification(notification);
        SurfaceTransfers.NoteTransfer(SurfaceTransfers.Operation.Downscale, srcAddr, 0, dstAddr, 0, (uint)Math.Abs(dstStride) * (dstY + srcHeight / 2),
            srcWidth, srcHeight, dstFormat, Display.FramesPresented);
        Log.DebugOnce($"downscale-{srcAddr:X8}-{dstAddr:X8}", $"[gxm] TransferDownscale 0x{srcAddr:X8} ({srcX},{srcY} {srcWidth}x{srcHeight} stride {srcStride}) -> 0x{dstAddr:X8} ({dstX},{dstY} stride {dstStride}) fmt 0x{srcFormat:X8}");
        Gpu.Submit(new CallbackCommand
        {
            WriteAddress = dstAddr, WriteSize = (uint)Math.Abs(dstStride) * (dstY + srcHeight / 2),
            WriteRows = LinearRows(0, dstX, dstY, srcWidth / 2, srcHeight / 2, dstStride, bpp),
            ReadAddress = srcAddr, ReadSize = (uint)Math.Abs(srcStride) * (srcY + srcHeight),
            Transfer = srcFormat == dstFormat && srcStride > 0 && dstStride > 0
                ? new GpuTransfer(true, srcFormat, (uint)bpp, srcWidth, srcHeight, srcAddr, 0, srcX, srcY, (uint)srcStride, dstAddr, 0, dstX, dstY, (uint)dstStride)
                : null,
            Action = () =>
            {
                uint ss = (uint)Math.Abs(srcStride), ds = (uint)Math.Abs(dstStride);
                for (uint y = 0; y < srcHeight / 2; y++)
                    for (uint x = 0; x < srcWidth / 2; x++)
                    {
                        uint s0 = srcAddr + (srcY + 2 * y) * ss + (srcX + 2 * x) * (uint)bpp;
                        uint d = dstAddr + (dstY + y) * ds + (dstX + x) * (uint)bpp;
                        if (bpp == 4)
                        {
                            uint a = GuestMemory.R32(s0), b = GuestMemory.R32(s0 + 4), c = GuestMemory.R32(s0 + ss), e = GuestMemory.R32(s0 + ss + 4);
                            uint r = 0;
                            for (int k = 0; k < 32; k += 8)
                                r |= ((((a >> k) & 0xFF) + ((b >> k) & 0xFF) + ((c >> k) & 0xFF) + ((e >> k) & 0xFF) + 2) / 4) << k;
                            GuestMemory.W32(d, r);
                        }
                        else GuestMemory.Copy(d, s0, (uint)bpp);
                    }
            },
        });
        // the notification follows the transfer in GPU order, once earlier results are in memory
        if (notif is { } n && n.Item1 != 0) Gpu.Notify(n.Item1, n.Item2);
        return 0;
    }
}
