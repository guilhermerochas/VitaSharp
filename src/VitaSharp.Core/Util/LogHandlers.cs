using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace VitaSharp.Core.Util;

/// <summary>
/// Interpolated-string handler for <see cref="Log.Debug(ref DebugLogHandler)"/> and friends: when the level is disabled
/// the holes are neither formatted nor boxed, so disabled logging on hot paths allocates nothing.
/// </summary>
[InterpolatedStringHandler]
public ref struct DebugLogHandler
{
    private LevelLogHandler _handler;
    public DebugLogHandler(int literalLength, int formattedCount, out bool enabled) => _handler = new(literalLength, formattedCount, LogLevel.Debug, out enabled);
    public void AppendLiteral(string s) => _handler.AppendLiteral(s);
    public void AppendFormatted<T>(T value) => _handler.AppendFormatted(value);
    public void AppendFormatted<T>(T value, string? format) => _handler.AppendFormatted(value, format);
    public void AppendFormatted<T>(T value, int alignment) => _handler.AppendFormatted(value, alignment);
    public void AppendFormatted<T>(T value, int alignment, string? format) => _handler.AppendFormatted(value, alignment, format);
    public void AppendFormatted(ReadOnlySpan<char> value) => _handler.AppendFormatted(value);
    public void AppendFormatted(string? value) => _handler.AppendFormatted(value);
    internal string ToStringAndClear() => _handler.ToStringAndClear();
}

/// <summary>Trace-level counterpart of <see cref="DebugLogHandler"/>.</summary>
[InterpolatedStringHandler]
public ref struct TraceLogHandler
{
    private LevelLogHandler _handler;
    public TraceLogHandler(int literalLength, int formattedCount, out bool enabled) => _handler = new(literalLength, formattedCount, LogLevel.Trace, out enabled);
    public void AppendLiteral(string s) => _handler.AppendLiteral(s);
    public void AppendFormatted<T>(T value) => _handler.AppendFormatted(value);
    public void AppendFormatted<T>(T value, string? format) => _handler.AppendFormatted(value, format);
    public void AppendFormatted<T>(T value, int alignment) => _handler.AppendFormatted(value, alignment);
    public void AppendFormatted<T>(T value, int alignment, string? format) => _handler.AppendFormatted(value, alignment, format);
    public void AppendFormatted(ReadOnlySpan<char> value) => _handler.AppendFormatted(value);
    public void AppendFormatted(string? value) => _handler.AppendFormatted(value);
    internal string ToStringAndClear() => _handler.ToStringAndClear();
}

/// <summary>Shared implementation: formats into a <see cref="DefaultInterpolatedStringHandler"/> only when enabled.</summary>
internal ref struct LevelLogHandler
{
    private DefaultInterpolatedStringHandler _inner;
    private readonly bool _enabled;

    public LevelLogHandler(int literalLength, int formattedCount, LogLevel level, out bool enabled)
    {
        _enabled = enabled = Log.Level <= level;
        _inner = enabled ? new DefaultInterpolatedStringHandler(literalLength, formattedCount) : default;
    }

    public void AppendLiteral(string s)
    {
        if (_enabled)
        {
            _inner.AppendLiteral(s);
        }
    }
    public void AppendFormatted<T>(T value)
    {
        if (_enabled)
        {
            _inner.AppendFormatted(value);
        }
    }
    public void AppendFormatted<T>(T value, string? format)
    {
        if (_enabled)
        {
            _inner.AppendFormatted(value, format);
        }
    }
    public void AppendFormatted<T>(T value, int alignment)
    {
        if (_enabled)
        {
            _inner.AppendFormatted(value, alignment);
        }
    }
    public void AppendFormatted<T>(T value, int alignment, string? format)
    {
        if (_enabled)
        {
            _inner.AppendFormatted(value, alignment, format);
        }
    }
    public void AppendFormatted(ReadOnlySpan<char> value)
    {
        if (_enabled)
        {
            _inner.AppendFormatted(value);
        }
    }
    public void AppendFormatted(string? value)
    {
        if (_enabled)
        {
            _inner.AppendFormatted(value);
        }
    }
    public string ToStringAndClear() => _enabled ? _inner.ToStringAndClear() : "";
}

