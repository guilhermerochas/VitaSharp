using VitaSharp.Core.Memory;

namespace VitaSharp.Core.Hle.Modules;

/// <summary>
/// SceSystemGesture: turns raw SceTouchData (supplied by the game every frame) into primitive touch events and
/// recognised gestures (tap, drag, tap-and-hold, pinch). Coordinates are touch-panel units (front 1920x1088).
/// </summary>
public sealed partial class SystemGesture : HleModule
{
    // libsystemgesture (FW 3.74) error codes: a NULL pointer or a bad argument, an unknown recognizer type (Create),
    // the primitive recognizer not initialised or a recognizer buffer Create never filled, an event index past the
    // count, and a primitiveID or eventID with no event.
    const int ERR_INVALID_ARG = unchecked((int)0x80890001), ERR_INVALID_TYPE = unchecked((int)0x80890002);
    const int ERR_NOT_INITIALIZED = unchecked((int)0x80890003), ERR_OUT_OF_RANGE = unchecked((int)0x80890004);
    const int ERR_NOT_FOUND = unchecked((int)0x80890005);
    // SceSystemGestureType: one bit per recognizer kind; 0x10 = rotation (two-finger twist). PhyreEngine games
    // create one of each and abort their whole init if any create fails.
    const uint TYPE_TAP = 1, TYPE_DRAG = 2, TYPE_TAP_AND_HOLD = 4, TYPE_PINCH = 8, TYPE_ROTATION = 0x10;
    const uint STATE_INACTIVE = 0, STATE_BEGIN = 1, STATE_ACTIVE = 2, STATE_END = 3;

    /// <summary>A contact the primitive recognizer stopped following (FW 3.74): its primitive leaves once with this
    /// state, and a gesture it was making ends with it too.</summary>
    const uint STATE_LOCKED = 4;

    /// <summary>SceTouchData.status of a panel whose samples the system holds back (libsystemgesture locks every contact
    /// of such a sample).</summary>
    const uint TouchStatusHeld = 0x10000;

    /// <summary>SceTouchReport.info of a contact the panel marks (libsystemgesture locks it).</summary>
    const ushort TouchReportInfoLocked = 1;

    /// <summary>
    /// The contact lock of libsystemgesture (FW 3.74, sceSystemGestureUpdatePrimitiveTouchRecognizer): one bit per
    /// report id (0..127) and panel, word (port &lt;&lt; 1) | (id &gt;= 64). A contact is locked when its report has
    /// info 1 or its sample has status 0x10000 or comes more than 200 ms after the panel's previous one
    /// (<see cref="_previousSampleTime"/>): its live primitive leaves once in state 4, and the id begins no primitive
    /// until it is released (absent from one update).
    /// </summary>
    [VitaSharp.Core.SaveState.SnapshotMissing] // states of builds before it: no contact was ever locked
    readonly ulong[] _lockedContacts = new ulong[4];

    /// <summary>The report ids seen by the last update (same layout as <see cref="_lockedContacts"/>): a locked id
    /// missing from the next one is released.</summary>
    [VitaSharp.Core.SaveState.SnapshotMissing] // states of builds before it: no contact was ever locked
    readonly ulong[] _seenContacts = new ulong[4];

    /// <summary>
    /// The time the host alone has spent so far (guest microseconds) that the guest's clock counted but the console
    /// never spends: the guest waiting while the host translates or compiles a shader, loads the shader pack or builds
    /// a pipeline (<see cref="Util.FrameLedger"/>), and the emulation's pause. Tests give their own.
    /// </summary>
    [VitaSharp.Core.SaveState.SnapshotIgnore] // a host clock: it starts again with every session
    internal Func<ulong> HostStallMicroseconds = DefaultHostStallMicroseconds;

    /// <summary>
    /// The frames the game has presented so far (<see cref="Display.FramesPresented"/>). A game too slow on the host
    /// (a weak CPU) still calls the update once per frame, one frame between updates, where on the console it runs at
    /// its speed; only a game that stopped calling the update while its frames go on (two or more between) is late as
    /// the console sees it. Tests give their own.
    /// </summary>
    [VitaSharp.Core.SaveState.SnapshotIgnore] // a count of the session's presents, not the guest's state
    internal Func<long> PresentedFrames = static () => Display.FramesPresented;

    /// <summary>The ledger's host-only causes (pipeline creation, shader translation, compilation, pack load and wait)
    /// plus the pause, in guest microseconds (the guest's speed applied).</summary>
    static ulong DefaultHostStallMicroseconds()
    {
        long ticks = Util.FrameLedger.Total(Util.FrameLedger.Cat.PipelineCreate)
            + Util.FrameLedger.Total(Util.FrameLedger.Cat.ShaderTranslate)
            + Util.FrameLedger.Total(Util.FrameLedger.Cat.ShaderCompile)
            + Util.FrameLedger.Total(Util.FrameLedger.Cat.ShaderPackLoad)
            + Util.FrameLedger.Total(Util.FrameLedger.Cat.ShaderWait)
            + EmulationPause.PausedHostTicks;
        double microseconds = ticks * (1_000_000.0 / System.Diagnostics.Stopwatch.Frequency) * Util.GuestClock.Speed;
        return microseconds <= 0 ? 0 : (ulong)microseconds;
    }

