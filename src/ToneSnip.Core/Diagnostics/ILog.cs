using System.Runtime.CompilerServices;

namespace ToneSnip.Core.Diagnostics;

/// <summary>
/// Log severity. The release build writes <see cref="Info"/> and above; tonesnip-debug.exe also writes
/// <see cref="Debug"/>.
/// <para>
/// <see cref="Info"/> is what a bug report needs (startup, snip outcomes, files written, environment changes);
/// <see cref="Debug"/> is anything that repeats with the work (per frame, per window, timings).
/// </para>
/// </summary>
public enum LogLevel { Debug, Info, Warn, Error }

public interface ILog
{
    /// <summary>Repetitive diagnostics; written only by tonesnip-debug.exe.</summary>
    void Debug(string message);
    void Info(string message);
    void Warn(string message);
    void Error(string message);

    /// <summary>Whether a line at <paramref name="level"/> would be written at all.</summary>
    bool IsEnabled(LogLevel level) => true;

    /// <summary><see cref="Debug(string)"/> for an interpolated string, which is not even formatted unless Debug lines
    /// are written: production does not build the strings it would throw away.</summary>
    void Debug([InterpolatedStringHandlerArgument("")] ref DebugInterpolatedStringHandler message)
    {
        if (message.Enabled) Debug(message.ToStringAndClear());
    }
}

/// <summary>Formats a <see cref="ILog.Debug(ref DebugInterpolatedStringHandler)"/> message only when the log writes
/// Debug lines; otherwise every hole is skipped. Formats as <c>$"..."</c> to a string does (the current
/// culture).</summary>
[InterpolatedStringHandler]
public ref struct DebugInterpolatedStringHandler
{
    private DefaultInterpolatedStringHandler _inner;
    public bool Enabled { get; }

    public DebugInterpolatedStringHandler(int literalLength, int formattedCount, ILog log, out bool shouldAppend)
    {
        Enabled = shouldAppend = log.IsEnabled(LogLevel.Debug);
        _inner = shouldAppend ? new DefaultInterpolatedStringHandler(literalLength, formattedCount) : default;
    }

    public void AppendLiteral(string value) => _inner.AppendLiteral(value);
    public void AppendFormatted<T>(T value) => _inner.AppendFormatted(value);
    public void AppendFormatted<T>(T value, string? format) => _inner.AppendFormatted(value, format);
    public void AppendFormatted<T>(T value, int alignment) => _inner.AppendFormatted(value, alignment);
    public void AppendFormatted<T>(T value, int alignment, string? format) => _inner.AppendFormatted(value, alignment, format);
    public void AppendFormatted(ReadOnlySpan<char> value) => _inner.AppendFormatted(value);
    public void AppendFormatted(string? value) => _inner.AppendFormatted(value);

    public string ToStringAndClear() => _inner.ToStringAndClear();
}
