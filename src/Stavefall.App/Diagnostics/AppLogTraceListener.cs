using System.Diagnostics;
using System.Text;
using Stavefall.Core.Diagnostics;

namespace Stavefall.App.Diagnostics;

internal sealed class AppLogTraceListener(ILogSink sink) : TraceListener("Stavefall.AppLog")
{
    private readonly Lock _sync = new();
    private readonly StringBuilder _pending = new();

    public override bool IsThreadSafe => true;

    public override void Write(string? message)
    {
        if (string.IsNullOrEmpty(message))
        {
            return;
        }
        lock (_sync)
        {
            _pending.Append(message);
            if (_pending.Length > 8192)
            {
                EmitLocked();
            }
        }
    }

    public override void WriteLine(string? message)
    {
        lock (_sync)
        {
            if (!string.IsNullOrEmpty(message))
            {
                _pending.Append(message);
            }
            EmitLocked();
        }
    }

    public override void Fail(string? message, string? detailMessage) =>
        sink.Write("ERROR", "Trace", $"Assertion failed: {message} {detailMessage}".TrimEnd());

    public override void Flush()
    {
        lock (_sync)
        {
            if (_pending.Length > 0)
            {
                EmitLocked();
            }
        }
    }

    private void EmitLocked()
    {
        string text = _pending.ToString().Trim();
        _pending.Clear();
        if (text.Length > 0)
        {
            sink.Write("TRACE", "Trace", text);
        }
    }
}
