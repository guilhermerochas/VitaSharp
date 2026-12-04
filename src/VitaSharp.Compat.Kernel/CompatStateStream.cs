using VitaSharp.Core.SaveState;

namespace VitaSharp.Core.Compat.Kernel;

/// <summary>
/// The kernel's save state in one direction or the other: each call gives the current value and returns the one to keep
/// (saving: the same; loading: the state's), so one method says what a type has in both. Objects that name each other
/// come back as the same objects.
/// </summary>
internal sealed class CompatStateStream
{
    private readonly SnapshotWriter? _writer;
    private readonly SnapshotReader? _reader;
    private readonly Dictionary<object, int> _saved = new(ReferenceEqualityComparer.Instance);
    private readonly List<object> _loaded = [];

    public CompatStateStream(SnapshotWriter writer)
    {
        _writer = writer;
    }

    public CompatStateStream(SnapshotReader reader)
    {
        _reader = reader;
    }

    public bool IsLoading => _reader != null;

    public T Value<T>(T value)
        where T : unmanaged
    {
        if (_reader != null)
        {
            return _reader.ReadStruct<T>();
        }

        _writer!.WriteStruct(value);
        return value;
    }

    public T? Optional<T>(T? value)
        where T : unmanaged
    {
        bool there = Value(value.HasValue);
        T kept = Value(value.GetValueOrDefault());
        return there ? kept : null;
    }

    public string? Text(string? value)
    {
        if (_reader != null)
        {
            return _reader.ReadString();
        }

        _writer!.Write(value);
        return value;
    }

    public string Name(string? value)
    {
        return Text(value) ?? "";
    }

    /// <summary>An array whose length never changes, in place.</summary>
    public void Fixed<T>(T[] values)
        where T : unmanaged
    {
        for (int i = 0; i < values.Length; i++)
        {
            values[i] = Value(values[i]);
        }
    }

    public List<T> Items<T>(IReadOnlyCollection<T> values, Func<T?, T> item)
    {
        int count = Value(values.Count);
        List<T> kept = [];
        if (_reader == null)
        {
            foreach (T value in values)
            {
                kept.Add(item(value));
            }

            return kept;
        }

        for (int i = 0; i < count; i++)
        {
            kept.Add(item(default));
        }

        return kept;
    }

    /// <summary>A collection of values, in place.</summary>
    public void Values<T>(ICollection<T> values)
        where T : unmanaged
    {
        List<T> kept = Items([.. values], Value);
        Refill(values, kept);
    }

    /// <summary>A stack in place, its top last.</summary>
    public void Stack<T>(Stack<T> values, Func<T?, T> item)
    {
        List<T> kept = Items([.. values.Reverse()], item);
        if (IsLoading)
        {
            values.Clear();
            kept.ForEach(values.Push);
        }
    }

    /// <summary>A collection of objects, in place.</summary>
    public void Refill<T>(ICollection<T> values, List<T> kept)
    {
        if (IsLoading)
        {
            values.Clear();
            kept.ForEach(values.Add);
        }
    }

    /// <summary>An object and what it has, the first time; after that only which one it is.</summary>
    /// <param name="make">Gives the stream the values the object is made with, and makes one of them.</param>
    /// <param name="rest">What it has besides them.</param>
    public T? Object<T>(T? value, Func<T?, T> make, Action<T>? rest = null)
        where T : class
    {
        if (_reader != null)
        {
            return Load(make, rest);
        }

        int number = 0;
        bool known = value == null || _saved.TryGetValue(value, out number);
        Value(value == null ? -1 : known ? number : _saved.Count);
        if (value != null && !known)
        {
            _saved.Add(value, _saved.Count);
            make(value);
            rest?.Invoke(value);
        }

        return value;
    }

    private T? Load<T>(Func<T?, T> make, Action<T>? rest)
        where T : class
    {
        int number = Value(0);
        if (number == -1)
        {
            return null;
        }

        if (number >= 0 && number < _loaded.Count)
        {
            return _loaded[number] as T ?? throw Damaged();
        }

        if (number != _loaded.Count)
        {
            throw Damaged();
        }

        // it has its number before what it names is read: that may name it back
        _loaded.Add(this);
        T made = make(null);
        _loaded[number] = made;
        rest?.Invoke(made);
        return made;
    }

    /// <summary>A place of a name in the state that is not there.</summary>
    public static SnapshotException Damaged()
    {
        return new SnapshotException("the save state of the PSP kernel is damaged");
    }
}
