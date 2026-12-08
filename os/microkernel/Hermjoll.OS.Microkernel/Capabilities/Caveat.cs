using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace Hermjoll.OS.Microkernel.Capabilities;

/// <summary>
/// Standardized composable caveat kinds per SPEC-HERMJOLLOS-CAPABILITY-MODEL Section 3.
/// </summary>
[SuppressMessage("Design", "CA1027:Mark enums with FlagsAttribute", Justification = "CaveatKind is a discrete wire discriminator with ServiceCustomBase = 0x8000 per spec.")]
public enum CaveatKind
{
    None = 0x0000,
    NotAfter = 0x0001,
    MaxUses = 0x0002,
    RateLimit = 0x0003,
    QuotaBytes = 0x0004,
    NamespacePrefix = 0x0005,
    MethodAllowlist = 0x0006,
    BudgetCap = 0x0007,
    DisplayRegion = 0x0008,
    ServiceCustomBase = 0x8000,
}

/// <summary>
/// Rectangular display/compositor sub-region for DisplayRegion caveats.
/// </summary>
public readonly record struct DisplayRect(uint X, uint Y, uint Width, uint Height)
{
    public bool Contains(DisplayRect inner)
    {
        if (inner.X < X || inner.Y < Y)
        {
            return false;
        }

        var outerRight = (ulong)X + Width;
        var outerBottom = (ulong)Y + Height;
        var innerRight = (ulong)inner.X + inner.Width;
        var innerBottom = (ulong)inner.Y + inner.Height;
        return innerRight <= outerRight && innerBottom <= outerBottom;
    }
}

/// <summary>
/// Contextual parameters supplied when evaluating a capability caveat chain.
/// </summary>
public readonly record struct CaveatEvaluationContext(
    ulong ClockTicks,
    ulong CommandOpcode = 0,
    ulong TransferBytes = 0,
    string? NamespacePath = null,
    uint CurrencyId = 0,
    ulong SpendMicrounits = 0,
    DisplayRect? TargetDisplayRegion = null,
    Func<Caveat, CaveatEvaluationContext, ushort>? CustomCaveatEvaluator = null);

/// <summary>
/// Thread-safe mutable per-capability stateful counters enforced by caretakers and target services
/// for MaxUses, RateLimit, QuotaBytes, and BudgetCap caveats. Supports atomic two-phase prepare/commit.
/// </summary>
public sealed class CaveatEnforcementState
{
    private static long _nextId;
    private readonly Lock _gate = new();
    private readonly Dictionary<int, ulong> _remainingUsesByCaveat = [];
    private readonly Dictionary<int, (ulong WindowStartTicks, uint OpsInWindow)> _rateWindowsByCaveat = [];
    private readonly Dictionary<int, ulong> _bytesUsedByCaveat = [];
    private readonly Dictionary<int, ulong> _budgetSpentByCaveat = [];

    public CaveatEnforcementState()
    {
        Id = Interlocked.Increment(ref _nextId);
    }

    internal long Id { get; }

    internal Lock SyncRoot => _gate;

