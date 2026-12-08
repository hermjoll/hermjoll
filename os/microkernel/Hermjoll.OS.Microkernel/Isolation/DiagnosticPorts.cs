using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using Hermjoll.Network.CacheEngine.Store;
using Hermjoll.OS.Microkernel.Boot;
using Hermjoll.OS.Microkernel.Capabilities;
using Laeradr.Isa.Codec;
using Laeradr.Isa.Model;
using Laeradr.Isa.Validator;

namespace Hermjoll.OS.Microkernel.Isolation;

/// <summary>
/// Structured severity level for LogStream entries.
/// </summary>
public enum LogSeverity
{
    Trace = 0,
    Debug = 1,
    Info = 2,
    Warning = 3,
    Error = 4,
    Critical = 5,
}

/// <summary>
/// One structured timestamped log entry emitted by a compartment's LogStream.
/// </summary>
public sealed record LogEntry(
    ulong ClockTicks,
    LogSeverity Severity,
    ushort TopicId,
    string PayloadUtf8,
    int EncodedBytes);

/// <summary>
/// Thread-safe bounded ring-buffer LogStream with saturating credit-gated Subscribe push delivery
/// and accurate drop accounting (SPEC-HERMJOLLOS-MICROKERNEL-ABI Section 4.3).
/// Invokes subscriber callbacks strictly OUTSIDE locks to avoid reentrancy deadlocks.
/// </summary>
[SuppressMessage("Naming", "CA1711:Identifiers should not have incorrect suffix", Justification = "Matches normative SPEC-HERMJOLLOS-MICROKERNEL-ABI LogStream name.")]
public sealed class LogStream
{
    public const int DefaultRingCapacityBytes = 65536;
    private const int EntryHeaderBytes = 12;

    private readonly Lock _gate = new();
    private readonly Queue<LogEntry> _ring = new();
    private int _usedBytes;
    private ulong _nextSubscriptionId = 1;
    private ulong _activeSubscriptionId;
    private uint _credits;
    private Action<LogEntry>? _subscriberCallback;
    private ulong _totalAppendedCount;
    private ulong _totalDeliveredCount;
    private ulong _droppedCount;

    public LogStream(int ringCapacityBytes = DefaultRingCapacityBytes)
    {
        RingCapacityBytes = Math.Max(0, ringCapacityBytes);
    }

    public int RingCapacityBytes { get; }

    public int UsedBytes
    {
        get
        {
            lock (_gate)
            {
                return _usedBytes;
            }
        }
    }

    public int BufferedCount
    {
        get
        {
            lock (_gate)
            {
                return _ring.Count;
            }
        }
    }

    public ulong TotalAppendedCount
    {
        get
        {
            lock (_gate)
            {
                return _totalAppendedCount;
            }
        }
    }

    public ulong TotalDeliveredCount
    {
        get
        {
            lock (_gate)
            {
                return _totalDeliveredCount;
            }
        }
    }

    public ulong DroppedCount
    {
        get
        {
            lock (_gate)
            {
                return _droppedCount;
            }
        }
    }

    public uint AvailableCredits
    {
        get
        {
            lock (_gate)
            {
                return _credits;
            }
        }
    }

    public bool IsSubscribed
    {
        get
        {
            lock (_gate)
            {
                return _activeSubscriptionId != 0;
            }
        }
    }

    public ulong Subscribe(uint initialCredits, Action<LogEntry> onPush)
    {
        ArgumentNullException.ThrowIfNull(onPush);

        ulong subId;
        List<LogEntry>? toDeliver;
        lock (_gate)
        {
            subId = _nextSubscriptionId++;
            _activeSubscriptionId = subId;
            _credits = initialCredits;
            _subscriberCallback = onPush;
            toDeliver = DrainForDeliveryLocked();
        }

        DeliverOutsideLock(toDeliver, onPush);
        return subId;
    }

    public bool GrantCredits(ulong subscriptionId, uint additionalCredits)
    {
        List<LogEntry>? toDeliver;
        Action<LogEntry>? callback;
        lock (_gate)
        {
            if (_activeSubscriptionId == 0 || _activeSubscriptionId != subscriptionId)
            {
                return false;
            }

            // Saturate credit addition so untrusted/repeated grants can never throw OverflowException.
            _credits = uint.MaxValue - _credits < additionalCredits
                ? uint.MaxValue
                : _credits + additionalCredits;
            callback = _subscriberCallback;
            toDeliver = DrainForDeliveryLocked();
        }

        DeliverOutsideLock(toDeliver, callback);
        return true;
    }