/// <summary>
/// Key of <see cref="Log.WarnOnce(ref OnceKeyHandler, ref OnceMessageHandler)"/>: formatted into a per-thread buffer, so
/// a key that was already seen costs no allocation (keys are built on every call, messages only the first time).
/// </summary>
[InterpolatedStringHandler]
public ref struct OnceKeyHandler
{
    [SuppressMessage("Style", "IDE1006", Justification = "[ThreadStatic]: t_camelCase; .editorconfig cannot select the attribute")]
    [ThreadStatic] private static char[]? t_scratch;
    private char[] _buf;
    private int _pos;

    public OnceKeyHandler(int literalLength, int formattedCount)
    {
        _buf = t_scratch ??= new char[256];
        _pos = 0;
    }

    internal readonly ReadOnlySpan<char> Text => _buf.AsSpan(0, _pos);

    private void Grow(int need)
    {
        char[] n = new char[Math.Max(_buf.Length * 2, _pos + need)];
        _buf.AsSpan(0, _pos).CopyTo(n);
        _buf = t_scratch = n;
    }

    public void AppendLiteral(string s) => AppendFormatted(s.AsSpan());

    public void AppendFormatted(ReadOnlySpan<char> s)
    {
        if (_pos + s.Length > _buf.Length)
        {
            Grow(s.Length);
        }

        s.CopyTo(_buf.AsSpan(_pos));
        _pos += s.Length;
    }

    public void AppendFormatted(string? s) => AppendFormatted(s.AsSpan());

    public void AppendFormatted<T>(T value) => AppendFormatted(value, null);

    // fully optimised from the first call: the interface checks below must fold to constrained calls (no boxing)
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public void AppendFormatted<T>(T value, string? format)
    {
        // the common key holes (addresses, ids) are formatted without the interface cast: the JIT only removes the box
        // of `(ISpanFormattable)value` for optimised IL, so Debug builds allocated 24 bytes per seen key
        if (typeof(T) == typeof(uint))
        {
            Append(Unsafe.As<T, uint>(ref value), format);
            return;
        }
        if (typeof(T) == typeof(int))
        {
            Append(Unsafe.As<T, int>(ref value), format);
            return;
        }
        if (typeof(T) == typeof(ulong))
        {
            Append(Unsafe.As<T, ulong>(ref value), format);
            return;
        }
        if (typeof(T) == typeof(long))
        {
            Append(Unsafe.As<T, long>(ref value), format);
            return;
        }
        if (typeof(T) == typeof(ushort))
        {
            Append(Unsafe.As<T, ushort>(ref value), format);
            return;
        }
        if (typeof(T) == typeof(byte))
        {
            Append(Unsafe.As<T, byte>(ref value), format);
            return;
        }
#pragma warning disable IDE0038 // `is X x` boxes a generic T; `is X` + cast is the shape the JIT compiles box-free
        if (value is ISpanFormattable)
#pragma warning restore IDE0038
        {
            int written;
            while (!((ISpanFormattable)value).TryFormat(_buf.AsSpan(_pos), out written, format, null))
            {
                Grow(64);
            }

            _pos += written;
        }
        else
        {
            AppendFormatted(value is IFormattable f ? f.ToString(format, null) : value?.ToString());
        }
    }

    private void Append<TF>(TF value, string? format) where TF : ISpanFormattable
    {
        int written;
        while (!value.TryFormat(_buf.AsSpan(_pos), out written, format, null))
        {
            Grow(64);
        }

        _pos += written;
    }
}

/// <summary>Message of <see cref="Log.WarnOnce(ref OnceKeyHandler, ref OnceMessageHandler)"/>: only formatted when the key is new.</summary>
[InterpolatedStringHandler]
public ref struct OnceMessageHandler
{
    private DefaultInterpolatedStringHandler _inner;
    internal readonly bool _enabled;

    public OnceMessageHandler(int literalLength, int formattedCount, scoped ref OnceKeyHandler key, out bool enabled)
    {
        enabled = _enabled = Log.TryAddOnce(key.Text);
        _inner = enabled ? new DefaultInterpolatedStringHandler(literalLength, formattedCount) : default;
    }

    /// <summary>A plain string key (constant or already built): the message is still only formatted when it is new.</summary>
    public OnceMessageHandler(int literalLength, int formattedCount, string key, out bool enabled)
    {
        enabled = _enabled = Log.TryAddOnce(key);
        _inner = enabled ? new DefaultInterpolatedStringHandler(literalLength, formattedCount) : default;
    }

    public void AppendLiteral(string s) => _inner.AppendLiteral(s);
    public void AppendFormatted<T>(T value) => _inner.AppendFormatted(value);
    public void AppendFormatted<T>(T value, string? format) => _inner.AppendFormatted(value, format);
    public void AppendFormatted<T>(T value, int alignment) => _inner.AppendFormatted(value, alignment);
    public void AppendFormatted<T>(T value, int alignment, string? format) => _inner.AppendFormatted(value, alignment, format);
    public void AppendFormatted(ReadOnlySpan<char> value) => _inner.AppendFormatted(value);
    public void AppendFormatted(string? value) => _inner.AppendFormatted(value);
    internal string ToStringAndClear() => _inner.ToStringAndClear();
}

/// <summary>Message of <see cref="Log.InfoOnce(ref OnceKeyHandler, ref InfoOnceMessageHandler)"/>: like
/// <see cref="OnceMessageHandler"/>, but with info logging off the key is not consumed and nothing is formatted (the
/// contract of <see cref="Log.InfoOnce(string, string)"/>).</summary>
[InterpolatedStringHandler]
public ref struct InfoOnceMessageHandler
{
    private DefaultInterpolatedStringHandler _inner;
    internal readonly bool _enabled;

    public InfoOnceMessageHandler(int literalLength, int formattedCount, scoped ref OnceKeyHandler key, out bool enabled)
    {
        enabled = _enabled = Log.Level <= LogLevel.Info && Log.TryAddOnce(key.Text);
        _inner = enabled ? new DefaultInterpolatedStringHandler(literalLength, formattedCount) : default;
    }

    public InfoOnceMessageHandler(int literalLength, int formattedCount, string key, out bool enabled)
    {
        enabled = _enabled = Log.Level <= LogLevel.Info && Log.TryAddOnce(key);
        _inner = enabled ? new DefaultInterpolatedStringHandler(literalLength, formattedCount) : default;
    }

    public void AppendLiteral(string s) => _inner.AppendLiteral(s);
    public void AppendFormatted<T>(T value) => _inner.AppendFormatted(value);
    public void AppendFormatted<T>(T value, string? format) => _inner.AppendFormatted(value, format);
    public void AppendFormatted<T>(T value, int alignment) => _inner.AppendFormatted(value, alignment);
    public void AppendFormatted<T>(T value, int alignment, string? format) => _inner.AppendFormatted(value, alignment, format);
    public void AppendFormatted(ReadOnlySpan<char> value) => _inner.AppendFormatted(value);
    public void AppendFormatted(string? value) => _inner.AppendFormatted(value);
    internal string ToStringAndClear() => _inner.ToStringAndClear();
}