    internal ushort CheckAndPrepareUnlocked(
        int caveatIndex,
        Caveat caveat,
        in CaveatEvaluationContext context,
        out PendingStateUpdate? pendingUpdate)
    {
        pendingUpdate = null;

        switch (caveat.Kind)
        {
            case CaveatKind.MaxUses:
                {
                    var remaining = _remainingUsesByCaveat.TryGetValue(caveatIndex, out var current)
                        ? current
                        : caveat.MaxUses;
                    if (remaining == 0)
                    {
                        return CapErrorCodes.Exhausted;
                    }

                    pendingUpdate = new PendingStateUpdate(caveatIndex, CaveatKind.MaxUses, remaining - 1, 0, 0);
                    return CapErrorCodes.None;
                }

            case CaveatKind.RateLimit:
                {
                    if (caveat.RateLimitMaxOps == 0 || caveat.RateLimitWindowTicks == 0)
                    {
                        return CapErrorCodes.RateLimited;
                    }

                    var (windowStart, ops) = _rateWindowsByCaveat.TryGetValue(caveatIndex, out var window)
                        ? window
                        : (context.ClockTicks, 0u);

                    if (context.ClockTicks >= windowStart && context.ClockTicks - windowStart >= caveat.RateLimitWindowTicks)
                    {
                        windowStart = context.ClockTicks;
                        ops = 0;
                    }

                    if (ops >= caveat.RateLimitMaxOps)
                    {
                        return CapErrorCodes.RateLimited;
                    }

                    pendingUpdate = new PendingStateUpdate(caveatIndex, CaveatKind.RateLimit, windowStart, ops + 1, 0);
                    return CapErrorCodes.None;
                }

            case CaveatKind.QuotaBytes:
                {
                    var used = _bytesUsedByCaveat.GetValueOrDefault(caveatIndex);
                    if (context.TransferBytes > caveat.QuotaBytes || used > caveat.QuotaBytes - context.TransferBytes)
                    {
                        return CapErrorCodes.QuotaExceeded;
                    }

                    pendingUpdate = new PendingStateUpdate(caveatIndex, CaveatKind.QuotaBytes, used + context.TransferBytes, 0, 0);
                    return CapErrorCodes.None;
                }

            case CaveatKind.BudgetCap:
                {
                    if (context.SpendMicrounits == 0)
                    {
                        return CapErrorCodes.None;
                    }

                    if (context.CurrencyId != caveat.BudgetCurrencyId)
                    {
                        return CapErrorCodes.ScopeViolation;
                    }

                    var spent = _budgetSpentByCaveat.GetValueOrDefault(caveatIndex);
                    if (context.SpendMicrounits > caveat.BudgetMaxMicrounits || spent > caveat.BudgetMaxMicrounits - context.SpendMicrounits)
                    {
                        return CapErrorCodes.QuotaExceeded;
                    }

                    pendingUpdate = new PendingStateUpdate(caveatIndex, CaveatKind.BudgetCap, spent + context.SpendMicrounits, 0, 0);
                    return CapErrorCodes.None;
                }

            default:
                return CapErrorCodes.None;
        }
    }

    internal void CommitUnlocked(in PendingStateUpdate update)
    {
        switch (update.Kind)
        {
            case CaveatKind.MaxUses:
                _remainingUsesByCaveat[update.CaveatIndex] = update.ValueU64;
                break;
            case CaveatKind.RateLimit:
                _rateWindowsByCaveat[update.CaveatIndex] = (update.ValueU64, update.ValueU32);
                break;
            case CaveatKind.QuotaBytes:
                _bytesUsedByCaveat[update.CaveatIndex] = update.ValueU64;
                break;
            case CaveatKind.BudgetCap:
                _budgetSpentByCaveat[update.CaveatIndex] = update.ValueU64;
                break;
        }
    }

    internal readonly record struct PendingStateUpdate(
        int CaveatIndex,
        CaveatKind Kind,
        ulong ValueU64,
        uint ValueU32,
        ulong AuxU64);
}

/// <summary>
/// Immutable, composable, binary-serializable capability caveat: (kind: u16, length: u16, body[length]).
/// Evaluates strictly conjunctively (AND) and fails closed on unknown CaveatKind values.
/// </summary>
public sealed class Caveat : IEquatable<Caveat>
{
    public const int HeaderSize = 4;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly byte[] _body;
    private readonly ulong[]? _methodAllowlist;

    private Caveat(ushort rawKind, byte[] body, ulong[]? methodAllowlist = null)
    {
        RawKind = rawKind;
        _body = body;
        _methodAllowlist = methodAllowlist;
    }

    public ushort RawKind { get; }

    public CaveatKind Kind => (CaveatKind)RawKind;

    public bool IsKnownStandardKind => RawKind is >= (ushort)CaveatKind.NotAfter and <= (ushort)CaveatKind.DisplayRegion;