    public bool Unsubscribe(ulong subscriptionId)
    {
        lock (_gate)
        {
            if (_activeSubscriptionId == 0 || _activeSubscriptionId != subscriptionId)
            {
                return false;
            }

            _activeSubscriptionId = 0;
            _credits = 0;
            _subscriberCallback = null;
            return true;
        }
    }

    /// <summary>
    /// Appends a log entry in O(1) amortized time without ever stalling the producing compartment.
    /// </summary>
    public void Append(ulong clockTicks, LogSeverity severity, ushort topicId, string message)
    {
        ArgumentNullException.ThrowIfNull(message);

        var encodedBytes = EntryHeaderBytes + Encoding.UTF8.GetByteCount(message);
        var entry = new LogEntry(clockTicks, severity, topicId, message, encodedBytes);

        LogEntry? directPush = null;
        List<LogEntry>? toDeliver = null;
        Action<LogEntry>? callback = null;

        lock (_gate)
        {
            _totalAppendedCount++;

            if (_activeSubscriptionId != 0 && _credits > 0 && _ring.Count == 0 && _subscriberCallback is not null)
            {
                _credits--;
                _totalDeliveredCount++;
                directPush = entry;
                callback = _subscriberCallback;
            }
            else if (encodedBytes > RingCapacityBytes)
            {
                // Single entry larger than entire ring buffer cannot be buffered -> count as dropped.
                _droppedCount++;
            }
            else
            {
                while (_usedBytes + encodedBytes > RingCapacityBytes && _ring.Count > 0)
                {
                    var evicted = _ring.Dequeue();
                    _usedBytes -= evicted.EncodedBytes;
                    _droppedCount++;
                }

                _ring.Enqueue(entry);
                _usedBytes += encodedBytes;
                callback = _subscriberCallback;
                toDeliver = DrainForDeliveryLocked();
            }
        }

        if (directPush is not null && callback is not null)
        {
            callback(directPush);
        }
        else
        {
            DeliverOutsideLock(toDeliver, callback);
        }
    }

    public IReadOnlyList<LogEntry> ReadSnapshot()
    {
        lock (_gate)
        {
            return _ring.ToArray();
        }
    }

    private List<LogEntry>? DrainForDeliveryLocked()
    {
        if (_activeSubscriptionId == 0 || _subscriberCallback is null || _credits == 0 || _ring.Count == 0)
        {
            return null;
        }

        var batch = new List<LogEntry>((int)Math.Min(_credits, (uint)_ring.Count));
        while (_credits > 0 && _ring.Count > 0)
        {
            var entry = _ring.Dequeue();
            _usedBytes -= entry.EncodedBytes;
            _credits--;
            _totalDeliveredCount++;
            batch.Add(entry);
        }

        return batch;
    }

    private static void DeliverOutsideLock(List<LogEntry>? batch, Action<LogEntry>? callback)
    {
        if (batch is null || callback is null)
        {
            return;
        }

        for (var i = 0; i < batch.Count; i++)
        {
            callback(batch[i]);
        }
    }
}

/// <summary>
/// Read-only runtime resource and execution profile returned by InspectPort.
/// </summary>
public sealed record CompartmentProfile(
    ulong CompartmentId,
    uint Generation,
    CompartmentState State,
    ulong TotalStepsExecuted,
    ulong EpochStepsRemaining,
    uint UsedNodeSlots,
    ulong UsedBufferBytes,
    int ActiveActorCount,
    int QueuedMailboxMessages,
    uint Revision);

/// <summary>
/// Strictly read-only diagnostic port returning code hash, actors, memory/step profile,
/// and zero-secret CapDescriptor inventory (SPEC-HERMJOLLOS-MICROKERNEL-ABI Section 4.3).
/// </summary>
public sealed class InspectPort
{
    private readonly Compartment _compartment;

    internal InspectPort(Compartment compartment)
    {
        _compartment = compartment;
    }