    /// <summary>
    /// The timeStamp of the last SceTouchData each panel was given (front, rear): libsystemgesture keeps each panel's
    /// whole sample, and a sample more than <see cref="PanelDelayLimitUs"/> after the kept one locks every contact of it.
    /// 0 = none kept (Initialize and Finalize clear the module's state; Reset keeps it; a panel passed as NULL keeps
    /// its old sample).
    /// </summary>
    [VitaSharp.Core.SaveState.SnapshotMissing] // states of builds before it: none kept, the next update never locks
    readonly ulong[] _previousSampleTime = new ulong[2];

    /// <summary><see cref="HostStallMicroseconds"/> when each panel's sample was kept.</summary>
    [VitaSharp.Core.SaveState.SnapshotIgnore] // a host clock: it starts again with every session
    readonly ulong[] _hostStallAtPreviousSample = new ulong[2];

    /// <summary><see cref="PresentedFrames"/> when each panel's sample was kept.</summary>
    [VitaSharp.Core.SaveState.SnapshotIgnore] // a count of the session's presents
    readonly long[] _framesAtPreviousSample = new long[2];

    /// <summary>Frames presented between two samples of a panel from which the delay counts: one is a game that updates
    /// every frame, however slow the host runs it.</summary>
    const long PanelDelayMinFrames = 2;

    /// <summary>FW 3.74: a panel whose sample comes more than this after the kept one (us of SceTouchData.timeStamp)
    /// locks its contacts.</summary>
    const ulong PanelDelayLimitUs = 200_000;

    /// <summary>Lines "gesture: panel N locked after M ms (guest)" per module at most (a game under 5 fps would lock
    /// every frame).</summary>
    const int MaxDelayLockLines = 64;

    [VitaSharp.Core.SaveState.SnapshotIgnore] // diagnostics only
    int _delayLockLines;

    static int ContactWord(int port, byte reportId) => (port << 1) | (reportId >= 64 ? 1 : 0);

    static ulong ContactBit(byte reportId) => 1UL << (reportId & 63);

    const int TapMaxMove = 40;                               // panel units
    const ulong TapMaxTime = 500_000, HoldTime = 500_000;  // µs
    const ulong MultiTapWindow = 350_000;

    sealed partial class Primitive
    {
        public ushort Id;
        public int Port;
        public byte ReportId;
        public uint State;
        public short PressX, PressY, PressForce, CurX, CurY, CurForce, DX, DY, DForce;
        public ulong PressTime, LastTime, DeltaTime;
        public bool Seen;
    }

    readonly object _lock = new();
    bool _initialized;
    readonly List<Primitive> _primitives = new();     // live + just ended

    /// <summary>
    /// The primitiveID of the contact <paramref name="reportId"/> on panel <paramref name="port"/>: libsystemgesture
    /// (FW 3.74, sceSystemGestureUpdatePrimitiveTouchRecognizer) stores the u16 (port &lt;&lt; 8) | report id, and games
    /// match it with SceTouchReport.id (Table Football looks the primitive up by the report id of its own touch data).
    /// </summary>
    internal static ushort PrimitiveId(int port, byte reportId)
    {
        return (ushort)((port << 8) | reportId);
    }

    ulong _now;

    sealed partial class Recognizer
    {
        public uint Type;
        public int Port;
        public short RX, RY, RW, RH;
        public int MaxTapCount = 1;
        public uint NextEventId = 1;
        public ulong UpdatedTime;
        public readonly List<byte[]> Events = new();
        // per-primitive gesture tracking
        public readonly Dictionary<ushort, (uint State, ulong Begin, uint EventId)> Tracks = new();
        public int TapCount;
        public ulong LastTapTime;
        public short LastTapX, LastTapY;
        public uint PinchEventId;
        public float PinchStartDist;
        public bool PinchActive;
        public float RotationStartAngle;
    }

    /// <summary>Recognizers by the handle tagged into their SceSystemGestureTouchRecognizer buffer (save states from
    /// before the tag are keyed by the buffer address, see <see cref="TryGetRecognizer"/>).</summary>
    readonly Dictionary<uint, Recognizer> _recognizers = new();

    /// <summary>"VSGR": marks a SceSystemGestureTouchRecognizer buffer initialised by Create; the next word is the handle.</summary>
    const uint RecognizerTag = 0x52475356;

    /// <summary>
    /// libsystemgesture keeps a recognizer's whole state in the caller's SceSystemGestureTouchRecognizer buffer
    /// (uint64_t reserved[307]): the buffer is a plain value, so games build it in a scratch buffer and copy it into
    /// their own objects (Assassin's Creed III Liberation creates every recognizer in one stack buffer, port 0 and
    /// port 1 in turn, and memcpy's each into its gesture object). The handle therefore travels inside the buffer,
    /// never by its address.
    /// </summary>
    bool TryGetRecognizer(uint rec, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Recognizer? recognizer)
    {
        if (rec != 0 && GuestMemory.R32(rec) == RecognizerTag && _recognizers.TryGetValue(GuestMemory.R32(rec + 4), out recognizer))
        {
            return true;
        }

        return _recognizers.TryGetValue(rec, out recognizer);
    }