    public bool IsServiceCustomKind => RawKind >= (ushort)CaveatKind.ServiceCustomBase;

    public ReadOnlyMemory<byte> Body => _body;

    public int EncodedLength => HeaderSize + _body.Length;

    public ulong NotAfterTicks => Kind == CaveatKind.NotAfter
        ? BinaryPrimitives.ReadUInt64LittleEndian(_body)
        : 0;

    public ulong MaxUses => Kind == CaveatKind.MaxUses
        ? BinaryPrimitives.ReadUInt64LittleEndian(_body)
        : 0;

    public uint RateLimitMaxOps => Kind == CaveatKind.RateLimit
        ? BinaryPrimitives.ReadUInt32LittleEndian(_body.AsSpan(0, 4))
        : 0;

    public ulong RateLimitWindowTicks => Kind == CaveatKind.RateLimit
        ? BinaryPrimitives.ReadUInt64LittleEndian(_body.AsSpan(4, 8))
        : 0;

    public ulong QuotaBytes => Kind == CaveatKind.QuotaBytes
        ? BinaryPrimitives.ReadUInt64LittleEndian(_body)
        : 0;

    public string NamespacePrefix => Kind == CaveatKind.NamespacePrefix
        ? StrictUtf8.GetString(_body)
        : string.Empty;

    public ReadOnlySpan<ulong> MethodAllowlist => _methodAllowlist is null ? ReadOnlySpan<ulong>.Empty : _methodAllowlist;

    public uint BudgetCurrencyId => Kind == CaveatKind.BudgetCap
        ? BinaryPrimitives.ReadUInt32LittleEndian(_body.AsSpan(0, 4))
        : 0;

    public ulong BudgetMaxMicrounits => Kind == CaveatKind.BudgetCap
        ? BinaryPrimitives.ReadUInt64LittleEndian(_body.AsSpan(4, 8))
        : 0;

    public DisplayRect DisplayRegion => Kind == CaveatKind.DisplayRegion
        ? new DisplayRect(
            BinaryPrimitives.ReadUInt32LittleEndian(_body.AsSpan(0, 4)),
            BinaryPrimitives.ReadUInt32LittleEndian(_body.AsSpan(4, 4)),
            BinaryPrimitives.ReadUInt32LittleEndian(_body.AsSpan(8, 4)),
            BinaryPrimitives.ReadUInt32LittleEndian(_body.AsSpan(12, 4)))
        : default;

    public static Caveat CreateNotAfter(ulong deadlineTicks)
    {
        var body = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(body, deadlineTicks);
        return new Caveat((ushort)CaveatKind.NotAfter, body);
    }

    public static Caveat CreateMaxUses(ulong remainingUses)
    {
        var body = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(body, remainingUses);
        return new Caveat((ushort)CaveatKind.MaxUses, body);
    }

