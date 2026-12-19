using System.Numerics;
using VitaSharp.Core.Host;
using VitaSharp.Core.Memory;

namespace VitaSharp.Core.Hle.Motion;

/// <summary>
/// State behind SceMotion: drains the host <see cref="IMotionSource"/>, runs every sample through
/// <see cref="MotionFusion"/>, keeps the last 64 raw records for sceMotionGetSensorState and writes the guest
/// structures (layouts from vita-headers psp2/motion.h). Without a live source the device is at rest (the values
/// VitaSharp always reported). Thread-safe: guest threads may call SceMotion concurrently.
/// </summary>
public sealed class MotionDevice
{
    public const int MaxRecords = 64, StateSize = 0xF8, SensorStateSize = 0x40;
    /// <summary>Spacing of the synthesised at-rest records: unconfirmed, the vblank period like Ctrl/Touch.</summary>
    public const long SampleIntervalUs = 16667;

    readonly record struct Record(Vector3 Accel, Vector3 Gyro, Vector3 Field, long TimestampUs, uint Counter);

    readonly object _lock = new();
    readonly MotionSample[] _buffer = new MotionSample[1024];
    readonly Record[] _ring = new Record[MaxRecords];
    int _head, _count;
    uint _counter, _restCounter;
    ulong _lastHostUs;
    long _lastGuestUs;
    bool _live;

    /// <summary>The magnetometer readings of the latest samples (microtesla), newest at <see cref="_fieldHead"/>; the
    /// field is stable while they agree (<see cref="FieldStable"/>).</summary>
    readonly Vector3[] _fields = new Vector3[FieldWindow];
    int _fieldHead, _fieldCount;

    /// <summary>The driver's world reference reported as the NED matrix (identity until the magnetometer gives a
    /// heading, as driver_us 3.74 starts it).</summary>
    Matrix4x4 _nedReference = Matrix4x4.Identity;

    /// <summary>Readings the stability looks at, and how far one may be from their mean (microtesla): a magnet or a
    /// metal object near the unit moves the field by more.</summary>
    const int FieldWindow = 8;
    const float FieldTolerance = 3f;

    /// <summary>The magnitude range of the Earth's field (about 25 to 65 uT), with some margin: outside it the reading is
    /// disturbed, not the Earth's.</summary>
    const float FieldMin = 15f, FieldMax = 90f;

    /// <summary>SceMotionMagnFieldStability (psp2/motion.h).</summary>
    public const byte FieldUnstable = 0, FieldStable = 2;

    public MotionFusion Fusion { get; } = new();

    /// <summary>True once a host source with sensors delivered samples (the state is no longer the at-rest one).</summary>
    public bool Live { get { lock (_lock) return _live; } }

    /// <summary>Pulls new samples from <paramref name="source"/> and integrates them. Each sample gets a guest
    /// timestamp: <paramref name="guestNowUs"/> for the newest, older ones spaced by their host time differences.</summary>
    public void Poll(IMotionSource? source, long guestNowUs)
    {
        lock (_lock)
        {
            if (source is not { HasSensors: true })
            {
                // the controller went away: back to rest, and the next one starts a fresh history
                if (_live)
                {
                    _live = false;
                    _count = 0;
                    _lastHostUs = 0;
                    _fieldCount = 0;
                }

                return;
            }
            // a source may hand a backlog over in several pieces
            int n = 0;
            while (n < _buffer.Length)
            {
                int got = source.ReadSamples(_buffer.AsSpan(n));
                if (got <= 0) break;
                n += got;
            }
            if (n == 0) return;
            ulong newest = _buffer[n - 1].TimestampUs;
            for (int i = 0; i < n; i++)
            {
                var s = _buffer[i];
                // over a second back in time: another source (controller <-> keyboard) with its own clock took over
                if (_lastHostUs != 0 && s.TimestampUs + 1_000_000 < _lastHostUs) _lastHostUs = 0;
                if (_lastHostUs != 0 && s.TimestampUs <= _lastHostUs) continue; // duplicate / out of order
                float dt = _lastHostUs == 0 ? 0 : (s.TimestampUs - _lastHostUs) / 1e6f;
                _lastHostUs = s.TimestampUs;
                Fusion.Update(s.Acceleration, s.AngularVelocity, dt);
                if (s.MagneticField != Vector3.Zero)
                {
                    _fields[_fieldHead] = s.MagneticField;
                    _fieldHead = (_fieldHead + 1) % FieldWindow;
                    if (_fieldCount < FieldWindow)
                    {
                        _fieldCount++;
                    }
                }
                else
                {
                    // a reading without the field (the source has no magnetometer now): no heading
                    _fieldCount = 0;
                }

                long ts = guestNowUs - (long)Math.Min(newest - s.TimestampUs, 1_000_000UL);
                if (ts <= _lastGuestUs) ts = _lastGuestUs + 1; // strictly increasing for the guest
                _lastGuestUs = ts;
                _ring[_head] = new Record(Fusion.Acceleration, s.AngularVelocity, s.MagneticField, ts, ++_counter);
                _head = (_head + 1) % MaxRecords;
                if (_count < MaxRecords) _count++;
                _live = true;
            }
        }
    }

