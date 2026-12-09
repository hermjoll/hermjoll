using Hermjoll.Network.CacheEngine.Cache;
using Hermjoll.Network.CacheEngine.Store;
using Hermjoll.Network.CacheEngine.Transport;
using Hermjoll.OS.IdentityPayments.Identity;
using Hermjoll.OS.IdentityPayments.Payments;
using Laeradr.Peripherals.Nic;
using Laeradr.Simulator.Observability;

namespace Hermjoll.OS.Integration.Tests.Cluster;

/// <summary>
/// Deterministic multi-node HermjollOS cluster connecting <c>N</c> <see cref="VirtualOsNode"/>
/// instances over a shared <see cref="VirtualSwitchBackend"/>, shared <see cref="VirtualNetworkClock"/>,
/// scriptable network partitions/heals, and zero-sleep deterministic stepping.
/// </summary>
internal sealed class VirtualOsCluster : IDisposable
{
    public const ulong BaseHwAddr = 0x0000_484F_0000_0001UL;

    private readonly List<VirtualOsNode> _nodes;
    private readonly bool _ownsSharedIdentity;
    private bool _disposed;

    public VirtualOsCluster(
        int nodeCount,
        IFaultInjector? switchFaultInjector = null,
        SigAlg flipIdentityAlgorithm = SigAlg.Ed25519,
        SigAlg bootSigningAlgorithm = SigAlg.HybridEd25519MlDsa65,
        SigAlg identitySigningAlgorithm = SigAlg.Ed25519,
        ushort nicMtu = NicConstants.DefaultMtu,
        int meshWidth = 4,
        int meshHeight = 4,
        ulong rngSeed = 0x4F53_C0DE_BEEF_4505UL,
        bool shareIdentityService = false,
        ISettlementAdapter? sharedSettlementAdapter = null,
        Func<int, VirtualOsNodeOptions, VirtualOsNodeOptions>? customizeNode = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(nodeCount, 1);

        Clock = new VirtualNetworkClock(initialMilliseconds: 10_000);
        Rng = new DeterministicNetworkRng(rngSeed);
        Switch = new VirtualSwitchBackend(switchFaultInjector);
        SharedSettlementAdapter = sharedSettlementAdapter;

        if (shareIdentityService)
        {
            SharedIdentity = new IdentityService(Clock, Rng);
            _ownsSharedIdentity = true;
            var pass = "cluster-shared-vault"u8;
            var (owner, _) = SharedIdentity.InitializeLocalVault(pass, Argon2IdParameters.FastInteractive);
            var unlock = SharedIdentity.UnlockDeviceVault(AuthFactorKind.Passphrase, pass, owner);
            if (!unlock.Succeeded)
            {
                throw new InvalidOperationException($"Failed to unlock shared cluster vault: 0x{unlock.ErrorCode:X4}.");
            }
        }

        _nodes = new List<VirtualOsNode>(nodeCount);
        for (var i = 0; i < nodeCount; i++)
        {
            var baseOpts = new VirtualOsNodeOptions(
                HwAddr: BaseHwAddr + (ulong)i,
                LinkBackend: Switch,
                NetworkClock: Clock,
                NetworkRng: Rng,
                FlipIdentityAlgorithm: flipIdentityAlgorithm,
                BootSigningAlgorithm: bootSigningAlgorithm,
                IdentitySigningAlgorithm: identitySigningAlgorithm,
                SharedIdentityService: SharedIdentity,
                SettlementAdapter: sharedSettlementAdapter,
                MeshWidth: meshWidth,
                MeshHeight: meshHeight,
                EdgeTileId: (ushort)(i % Math.Max(1, meshWidth * meshHeight)),
                NicMtu: nicMtu,
                Name: $"OsNode{i}");

            var finalOpts = customizeNode is not null ? customizeNode(i, baseOpts) : baseOpts;
            _nodes.Add(new VirtualOsNode(finalOpts));
        }
    }

    public VirtualNetworkClock Clock { get; }

    public DeterministicNetworkRng Rng { get; }

    public VirtualSwitchBackend Switch { get; }

    public IdentityService? SharedIdentity { get; }

    public ISettlementAdapter? SharedSettlementAdapter { get; }

    public IReadOnlyList<VirtualOsNode> Nodes => _nodes;

    public VirtualOsNode this[int index] => _nodes[index];

    public void ReplaceNode(int index, VirtualOsNode replacement)
    {
        ArgumentNullException.ThrowIfNull(replacement);
        _nodes[index] = replacement;
    }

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
    /// Connects all unordered pairs <c>(i, j)</c> in the cluster deterministically.
    /// </summary>
    public async Task<FlipSession[][]> ConnectFullMeshAsync()
    {
        var n = _nodes.Count;
        var sessions = new FlipSession[n][];
        for (var i = 0; i < n; i++)
        {
            sessions[i] = new FlipSession[n];
            for (var j = 0; j < n; j++)
            {
                if (i == j)
                {
                    continue;
                }

                sessions[i][j] = await ConnectAsync(i, j).ConfigureAwait(false);
            }
        }

        return sessions;
    }

    /// <summary>
    /// Deterministically awaits a cluster-driven asynchronous task while stepping switch/bus/FLIP queues.
    /// </summary>
    public async Task<T> RunWithDrainAsync<T>(Task<T> task, int maxSteps = 250, long stepMs = 20)
    {
        ArgumentNullException.ThrowIfNull(task);
        DrainCluster(() => task.IsCompleted, maxSteps: maxSteps, stepMs: stepMs);
        return await task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
    }

    public int StepCluster(long advanceMs = 15, bool stepChips = false, bool stepAudio = false)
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

            if (stepAudio && node.AudioDsp.State != Laeradr.Peripherals.Bus.DeviceState.Detached)
            {
                node.StepAudioQuantum(advanceClock: false);
                activity++;
            }

            if (stepChips && node.Chip.StepCycle(out _))
            {
                activity++;
            }
        }

        return activity;
    }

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

        if (_ownsSharedIdentity)
        {
            SharedIdentity?.Dispose();
        }
    }
}
