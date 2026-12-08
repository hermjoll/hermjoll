using System.Diagnostics.CodeAnalysis;
using Laeradr.Simulator.Tile;

namespace Laeradr.Peripherals.Bus;

/// <summary>
/// Deterministic overflow policy applied when hardware produces events while subscription credits are zero.
/// </summary>
public enum ZeroCreditPolicy
{
    Coalesce = 0,
    DropWithCounter = 1,
    ManifestResync = 2,
}

/// <summary>
/// Asynchronous event pushed by an edge-tile peripheral to a subscribed actor mailbox.
/// </summary>
public readonly record struct PushedHardwareEvent(
    uint SourceActorId,
    ushort EdgeTileId,
    uint SinkActorId,
    uint SinkGeneration,
    uint StreamMask,
    ushort EventTag,
    ulong EventSequence,
    ReadOnlyMemory<byte> Payload);

/// <summary>
/// Uniform credit-based subscription state machine shared across all peripheral edge tiles
/// (SPEC-HARDWARE-IO-CAP Section 5).
/// </summary>
[SuppressMessage("Naming", "CA1711:Identifiers should not have incorrect suffix", Justification = "Matches SPEC-HARDWARE-IO-CAP terminology for credit-gated hardware event streams.")]
public sealed class CreditSubscriptionStream
{
    private ulong _nextSubscriptionId = 1;
    private ulong _nextEventSequence = 1;

    public CreditSubscriptionStream(
        uint validStreamMask,
        uint maxCredits,
        bool isExclusive,
        ZeroCreditPolicy zeroCreditPolicy)
    {
        ValidStreamMask = validStreamMask;
        MaxCredits = maxCredits;
        IsExclusive = isExclusive;
        ZeroCreditPolicy = zeroCreditPolicy;
    }

    public uint ValidStreamMask { get; }

    public uint MaxCredits { get; }

    public bool IsExclusive { get; }

    public ZeroCreditPolicy ZeroCreditPolicy { get; }

    public bool IsSubscribed { get; private set; }

    public ulong SubscriptionId { get; private set; }

    public CapabilityToken SinkCap { get; private set; }

    public uint SubscribedMask { get; private set; }

    public uint Credits { get; private set; }

    public ulong TotalPushedEvents { get; private set; }

    public bool IsStreamActive(uint streamBit) => IsSubscribed && (SubscribedMask & streamBit) != 0;

    public bool TrySubscribe(
        ulong requestArgument,
        ReadOnlySpan<byte> payload,
        out ulong subscriptionId,
        out ushort errorCode)
    {
        var initialCredits = (uint)(requestArgument & 0xFFFF_FFFFUL);
        var streamMask = (uint)(requestArgument >> 32);

        if (streamMask == 0 || (streamMask & ~ValidStreamMask) != 0)
        {
            subscriptionId = 0;
            errorCode = HardwareErrorCodes.InvalidArgument;
            return false;
        }

        if (!CapabilityToken.TryReadFrom(payload, out var sinkCap))
        {
            subscriptionId = 0;
            errorCode = HardwareErrorCodes.ContractViolation;
            return false;
        }

        if (!sinkCap.IsCapabilityTagged)
        {
            subscriptionId = 0;
            errorCode = HardwareErrorCodes.Revoked;
            return false;
        }

        if ((sinkCap.Permissions & CapPermissions.Send) == 0)
        {
            subscriptionId = 0;
            errorCode = HardwareErrorCodes.PermissionDenied;
            return false;
        }

        if (IsExclusive && IsSubscribed)
        {
            subscriptionId = 0;
            errorCode = HardwareErrorCodes.AlreadySubscribed;
            return false;
        }

        SinkCap = sinkCap;
        SubscribedMask = streamMask;
        Credits = Math.Min(initialCredits, MaxCredits);
        SubscriptionId = _nextSubscriptionId++;
        IsSubscribed = true;

        subscriptionId = SubscriptionId;
        errorCode = 0;
        return true;
    }