    /// <summary>A handle no live recognizer uses (deterministic, so save states replay the same handles).</summary>
    uint NewRecognizerHandle()
    {
        uint handle = 1;
        foreach (uint key in _recognizers.Keys)
        {
            if (key >= handle && key < 0x10000000)
            {
                handle = key + 1;
            }
        }

        return handle;
    }

    // ------------------------------------------------------------------ primitive recognizer

    [Hle]
    int sceSystemGestureInitializePrimitiveTouchRecognizer(uint param)
    {
        lock (_lock)
        {
            _initialized = true;
            _primitives.Clear();
            Array.Clear(_previousSampleTime);
            ClearFrontLocks();
        }

        return 0;
    }

    /// <summary>The firmware's reset of the primitive recognizer (also run by its initialisation) clears the lock words of
    /// the front panel only; the rear's and the ids seen last stay.</summary>
    void ClearFrontLocks()
    {
        _lockedContacts[0] = 0;
        _lockedContacts[1] = 0;
    }

    [Hle]
    int sceSystemGestureFinalizePrimitiveTouchRecognizer()
    {
        lock (_lock)
        {
            _initialized = false;
            _primitives.Clear();
            Array.Clear(_previousSampleTime);
        }

        return 0;
    }
    [Hle]
    int sceSystemGestureResetPrimitiveTouchRecognizer()
    {
        lock (_lock)
        {
            if (!_initialized)
            {
                return ERR_NOT_INITIALIZED;
            }

            _primitives.Clear();
            ClearFrontLocks();
        }

        return 0;
    }

    [Hle]
    int sceSystemGestureUpdatePrimitiveTouchRecognizer(uint front, uint back)
    {
        lock (_lock)
        {
            if (!_initialized) return ERR_NOT_INITIALIZED;
            if (front == 0 && back == 0)
            {
                return ERR_INVALID_ARG;
            }

            // the ended and the locked primitives of the previous update leave
            _primitives.RemoveAll(p => p.State is STATE_END or STATE_LOCKED);
            foreach (var p in _primitives) p.Seen = false;
            ulong stamp = Emu.Kernel.ProcessTimeUs;
            if (front != 0) stamp = Math.Max(stamp, GuestMemory.Read<ulong>(front));
            _now = stamp;
            Span<ulong> seenBefore = stackalloc ulong[4];
            _seenContacts.CopyTo(seenBefore);
            Array.Clear(_seenContacts);
            ulong hostStall = HostStallMicroseconds();
            long frames = PresentedFrames();
            Consume(front, 0, KeepSample(front, 0, hostStall, frames));
            Consume(back, 1, KeepSample(back, 1, hostStall, frames));
            foreach (var p in _primitives)
            {
                if (p.Seen) continue;
                p.State = STATE_END;
                p.DX = 0; p.DY = 0; p.DForce = 0;
            }

            // a locked contact is released once its id is missing from an update
            for (int word = 0; word < _lockedContacts.Length; word++)
            {
                _lockedContacts[word] &= ~(seenBefore[word] & ~_seenContacts[word]);
            }

            ReportUpdate();
        }
        return 0;
    }

    /// <summary>Lines <see cref="ReportUpdate"/> writes per module at most (a long drag must not flood the log).</summary>
    internal const int MaxUpdateLines = 400;

    [VitaSharp.Core.SaveState.SnapshotIgnore] // diagnostics only
    ulong _lastUpdateSignature;

    [VitaSharp.Core.SaveState.SnapshotIgnore] // diagnostics only
    int _updateLines;

    /// <summary>
    /// The "Gravar tudo" record of what an update produced: the counters of <see cref="Input.TouchDiagnostics"/> and,
    /// when the primitives changed (a press, a move, a release), one <c>[touch] gesture</c> line with each primitive's
    /// state, primitiveID, the panel and report id it came from, and its position, under <see cref="MaxUpdateLines"/>.
    /// Nothing is built while the primitives stay the same or past the cap.
    /// </summary>
    void ReportUpdate()
    {
        ulong signature = Input.TouchDiagnostics.HashSeed;
        int begins = 0;
        int ends = 0;
        foreach (Primitive primitive in _primitives)
        {
            signature = Input.TouchDiagnostics.Mix(signature, primitive.State | (ulong)primitive.Id << 8 | (ulong)(ushort)primitive.CurX << 32 | (ulong)(ushort)primitive.CurY << 48);
            if (primitive.State == STATE_BEGIN)
            {
                begins++;
            }
            else if (primitive.State == STATE_END)
            {
                ends++;
            }
        }

        for (int word = 0; word < _lockedContacts.Length; word++)
        {
            if (_lockedContacts[word] != 0)
            {
                signature = Input.TouchDiagnostics.Mix(signature, _lockedContacts[word] ^ (ulong)word);
            }
        }

        // the text is built only for a logged line: past the cap a long drag allocates nothing per frame, and the
        // session counters keep the last logged change
        bool logged = signature != _lastUpdateSignature && _updateLines < MaxUpdateLines;
        _lastUpdateSignature = signature;
        string? description = logged ? DescribePrimitives() : null;
        Input.TouchDiagnostics.GestureUpdated(_primitives.Count, begins, ends, description);
        if (description == null)
        {
            return;
        }

        _updateLines++;
        Util.Log.Info($"[touch] gesture update t={_now}: {_primitives.Count} primitive(s){description}");
    }

