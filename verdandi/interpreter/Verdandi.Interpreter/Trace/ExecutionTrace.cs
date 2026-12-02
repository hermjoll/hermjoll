using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Verdandi.Interpreter.Trace;

public enum TraceEventKind
{
    FuncEnter,
    FuncExit,
    NeedsCheck,
    EffectPerform,
    EffectHandle,
    DeferRun,
    DupEraMarker,
    ActorEnqueue,
    ActorProcess,
    LaterCreate,
    LaterFill,
    LaterRead,
}

public sealed record TraceEvent(
    long Step,
    TraceEventKind Kind,
    string Detail);

public sealed class ExecutionTrace
{
    private readonly List<TraceEvent> _events = [];

    public IReadOnlyList<TraceEvent> Events => _events;

    public void Record(long step, TraceEventKind kind, string detail)
    {
        ArgumentNullException.ThrowIfNull(detail);
        _events.Add(new TraceEvent(step, kind, detail));
    }

    public string ComputeSha256Hex()
    {
        var sb = new StringBuilder(_events.Count * 32);
        foreach (var ev in _events)
        {
            sb.Append(ev.Step.ToString(CultureInfo.InvariantCulture));
            sb.Append('|');
            sb.Append(ev.Kind);
            sb.Append('|');
            sb.AppendLine(ev.Detail);
        }

        var bytes = Encoding.UTF8.GetBytes(sb.ToString());
        var hash = SHA256.HashData(bytes);
        return Convert.ToHexStringLower(hash);
    }
}