    [SuppressMessage("Design", "CA1024:Use properties where appropriate", Justification = "Matches normative SPEC-HERMJOLLOS-MICROKERNEL-ABI InspectPort.GetCodeBundleHash RPC query.")]
    public ContentHash GetCodeBundleHash() => _compartment.CodeBundleHash;

    public IReadOnlyList<uint> ListActors() => _compartment.ActorIds.ToArray();

    [SuppressMessage("Design", "CA1024:Use properties where appropriate", Justification = "Matches normative SPEC-HERMJOLLOS-MICROKERNEL-ABI InspectPort.GetMemoryAndStepProfile RPC query.")]
    public CompartmentProfile GetMemoryAndStepProfile() => new(
        _compartment.Id,
        _compartment.Generation,
        _compartment.State,
        _compartment.TotalStepsExecuted,
        _compartment.Budget.EpochStepsRemaining,
        _compartment.Budget.LocalUsedNodeSlots,
        _compartment.Budget.LocalUsedBufferBytes,
        _compartment.ActorIds.Count,
        _compartment.MailboxCount,
        _compartment.Revision);

    /// <summary>
    /// Returns truthful CapDescriptor metadata for all live capabilities in this compartment,
    /// exposing ZERO secrets, target actor IDs, AEAD keys, or raw signatures.
    /// </summary>
    public ImmutableArray<CapDescriptor> ReadCapabilityInventory() =>
        _compartment.Capabilities.ReadInventory();

    public ContentHash GetReplayCheckpointHash()
    {
        Span<byte> buf = stackalloc byte[80];
        BinaryPrimitives.WriteUInt64LittleEndian(buf[0..8], _compartment.Id);
        BinaryPrimitives.WriteUInt32LittleEndian(buf[8..12], _compartment.Generation);
        buf[12] = (byte)_compartment.State;
        BinaryPrimitives.WriteUInt32LittleEndian(buf[16..20], _compartment.Revision);
        BinaryPrimitives.WriteUInt64LittleEndian(buf[20..28], _compartment.TotalStepsExecuted);
        BinaryPrimitives.WriteUInt64LittleEndian(buf[28..36], _compartment.Budget.EpochStepsRemaining);
        BinaryPrimitives.WriteUInt32LittleEndian(buf[36..40], _compartment.Budget.LocalUsedNodeSlots);
        BinaryPrimitives.WriteUInt64LittleEndian(buf[40..48], _compartment.Budget.LocalUsedBufferBytes);
        _compartment.CodeBundleHash.WriteTo(buf[48..80]);

        Span<byte> digest = stackalloc byte[ContentHash.ByteLength];
        SHA256.HashData(buf, digest);
        return ContentHash.FromBytes(digest);
    }
}

/// <summary>
/// Immutable version history record for atomic CodeUpgrade and 1-step RollbackCode.
/// </summary>
public sealed record CodeVersionRecord(
    ContentHash CodeBundleHash,
    uint EntryTemplateIndex,
    LaeradrContainer Container,
    uint Revision);

/// <summary>
/// Result of an atomic CodeUpgrade or RollbackCode operation.
/// </summary>
public sealed record CodeUpgradeResult(
    ContentHash PreviousCodeBundleHash,
    ContentHash CurrentCodeBundleHash,
    uint Revision);

/// <summary>
/// Capability-gated live code upgrade and 1-step rollback port backed by content-addressed
/// CodeBundles validated via ContentHash + LbcCodec + IsaValidator and MaxNodeSlots quota checks
/// (SPEC-HERMJOLLOS-MICROKERNEL-ABI Section 4.3).
/// </summary>
public sealed class CodeUpgradePort
{
    private readonly Compartment _compartment;
    private readonly IContentStore _contentStore;
    private readonly Stack<CodeVersionRecord> _history = new();

    internal CodeUpgradePort(Compartment compartment, IContentStore contentStore)
    {
        _compartment = compartment;
        _contentStore = contentStore;
    }

    public int RollbackDepth => _history.Count;