    /// <summary>" [BEGIN id 70 &lt;- front report 70 (929,733)]..." for every primitive of the last update.</summary>
    string DescribePrimitives()
    {
        var text = new System.Text.StringBuilder();
        foreach (Primitive primitive in _primitives)
        {
            string state = primitive.State switch
            {
                STATE_BEGIN => "BEGIN",
                STATE_ACTIVE => "ACTIVE",
                STATE_END => "END",
                STATE_LOCKED => "LOCKED",
                _ => primitive.State.ToString(System.Globalization.CultureInfo.InvariantCulture),
            };
            text.Append(System.Globalization.CultureInfo.InvariantCulture,
                $" [{state} id {primitive.Id} <- {(primitive.Port == 0 ? "front" : "back")} report {primitive.ReportId} ({primitive.CurX},{primitive.CurY})]");
        }

        // the contacts held back until released (no primitive while locked): the capture shows why a touch is ignored
        for (int word = 0; word < _lockedContacts.Length; word++)
        {
            ulong bits = _lockedContacts[word];
            while (bits != 0)
            {
                int bit = System.Numerics.BitOperations.TrailingZeroCount(bits);
                bits &= bits - 1;
                text.Append(System.Globalization.CultureInfo.InvariantCulture,
                    $" [locked {((word >> 1) == 0 ? "front" : "back")} report {((word & 1) << 6) | bit}]");
            }
        }

        return text.ToString();
    }

    /// <summary>
    /// Keeps the panel's sample as the previous one and answers whether it came too late (FW 3.74): more than
    /// <see cref="PanelDelayLimitUs"/> after the kept one, 0 meaning none kept. The gap is the guest's clock (the
    /// timestamps) less what the host alone spent meanwhile (<see cref="HostStallMicroseconds"/>), which the console
    /// never spends: a shader compile the game waited for locks nothing. The game must also have presented at least
    /// <see cref="PanelDelayMinFrames"/> frames since (<see cref="PresentedFrames"/>): a game the host runs below 5 fps
    /// but that updates every frame never locks. A timestamp that does not move forward locks nothing (the firmware's
    /// handling of it was not determined; the emulator's driver never goes back).
    /// </summary>
    bool KeepSample(uint data, int port, ulong hostStall, long frames)
    {
        if (data == 0)
        {
            return false;
        }

        ulong sampleTime = GuestMemory.Read<ulong>(data);
        ulong previous = _previousSampleTime[port];
        ulong stallBefore = _hostStallAtPreviousSample[port];
        ulong hostSpent = hostStall > stallBefore ? hostStall - stallBefore : 0;
        long framesBetween = frames - _framesAtPreviousSample[port];
        _previousSampleTime[port] = sampleTime;
        _hostStallAtPreviousSample[port] = hostStall;
        _framesAtPreviousSample[port] = frames;
        if (previous == 0 || sampleTime <= previous || framesBetween < PanelDelayMinFrames)
        {
            return false;
        }

        ulong guestGap = sampleTime - previous;
        ulong gamesGap = guestGap > hostSpent ? guestGap - hostSpent : 0;
        if (gamesGap <= PanelDelayLimitUs)
        {
            return false;
        }

        if (GuestMemory.R32(data + 12) != 0 && _delayLockLines < MaxDelayLockLines)
        {
            _delayLockLines++;
            Util.Log.Info($"gesture: panel {port} locked after {gamesGap / 1000} ms (guest) since its previous sample, {framesBetween} frames presented, {hostSpent / 1000} ms of host stall left out");
        }

        return true;
    }

