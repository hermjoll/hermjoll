using System.Buffers.Binary;
using Laeradr.Isa.Model;

namespace Laeradr.Simulator.Observability;

public enum ClockCommand
{
    Now = 0,
    After = 1,
}

/// <summary>
/// Built-in board-level monotonic Clock edge-tile actor (SPEC-LAERADR-OBSERVABILITY-IO).
/// Isolates real/monotonic time at one edge tile so asynchronous tiles never require a synchronized clock tree.
/// </summary>
public sealed class ClockEdgeActor : IEdgeTileActor
{
    private ulong _monotonicTicks;
    private readonly ulong _tickIncrement;

    public ClockEdgeActor(
        uint actorId = 1,
        ushort edgeTileId = 0,
        ulong initialTicks = 1_000,
        ulong tickIncrement = 10)
    {
        ActorId = actorId;
        EdgeTileId = edgeTileId;
        _monotonicTicks = initialTicks;
        _tickIncrement = tickIncrement;
    }

    public uint ActorId { get; }

    public ushort EdgeTileId { get; }

    public string Name => "Clock";

    public ulong CurrentTicks => _monotonicTicks;

    public void Advance(ulong deltaTicks) => _monotonicTicks += deltaTicks;

    public EdgeIoResponse HandleMessage(EdgeIoRequest request)
    {
        var command = (ClockCommand)request.CommandOrTag;
        switch (command)
        {
            case ClockCommand.Now:
                {
                    var now = _monotonicTicks;
                    _monotonicTicks += _tickIncrement;
                    var bytes = new byte[8];
                    BinaryPrimitives.WriteUInt64LittleEndian(bytes, now);
                    return EdgeIoResponse.OkScalar(now, bytes);
                }

            case ClockCommand.After:
                {
                    var target = unchecked(_monotonicTicks + request.Argument);
                    if (target < _monotonicTicks)
                    {
                        return EdgeIoResponse.Fail(ErrCodes.Overflow);
                    }

                    _monotonicTicks = target;
                    var bytes = new byte[8];
                    BinaryPrimitives.WriteUInt64LittleEndian(bytes, target);
                    return EdgeIoResponse.OkScalar(target, bytes);
                }

            default:
                return EdgeIoResponse.Fail(ErrCodes.ContractViolation);
        }
    }
}