    public KernelResult<CodeUpgradeResult> UpgradeCode(
        ContentHash newCodeBundleHash,
        uint entryTemplateIndex,
        bool preserveStateCheckpoint)
    {
        if (_compartment.State == CompartmentState.Terminated)
        {
            return KernelResult.Fail<CodeUpgradeResult>(KernelErrorCodes.CompartmentNotFound);
        }

        if (_compartment.State is CompartmentState.Frozen or CompartmentState.FrozenFault)
        {
            return KernelResult.Fail<CodeUpgradeResult>(KernelErrorCodes.CompartmentFrozen);
        }

        var validated = LoadAndValidateCodeBundle(_contentStore, newCodeBundleHash, entryTemplateIndex);
        if (!validated.Succeeded)
        {
            return KernelResult.Fail<CodeUpgradeResult>(validated.ErrorCode);
        }

        var prevHash = _compartment.CodeBundleHash;
        var prevRecord = new CodeVersionRecord(
            _compartment.CodeBundleHash,
            _compartment.EntryTemplateIndex,
            _compartment.Container,
            _compartment.Revision);

        var swapErr = _compartment.TryApplyCodeSwap(newCodeBundleHash, entryTemplateIndex, validated.Value!, preserveStateCheckpoint);
        if (swapErr != KernelErrorCodes.None)
        {
            return KernelResult.Fail<CodeUpgradeResult>(swapErr);
        }

        _history.Push(prevRecord);
        return KernelResult.Ok(new CodeUpgradeResult(
            prevHash,
            _compartment.CodeBundleHash,
            _compartment.Revision));
    }

    public KernelResult<CodeUpgradeResult> RollbackCode()
    {
        if (_compartment.State == CompartmentState.Terminated)
        {
            return KernelResult.Fail<CodeUpgradeResult>(KernelErrorCodes.CompartmentNotFound);
        }

        if (_compartment.State is CompartmentState.Frozen or CompartmentState.FrozenFault)
        {
            return KernelResult.Fail<CodeUpgradeResult>(KernelErrorCodes.CompartmentFrozen);
        }

        if (_history.Count == 0)
        {
            return KernelResult.Fail<CodeUpgradeResult>(KernelErrorCodes.InvalidCodeBundle);
        }

        var prev = _history.Peek();
        var replacedHash = _compartment.CodeBundleHash;
        var swapErr = _compartment.TryApplyCodeSwap(prev.CodeBundleHash, prev.EntryTemplateIndex, prev.Container, preserveStateCheckpoint: true);
        if (swapErr != KernelErrorCodes.None)
        {
            return KernelResult.Fail<CodeUpgradeResult>(swapErr);
        }

        _history.Pop();
        return KernelResult.Ok(new CodeUpgradeResult(
            replacedHash,
            _compartment.CodeBundleHash,
            _compartment.Revision));
    }

    internal static KernelResult<LaeradrContainer> LoadAndValidateCodeBundle(
        IContentStore contentStore,
        ContentHash codeBundleHash,
        uint entryTemplateIndex)
    {
        if (!contentStore.TryGet(codeBundleHash, out var obj) || obj.Header.Kind != ObjectKind.CodeBundle || obj.IsEncrypted)
        {
            return KernelResult.Fail<LaeradrContainer>(KernelErrorCodes.InvalidCodeBundle);
        }

        // Unconditionally verify envelope ContentHash matches requested hash (fail-closed against store tampering).
        if (HermjollObjectCodec.ComputeHash(obj.RawEnvelope.Span) != codeBundleHash)
        {
            return KernelResult.Fail<LaeradrContainer>(KernelErrorCodes.InvalidCodeBundle);
        }

        var decoded = LbcCodec.Decode(obj.Payload.Span);
        if (!decoded.IsSuccess || decoded.Value is null)
        {
            return KernelResult.Fail<LaeradrContainer>(KernelErrorCodes.InvalidCodeBundle);
        }

        var validated = IsaValidator.Validate(decoded.Value, ValidationOptions.Default);
        if (!validated.IsSuccess)
        {
            return KernelResult.Fail<LaeradrContainer>(KernelErrorCodes.InvalidCodeBundle);
        }

        if (entryTemplateIndex >= (uint)decoded.Value.Templates.Length)
        {
            return KernelResult.Fail<LaeradrContainer>(KernelErrorCodes.InvalidCodeBundle);
        }

        return KernelResult.Ok(decoded.Value);
    }
}
