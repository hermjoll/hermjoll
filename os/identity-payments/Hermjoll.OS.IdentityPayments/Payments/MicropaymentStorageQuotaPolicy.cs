using Hermjoll.Network.CacheEngine.Cache;
using Hermjoll.Network.CacheEngine.Transport;
using Hermjoll.OS.IdentityPayments.Identity;
using Laeradr.Isa.Model;

namespace Hermjoll.OS.IdentityPayments.Payments;

/// <summary>
/// Concrete implementation of R3-04's IStorageQuotaPolicy bridging HermjollOS micropayments,
/// PriceQuotes, StorageReceipt proof-of-delivery, monotonic "HVCH" PaymentVouchers,
/// and zero-fee shared-Domain peering (SPEC-HERMJOLLOS-MICROPAYMENTS Section 3.2).
/// </summary>
public sealed class MicropaymentStorageQuotaPolicy : IStorageQuotaPolicy
{
    private readonly Lock _gate = new();
    private readonly PrincipalId _providerPrincipalId;
    private readonly IdentityService _identityService;
    private readonly PaymentService _paymentService;
    private readonly DomainCreditSettlementAdapter? _domainPeering;
    private readonly long _maxBytesPerPeer;
    private readonly ulong _maxLeaseTicks;
    private readonly Dictionary<NodeId, long> _usedBytesByPeer = [];
    private readonly Dictionary<NodeId, PrincipalId> _peerNodeOverrides = [];
    private readonly Dictionary<PrincipalId, ulong> _zeroFeeDomainAccountingBytes = [];

    public MicropaymentStorageQuotaPolicy(
        PrincipalId providerPrincipalId,
        IdentityService identityService,
        PaymentService paymentService,
        PriceQuote storagePinQuote,
        PriceQuote? bandwidthBlockQuote = null,
        DomainCreditSettlementAdapter? domainPeering = null,
        long maxBytesPerPeer = 64 * 1024 * 1024,
        ulong maxLeaseTicks = 86_400_000)
    {
        ArgumentNullException.ThrowIfNull(identityService);
        ArgumentNullException.ThrowIfNull(paymentService);
        ArgumentNullException.ThrowIfNull(storagePinQuote);
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytesPerPeer);

        if (storagePinQuote.ProviderPrincipalId != providerPrincipalId)
        {
            throw new ArgumentException("StoragePinQuote provider must match policy providerPrincipalId.", nameof(storagePinQuote));
        }

        if (bandwidthBlockQuote is not null && bandwidthBlockQuote.ProviderPrincipalId != providerPrincipalId)
        {
            throw new ArgumentException("BandwidthBlockQuote provider must match policy providerPrincipalId.", nameof(bandwidthBlockQuote));
        }