    void Consume(uint data, int port, bool sampleLate)
    {
        if (data == 0)
        {
            return;
        }

        uint count = Math.Min(GuestMemory.R32(data + 12), 8u);
        bool sampleHeld = sampleLate || GuestMemory.R32(data + 8) == TouchStatusHeld;
        for (uint i = 0; i < count; i++)
        {
            uint r = data + 16 + i * 16;
            byte id = GuestMemory.Read<byte>(r);
            short force = GuestMemory.Read<byte>(r + 1);
            short x = (short)GuestMemory.Read<ushort>(r + 2), y = (short)GuestMemory.Read<ushort>(r + 4);
            int word = ContactWord(port, id);
            ulong bit = ContactBit(id);
            _seenContacts[word] |= bit;
            bool locks = sampleHeld || GuestMemory.Read<ushort>(r + 14) == TouchReportInfoLocked;
            if (locks)
            {
                _lockedContacts[word] |= bit;
            }

            var p = _primitives.FirstOrDefault(q => q.Port == port && q.ReportId == id && q.State != STATE_END);
            if (p == null && (_lockedContacts[word] & bit) != 0)
            {
                // a locked id begins no primitive until it is released
                continue;
            }

            if (p == null)
            {
                p = new Primitive
                {
                    Id = PrimitiveId(port, id), Port = port, ReportId = id, State = STATE_BEGIN,
                    PressX = x, PressY = y, PressForce = force, CurX = x, CurY = y, CurForce = force, PressTime = _now, LastTime = _now,
                };
                _primitives.Add(p);
            }
            else
            {
                // a live primitive whose contact locks leaves once in state 4
                p.State = locks ? STATE_LOCKED : STATE_ACTIVE;
                p.DX = (short)(x - p.CurX); p.DY = (short)(y - p.CurY); p.DForce = (short)(force - p.CurForce);
                p.DeltaTime = _now - p.LastTime;
                p.CurX = x; p.CurY = y; p.CurForce = force; p.LastTime = _now;
            }
            p.Seen = true;
        }
    }

    void WritePrimitive(uint dst, Primitive p)
    {
        GuestMemory.Fill(dst, 0, 96);
        GuestMemory.W32(dst, p.State);
        GuestMemory.Write(dst + 4, p.Id);
        GuestMemory.Write(dst + 6, p.PressX); GuestMemory.Write(dst + 8, p.PressY);
        GuestMemory.Write(dst + 10, p.PressForce);
        GuestMemory.Write(dst + 12, p.CurX); GuestMemory.Write(dst + 14, p.CurY);
        GuestMemory.Write(dst + 16, p.CurForce);
        GuestMemory.Write(dst + 18, p.DX); GuestMemory.Write(dst + 20, p.DY);
        GuestMemory.Write(dst + 22, p.DForce);
        GuestMemory.Write(dst + 24, p.DeltaTime);
        GuestMemory.Write(dst + 32, _now - p.PressTime);
    }

    [Hle]
    int sceSystemGestureGetPrimitiveTouchEvents(uint buffer, uint capacity, Ptr<uint> num)
    {
        lock (_lock)
        {
            if (!_initialized)
            {
                return ERR_NOT_INITIALIZED;
            }

            // FW 3.74 (NID 0xC750D3DA): after the initialised check, a NULL buffer, a capacity of 0 or a NULL count
            // pointer is a bad argument, and the count is not written.
            if (buffer == 0 || capacity == 0 || num.IsNull)
            {
                return ERR_INVALID_ARG;
            }

            uint n = 0;
            foreach (var p in _primitives)
            {
                if (n >= capacity)
                {
                    break;
                }

                WritePrimitive(buffer + n * 96, p);
                n++;
            }
            num.TrySet(n);
        }
        return 0;
    }

    [Hle]
    int sceSystemGestureGetPrimitiveTouchEventsCount()
    {
        lock (_lock)
        {
            return _initialized ? _primitives.Count : ERR_NOT_INITIALIZED;
        }
    }

    [Hle]
    int sceSystemGestureGetPrimitiveTouchEventByIndex(uint index, uint dst)
    {
        lock (_lock)
        {
            if (!_initialized)
            {
                return ERR_NOT_INITIALIZED;
            }

            if (dst == 0)
            {
                return ERR_INVALID_ARG;
            }

            if (index >= _primitives.Count)
            {
                return ERR_OUT_OF_RANGE;
            }

            WritePrimitive(dst, _primitives[(int)index]);
        }
        return 0;
    }

    [Hle]
    int sceSystemGestureGetPrimitiveTouchEventByPrimitiveID(uint id, uint dst)
    {
        lock (_lock)
        {
            if (!_initialized)
            {
                return ERR_NOT_INITIALIZED;
            }

            if (dst == 0)
            {
                return ERR_INVALID_ARG;
            }

            // the firmware compares the whole u16 (port << 8 | report id)
            var p = _primitives.FirstOrDefault(q => q.Id == (ushort)id);
            if (p == null)
            {
                return ERR_NOT_FOUND;
            }

            WritePrimitive(dst, p);
        }
        return 0;
    }

    // ------------------------------------------------------------------ touch recognizers

    static (short X, short Y, short W, short H) ReadRect(uint rect) =>
        rect == 0 ? ((short)0, (short)0, (short)1920, (short)1088)
                  : (GuestMemory.Read<short>(rect), GuestMemory.Read<short>(rect + 2), GuestMemory.Read<short>(rect + 4), GuestMemory.Read<short>(rect + 6));