    /// <param name="hasSensor">False on a unit without a motion sensor: there is no gravity to take the tilt from.</param>
    public void Reset(bool hasSensor = true)
    {
        lock (_lock)
        {
            Fusion.Reset(hasSensor);
        }
    }

    public void RotateYaw(float radians) { lock (_lock) Fusion.RotateYaw(radians); }

    /// <summary>Basic orientation as of the last update (at rest: lying flat, screen up).</summary>
    public Vector3 BasicOrientation { get { lock (_lock) return _live ? Fusion.BasicOrientation : new Vector3(0, 0, 1); } }

    /// <summary>The acceleration (G) and angular velocity (rad/s) sceMotionGetState reports now (at rest: lying flat,
    /// screen up, still).</summary>
    public (Vector3 Acceleration, Vector3 AngularVelocity) CurrentMotion()
    {
        lock (_lock)
        {
            if (!_live)
            {
                return (new Vector3(0, 0, -1), Vector3.Zero);
            }

            return (Fusion.Acceleration, Fusion.AngularVelocity);
        }
    }

    /// <summary>The mean of the magnetometer readings kept (the driver's filtered field); zero without any.</summary>
    Vector3 FilteredField()
    {
        Vector3 mean = Vector3.Zero;
        if (_fieldCount == 0)
        {
            return mean;
        }

        for (int i = 0; i < _fieldCount; i++)
        {
            mean += _fields[i];
        }

        return mean / _fieldCount;
    }