    public bool TryGrantCredits(ulong requestArgument, out uint newBalance, out ushort errorCode)
    {
        var deltaCredits = (uint)(requestArgument & 0xFFFF_FFFFUL);
        var streamMask = (uint)(requestArgument >> 32);

        if (!IsSubscribed)
        {
            newBalance = 0;
            errorCode = HardwareErrorCodes.InvalidArgument;
            return false;
        }

        if (streamMask != 0 && (streamMask & ~ValidStreamMask) != 0)
        {
            newBalance = 0;
            errorCode = HardwareErrorCodes.InvalidArgument;
            return false;
        }

        var updated = (ulong)Credits + deltaCredits;
        Credits = updated > MaxCredits ? MaxCredits : (uint)updated;
        newBalance = Credits;
        errorCode = 0;
        return true;
    }

    public bool TryUnsubscribe(ulong requestArgument, out ushort errorCode)
    {
        var streamMask = (uint)(requestArgument & 0xFFFF_FFFFUL);
        if (streamMask == 0)
        {
            streamMask = (uint)(requestArgument >> 32);
        }

        if (streamMask == 0)
        {
            Cancel();
            errorCode = 0;
            return true;
        }

        if ((streamMask & ~ValidStreamMask) != 0)
        {
            errorCode = HardwareErrorCodes.InvalidArgument;
            return false;
        }

        SubscribedMask &= ~streamMask;
        if (SubscribedMask == 0)
        {
            Cancel();
        }

        errorCode = 0;
        return true;
    }

    public void Cancel()
    {
        IsSubscribed = false;
        SubscribedMask = 0;
        Credits = 0;
        SinkCap = default;
    }

    internal readonly record struct ReservedPush(
        ulong SubscriptionId,
        CapabilityToken SinkCap,
        PushedHardwareEvent Event,
        Func<CapabilityToken, PushedHardwareEvent, ushort> DeliverCallback)
    {
        public ushort Deliver() => DeliverCallback(SinkCap, Event);
    }

    internal bool TryReservePush(
        uint streamBit,
        ushort eventTag,
        ReadOnlyMemory<byte> payload,
        uint sourceActorId,
        ushort edgeTileId,
        Func<CapabilityToken, PushedHardwareEvent, ushort>? deliverCallback,
        out ReservedPush reserved)
    {
        if (!IsStreamActive(streamBit) || Credits == 0 || deliverCallback is null)
        {
            reserved = default;
            return false;
        }

        var subId = SubscriptionId;
        var sinkCap = SinkCap;
        var seq = _nextEventSequence++;
        Credits--;

        var evt = new PushedHardwareEvent(
            sourceActorId,
            edgeTileId,
            sinkCap.TargetActorId,
            sinkCap.Generation,
            streamBit,
            eventTag,
            seq,
            payload);

        reserved = new ReservedPush(subId, sinkCap, evt, deliverCallback);
        return true;
    }

    internal bool CompletePush(ReservedPush reserved, ushort resultCode, out bool sinkRevoked)
    {
        sinkRevoked = false;
        if (resultCode == 0)
        {
            TotalPushedEvents++;
            return true;
        }

        if (resultCode == HardwareErrorCodes.Revoked)
        {
            if (IsSubscribed && SubscriptionId == reserved.SubscriptionId)
            {
                Cancel();
            }

            sinkRevoked = true;
            return false;
        }

        if (IsSubscribed && SubscriptionId == reserved.SubscriptionId && Credits < MaxCredits)
        {
            Credits++;
        }

        return false;
    }

    /// <summary>
    /// Attempts to consume 1 credit and push an event to the subscribed sink.
    /// Decrements credits strictly before invoking <paramref name="deliverCallback"/> so reentrant
    /// pushes or unsubscribes can never underflow <see cref="Credits"/> or exceed the credit bound.
    /// Automatically cancels the subscription if the sink returns <c>ERR(Revoked)</c>.
    /// </summary>
    public bool TryPush(
        uint streamBit,
        ushort eventTag,
        ReadOnlyMemory<byte> payload,
        uint sourceActorId,
        ushort edgeTileId,
        Func<CapabilityToken, PushedHardwareEvent, ushort>? deliverCallback,
        out bool sinkRevoked)
    {
        sinkRevoked = false;
        if (!TryReservePush(streamBit, eventTag, payload, sourceActorId, edgeTileId, deliverCallback, out var reserved))
        {
            return false;
        }

        var resultCode = reserved.Deliver();
        return CompletePush(reserved, resultCode, out sinkRevoked);
    }
}