    public static Caveat CreateRateLimit(uint maxOps, ulong windowTicks)
    {
        var body = new byte[12];
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(0, 4), maxOps);
        BinaryPrimitives.WriteUInt64LittleEndian(body.AsSpan(4, 8), windowTicks);
        return new Caveat((ushort)CaveatKind.RateLimit, body);
    }

    public static Caveat CreateQuotaBytes(ulong maxBytes)
    {
        var body = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(body, maxBytes);
        return new Caveat((ushort)CaveatKind.QuotaBytes, body);
    }

    public static Caveat CreateNamespacePrefix(string prefix)
    {
        ArgumentNullException.ThrowIfNull(prefix);
        var body = StrictUtf8.GetBytes(prefix);
        if (body.Length > ushort.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(prefix), "NamespacePrefix exceeds 65535 UTF-8 bytes.");
        }

        return new Caveat((ushort)CaveatKind.NamespacePrefix, body);
    }

    public static Caveat CreateMethodAllowlist(ReadOnlySpan<ulong> opcodes)
    {
        if (opcodes.Length > (ushort.MaxValue - 2) / 8)
        {
            throw new ArgumentOutOfRangeException(nameof(opcodes), "MethodAllowlist exceeds maximum encoded caveat size.");
        }

        var sorted = opcodes.ToArray();
        Array.Sort(sorted);

        var body = new byte[2 + (sorted.Length * 8)];
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(0, 2), (ushort)sorted.Length);
        for (var i = 0; i < sorted.Length; i++)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(body.AsSpan(2 + (i * 8), 8), sorted[i]);
        }

        return new Caveat((ushort)CaveatKind.MethodAllowlist, body, sorted);
    }

    public static Caveat CreateBudgetCap(uint currencyId, ulong maxMicrounits)
    {
        var body = new byte[12];
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(0, 4), currencyId);
        BinaryPrimitives.WriteUInt64LittleEndian(body.AsSpan(4, 8), maxMicrounits);
        return new Caveat((ushort)CaveatKind.BudgetCap, body);
    }

    public static Caveat CreateDisplayRegion(uint x, uint y, uint width, uint height)
    {
        var body = new byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(0, 4), x);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(4, 4), y);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(8, 4), width);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(12, 4), height);
        return new Caveat((ushort)CaveatKind.DisplayRegion, body);
    }

    /// <summary>
    /// Creates a raw caveat for service-custom extensions (0x8000..0xFFFF) or unknown kind negative testing.
    /// Standard kinds (0x0001..0x0008) are strictly validated against their canonical payload layouts.
    /// </summary>
    public static Caveat CreateRaw(ushort rawKind, ReadOnlySpan<byte> body)
    {
        if (body.Length > ushort.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(body), "Caveat body exceeds 65535 bytes.");
        }

        if (rawKind is >= (ushort)CaveatKind.NotAfter and <= (ushort)CaveatKind.DisplayRegion)
        {
            var framed = new byte[HeaderSize + body.Length];
            BinaryPrimitives.WriteUInt16LittleEndian(framed.AsSpan(0, 2), rawKind);
            BinaryPrimitives.WriteUInt16LittleEndian(framed.AsSpan(2, 2), (ushort)body.Length);
            body.CopyTo(framed.AsSpan(HeaderSize));
            if (!TryDecode(framed, out var validated, out _, out _))
            {
                throw new ArgumentException($"Malformed payload for standard CaveatKind 0x{rawKind:X4}.", nameof(body));
            }

            return validated;
        }

        return new Caveat(rawKind, body.ToArray());
    }

    public void WriteTo(Span<byte> destination)
    {
        if (destination.Length < EncodedLength)
        {
            throw new ArgumentException($"Destination requires at least {EncodedLength} bytes.", nameof(destination));
        }

        BinaryPrimitives.WriteUInt16LittleEndian(destination[0..2], RawKind);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[2..4], (ushort)_body.Length);
        _body.AsSpan().CopyTo(destination.Slice(HeaderSize, _body.Length));
    }

    public byte[] ToBytes()
    {
        var bytes = new byte[EncodedLength];
        WriteTo(bytes);
        return bytes;
    }

    public static bool TryDecode(
        ReadOnlySpan<byte> source,
        [NotNullWhen(true)] out Caveat? caveat,
        out int bytesConsumed,
        out ushort errorCode)
    {
        if (source.Length < HeaderSize)
        {
            caveat = null;
            bytesConsumed = 0;
            errorCode = CapErrorCodes.InvalidToken;
            return false;
        }

        var rawKind = BinaryPrimitives.ReadUInt16LittleEndian(source[0..2]);
        var length = BinaryPrimitives.ReadUInt16LittleEndian(source[2..4]);
        if (source.Length < HeaderSize + length)
        {
            caveat = null;
            bytesConsumed = 0;
            errorCode = CapErrorCodes.InvalidToken;
            return false;
        }

        var bodySpan = source.Slice(HeaderSize, length);
        bytesConsumed = HeaderSize + length;

        switch ((CaveatKind)rawKind)
        {
            case CaveatKind.NotAfter:
            case CaveatKind.MaxUses:
            case CaveatKind.QuotaBytes:
                if (length != 8)
                {
                    caveat = null;
                    errorCode = CapErrorCodes.InvalidToken;
                    return false;
                }

                caveat = new Caveat(rawKind, bodySpan.ToArray());
                errorCode = CapErrorCodes.None;
                return true;

            case CaveatKind.RateLimit:
            case CaveatKind.BudgetCap:
                if (length != 12)
                {
                    caveat = null;
                    errorCode = CapErrorCodes.InvalidToken;
                    return false;
                }

                caveat = new Caveat(rawKind, bodySpan.ToArray());
                errorCode = CapErrorCodes.None;
                return true;

            case CaveatKind.DisplayRegion:
                if (length != 16)
                {
                    caveat = null;
                    errorCode = CapErrorCodes.InvalidToken;
                    return false;
                }

                caveat = new Caveat(rawKind, bodySpan.ToArray());
                errorCode = CapErrorCodes.None;
                return true;

            case CaveatKind.NamespacePrefix:
                try
                {
                    _ = StrictUtf8.GetString(bodySpan);
                }
                catch (DecoderFallbackException)
                {
                    caveat = null;
                    errorCode = CapErrorCodes.InvalidToken;
                    return false;
                }

                caveat = new Caveat(rawKind, bodySpan.ToArray());
                errorCode = CapErrorCodes.None;
                return true;

            case CaveatKind.MethodAllowlist:
                if (length < 2)
                {
                    caveat = null;
                    errorCode = CapErrorCodes.InvalidToken;
                    return false;
                }

                var count = BinaryPrimitives.ReadUInt16LittleEndian(bodySpan[0..2]);
                if (length != 2 + (count * 8))
                {
                    caveat = null;
                    errorCode = CapErrorCodes.InvalidToken;
                    return false;
                }

                var opcodes = new ulong[count];
                for (var i = 0; i < count; i++)
                {
                    opcodes[i] = BinaryPrimitives.ReadUInt64LittleEndian(bodySpan.Slice(2 + (i * 8), 8));
                }

                caveat = new Caveat(rawKind, bodySpan.ToArray(), opcodes);
                errorCode = CapErrorCodes.None;
                return true;

            default:
                // Decode succeeds so verification/evaluation can fail closed with UnsupportedCaveat
                // (or allow a service-custom evaluator for 0x8000..0xFFFF).
                caveat = new Caveat(rawKind, bodySpan.ToArray());
                errorCode = CapErrorCodes.None;
                return true;
        }
    }

    /// <summary>
    /// Evaluates a single stateless caveat; unknown kinds fail closed with UnsupportedCaveat.
    /// </summary>
    public ushort EvaluateStateless(in CaveatEvaluationContext context)
    {
        switch (Kind)
        {
            case CaveatKind.NotAfter:
                return context.ClockTicks > NotAfterTicks ? CapErrorCodes.Expired : CapErrorCodes.None;

            case CaveatKind.MaxUses:
                return MaxUses == 0 ? CapErrorCodes.Exhausted : CapErrorCodes.None;

            case CaveatKind.RateLimit:
                return RateLimitMaxOps == 0 || RateLimitWindowTicks == 0 ? CapErrorCodes.RateLimited : CapErrorCodes.None;

            case CaveatKind.QuotaBytes:
                return context.TransferBytes > QuotaBytes ? CapErrorCodes.QuotaExceeded : CapErrorCodes.None;

            case CaveatKind.NamespacePrefix:
                if (context.NamespacePath is null || !context.NamespacePath.StartsWith(NamespacePrefix, StringComparison.Ordinal))
                {
                    return CapErrorCodes.ScopeViolation;
                }

                return CapErrorCodes.None;

            case CaveatKind.MethodAllowlist:
                if (_methodAllowlist is null)
                {
                    return CapErrorCodes.PermissionDenied;
                }

                for (var i = 0; i < _methodAllowlist.Length; i++)
                {
                    if (_methodAllowlist[i] == context.CommandOpcode)
                    {
                        return CapErrorCodes.None;
                    }
                }

                return CapErrorCodes.PermissionDenied;

            case CaveatKind.BudgetCap:
                if (context.SpendMicrounits == 0)
                {
                    return CapErrorCodes.None;
                }

                if (context.CurrencyId != BudgetCurrencyId)
                {
                    return CapErrorCodes.ScopeViolation;
                }

                return context.SpendMicrounits > BudgetMaxMicrounits ? CapErrorCodes.QuotaExceeded : CapErrorCodes.None;

            case CaveatKind.DisplayRegion:
                if (context.TargetDisplayRegion is not DisplayRect target || !DisplayRegion.Contains(target))
                {
                    return CapErrorCodes.ScopeViolation;
                }

                return CapErrorCodes.None;

            default:
                if (IsServiceCustomKind && context.CustomCaveatEvaluator is not null)
                {
                    return context.CustomCaveatEvaluator(this, context);
                }

                // Strict fail-closed on any unrecognized CaveatKind.
                return CapErrorCodes.UnsupportedCaveat;
        }
    }

    /// <summary>
    /// Evaluates a chain of caveats conjunctively (AND). Stateful counters (MaxUses, RateLimit, QuotaBytes, BudgetCap)
    /// are committed atomically ONLY if every caveat in the chain succeeds.
    /// </summary>
    public static ushort EvaluateChain(
        IReadOnlyList<Caveat> caveats,
        in CaveatEvaluationContext context,
        CaveatEnforcementState? state = null)
    {
        ArgumentNullException.ThrowIfNull(caveats);

        if (caveats.Count == 0)
        {
            return CapErrorCodes.None;
        }

        if (state is not null)
        {
            lock (state.SyncRoot)
            {
                List<(CaveatEnforcementState State, CaveatEnforcementState.PendingStateUpdate Update)>? pending = null;
                var err = PrepareChainUnlocked(caveats, context, state, ref pending);
                if (err != CapErrorCodes.None)
                {
                    return err;
                }

                CommitPreparedUnlocked(pending);
                return CapErrorCodes.None;
            }
        }

        List<(CaveatEnforcementState State, CaveatEnforcementState.PendingStateUpdate Update)>? noStatePending = null;
        return PrepareChainUnlocked(caveats, context, state: null, ref noStatePending);
    }

    /// <summary>
    /// Phase 1 of atomic multi-segment caveat evaluation: validates all caveats and collects pending
    /// stateful updates without mutating any state. Caller must hold appropriate synchronization.
    /// </summary>
    internal static ushort PrepareChainUnlocked(
        IReadOnlyList<Caveat> caveats,
        in CaveatEvaluationContext context,
        CaveatEnforcementState? state,
        ref List<(CaveatEnforcementState State, CaveatEnforcementState.PendingStateUpdate Update)>? pending)
    {
        for (var i = 0; i < caveats.Count; i++)
        {
            var caveat = caveats[i];
            if (state is not null && caveat.Kind is CaveatKind.MaxUses or CaveatKind.RateLimit or CaveatKind.QuotaBytes or CaveatKind.BudgetCap)
            {
                var stateErr = state.CheckAndPrepareUnlocked(i, caveat, context, out var update);
                if (stateErr != CapErrorCodes.None)
                {
                    return stateErr;
                }

                if (update is CaveatEnforcementState.PendingStateUpdate upd)
                {
                    pending ??= new List<(CaveatEnforcementState, CaveatEnforcementState.PendingStateUpdate)>(4);
                    pending.Add((state, upd));
                }
            }
            else
            {
                var err = caveat.EvaluateStateless(context);
                if (err != CapErrorCodes.None)
                {
                    return err;
                }
            }
        }

        return CapErrorCodes.None;
    }

    /// <summary>
    /// Phase 2 of atomic multi-segment caveat evaluation: commits all prepared stateful updates.
    /// </summary>
    internal static void CommitPreparedUnlocked(
        List<(CaveatEnforcementState State, CaveatEnforcementState.PendingStateUpdate Update)>? pending)
    {
        if (pending is null)
        {
            return;
        }

        for (var i = 0; i < pending.Count; i++)
        {
            var (targetState, update) = pending[i];
            targetState.CommitUnlocked(update);
        }
    }

    /// <summary>
    /// Validates that <paramref name="childCaveats"/> is a strictly monotonic narrowing of <paramref name="parentCaveats"/>:
    /// every parent caveat must be preserved or strictly narrowed in the child.
    /// </summary>
    public static bool IsMonotonicNarrowing(IReadOnlyList<Caveat> parentCaveats, IReadOnlyList<Caveat> childCaveats)
    {
        ArgumentNullException.ThrowIfNull(parentCaveats);
        ArgumentNullException.ThrowIfNull(childCaveats);

        for (var p = 0; p < parentCaveats.Count; p++)
        {
            var parent = parentCaveats[p];
            var satisfied = false;
            for (var c = 0; c < childCaveats.Count; c++)
            {
                if (IsNarrowerOrEqual(parent, childCaveats[c]))
                {
                    satisfied = true;
                    break;
                }
            }

            if (!satisfied)
            {
                return false;
            }
        }

        return true;
    }

    public static bool IsNarrowerOrEqual(Caveat parent, Caveat child)
    {
        ArgumentNullException.ThrowIfNull(parent);
        ArgumentNullException.ThrowIfNull(child);

        if (parent.RawKind != child.RawKind)
        {
            return false;
        }

        return parent.Kind switch
        {
            CaveatKind.NotAfter => child.NotAfterTicks <= parent.NotAfterTicks,
            CaveatKind.MaxUses => child.MaxUses <= parent.MaxUses,
            CaveatKind.RateLimit => child.RateLimitWindowTicks >= parent.RateLimitWindowTicks
                && child.RateLimitMaxOps <= parent.RateLimitMaxOps,
            CaveatKind.QuotaBytes => child.QuotaBytes <= parent.QuotaBytes,
            CaveatKind.NamespacePrefix => child.NamespacePrefix.StartsWith(parent.NamespacePrefix, StringComparison.Ordinal),
            CaveatKind.MethodAllowlist => IsAllowlistSubset(parent, child),
            CaveatKind.BudgetCap => child.BudgetCurrencyId == parent.BudgetCurrencyId
                && child.BudgetMaxMicrounits <= parent.BudgetMaxMicrounits,
            CaveatKind.DisplayRegion => parent.DisplayRegion.Contains(child.DisplayRegion),
            _ => parent.Equals(child),
        };
    }

    private static bool IsAllowlistSubset(Caveat parent, Caveat child)
    {
        var pOps = parent.MethodAllowlist;
        var cOps = child.MethodAllowlist;
        for (var i = 0; i < cOps.Length; i++)
        {
            var found = false;
            for (var j = 0; j < pOps.Length; j++)
            {
                if (pOps[j] == cOps[i])
                {
                    found = true;
                    break;
                }
            }

            if (!found)
            {
                return false;
            }
        }

        return true;
    }

    public bool Equals(Caveat? other)
    {
        if (other is null)
        {
            return false;
        }

        if (ReferenceEquals(this, other))
        {
            return true;
        }

        return RawKind == other.RawKind && _body.AsSpan().SequenceEqual(other._body);
    }

    public override bool Equals(object? obj) => obj is Caveat other && Equals(other);

    public override int GetHashCode()
    {
        var hc = new HashCode();
        hc.Add(RawKind);
        hc.AddBytes(_body);
        return hc.ToHashCode();
    }
}
