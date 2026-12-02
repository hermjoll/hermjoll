namespace Laeradr.Simulator.Observability;

/// <summary>
/// First-class deterministic fault-injection hooks for testing resilience, capability confinement,
/// networking, and orthogonal persistence recovery.
/// </summary>
public interface IFaultInjector
{
    bool ShouldDropFrame(ushort sourceTileId, ushort targetTileId, ulong messageSequence);

    bool ShouldReorderFrame(ushort sourceTileId, ushort targetTileId, ulong messageSequence);

    int GetIoDelaySteps(ushort edgeTileId, ulong requestSequence);

    bool ShouldFailIo(ushort edgeTileId, ulong requestSequence, out ushort errorCode);

    bool IsTilePoweredOff(ushort tileId, ulong globalStep);
}

/// <summary>
/// Default zero-fault injector used for normal simulation runs.
/// </summary>
public sealed class NullFaultInjector : IFaultInjector
{
    public static NullFaultInjector Instance { get; } = new();

    private NullFaultInjector()
    {
    }

    public bool ShouldDropFrame(ushort sourceTileId, ushort targetTileId, ulong messageSequence) => false;

    public bool ShouldReorderFrame(ushort sourceTileId, ushort targetTileId, ulong messageSequence) => false;

    public int GetIoDelaySteps(ushort edgeTileId, ulong requestSequence) => 0;

    public bool ShouldFailIo(ushort edgeTileId, ulong requestSequence, out ushort errorCode)
    {
        errorCode = 0;
        return false;
    }

    public bool IsTilePoweredOff(ushort tileId, ulong globalStep) => false;
}

/// <summary>
/// Scriptable deterministic fault injector for unit and integration tests.
/// </summary>
public sealed class DeterministicFaultInjector : IFaultInjector
{
    private readonly HashSet<ulong> _droppedSequences = [];
    private readonly HashSet<ulong> _reorderedSequences = [];
    private readonly Dictionary<(ushort EdgeTileId, ulong ReqSeq), int> _ioDelays = [];
    private readonly Dictionary<(ushort EdgeTileId, ulong ReqSeq), ushort> _ioFailures = [];
    private readonly Dictionary<ushort, ulong> _tilePowerLossAtStep = [];

    public ulong DroppedFrameCount { get; private set; }

    public ulong ReorderedFrameCount { get; private set; }

    public ulong FailedIoCount { get; private set; }

    public ulong DelayedIoCount { get; private set; }

    public void DropFrameSequence(ulong messageSequence) => _droppedSequences.Add(messageSequence);

    public void ReorderFrameSequence(ulong messageSequence) => _reorderedSequences.Add(messageSequence);

    public void DelayIo(ushort edgeTileId, ulong requestSequence, int delaySteps)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(delaySteps);
        _ioDelays[(edgeTileId, requestSequence)] = delaySteps;
    }

    public void FailIo(ushort edgeTileId, ulong requestSequence, ushort errorCode) =>
        _ioFailures[(edgeTileId, requestSequence)] = errorCode;

    public void PowerOffTileAtStep(ushort tileId, ulong globalStep) =>
        _tilePowerLossAtStep[tileId] = globalStep;

    public void RestoreTilePower(ushort tileId) =>
        _tilePowerLossAtStep.Remove(tileId);

    public bool ShouldDropFrame(ushort sourceTileId, ushort targetTileId, ulong messageSequence)
    {
        if (_droppedSequences.Contains(messageSequence))
        {
            DroppedFrameCount++;
            return true;
        }

        return false;
    }

    public bool ShouldReorderFrame(ushort sourceTileId, ushort targetTileId, ulong messageSequence)
    {
        if (_reorderedSequences.Remove(messageSequence))
        {
            ReorderedFrameCount++;
            return true;
        }

        return false;
    }

    public int GetIoDelaySteps(ushort edgeTileId, ulong requestSequence)
    {
        if (_ioDelays.Remove((edgeTileId, requestSequence), out var delay) && delay > 0)
        {
            DelayedIoCount++;
            return delay;
        }

        return 0;
    }

    public bool ShouldFailIo(ushort edgeTileId, ulong requestSequence, out ushort errorCode)
    {
        if (_ioFailures.TryGetValue((edgeTileId, requestSequence), out errorCode))
        {
            FailedIoCount++;
            return true;
        }

        errorCode = 0;
        return false;
    }

    public bool IsTilePoweredOff(ushort tileId, ulong globalStep) =>
        _tilePowerLossAtStep.TryGetValue(tileId, out var failStep) && globalStep >= failStep;
}
