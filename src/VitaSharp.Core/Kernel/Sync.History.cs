namespace VitaSharp.Core.Kernel;

// The last operations of each sync object (SyncHistory), shown by the thread dumps for the objects threads wait on.

public sealed partial class Semaphore
{
    private SyncHistory _history;

    private void Record(SyncOp op, int waitersFound = 0) => _history.Record(op, after: (uint)Count, extra: waitersFound);

    internal override string DescribeHistory(long nowTicks, int last = SyncHistory.Length) => SyncHistory.Describe(this, ref _history, nowTicks, last);
}

public sealed partial class EventFlag
{
    private SyncHistory _history;

    internal override string DescribeHistory(long nowTicks, int last = SyncHistory.Length) => SyncHistory.Describe(this, ref _history, nowTicks, last);
}

public sealed partial class Mutex
{
    private SyncHistory _history;

    internal override string DescribeHistory(long nowTicks, int last = SyncHistory.Length) => SyncHistory.Describe(this, ref _history, nowTicks, last);
}

public sealed partial class CondVar
{
    private SyncHistory _history;

    internal override string DescribeHistory(long nowTicks, int last = SyncHistory.Length) => SyncHistory.Describe(this, ref _history, nowTicks, last);
}

public sealed partial class MsgPipe
{
    private SyncHistory _history;

    internal override string DescribeHistory(long nowTicks, int last = SyncHistory.Length) => SyncHistory.Describe(this, ref _history, nowTicks, last);
}

public sealed partial class RwLock
{
    private SyncHistory _history;

    internal override string DescribeHistory(long nowTicks, int last = SyncHistory.Length) => SyncHistory.Describe(this, ref _history, nowTicks, last);
}

public sealed partial class SimpleEvent
{
    private SyncHistory _history;

    internal override string DescribeHistory(long nowTicks, int last = SyncHistory.Length) => SyncHistory.Describe(this, ref _history, nowTicks, last);
}

public sealed partial class TimerObject
{
    private SyncHistory _history;

    internal override string DescribeHistory(long nowTicks, int last = SyncHistory.Length) => SyncHistory.Describe(this, ref _history, nowTicks, last);
}