    /// <summary>The magnetometer readings agree with each other and have the Earth field's magnitude (under the lock).</summary>
    bool FieldIsStable(Vector3 mean)
    {
        if (_fieldCount < FieldWindow)
        {
            return false;
        }

        float magnitude = mean.Length();
        if (magnitude is < FieldMin or > FieldMax)
        {
            return false;
        }

        for (int i = 0; i < _fieldCount; i++)
        {
            if (Vector3.Distance(_fields[i], mean) > FieldTolerance)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// The NED matrix (SceMotionState +120) as driver_us 3.74 builds its world reference (FUN_8100b380, TRIAD): row 0
    /// is north, row 1 east and row 2 down, each a unit vector in the device's axes, with w = 0 and a last row
    /// (0, 0, 0, 1). Down is the acceleration the accelerometer reports (the driver uses that same vector, the one
    /// sceMotionGetSensorState returns, unnegated), east is down x the field and north is east x down, so the field's
    /// dip drops out. False when gravity and the field are parallel (no heading).
    /// </summary>
    public static bool NedMatrix(Vector3 gravity, Vector3 field, Span<float> m)
    {
        if (gravity.LengthSquared() < 1e-6f || field.LengthSquared() < 1e-6f)
        {
            return false;
        }

        Vector3 down = Vector3.Normalize(gravity);
        Vector3 east = Vector3.Cross(down, field);
        if (east.LengthSquared() < 1e-6f)
        {
            return false;
        }

        east = Vector3.Normalize(east);
        Vector3 north = Vector3.Cross(east, down);
        m.Clear();
        m[0] = north.X;
        m[1] = north.Y;
        m[2] = north.Z;
        m[4] = east.X;
        m[5] = east.Y;
        m[6] = east.Z;
        m[8] = down.X;
        m[9] = down.Y;
        m[10] = down.Z;
        m[15] = 1;
        return true;
    }

    /// <summary>Writes SceMotionState (0xF8 bytes). The NED matrix is the driver's world reference (driver_us 3.74):
    /// with <paramref name="magnetometer"/> on (sceMotionMagnetometerOn) it is rebuilt from gravity and the filtered
    /// field whenever the source reads a field, stable or not, and kept while it reads none; off, it is the constant
    /// identity the driver resets it to. magFieldStability is STABLE only with the magnetometer on and a steady Earth
    /// field. The device quaternion never uses the field: the driver fuses only the gyroscope and gravity.</summary>
    public void WriteState(uint state, long guestNowUs, bool magnetometer = false)
    {
        lock (_lock)
        {
            GuestMemory.Fill(state, 0, StateSize);
            if (!_live)
            {
                WriteRestState(state, guestNowUs);
                return;
            }
            var last = _ring[(_head + MaxRecords - 1) % MaxRecords];
            var f = Fusion;
            GuestMemory.W32(state, (uint)last.TimestampUs);              // timestamp
            WriteVector(state + 4, f.Acceleration);                      // acceleration (G)
            WriteVector(state + 16, f.AngularVelocity);                  // angularVelocity (rad/s)
            var q = f.Orientation;                                       // deviceQuat x, y, z, w
            GuestMemory.Write(state + 40, q.X);
            GuestMemory.Write(state + 44, q.Y);
            GuestMemory.Write(state + 48, q.Z);
            GuestMemory.Write(state + 52, q.W);
            Span<float> m = stackalloc float[16];
            MotionFusion.ToMatrix(q, m);
            Vector3 field = FilteredField();
            bool stable = magnetometer && FieldIsStable(field);
            if (!magnetometer)
            {
                _nedReference = Matrix4x4.Identity;
            }
            else if (_fieldCount > 0)
            {
                Span<float> triad = stackalloc float[16];
                if (NedMatrix(f.Acceleration, field, triad))
                {
                    _nedReference = MatrixFrom(triad);
                }
            }

            for (int i = 0; i < 16; i++)
            {
                GuestMemory.Write(state + 56 + (uint)i * 4, m[i]);       // rotationMatrix
            }

            WriteMatrix(state + 120, _nedReference);                     // nedMatrix
            WriteVector(state + 188, f.BasicOrientation);                // basicOrientation
            GuestMemory.Write(state + 200, (ulong)last.TimestampUs);     // hostTimestamp
            GuestMemory.Write(state + 244, stable ? FieldStable : FieldUnstable); // magFieldStability
        }
    }

    /// <summary>
    /// SceMotionState of a unit without a motion sensor (a PS TV): what driver_us 3.74 starts with and never changes
    /// while no sample comes. Acceleration, angular velocity, basic orientation, times and the field's stability are 0,
    /// the NED matrix the identity; the orientation is the identity turned only by the program (sceMotionRotateYaw,
    /// sceMotionReset).
    /// </summary>
    public void WriteNoSensorState(uint state)
    {
        lock (_lock)
        {
            GuestMemory.Fill(state, 0, StateSize);
            Quaternion orientation = Fusion.Orientation;
            GuestMemory.Write(state + 40, orientation.X);
            GuestMemory.Write(state + 44, orientation.Y);
            GuestMemory.Write(state + 48, orientation.Z);
            GuestMemory.Write(state + 52, orientation.W);
            Span<float> rotation = stackalloc float[16];
            MotionFusion.ToMatrix(orientation, rotation);
            for (int i = 0; i < 16; i++)
            {
                GuestMemory.Write(state + 56 + (uint)i * 4, rotation[i]);
            }

            WriteMatrix(state + 120, Matrix4x4.Identity);
        }
    }

    /// <summary>The historic at-rest state: lying flat (acceleration z = -1, basic orientation z = 1) with identity
    /// quaternion and matrices, as before motion sources existed (Vita3K's fallback is similar).</summary>
    static void WriteRestState(uint state, long nowUs)
    {
        GuestMemory.W32(state, (uint)nowUs);
        GuestMemory.Write(state + 12, -1.0f);         // acceleration z
        GuestMemory.Write(state + 52, 1.0f);          // quaternion w
        for (uint i = 0; i < 4; i++)
        {
            GuestMemory.Write(state + 56 + i * 20, 1.0f);   // rotation matrix identity
            GuestMemory.Write(state + 120 + i * 20, 1.0f);  // NED matrix identity
        }
        GuestMemory.Write(state + 196, 1.0f);         // basic orientation z
        GuestMemory.Write(state + 200, nowUs);
    }

    /// <summary>
    /// Writes <paramref name="numRecords"/> SceMotionSensorState records (0x40 each), oldest first, newest last.
    /// Live: the most recent raw samples; when fewer exist the oldest is repeated with earlier timestamps/counters.
    /// At rest: synthetic records whose counter advances once per call.
    /// </summary>
    public void WriteSensorStates(uint states, int numRecords, long guestNowUs)
    {
        lock (_lock)
        {
            if (!_live)
            {
                WriteRestSensorStates(states, numRecords, guestNowUs, _restCounter++);
                return;
            }
            for (int i = 0; i < numRecords; i++)
            {
                int age = numRecords - 1 - i;                 // 0 = newest
                int have = Math.Min(age, _count - 1);
                var r = _ring[(_head + MaxRecords - 1 - have) % MaxRecords];
                int missing = age - have;                     // records older than the history: extrapolate
                long ts = r.TimestampUs - missing * SampleIntervalUs;
                WriteSensorRecord(states + (uint)i * SensorStateSize, r.Accel, r.Gyro, ts, r.Counter - (uint)missing);
            }
        }
    }

    /// <summary>The state the F8 capture reports: a live source or at rest, the magnetometer readings kept, whether the
    /// field is stable and the latest field (uT), and how many samples the ring has taken.</summary>
    public (bool Live, int FieldReadings, bool FieldStable, Vector3 Field, uint Samples) Status()
    {
        lock (_lock)
        {
            Vector3 mean = FilteredField();
            return (_live, _fieldCount, FieldIsStable(mean), mean, _counter);
        }
    }

    /// <summary>
    /// The newest raw record the game can read (sceMotionGetSensorState's last entry) and the fused attitude
    /// (sceMotionGetState): accelerometer (G), gyro (rad/s), guest timestamp (us) and the device quaternion. At rest:
    /// lying flat and still, identity, timestamp 0. For the F8 capture: what the game read next to the pose it came from.
    /// </summary>
    public (Vector3 Accel, Vector3 Gyro, long TimestampUs, Quaternion Orientation) Latest()
    {
        lock (_lock)
        {
            if (!_live || _count == 0)
            {
                return (new Vector3(0, 0, -1), Vector3.Zero, 0, Quaternion.Identity);
            }

            Record last = _ring[(_head + MaxRecords - 1) % MaxRecords];
            return (last.Accel, last.Gyro, last.TimestampUs, Fusion.Orientation);
        }
    }

    /// <summary>Size of one record of the sensor driver's ring (SceMotionDev 3.74, FUN_81004420 copies 0xF0 bytes).</summary>
    public const int DriverRecordSize = 0xF0;

    /// <summary>The sample bits of a driver record (+0x1E of each sample, FUN_810027e4/FUN_810003a4): the gyro triple
    /// at +0x20, the accelerometer triple at +0x2C and the magnetometer triple at +0x32.</summary>
    public const ushort DriverSampleGyro = 0x1, DriverSampleAccel = 0x4, DriverSampleField = 0x8;

    /// <summary>
    /// Nominal raw units of the driver records: the unsigned gyro and accelerometer words are centred on 0x8000, the
    /// magnetometer word is the chip's reading shifted left by 2 (FUN_810003a4). driver_us converts them with the factory
    /// calibration (FUN_8100a478/FUN_8100a52c: scale x (raw - zero); FUN_8100a5fc: scale x (raw - offset) / 10), which
    /// this unit does not have; these scales are the ones that calibration would carry for the nominal ranges
    /// (accelerometer +-8 G, gyro +-2000 deg/s, magnetometer 0.15 uT per word).
    /// </summary>
    public const float DriverAccelPerG = 4096f, DriverGyroPerRadS = 16.4f * 180f / MathF.PI, DriverFieldPerUt = 1f / 0.15f;
    const int DriverRawZero = 0x8000;

    /// <summary>
    /// Copies the records of the sensor driver's ring that the reader has not seen yet into <paramref name="dest"/>
    /// (0xF0 each, at most <paramref name="count"/>; with more waiting, the newest <paramref name="count"/>, as
    /// FUN_81004420 skips the oldest), oldest first, and advances <paramref name="readerCounter"/>. One sample per record:
    /// +0 the timestamp (us), +0xA low nibble the counter step, +0xB the sample count; the sample (+0x18 relative) has
    /// the counter (step x sequence), +0x1C the sequence, +0x1E the bits, the gyro, accelerometer and field words in the
    /// driver's axes (the inverse of the PCH-1000 mapping of FUN_8100a478/a52c/a5fc). At rest: one record of a unit lying
    /// flat per call. Returns how many records were copied.
    /// </summary>
    public int WriteDriverRecords(uint dest, int count, ref uint readerCounter, long guestNowUs, bool fieldOn)
    {
        lock (_lock)
        {
            if (!_live)
            {
                _restCounter++;
                WriteDriverRecord(dest, new Vector3(0, 0, -1), Vector3.Zero, Vector3.Zero, guestNowUs, _restCounter, false);
                return 1;
            }

            uint waiting = _counter - readerCounter;
            int available = (int)Math.Min(waiting, (uint)_count);
            if (available <= 0)
            {
                return 0;
            }

            int copied = Math.Min(available, count);
            for (int i = 0; i < copied; i++)
            {
                int age = copied - 1 - i;
                Record record = _ring[(_head + MaxRecords - 1 - age) % MaxRecords];
                bool hasField = fieldOn && record.Field != Vector3.Zero;
                WriteDriverRecord(dest + (uint)(i * DriverRecordSize), record.Accel, record.Gyro, record.Field, record.TimestampUs, record.Counter, hasField);
            }

            readerCounter = _counter;
            return copied;
        }
    }

    static void WriteDriverRecord(uint p, Vector3 accel, Vector3 gyro, Vector3 field, long timestampUs, uint counter, bool hasField)
    {
        GuestMemory.Fill(p, 0, DriverRecordSize);
        GuestMemory.Write(p, (ulong)timestampUs);
        GuestMemory.Write(p + 0x9, (byte)1);   // one gyro range per sample (the packet's mode byte)
        GuestMemory.Write(p + 0xA, (byte)1);   // counter step: the sample counter is the sequence itself
        GuestMemory.Write(p + 0xB, (byte)1);   // one sample
        ushort sequence = (ushort)counter;
        ushort bits = (ushort)(DriverSampleGyro | DriverSampleAccel | (hasField ? DriverSampleField : 0));
        GuestMemory.W32(p + 0x18, sequence);
        GuestMemory.Write(p + 0x1C, sequence);
        GuestMemory.Write(p + 0x1E, bits);
        // gyro: x = raw y, y = -raw x, z = raw z
        GuestMemory.Write(p + 0x20, UnsignedRaw(-gyro.Y * DriverGyroPerRadS));
        GuestMemory.Write(p + 0x22, UnsignedRaw(gyro.X * DriverGyroPerRadS));
        GuestMemory.Write(p + 0x24, UnsignedRaw(gyro.Z * DriverGyroPerRadS));
        // accelerometer: x = -raw y, y = raw x, z = -raw z
        GuestMemory.Write(p + 0x2C, UnsignedRaw(accel.Y * DriverAccelPerG));
        GuestMemory.Write(p + 0x2E, UnsignedRaw(-accel.X * DriverAccelPerG));
        GuestMemory.Write(p + 0x30, UnsignedRaw(-accel.Z * DriverAccelPerG));
        if (hasField)
        {
            // magnetometer: x = -raw x, y = raw y, z = raw z
            GuestMemory.Write(p + 0x32, SignedRaw(-field.X * DriverFieldPerUt));
            GuestMemory.Write(p + 0x34, SignedRaw(field.Y * DriverFieldPerUt));
            GuestMemory.Write(p + 0x36, SignedRaw(field.Z * DriverFieldPerUt));
        }
    }

    static ushort UnsignedRaw(float value) => (ushort)Math.Clamp((int)MathF.Round(value) + DriverRawZero, 0, ushort.MaxValue);

    static short SignedRaw(float value) => (short)Math.Clamp((int)MathF.Round(value), short.MinValue, short.MaxValue);

    internal static void WriteRestSensorStates(uint states, int numRecords, long nowUs, uint counter)
    {
        for (int i = 0; i < numRecords; i++)
        {
            int age = numRecords - 1 - i;
            WriteSensorRecord(states + (uint)i * SensorStateSize, new Vector3(0, 0, -1), Vector3.Zero, nowUs - age * SampleIntervalUs, counter - (uint)age);
        }
    }

    static void WriteSensorRecord(uint p, Vector3 accel, Vector3 gyro, long ts, uint counter)
    {
        GuestMemory.Fill(p, 0, SensorStateSize);
        WriteVector(p, accel);                           // accelerometer (G)
        WriteVector(p + 0x0C, gyro);                     // gyro (rad/s)
        GuestMemory.W32(p + 0x24, (uint)ts);             // timestamp (us)
        GuestMemory.W32(p + 0x28, counter);              // counter
        GuestMemory.Write(p + 0x30, (ulong)ts);          // hostTimestamp
    }

    static Matrix4x4 MatrixFrom(ReadOnlySpan<float> m) => new(
        m[0], m[1], m[2], m[3],
        m[4], m[5], m[6], m[7],
        m[8], m[9], m[10], m[11],
        m[12], m[13], m[14], m[15]);

    static void WriteMatrix(uint p, Matrix4x4 m)
    {
        for (int row = 0; row < 4; row++)
        {
            for (int column = 0; column < 4; column++)
            {
                GuestMemory.Write(p + (uint)(row * 16 + column * 4), m[row, column]);
            }
        }
    }

    static void WriteVector(uint p, Vector3 v)
    {
        GuestMemory.Write(p, v.X);
        GuestMemory.Write(p + 4, v.Y);
        GuestMemory.Write(p + 8, v.Z);
    }
}
