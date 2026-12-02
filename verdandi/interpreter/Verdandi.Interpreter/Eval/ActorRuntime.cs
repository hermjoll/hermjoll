using Verdandi.Frontend.TypeCheck;
using Verdandi.Interpreter.Ir;

namespace Verdandi.Interpreter.Eval;

/// <summary>
/// Deterministic single-chip actor mailbox and <c>Later[T]</c> promise runtime.
/// Processes actor messages in deterministic registration + FIFO mailbox order.
/// </summary>
public sealed class ActorRuntime
{
    private readonly List<ActorInstance> _actors = [];
    private int _nextActorId = 1;
    private int _nextLaterId = 1;

    public int ActorCount => _actors.Count;

    public bool HasPendingMessages
    {
        get
        {
            for (var i = 0; i < _actors.Count; i++)
            {
                if (_actors[i].PendingMessageCount > 0)
                {
                    return true;
                }
            }

            return false;
        }
    }

    public ActorHandleValue CreateActor(string qualifiedName, Dictionary<string, VerdandiValue> fields)
    {
        ArgumentNullException.ThrowIfNull(qualifiedName);
        ArgumentNullException.ThrowIfNull(fields);
        var instance = new ActorInstance(_nextActorId++, qualifiedName, fields);
        _actors.Add(instance);
        return new ActorHandleValue(instance);
    }

    public LaterValue CreateLater(VerdandiType innerType)
    {
        ArgumentNullException.ThrowIfNull(innerType);
        return new LaterValue(_nextLaterId++, innerType);
    }

    public bool TryDequeueNext(out ActorInstance? actor, out ActorMessage? message)
    {
        for (var i = 0; i < _actors.Count; i++)
        {
            var candidate = _actors[i];
            if (candidate.TryDequeue(out var msg))
            {
                actor = candidate;
                message = msg;
                return true;
            }
        }

        actor = null;
        message = null;
        return false;
    }
}