    [Hle]
    int sceSystemGestureCreateTouchRecognizer(uint rec, uint type, uint port, uint rect, uint param)
    {
        if (rec == 0)
        {
            return ERR_INVALID_ARG;
        }

        if (type is not (TYPE_TAP or TYPE_DRAG or TYPE_TAP_AND_HOLD or TYPE_PINCH or TYPE_ROTATION))
        {
            return ERR_INVALID_TYPE;
        }

        var (x, y, w, h) = ReadRect(rect);
        var r = new Recognizer { Type = type, Port = (int)(port & 0xFF), RX = x, RY = y, RW = w, RH = h };
        if (type == TYPE_TAP && param != 0) r.MaxTapCount = Math.Max(1, (int)GuestMemory.Read<byte>(param));
        GuestMemory.Fill(rec, 0, 307 * 8);
        lock (_lock)
        {
            uint handle = NewRecognizerHandle();
            GuestMemory.W32(rec, RecognizerTag);
            GuestMemory.W32(rec + 4, handle);
            _recognizers[handle] = r;
        }

        Util.Log.Debug($"gesture recognizer 0x{rec:X8} type {type} port {port} rect ({x},{y},{w},{h})");
        return 0;
    }

    [Hle]
    int sceSystemGestureUpdateTouchRecognizerRectangle(uint rec, uint rect)
    {
        // FW 3.74 (NID 0xA9DB29F6): a NULL recognizer or a NULL rectangle is a bad argument, checked before the
        // recognizer's created flag.
        if (rec == 0 || rect == 0)
        {
            return ERR_INVALID_ARG;
        }

        lock (_lock)
        {
            if (!TryGetRecognizer(rec, out var r))
            {
                return RecognizerError(rec);
            }

            (r.RX, r.RY, r.RW, r.RH) = ReadRect(rect);
        }
        return 0;
    }

    [Hle]
    int sceSystemGestureResetTouchRecognizer(uint rec)
    {
        lock (_lock)
        {
            if (!TryGetRecognizer(rec, out var r)) return RecognizerError(rec);
            r.Events.Clear();
            r.Tracks.Clear();
            r.TapCount = 0;
            r.PinchActive = false;
        }
        return 0;
    }

    /// <summary>A recognizer call on <paramref name="rec"/> that names no recognizer: a NULL buffer is a bad argument, a
    /// buffer Create never filled is "not initialised" (the firmware checks the buffer's created flag).</summary>
    static int RecognizerError(uint rec)
    {
        return rec == 0 ? ERR_INVALID_ARG : ERR_NOT_INITIALIZED;
    }

    bool Inside(Recognizer r, short x, short y) => x >= r.RX && y >= r.RY && x < r.RX + r.RW && y < r.RY + r.RH;

    byte[] NewEvent(Recognizer r, uint id, uint state)
    {
        var e = new byte[144];
        BitConverter.TryWriteBytes(e.AsSpan(0), id);
        BitConverter.TryWriteBytes(e.AsSpan(4), state);
        BitConverter.TryWriteBytes(e.AsSpan(8), r.Type);
        BitConverter.TryWriteBytes(e.AsSpan(16), _now);
        r.Events.Add(e);
        return e;
    }

    static void V2(byte[] e, int off, short x, short y)
    {
        BitConverter.TryWriteBytes(e.AsSpan(off), x);
        BitConverter.TryWriteBytes(e.AsSpan(off + 2), y);
    }

    [Hle]
    int sceSystemGestureUpdateTouchRecognizer(uint rec)
    {
        lock (_lock)
        {
            if (!TryGetRecognizer(rec, out var r)) return RecognizerError(rec);
            r.Events.Clear();
            r.UpdatedTime = _now;
            // reused scratch list (updated every frame per recognizer; no LINQ garbage)
            var mine = _mine;
            mine.Clear();
            foreach (var p in _primitives) if (p.Port == r.Port) mine.Add(p);
            switch (r.Type)
            {
                case TYPE_TAP: UpdateTap(r, mine); break;
                case TYPE_DRAG: UpdateDrag(r, mine); break;
                case TYPE_TAP_AND_HOLD: UpdateHold(r, mine); break;
                case TYPE_PINCH:
                case TYPE_ROTATION: UpdatePinch(r, mine); break;
            }
        }
        return 0;
    }

    readonly List<Primitive> _mine = new(), _live = new();
    readonly List<ushort> _staleTracks = new();

    /// <summary>Forgets tracks whose primitive is gone (same as removing every key with no matching primitive).</summary>
    void RemoveStaleTracks(Recognizer r, List<Primitive> prims)
    {
        _staleTracks.Clear();
        foreach (var k in r.Tracks.Keys)
        {
            bool found = false;
            foreach (var p in prims) if (p.Id == k) { found = true; break; }
            if (!found) _staleTracks.Add(k);
        }
        foreach (var k in _staleTracks) r.Tracks.Remove(k);
    }

