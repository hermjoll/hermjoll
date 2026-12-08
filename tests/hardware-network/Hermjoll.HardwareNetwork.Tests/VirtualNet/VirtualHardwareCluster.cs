using Hermjoll.Network.CacheEngine.Cache;
using Hermjoll.Network.CacheEngine.Store;
using Hermjoll.Network.CacheEngine.Transport;
using Laeradr.Peripherals.Nic;
using Laeradr.Simulator.Observability;

namespace Hermjoll.HardwareNetwork.Tests.VirtualNet;

/// <summary>
/// Deterministic multi-node virtual hardware cluster connecting <c>N</c> <see cref="VirtualHardwareNode"/>
/// machines over a shared <see cref="VirtualSwitchBackend"/> with scriptable fault injection,
/// partition/heal matrix, and zero-sleep deterministic stepping.
/// </summary>
internal sealed class VirtualHardwareCluster : IDisposable
{
    public const ulong BaseHwAddr = 0x0000_484A_0000_0001UL;

    private readonly List<VirtualHardwareNode> _nodes;
    private bool _disposed;

    public VirtualHardwareCluster(
        int nodeCount,
        IFaultInjector? switchFaultInjector = null,
        SigAlg identityAlgorithm = SigAlg.Ed25519,
        FlipPeerConfig? flipConfig = null,
        TieredCacheConfig? cacheConfig = null,
        ushort nicMtu = NicConstants.DefaultMtu,
        ulong rngSeed = 0x51A7_C0DE_BEEF_1234UL,
        Func<int, IContentStore?>? customStoreFactory = null,
        Func<int, IStorageQuotaPolicy?>? quotaPolicyFactory = null,
        Func<int, SigAlg>? identityAlgorithmFactory = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(nodeCount, 1);

        Clock = new VirtualNetworkClock();
        Rng = new DeterministicNetworkRng(rngSeed);
        Switch = new VirtualSwitchBackend(switchFaultInjector);
        _nodes = new List<VirtualHardwareNode>(nodeCount);

        for (var i = 0; i < nodeCount; i++)
        {
            var hwAddr = BaseHwAddr + (ulong)i;
            var alg = identityAlgorithmFactory is not null ? identityAlgorithmFactory(i) : identityAlgorithm;
            var node = new VirtualHardwareNode(new VirtualHardwareNodeOptions(
                HwAddr: hwAddr,
                LinkBackend: Switch,
                NetworkClock: Clock,
                NetworkRng: Rng,
                FaultInjector: null,
                IdentityAlgorithm: alg,
                FlipConfig: flipConfig,
                CacheConfig: cacheConfig,
                CustomStore: customStoreFactory?.Invoke(i),
                QuotaPolicy: quotaPolicyFactory?.Invoke(i),
                EdgeTileId: (ushort)i,
                NicMtu: nicMtu,
                Name: $"Node{i}"));
            _nodes.Add(node);
        }
    }

    public VirtualNetworkClock Clock { get; }

    public DeterministicNetworkRng Rng { get; }

    public VirtualSwitchBackend Switch { get; }

    public IReadOnlyList<VirtualHardwareNode> Nodes => _nodes;

    public VirtualHardwareNode this[int index] => _nodes[index];

    public void Partition(IEnumerable<int> groupA, IEnumerable<int> groupB)
    {
        ArgumentNullException.ThrowIfNull(groupA);
        ArgumentNullException.ThrowIfNull(groupB);
        Switch.Partition(
            groupA.Select(i => _nodes[i].HwAddr),
            groupB.Select(i => _nodes[i].HwAddr));
    }

    public void Heal() => Switch.Heal();

    public async Task<FlipSession> ConnectAsync(int fromIndex, int toIndex, SuiteId? suiteOverride = null)
    {
        var connectTask = _nodes[fromIndex].FlipNode.ConnectAsync(_nodes[toIndex].L2Endpoint, suiteOverride);
        DrainCluster(() => connectTask.IsCompleted, maxSteps: 200, stepMs: 25);
        return await connectTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
    }

    /// <summary>
    /// Advances the entire simulated cluster deterministically by one step:
    /// advances network and hardware clocks, delivers due <see cref="VirtualSwitchBackend"/> frames,
    /// advances delayed <see cref="Laeradr.Peripherals.Bus.PeripheralBus"/> commands,
    /// drives <see cref="FlipPeerNode.Tick"/> timers, and optionally steps each <see cref="Laeradr.Simulator.ChipSimulator"/>.
    /// </summary>
    public int StepCluster(long advanceMs = 15, bool stepChips = false)
    {
        if (advanceMs > 0)
        {
            Clock.AdvanceMilliseconds(advanceMs);
        }

        var activity = Switch.StepSwitch();

        for (var i = 0; i < _nodes.Count; i++)
        {
            var node = _nodes[i];
            if (advanceMs > 0)
            {
                node.Bus.Clock.Advance((ulong)advanceMs);
            }

            activity += node.Bus.AdvanceDelayedCommands();
            node.FlipNode.Tick();

            if (stepChips && node.Chip.StepCycle(out _))
            {
                activity++;
            }
        }

        return activity;
    }

    /// <summary>
    /// Deterministically pumps the cluster until <paramref name="stopWhen"/> returns true or the
    /// switch/bus queues settle (zero real-time sleeps).
    /// </summary>
    public int DrainCluster(
        Func<bool>? stopWhen = null,
        int maxSteps = 250,
        long stepMs = 25,
        bool flushPendingAtEnd = true)
    {
        var totalSteps = 0;
        for (var step = 0; step < maxSteps; step++)
        {
            if (stopWhen is not null && stopWhen())
            {
                return totalSteps;
            }

            var activity = StepCluster(stepMs);
            totalSteps++;

            if (stopWhen is not null && stopWhen())
            {
                return totalSteps;
            }

            if (flushPendingAtEnd && activity == 0 && Switch.PendingDelayedCount > 0)
            {
                Switch.FlushPending();
            }
            else if (stopWhen is null && activity == 0 && Switch.PendingDelayedCount == 0)
            {
                var anyDelayedBus = false;
                for (var i = 0; i < _nodes.Count; i++)
                {
                    if (_nodes[i].Bus.PendingDelayedCommandCount > 0)
                    {
                        anyDelayedBus = true;
                        break;
                    }
                }

                if (!anyDelayedBus)
                {
                    break;
                }
            }
        }

        return totalSteps;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        for (var i = 0; i < _nodes.Count; i++)
        {
            _nodes[i].Dispose();
        }
    }
}