        _providerPrincipalId = providerPrincipalId;
        _identityService = identityService;
        _paymentService = paymentService;
        StoragePinQuote = storagePinQuote;
        BandwidthBlockQuote = bandwidthBlockQuote;
        _domainPeering = domainPeering;
        _maxBytesPerPeer = maxBytesPerPeer;
        _maxLeaseTicks = maxLeaseTicks;
    }

    public PriceQuote StoragePinQuote { get; }

    public PriceQuote? BandwidthBlockQuote { get; }

    public void RegisterPeerNodeBinding(NodeId nodeId, PrincipalId principalId)
    {
        lock (_gate)
        {
            _peerNodeOverrides[nodeId] = principalId;
        }
    }

    public long GetPeerUsedBytes(NodeId peerNodeId)
    {
        lock (_gate)
        {
            return _usedBytesByPeer.GetValueOrDefault(peerNodeId);
        }
    }

    public ulong GetZeroFeeDomainAccountedBytes(PrincipalId domainId)
    {
        lock (_gate)
        {
            return _zeroFeeDomainAccountingBytes.GetValueOrDefault(domainId);
        }
    }

    public QuotaDecision PrecheckPush(
        NodeId peerNodeId,
        ContentHash contentHash,
        int byteSize,
        ulong requestedLeaseTicks,
        ReadOnlySpan<byte> paymentToken = default,
        long inFlightReservedBytes = 0)
    {
        if (byteSize < 0 || inFlightReservedBytes < 0)
        {
            return new QuotaDecision(QuotaDecisionKind.Unauthorized);
        }

        lock (_gate)
        {
            var used = _usedBytesByPeer.GetValueOrDefault(peerNodeId);
            if (inFlightReservedBytes > _maxBytesPerPeer ||
                byteSize > _maxBytesPerPeer - inFlightReservedBytes ||
                used > _maxBytesPerPeer - inFlightReservedBytes - byteSize)
            {
                return new QuotaDecision(QuotaDecisionKind.QuotaExceeded);
            }
        }

        var grantedLease = requestedLeaseTicks == 0
            ? _maxLeaseTicks
            : Math.Min(requestedLeaseTicks, _maxLeaseTicks);

        // 1. Short-circuit zero-fee shared-Domain peering without mutating accounting counters.
        if (_domainPeering is not null &&
            TryResolvePeerPrincipal(peerNodeId, out var peerPrincipal) &&
            _domainPeering.TryFindSharedPeeringDomain(_providerPrincipalId, peerPrincipal, out _, out var policy) &&
            policy == PeeringPolicy.FreeWithinDomain)
        {
            return new QuotaDecision(QuotaDecisionKind.Allow, grantedLease);
        }

        // 2. Otherwise verify the canonical "HVCH" PaymentVoucher non-destructively BEFORE allocating reassembly state.
        if (paymentToken.IsEmpty)
        {
            return new QuotaDecision(QuotaDecisionKind.PaymentRequired);
        }

        if (!StoragePinQuote.TryComputeCostForQuantity((ulong)byteSize, out var requiredCost))
        {
            return new QuotaDecision(QuotaDecisionKind.PaymentRequired);
        }

        if (!PaymentVoucher.TryDecode(paymentToken, out var voucher, out _) ||
            !_paymentService.TryGetChannelPayee(voucher.ChannelId, out var payee) ||
            payee != _providerPrincipalId)
        {
            return new QuotaDecision(QuotaDecisionKind.PaymentRequired);
        }

        var validation = _paymentService.ValidateVoucher(voucher, StoragePinQuote, requiredCost);
        if (!validation.Succeeded)
        {
            return new QuotaDecision(QuotaDecisionKind.PaymentRequired);
        }

        _ = contentHash;
        return new QuotaDecision(QuotaDecisionKind.Allow, grantedLease);
    }

    public QuotaDecision AdmitPush(
        NodeId peerNodeId,
        ContentHash contentHash,
        int byteSize,
        ulong requestedLeaseTicks,
        ReadOnlySpan<byte> paymentToken = default)
    {
        if (byteSize < 0)
        {
            return new QuotaDecision(QuotaDecisionKind.Unauthorized);
        }

        lock (_gate)
        {
            var used = _usedBytesByPeer.GetValueOrDefault(peerNodeId);
            if (byteSize > _maxBytesPerPeer || used > _maxBytesPerPeer - byteSize)
            {
                return new QuotaDecision(QuotaDecisionKind.QuotaExceeded);
            }
        }

        var grantedLease = requestedLeaseTicks == 0
            ? _maxLeaseTicks
            : Math.Min(requestedLeaseTicks, _maxLeaseTicks);

        // 1. Check zero-fee shared-Domain peering policy via IdentityService MembershipCerts.
        if (_domainPeering is not null &&
            TryResolvePeerPrincipal(peerNodeId, out var peerPrincipal) &&
            _domainPeering.TryFindSharedPeeringDomain(_providerPrincipalId, peerPrincipal, out var sharedDomainId, out var policy) &&
            policy == PeeringPolicy.FreeWithinDomain)
        {
            lock (_gate)
            {
                var prev = _zeroFeeDomainAccountingBytes.GetValueOrDefault(sharedDomainId);
                _zeroFeeDomainAccountingBytes[sharedDomainId] = checked(prev + (ulong)byteSize);
            }

            return new QuotaDecision(QuotaDecisionKind.Allow, grantedLease);
        }

        // 2. Otherwise require a valid canonical "HVCH" PaymentVoucher covering StoragePinQuote.
        if (paymentToken.IsEmpty)
        {
            return new QuotaDecision(QuotaDecisionKind.PaymentRequired);
        }

        if (!StoragePinQuote.TryComputeCostForQuantity((ulong)byteSize, out var requiredCost))
        {
            return new QuotaDecision(QuotaDecisionKind.PaymentRequired);
        }

        if (!PaymentVoucher.TryDecode(paymentToken, out var voucher, out _) ||
            !_paymentService.TryGetChannelPayee(voucher.ChannelId, out var payee) ||
            payee != _providerPrincipalId)
        {
            return new QuotaDecision(QuotaDecisionKind.PaymentRequired);
        }

        var accept = _paymentService.AcceptVoucher(voucher, StoragePinQuote, requiredCost);
        if (!accept.Succeeded)
        {
            return new QuotaDecision(QuotaDecisionKind.PaymentRequired);
        }

        _ = contentHash;
        return new QuotaDecision(QuotaDecisionKind.Allow, grantedLease);
    }

    public QuotaDecision AdmitFetch(
        NodeId peerNodeId,
        ContentHash contentHash,
        int byteSize,
        ReadOnlySpan<byte> paymentToken = default)
    {
        if (byteSize < 0)
        {
            return new QuotaDecision(QuotaDecisionKind.Unauthorized);
        }

        if (_domainPeering is not null &&
            TryResolvePeerPrincipal(peerNodeId, out var peerPrincipal) &&
            _domainPeering.TryFindSharedPeeringDomain(_providerPrincipalId, peerPrincipal, out var sharedDomainId, out var policy) &&
            policy == PeeringPolicy.FreeWithinDomain)
        {
            lock (_gate)
            {
                var prev = _zeroFeeDomainAccountingBytes.GetValueOrDefault(sharedDomainId);
                _zeroFeeDomainAccountingBytes[sharedDomainId] = checked(prev + (ulong)byteSize);
            }

            return new QuotaDecision(QuotaDecisionKind.Allow);
        }

        if (BandwidthBlockQuote is null)
        {
            return new QuotaDecision(QuotaDecisionKind.Allow);
        }

        if (paymentToken.IsEmpty || !BandwidthBlockQuote.TryComputeCostForQuantity((ulong)byteSize, out var requiredCost))
        {
            return new QuotaDecision(QuotaDecisionKind.PaymentRequired);
        }

        if (!PaymentVoucher.TryDecode(paymentToken, out var voucher, out _) ||
            !_paymentService.TryGetChannelPayee(voucher.ChannelId, out var payee) ||
            payee != _providerPrincipalId)
        {
            return new QuotaDecision(QuotaDecisionKind.PaymentRequired);
        }

        var accept = _paymentService.AcceptVoucher(voucher, BandwidthBlockQuote, requiredCost);
        _ = contentHash;
        return accept.Succeeded
            ? new QuotaDecision(QuotaDecisionKind.Allow)
            : new QuotaDecision(QuotaDecisionKind.PaymentRequired);
    }

    public void RecordStored(NodeId peerNodeId, int byteSize)
    {
        if (byteSize <= 0)
        {
            return;
        }

        lock (_gate)
        {
            _usedBytesByPeer[peerNodeId] = _usedBytesByPeer.GetValueOrDefault(peerNodeId) + byteSize;
        }
    }

    public void RecordReleased(NodeId peerNodeId, int byteSize)
    {
        if (byteSize <= 0)
        {
            return;
        }

        lock (_gate)
        {
            var current = _usedBytesByPeer.GetValueOrDefault(peerNodeId);
            _usedBytesByPeer[peerNodeId] = Math.Max(0, current - byteSize);
        }
    }

    /// <summary>
    /// Verifies a peer's signed R3-02 StorageReceipt and hashes it as the canonical receipt_hash
    /// bound into the requester's PaymentVoucher (SPEC-HERMJOLLOS-MICROPAYMENTS Section 3.2).
    /// </summary>
    public static bool TryVerifyStorageReceiptHash(
        StorageReceipt receipt,
        ContentHash expectedContentHash,
        NodeId expectedProviderNodeId,
        out ContentHash receiptHash)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        if (!receipt.Verify(expectedContentHash, expectedProviderNodeId))
        {
            receiptHash = ContentHash.Zero;
            return false;
        }

        receiptHash = ContentHash.ComputeSha256(receipt.Serialize());
        return true;
    }

    private bool TryResolvePeerPrincipal(NodeId peerNodeId, out PrincipalId principalId)
    {
        lock (_gate)
        {
            if (_peerNodeOverrides.TryGetValue(peerNodeId, out principalId))
            {
                return true;
            }
        }

        return _identityService.TryGetPrincipalByDeviceNodeId(peerNodeId, out principalId);
    }
}