    void UpdateTap(Recognizer r, List<Primitive> prims)
    {
        foreach (var p in prims)
        {
            if (p.State != STATE_END || !Inside(r, p.PressX, p.PressY) || !Inside(r, p.CurX, p.CurY)) continue;
            int move = Math.Abs(p.CurX - p.PressX) + Math.Abs(p.CurY - p.PressY);
            if (move > TapMaxMove || _now - p.PressTime > TapMaxTime) continue;
            bool chained = r.TapCount > 0 && r.TapCount < r.MaxTapCount && _now - r.LastTapTime <= MultiTapWindow
                           && Math.Abs(p.CurX - r.LastTapX) + Math.Abs(p.CurY - r.LastTapY) <= TapMaxMove * 2;
            r.TapCount = chained ? r.TapCount + 1 : 1;
            r.LastTapTime = _now;
            r.LastTapX = p.CurX; r.LastTapY = p.CurY;
            var e = NewEvent(r, r.NextEventId++, STATE_END);
            BitConverter.TryWriteBytes(e.AsSpan(24), p.Id);
            V2(e, 26, p.CurX, p.CurY);
            e[30] = (byte)r.TapCount;
            Util.Log.Debug($"gesture tap at ({p.CurX},{p.CurY}) recognizer rect ({r.RX},{r.RY},{r.RW},{r.RH})");
        }
    }

    void UpdateDrag(Recognizer r, List<Primitive> prims)
    {
        foreach (var p in prims)
        {
            var t = TrackOf(r, p);
            if (t.State == STATE_INACTIVE)
            {
                // a drag starts at touch-down (games derive taps from short begin/end drags); a locked contact starts none
                if (!Inside(r, p.PressX, p.PressY) || p.State == STATE_LOCKED) continue;
                t = (STATE_BEGIN, _now, r.NextEventId++);
                if (p.State == STATE_END)
                {
                    // pressed and released between two updates: report the begin and the end together
                    var b = NewEvent(r, t.EventId, STATE_BEGIN);
                    BitConverter.TryWriteBytes(b.AsSpan(24), p.Id);
                    V2(b, 30, p.PressX, p.PressY); V2(b, 34, p.PressX, p.PressY);
                    t.State = STATE_END;
                }
            }
            else
            {
                // the drag of a contact that locks ends in state 4 (libsystemgesture 3.74)
                t.State = p.State switch
                {
                    STATE_END => STATE_END,
                    STATE_LOCKED => STATE_LOCKED,
                    _ => STATE_ACTIVE,
                };
            }

            var e = NewEvent(r, t.EventId, t.State);
            Util.Log.Debug($"gesture drag ev {t.EventId} state {t.State} prim {p.Id} at ({p.CurX},{p.CurY})");
            BitConverter.TryWriteBytes(e.AsSpan(24), p.Id);
            V2(e, 26, p.DX, p.DY);
            V2(e, 30, p.CurX, p.CurY);
            V2(e, 34, p.PressX, p.PressY);
            if (t.State is STATE_END or STATE_LOCKED) r.Tracks.Remove(p.Id); else r.Tracks[p.Id] = t;
        }
        RemoveStaleTracks(r, prims);
    }

    /// <summary>
    /// The recognizer's track of primitive <paramref name="p"/>; none for a contact that just began. Primitive ids are
    /// report ids, so a report id that comes back right after its END finds the ended contact's track still kept
    /// (tap-and-hold keeps it until the primitive is gone): that track belongs to the old contact.
    /// </summary>
    static (uint State, ulong Begin, uint EventId) TrackOf(Recognizer r, Primitive p)
    {
        r.Tracks.TryGetValue(p.Id, out var track);
        if (p.State == STATE_BEGIN && track.State != STATE_INACTIVE)
        {
            r.Tracks.Remove(p.Id);
            return default;
        }

        return track;
    }

    void UpdateHold(Recognizer r, List<Primitive> prims)
    {
        foreach (var p in prims)
        {
            var t = TrackOf(r, p);
            int move = Math.Abs(p.CurX - p.PressX) + Math.Abs(p.CurY - p.PressY);
            if (t.State == STATE_INACTIVE)
            {
                if (p.State is STATE_END or STATE_LOCKED || !Inside(r, p.PressX, p.PressY) || move > TapMaxMove || _now - p.PressTime < HoldTime) continue;
                t = (STATE_BEGIN, _now, r.NextEventId++);
            }
            else if (p.State == STATE_LOCKED)
            {
                // the hold of a contact that locks ends in state 4 (libsystemgesture 3.74); kept like an ended one
                t.State = t.State == STATE_END ? STATE_END : STATE_LOCKED;
            }
            else t.State = p.State == STATE_END || move > TapMaxMove ? STATE_END : STATE_ACTIVE;
            var e = NewEvent(r, t.EventId, t.State);
            Util.Log.Debug($"gesture drag ev {t.EventId} state {t.State} prim {p.Id} at ({p.CurX},{p.CurY})");
            BitConverter.TryWriteBytes(e.AsSpan(24), p.Id);
            V2(e, 26, p.PressX, p.PressY);
            if (t.State == STATE_END) r.Tracks[p.Id] = (STATE_END, t.Begin, t.EventId); else r.Tracks[p.Id] = t;
        }
        RemoveStaleTracks(r, prims);
    }

    void UpdatePinch(Recognizer r, List<Primitive> prims)
    {
        var live = _live; // first two primitives pressed inside the recognizer (reused list)
        live.Clear();
        foreach (var p in prims) { if (live.Count == 2) break; if (Inside(r, p.PressX, p.PressY)) live.Add(p); }
        if (live.Count < 2)
        {
            if (r.PinchActive)
            {
                NewEvent(r, r.PinchEventId, STATE_END);
                r.PinchActive = false;
            }
            return;
        }
        bool locked = live[0].State == STATE_LOCKED || live[1].State == STATE_LOCKED;
        if (locked && !r.PinchActive)
        {
            // a locked contact starts no gesture
            return;
        }

        float dist = MathF.Sqrt(MathF.Pow(live[0].CurX - live[1].CurX, 2) + MathF.Pow(live[0].CurY - live[1].CurY, 2));
        float angle = MathF.Atan2(live[1].CurY - live[0].CurY, live[1].CurX - live[0].CurX);
        uint state;
        if (locked)
        {
            // the pinch or rotation of a contact that locks ends in state 4 (libsystemgesture 3.74)
            state = STATE_LOCKED;
        }
        else if (!r.PinchActive)
        {
            r.PinchActive = true;
            r.PinchEventId = r.NextEventId++;
            r.PinchStartDist = Math.Max(dist, 1);
            r.RotationStartAngle = angle;
            state = STATE_BEGIN;
        }
        else state = live[0].State == STATE_END || live[1].State == STATE_END ? STATE_END : STATE_ACTIVE;
        var e = NewEvent(r, r.PinchEventId, state);
        // pinch: distance ratio since the begin; rotation: angle (radians, -pi..pi) since the begin
        float value = r.Type == TYPE_ROTATION ? RotationSince(r.RotationStartAngle, angle) : dist / r.PinchStartDist;
        BitConverter.TryWriteBytes(e.AsSpan(24), value);
        for (int i = 0; i < 2; i++)
        {
            int o = 28 + i * 10;
            BitConverter.TryWriteBytes(e.AsSpan(o), live[i].Id);
            V2(e, o + 2, live[i].CurX, live[i].CurY);
            V2(e, o + 6, live[i].DX, live[i].DY);
        }
        if (state is STATE_END or STATE_LOCKED) r.PinchActive = false;
    }

    internal static float RotationSince(float start, float now)
    {
        float a = now - start;
        return a > MathF.PI ? a - 2 * MathF.PI : a < -MathF.PI ? a + 2 * MathF.PI : a;
    }

    [Hle]
    int sceSystemGestureGetTouchEvents(uint rec, uint buffer, uint capacity, Ptr<uint> num)
    {
        lock (_lock)
        {
            if (!TryGetRecognizer(rec, out var r)) { num.TrySet(0); return RecognizerError(rec); }
            uint n = 0;
            foreach (var e in r.Events)
            {
                if (n >= capacity) break;
                if (buffer != 0) e.CopyTo(GuestMemory.Span(buffer + n * 144, 144));
                n++;
            }
            num.TrySet(n);
        }
        return 0;
    }

    [Hle] int sceSystemGestureGetTouchEventsCount(uint rec) { lock (_lock) return TryGetRecognizer(rec, out var r) ? r.Events.Count : RecognizerError(rec); }

    [Hle]
    int sceSystemGestureGetTouchEventByIndex(uint rec, uint index, uint dst)
    {
        lock (_lock)
        {
            if (rec == 0 || dst == 0)
            {
                return ERR_INVALID_ARG;
            }

            if (!TryGetRecognizer(rec, out var r))
            {
                return ERR_NOT_INITIALIZED;
            }

            if (index >= r.Events.Count)
            {
                return ERR_OUT_OF_RANGE;
            }

            r.Events[(int)index].CopyTo(GuestMemory.Span(dst, 144));
        }
        return 0;
    }

    [Hle]
    int sceSystemGestureGetTouchEventByEventID(uint rec, uint id, uint dst)
    {
        lock (_lock)
        {
            if (rec == 0 || dst == 0)
            {
                return ERR_INVALID_ARG;
            }

            if (!TryGetRecognizer(rec, out var r))
            {
                return ERR_NOT_INITIALIZED;
            }

            var e = r.Events.FirstOrDefault(ev => BitConverter.ToUInt32(ev, 0) == id);
            if (e == null)
            {
                return ERR_NOT_FOUND;
            }

            e.CopyTo(GuestMemory.Span(dst, 144));
        }
        return 0;
    }

    [Hle]
    int sceSystemGestureGetTouchRecognizerInformation(uint rec, uint info)
    {
        lock (_lock)
        {
            if (rec == 0 || info == 0)
            {
                return ERR_INVALID_ARG;
            }

            if (!TryGetRecognizer(rec, out var r))
            {
                return ERR_NOT_INITIALIZED;
            }

            GuestMemory.Fill(info, 0, 280);
            GuestMemory.W32(info, r.Type);
            GuestMemory.W32(info + 4, (uint)r.Port);
            GuestMemory.Write(info + 8, r.RX); GuestMemory.Write(info + 10, r.RY);
            GuestMemory.Write(info + 12, r.RW); GuestMemory.Write(info + 14, r.RH);
            GuestMemory.Write(info + 16, r.UpdatedTime);
        }
        return 0;
    }
}
