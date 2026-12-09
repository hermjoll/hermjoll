using System.Collections.Immutable;
using Hermjoll.Network.CacheEngine.Transport;
using Hermjoll.OS.IdentityPayments.Identity;
using Hermjoll.OS.Microkernel.Capabilities;
using Laeradr.Isa.Model;
using Laeradr.Peripherals.Bus;
using Laeradr.Simulator.Tile;

namespace Hermjoll.OS.IdentityPayments.Payments;

/// <summary>
/// Opaque handle identifying a capability-scoped PaymentCap caretaker minted by PaymentService (Opcode 0x0400).
/// </summary>
public readonly record struct PaymentCapHandle(uint Id)
{
    public static PaymentCapHandle Invalid => default;

    public bool IsValid => Id != 0;
}

/// <summary>
/// Summary of a single channel's exact integer balances for QueryLedgerAndBudget (Opcode 0x0405).
/// </summary>
public sealed record ChannelBalanceSummary(
    ChannelId ChannelId,
    PrincipalId Payer,
    PrincipalId Payee,
    uint CurrencyId,
    ulong DepositMicrounits,
    ulong SentCumulativeMicrounits,
    ulong AcceptedCumulativeMicrounits,
    ulong SettledMicrounits,
    ulong UnsettledExposureMicrounits,
    bool IsSettled);

/// <summary>
/// Exact integer budget, ledger, and truthful CapDescriptor summary returned by QueryLedgerAndBudget (0x0405).
/// </summary>
public sealed record BudgetAndLedgerSnapshot(
    PaymentCapHandle PaymentCap,
    uint CurrencyId,
    ulong MaxMicrounits,
    ulong SpentMicrounits,
    ulong RemainingMicrounits,
    ulong? ConfirmAboveMicrounits,
    bool IsRevoked,
    ulong TotalUnsettledExposureMicrounits,
    ImmutableArray<ChannelBalanceSummary> Channels,
    CapDescriptor CapDescriptor);

/// <summary>
/// Isolated HermjollOS PaymentService actor compartment implementing SPEC-HERMJOLLOS-MICROPAYMENTS (opcodes 0x0400..0x0405).
/// Enforces strict atomic BudgetCap confinement, O(1) monotonic PQ-signed PaymentVouchers, pluggable ISettlementAdapter
/// clearing with stale-close dispute safety, and zero private-key handling outside IdentityService.
/// </summary>
public sealed class PaymentService
{
    private sealed class PaymentCapRecord
    {
        public PaymentCapRecord(
            PaymentCapHandle handle,
            PrincipalId payerPrincipalId,
            uint currencyId,
            ulong maxMicrounits,
            ulong? notAfterTicks,
            (uint MaxOps, ulong WindowTicks)? rateLimit,
            ulong? confirmAboveMicrounits,
            string displayLabel,
            PaymentCapRecord? parent,
            CapabilityTable capTable,
            uint wrappedCapHandle,
            ushort delegationDepth)
        {
            Handle = handle;
            PayerPrincipalId = payerPrincipalId;
            CurrencyId = currencyId;
            MaxMicrounits = maxMicrounits;
            RemainingMicrounits = maxMicrounits;
            NotAfterTicks = notAfterTicks;
            RateLimit = rateLimit;
            ConfirmAboveMicrounits = confirmAboveMicrounits;
            DisplayLabel = displayLabel;
            Parent = parent;
            CapTable = capTable;
            WrappedCapHandle = wrappedCapHandle;
            DelegationDepth = delegationDepth;
        }

        public PaymentCapHandle Handle { get; }

        public PrincipalId PayerPrincipalId { get; }

        public uint CurrencyId { get; }

        public ulong MaxMicrounits { get; }

        public ulong RemainingMicrounits { get; set; }

        public ulong SpentMicrounits => MaxMicrounits - RemainingMicrounits;

        public ulong? NotAfterTicks { get; }

        public (uint MaxOps, ulong WindowTicks)? RateLimit { get; }

        public ulong RateWindowStartTicks { get; set; }

        public uint RateOpsInWindow { get; set; }

        public ulong? ConfirmAboveMicrounits { get; }

        public string DisplayLabel { get; }

        public PaymentCapRecord? Parent { get; }

        public CapabilityTable CapTable { get; }

        public uint WrappedCapHandle { get; }

        public ushort DelegationDepth { get; }

        public bool IsRevoked()
        {
            for (var cur = this; cur is not null; cur = cur.Parent)
            {
                var inspect = cur.CapTable.InspectCap(cur.WrappedCapHandle);
                if (!inspect.Succeeded)
                {
                    return true;
                }
            }

            return false;
        }
    }

    private sealed class ChannelLedger
    {
        public ChannelLedger(ChannelSettlementState state)
        {
            ChannelId = state.ChannelId;
            Payer = state.Payer;
            Payee = state.Payee;
            CurrencyId = state.CurrencyId;
            DepositMicrounits = state.DepositMicrounits;
            ExpiryTicks = state.ExpiryTicks;
        }

        public ChannelId ChannelId { get; }

        public PrincipalId Payer { get; }

        public PrincipalId Payee { get; }

        public uint CurrencyId { get; }

        public ulong DepositMicrounits { get; set; }

        public ulong ExpiryTicks { get; }

        public ulong LastSentSeq { get; set; }

        public ulong LastSentCumulative { get; set; }

        public PaymentVoucher? LatestSentVoucher { get; set; }

        public ulong LastAcceptedSeq { get; set; }

        public ulong LastAcceptedCumulative { get; set; }

        public PaymentVoucher? LatestAcceptedVoucher { get; set; }

        public ulong SettledMicrounits { get; set; }

        public bool IsSettled { get; set; }
    }

    private const ushort AllowedVoucherFlagsMask = (ushort)PaymentVoucherFlags.IsFinalClose;

    private readonly Lock _gate = new();
    private readonly IdentityService _identityService;
    private readonly ISettlementAdapter _settlementAdapter;
    private readonly INetworkClock _clock;
    private readonly INetworkRng _rng;
    private readonly Dictionary<uint, PaymentCapRecord> _paymentCaps = [];
    private readonly Dictionary<ChannelId, ChannelLedger> _channels = [];
    private uint _nextCapId = 1;
    private uint _nextActorId = 80_000;

    public PaymentService(
        IdentityService identityService,
        ISettlementAdapter settlementAdapter,
        INetworkClock? clock = null,
        INetworkRng? rng = null)
    {
        ArgumentNullException.ThrowIfNull(identityService);
        ArgumentNullException.ThrowIfNull(settlementAdapter);

        _identityService = identityService;
        _settlementAdapter = settlementAdapter;
        _clock = clock ?? SystemNetworkClock.Instance;
        _rng = rng ?? CryptoNetworkRng.Instance;
    }

    public ISettlementAdapter SettlementAdapter => _settlementAdapter;

    /// <summary>
    /// Creates a PQ-signed canonical "HQUO" PriceQuote signed inside IdentityService.
    /// </summary>
    public PaymentResult<PriceQuote> CreateSignedPriceQuote(
        PrincipalId providerPrincipalId,
        MeteredResourceKind resourceKind,
        uint currencyId,
        uint unitSize,
        ulong pricePerUnitMicrounits,
        ulong validUntilTicks,
        PrincipalId? vaultOwner = null)
    {
        if (providerPrincipalId.IsZero || unitSize == 0 ||
            resourceKind is not (MeteredResourceKind.StoragePinEpoch or MeteredResourceKind.BandwidthBlock or MeteredResourceKind.ComputeSteps))
        {
            return PaymentResult.Fail<PriceQuote>(PaymentErrorCodes.QuoteExpiredOrInvalid);
        }

        var digest = PriceQuote.ComputeSigningDigest(
            resourceKind,
            providerPrincipalId,
            currencyId,
            unitSize,
            pricePerUnitMicrounits,
            validUntilTicks);

        var sigRes = _identityService.SignPayload(providerPrincipalId, digest, vaultOwner: vaultOwner);
        if (!sigRes.Succeeded)
        {
            return PaymentResult.Fail<PriceQuote>(PaymentErrorCodes.QuoteExpiredOrInvalid);
        }

        var quote = new PriceQuote(
            resourceKind,
            providerPrincipalId,
            currencyId,
            unitSize,
            pricePerUnitMicrounits,
            validUntilTicks,
            sigRes.Value!.SigAlg,
            sigRes.Value.Signature);

        return PaymentResult.Ok(quote);
    }

    /// <summary>
    /// Opcode 0x0400 MintPaymentCap: creates an attenuated PaymentCap caretaker with mandatory BudgetCap,
    /// optional NotAfter / RateLimit / ConfirmAboveMicrounits, and an O(1) Membrane RevokeHandle.
    /// </summary>
    public PaymentResult<(PaymentCapHandle Handle, RevokeHandle RevokeHandle)> MintPaymentCap(
        PrincipalId payerPrincipalId,
        uint currencyId,
        ulong maxMicrounits,
        ulong? notAfterTicks = null,
        (uint MaxOps, ulong WindowTicks)? rateLimit = null,
        ulong? confirmAboveMicrounits = null,
        string displayLabel = "")
    {
        if (payerPrincipalId.IsZero)
        {
            return PaymentResult.Fail<(PaymentCapHandle, RevokeHandle)>(PaymentErrorCodes.SettlementFailed);
        }

        lock (_gate)
        {
            var handle = new PaymentCapHandle(_nextCapId++);
            var caveats = BuildCaveats(currencyId, maxMicrounits, notAfterTicks, rateLimit);

            var capTable = new CapabilityTable();
            var hw = new CapabilityToken(_nextActorId++, 1, CapPermissions.Send | CapPermissions.Read | CapPermissions.Write | CapPermissions.Attenuate);
            var rootSlot = capTable.Insert(OsCap.FromHardware(hw, OsResourceKind.PaymentChannel, string.IsNullOrEmpty(displayLabel) ? $"PayCap-{handle.Id}" : displayLabel));
            var atten = capTable.Attenuate(rootSlot, CapPermissions.Send | CapPermissions.Read | CapPermissions.Write, caveats);
            var wrapped = capTable.WrapInMembrane([atten.Value.AttenuatedHandle]);

            var record = new PaymentCapRecord(
                handle,
                payerPrincipalId,
                currencyId,
                maxMicrounits,
                notAfterTicks,
                rateLimit,
                confirmAboveMicrounits,
                string.IsNullOrEmpty(displayLabel) ? $"PayCap-{handle.Id}" : displayLabel,
                parent: null,
                capTable,
                wrapped.Value.WrappedHandles[0],
                delegationDepth: 1);

            _paymentCaps[handle.Id] = record;
            return PaymentResult.Ok((handle, wrapped.Value.RevokeHandle));
        }
    }

    /// <summary>
    /// Monotonically attenuates an existing PaymentCap into a narrower child PaymentCap chained to the parent's
    /// remaining budget and O(1) Membrane.
    /// </summary>
    public PaymentResult<(PaymentCapHandle ChildHandle, RevokeHandle ChildRevokeHandle)> AttenuatePaymentCap(
        PaymentCapHandle parentHandle,
        ulong maxMicrounits,
        ulong? notAfterTicks = null,
        ulong? confirmAboveMicrounits = null,
        string displayLabel = "")
    {
        lock (_gate)
        {
            if (!_paymentCaps.TryGetValue(parentHandle.Id, out var parent))
            {
                return PaymentResult.Fail<(PaymentCapHandle, RevokeHandle)>(PaymentErrorCodes.Revoked);
            }

            if (parent.IsRevoked())
            {
                return PaymentResult.Fail<(PaymentCapHandle, RevokeHandle)>(PaymentErrorCodes.Revoked);
            }

            if (parent.DelegationDepth >= CapToken.MaxDelegationDepth)
            {
                return PaymentResult.Fail<(PaymentCapHandle, RevokeHandle)>(CapErrorCodes.InvalidToken);
            }

            if (maxMicrounits > parent.MaxMicrounits)
            {
                return PaymentResult.Fail<(PaymentCapHandle, RevokeHandle)>(PaymentErrorCodes.BudgetExhausted);
            }

            var effectiveNotAfter = (parent.NotAfterTicks, notAfterTicks) switch
            {
                (ulong p, ulong c) => Math.Min(p, c),
                (ulong p, null) => p,
                (null, ulong c) => c,
                _ => (ulong?)null,
            };

            var effectiveConfirm = (parent.ConfirmAboveMicrounits, confirmAboveMicrounits) switch
            {
                (ulong p, ulong c) => Math.Min(p, c),
                (ulong p, null) => p,
                (null, ulong c) => c,
                _ => (ulong?)null,
            };

            var childHandle = new PaymentCapHandle(_nextCapId++);
            var caveats = BuildCaveats(parent.CurrencyId, maxMicrounits, effectiveNotAfter, parent.RateLimit);

            var capTable = new CapabilityTable();
            var hw = new CapabilityToken(_nextActorId++, 1, CapPermissions.Send | CapPermissions.Read | CapPermissions.Write | CapPermissions.Attenuate);
            var rootSlot = capTable.Insert(OsCap.FromHardware(hw, OsResourceKind.PaymentChannel, string.IsNullOrEmpty(displayLabel) ? $"PayCap-{childHandle.Id}" : displayLabel));
            var atten = capTable.Attenuate(rootSlot, CapPermissions.Send | CapPermissions.Read | CapPermissions.Write, caveats);
            var wrapped = capTable.WrapInMembrane([atten.Value.AttenuatedHandle]);

            var child = new PaymentCapRecord(
                childHandle,
                parent.PayerPrincipalId,
                parent.CurrencyId,
                maxMicrounits,
                effectiveNotAfter,
                parent.RateLimit,
                effectiveConfirm,
                string.IsNullOrEmpty(displayLabel) ? $"PayCap-{childHandle.Id}" : displayLabel,
                parent,
                capTable,
                wrapped.Value.WrappedHandles[0],
                (ushort)(parent.DelegationDepth + 1));

            _paymentCaps[childHandle.Id] = child;
            return PaymentResult.Ok((childHandle, wrapped.Value.RevokeHandle));
        }
    }

    /// <summary>
    /// Opcode 0x0401 OpenChannel: opens a payment channel on the configured ISettlementAdapter and registers local tracking.
    /// </summary>
    public PaymentResult<ChannelSettlementState> OpenChannel(
        PrincipalId payer,
        PrincipalId payee,
        uint currencyId,
        ulong depositMicrounits,
        ulong expiryTicks,
        ReadOnlySpan<byte> explicitNonce = default)
    {
        PaymentResult<ChannelSettlementState> openRes;
        if (explicitNonce.IsEmpty)
        {
            Span<byte> nonceBuf = stackalloc byte[16];
            _rng.Fill(nonceBuf);
            openRes = _settlementAdapter.OpenChannel(payer, payee, currencyId, depositMicrounits, expiryTicks, nonceBuf);
        }
        else
        {
            openRes = _settlementAdapter.OpenChannel(payer, payee, currencyId, depositMicrounits, expiryTicks, explicitNonce);
        }
        if (!openRes.Succeeded)
        {
            return openRes;
        }

        lock (_gate)
        {
            _channels[openRes.Value!.ChannelId] = new ChannelLedger(openRes.Value);
        }

        return openRes;
    }

    /// <summary>
    /// Opcode 0x0401 TopUpChannel: increases an open channel's deposit on the settlement adapter and local ledger.
    /// </summary>
    public PaymentResult<ulong> TopUpChannel(ChannelId channelId, ulong additionalMicrounits)
    {
        lock (_gate)
        {
            if (!TryGetOrHydrateChannelLocked(channelId, out var ledger) || ledger.IsSettled)
            {
                return PaymentResult.Fail<ulong>(PaymentErrorCodes.ChannelExpired);
            }

            var topUp = _settlementAdapter.TopUpChannel(channelId, additionalMicrounits);
            if (!topUp.Succeeded)
            {
                return topUp;
            }

            ledger.DepositMicrounits = topUp.Value;
            return topUp;
        }
    }

    /// <summary>
    /// Opcode 0x0402 AuthorizeSpend: validates PriceQuote + BudgetCap + channel headroom, atomically deducts
    /// remaining budget under Lock BEFORE voucher emission, and signs the next monotonic "HVCH" PaymentVoucher
    /// inside IdentityService.
    /// </summary>
    public PaymentResult<PaymentVoucher> AuthorizeSpend(
        PaymentCapHandle capHandle,
        ChannelId channelId,
        PriceQuote quote,
        ulong units,
        ContentHash receiptHash,
        bool humanConfirmed = false,
        bool isFinalClose = false,
        PrincipalId? vaultOwner = null)
    {
        ArgumentNullException.ThrowIfNull(quote);
        var now = _clock.NowTicks;

        lock (_gate)
        {
            if (!_paymentCaps.TryGetValue(capHandle.Id, out var cap))
            {
                return PaymentResult.Fail<PaymentVoucher>(PaymentErrorCodes.Revoked);
            }

            if (cap.IsRevoked())
            {
                return PaymentResult.Fail<PaymentVoucher>(PaymentErrorCodes.Revoked);
            }

            // Enforce NotAfter across cap & ancestors.
            for (var cur = cap; cur is not null; cur = cur.Parent)
            {
                if (cur.NotAfterTicks is ulong deadline && now > deadline)
                {
                    return PaymentResult.Fail<PaymentVoucher>(CapErrorCodes.Expired);
                }
            }

            // Validate PriceQuote expiry, currency isolation, unit size, and provider PQ signature.
            if (now > quote.ValidUntilTicks ||
                quote.CurrencyId != cap.CurrencyId ||
                quote.UnitSize == 0 ||
                !_identityService.VerifyPrincipalSignature(quote.ProviderPrincipalId, quote.SigAlg, quote.ComputeSigningDigest(), quote.Signature.Span, now))
            {
                return PaymentResult.Fail<PaymentVoucher>(PaymentErrorCodes.QuoteExpiredOrInvalid);
            }

            if (units == 0)
            {
                return PaymentResult.Fail<PaymentVoucher>(PaymentErrorCodes.QuoteExpiredOrInvalid);
            }

            if (!quote.TryComputeCost(units, out var cost) || cost == 0)
            {
                return PaymentResult.Fail<PaymentVoucher>(
                    quote.PricePerUnitMicrounits == 0 ? PaymentErrorCodes.QuoteExpiredOrInvalid : PaymentErrorCodes.InsufficientChannelFunds);
            }

            // Optional ConfirmAboveMicrounits threshold (returns ConfirmationRequired cleanly without deducting budget).
            for (var cur = cap; cur is not null; cur = cur.Parent)
            {
                if (cur.ConfirmAboveMicrounits is ulong threshold && cost > threshold && !humanConfirmed)
                {
                    return PaymentResult.Fail<PaymentVoucher>(PaymentErrorCodes.ConfirmationRequired);
                }
            }

            // Validate RateLimit across cap chain without mutating state yet.
            for (var cur = cap; cur is not null; cur = cur.Parent)
            {
                if (cur.RateLimit is (var maxOps, var windowTicks))
                {
                    if (maxOps == 0 || windowTicks == 0)
                    {
                        return PaymentResult.Fail<PaymentVoucher>(CapErrorCodes.RateLimited);
                    }

                    var ops = (now >= cur.RateWindowStartTicks && (now - cur.RateWindowStartTicks) >= windowTicks)
                        ? 0u
                        : cur.RateOpsInWindow;
                    if (ops >= maxOps)
                    {
                        return PaymentResult.Fail<PaymentVoucher>(CapErrorCodes.RateLimited);
                    }
                }
            }

            // Strict BudgetCap confinement check across cap & all ancestor caps.
            for (var cur = cap; cur is not null; cur = cur.Parent)
            {
                if (cost > cur.RemainingMicrounits)
                {
                    return PaymentResult.Fail<PaymentVoucher>(PaymentErrorCodes.BudgetExhausted);
                }
            }

            // Validate channel state, currency, payee, expiry, and checked deposit headroom.
            if (!TryGetOrHydrateChannelLocked(channelId, out var channel))
            {
                return PaymentResult.Fail<PaymentVoucher>(PaymentErrorCodes.InvalidVoucherSig);
            }

            if (channel.IsSettled || now > channel.ExpiryTicks)
            {
                return PaymentResult.Fail<PaymentVoucher>(PaymentErrorCodes.ChannelExpired);
            }

            if (channel.Payer != cap.PayerPrincipalId ||
                channel.Payee != quote.ProviderPrincipalId ||
                channel.CurrencyId != cap.CurrencyId)
            {
                return PaymentResult.Fail<PaymentVoucher>(PaymentErrorCodes.QuoteExpiredOrInvalid);
            }

            if (cost > channel.DepositMicrounits || channel.LastSentCumulative > channel.DepositMicrounits - cost)
            {
                return PaymentResult.Fail<PaymentVoucher>(PaymentErrorCodes.InsufficientChannelFunds);
            }

            var nextSeq = checked(channel.LastSentSeq + 1);
            var nextCumulative = checked(channel.LastSentCumulative + cost);
            var flags = isFinalClose ? PaymentVoucherFlags.IsFinalClose : PaymentVoucherFlags.None;
            var quoteHash = quote.ComputeQuoteHash();
            var voucherDigest = PaymentVoucher.ComputeSigningDigest(
                flags,
                channelId,
                nextSeq,
                nextCumulative,
                quoteHash,
                receiptHash,
                now);

            var signRes = _identityService.SignPayload(cap.PayerPrincipalId, voucherDigest, vaultOwner: vaultOwner);
            if (!signRes.Succeeded)
            {
                return PaymentResult.Fail<PaymentVoucher>(PaymentErrorCodes.InvalidVoucherSig);
            }

            var voucher = new PaymentVoucher(
                flags,
                channelId,
                nextSeq,
                nextCumulative,
                quoteHash,
                receiptHash,
                now,
                signRes.Value!.SigAlg,
                signRes.Value.Signature);

            // Atomic commit of budget deduction, rate limit window, and channel monotonic state.
            for (var cur = cap; cur is not null; cur = cur.Parent)
            {
                cur.RemainingMicrounits -= cost;
                if (cur.RateLimit is (_, var windowTicks))
                {
                    if (cur.RateOpsInWindow == 0 || (now >= cur.RateWindowStartTicks && (now - cur.RateWindowStartTicks) >= windowTicks))
                    {
                        cur.RateWindowStartTicks = now;
                        cur.RateOpsInWindow = 1;
                    }
                    else
                    {
                        cur.RateOpsInWindow++;
                    }
                }
            }

            channel.LastSentSeq = nextSeq;
            channel.LastSentCumulative = nextCumulative;
            channel.LatestSentVoucher = voucher;
            return PaymentResult.Ok(voucher);
        }
    }

    public bool TryGetChannelPayee(ChannelId channelId, out PrincipalId payeePrincipalId)
    {
        lock (_gate)
        {
            if (TryGetOrHydrateChannelLocked(channelId, out var ch))
            {
                payeePrincipalId = ch.Payee;
                return true;
            }

            payeePrincipalId = PrincipalId.Zero;
            return false;
        }
    }

    /// <summary>
    /// Non-mutating pre-admission validation of an inbound PaymentVoucher (verifies channel hydration,
    /// expiry, strict monotonicity, headroom, PriceQuote binding, and PQ signature without advancing
    /// the provider's accepted sequence number).
    /// </summary>
    public PaymentResult<ulong> ValidateVoucher(
        PaymentVoucher voucher,
        PriceQuote? expectedQuote = null,
        ulong expectedMinDeltaMicrounits = 0)
    {
        ArgumentNullException.ThrowIfNull(voucher);
        var now = _clock.NowTicks;
        lock (_gate)
        {
            return ValidateVoucherLocked(voucher, expectedQuote, expectedMinDeltaMicrounits, now, out _);
        }
    }

    /// <summary>
    /// Opcode 0x0403 AcceptVoucher (binary wire overload): decodes and validates an inbound "HVCH" PaymentVoucher in O(1).
    /// </summary>
    public PaymentResult<ulong> AcceptEncodedVoucher(
        ReadOnlySpan<byte> encodedVoucher,
        PriceQuote? expectedQuote = null,
        ulong expectedMinDeltaMicrounits = 0)
    {
        if (!PaymentVoucher.TryDecode(encodedVoucher, out var voucher, out var decodeErr))
        {
            return PaymentResult.Fail<ulong>(decodeErr);
        }

        return AcceptVoucher(voucher, expectedQuote, expectedMinDeltaMicrounits);
    }

    /// <summary>
    /// Opcode 0x0403 AcceptVoucher: validates an inbound PaymentVoucher fail-closed in O(1) and credits
    /// the provider's channel ledger, returning the newly accepted delta microunits.
    /// </summary>
    public PaymentResult<ulong> AcceptVoucher(
        PaymentVoucher voucher,
        PriceQuote? expectedQuote = null,
        ulong expectedMinDeltaMicrounits = 0)
    {
        ArgumentNullException.ThrowIfNull(voucher);
        var now = _clock.NowTicks;

        lock (_gate)
        {
            var validation = ValidateVoucherLocked(voucher, expectedQuote, expectedMinDeltaMicrounits, now, out var channel);
            if (!validation.Succeeded)
            {
                return validation;
            }

            channel!.LastAcceptedSeq = voucher.Seq;
            channel.LastAcceptedCumulative = voucher.CumulativeMicrounits;
            channel.LatestAcceptedVoucher = voucher;
            return validation;
        }
    }

    /// <summary>
    /// Opcode 0x0404 SettleChannel: submits the single highest-seq cumulative PaymentVoucher to ISettlementAdapter
    /// in O(1) on-rail clearing regardless of how many vouchers were exchanged off-chain.
    /// </summary>
    public PaymentResult<SettlementReceipt> SettleChannel(ChannelId channelId, PaymentVoucher? latestVoucher = null)
    {
        var now = _clock.NowTicks;
        lock (_gate)
        {
            if (!TryGetOrHydrateChannelLocked(channelId, out var channel))
            {
                return PaymentResult.Fail<SettlementReceipt>(PaymentErrorCodes.SettlementFailed);
            }

            var voucher = latestVoucher ?? channel.LatestAcceptedVoucher ?? channel.LatestSentVoucher;
            if (voucher is null ||
                voucher.ChannelId != channelId ||
                voucher.Seq == 0 ||
                ((ushort)voucher.Flags & ~AllowedVoucherFlagsMask) != 0)
            {
                return PaymentResult.Fail<SettlementReceipt>(PaymentErrorCodes.InvalidVoucherSig);
            }

            if (voucher.IssuedTicks > channel.ExpiryTicks)
            {
                return PaymentResult.Fail<SettlementReceipt>(PaymentErrorCodes.ChannelExpired);
            }

            var digest = voucher.ComputeSigningDigest();
            if (!_identityService.VerifyPrincipalSignature(channel.Payer, voucher.SigAlg, digest, voucher.Signature.Span, nowTicks: voucher.IssuedTicks))
            {
                return PaymentResult.Fail<SettlementReceipt>(PaymentErrorCodes.InvalidVoucherSig);
            }

            var res = _settlementAdapter.SettleChannel(channelId, voucher, now);
            if (!res.Succeeded)
            {
                return res;
            }

            channel.SettledMicrounits = res.Value!.SettledMicrounits;
            channel.IsSettled = true;
            return res;
        }
    }

    /// <summary>
    /// Opcode 0x0404 DisputeChannel: supersedes a stale settlement attempt with a strictly higher-seq valid voucher
    /// within the adapter's dispute window.
    /// </summary>
    public PaymentResult<SettlementReceipt> DisputeChannel(ChannelId channelId, PaymentVoucher newerVoucher)
    {
        ArgumentNullException.ThrowIfNull(newerVoucher);
        var now = _clock.NowTicks;
        lock (_gate)
        {
            if (!TryGetOrHydrateChannelLocked(channelId, out var channel))
            {
                return PaymentResult.Fail<SettlementReceipt>(PaymentErrorCodes.SettlementFailed);
            }

            if (newerVoucher.ChannelId != channelId ||
                newerVoucher.Seq == 0 ||
                ((ushort)newerVoucher.Flags & ~AllowedVoucherFlagsMask) != 0)
            {
                return PaymentResult.Fail<SettlementReceipt>(PaymentErrorCodes.InvalidVoucherSig);
            }

            if (newerVoucher.IssuedTicks > channel.ExpiryTicks)
            {
                return PaymentResult.Fail<SettlementReceipt>(PaymentErrorCodes.ChannelExpired);
            }

            var digest = newerVoucher.ComputeSigningDigest();
            if (!_identityService.VerifyPrincipalSignature(channel.Payer, newerVoucher.SigAlg, digest, newerVoucher.Signature.Span, nowTicks: newerVoucher.IssuedTicks))
            {
                return PaymentResult.Fail<SettlementReceipt>(PaymentErrorCodes.InvalidVoucherSig);
            }

            var res = _settlementAdapter.DisputeChannel(channelId, newerVoucher, now);
            if (!res.Succeeded)
            {
                return res;
            }

            channel.SettledMicrounits = res.Value!.SettledMicrounits;
            channel.IsSettled = true;
            return res;
        }
    }

    /// <summary>
    /// Opcode 0x0405 QueryLedgerAndBudget: returns exact integer remaining_microunits, channel balances,
    /// unsettled exposure, and truthful CapDescriptor summary for R5-01 UX.
    /// </summary>
    public PaymentResult<BudgetAndLedgerSnapshot> QueryLedgerAndBudget(PaymentCapHandle capHandle)
    {
        lock (_gate)
        {
            if (!_paymentCaps.TryGetValue(capHandle.Id, out var cap))
            {
                return PaymentResult.Fail<BudgetAndLedgerSnapshot>(PaymentErrorCodes.Revoked);
            }

            var isRevoked = cap.IsRevoked();

            // Clamp effective remaining budget, max budget, NotAfter, and confirmation threshold across ancestors.
            var effectiveRemaining = cap.RemainingMicrounits;
            var effectiveMax = cap.MaxMicrounits;
            var effectiveNotAfter = cap.NotAfterTicks;
            var effectiveConfirm = cap.ConfirmAboveMicrounits;
            for (var cur = cap.Parent; cur is not null; cur = cur.Parent)
            {
                if (cur.RemainingMicrounits < effectiveRemaining)
                {
                    effectiveRemaining = cur.RemainingMicrounits;
                }

                if (cur.MaxMicrounits < effectiveMax)
                {
                    effectiveMax = cur.MaxMicrounits;
                }

                if (cur.NotAfterTicks is ulong parentNotAfter)
                {
                    effectiveNotAfter = effectiveNotAfter is ulong curNotAfter
                        ? Math.Min(curNotAfter, parentNotAfter)
                        : parentNotAfter;
                }

                if (cur.ConfirmAboveMicrounits is ulong parentConfirm)
                {
                    effectiveConfirm = effectiveConfirm is ulong curConfirm
                        ? Math.Min(curConfirm, parentConfirm)
                        : parentConfirm;
                }
            }

            var channelsBuilder = ImmutableArray.CreateBuilder<ChannelBalanceSummary>();
            ulong totalExposure = 0;

            foreach (var ch in _channels.Values)
            {
                if (ch.Payer != cap.PayerPrincipalId || ch.CurrencyId != cap.CurrencyId)
                {
                    continue;
                }

                var highestCum = Math.Max(ch.LastSentCumulative, ch.LastAcceptedCumulative);
                var unsettled = ch.IsSettled ? 0UL : (highestCum >= ch.SettledMicrounits ? highestCum - ch.SettledMicrounits : 0UL);
                totalExposure = checked(totalExposure + unsettled);
                channelsBuilder.Add(new ChannelBalanceSummary(
                    ch.ChannelId,
                    ch.Payer,
                    ch.Payee,
                    ch.CurrencyId,
                    ch.DepositMicrounits,
                    ch.LastSentCumulative,
                    ch.LastAcceptedCumulative,
                    ch.SettledMicrounits,
                    unsettled,
                    ch.IsSettled));
            }

            var caveats = BuildCaveats(cap.CurrencyId, effectiveMax, effectiveNotAfter, cap.RateLimit);
            var descriptor = new CapDescriptor(
                OsResourceKind.PaymentChannel,
                CapPermissions.Send | CapPermissions.Read | CapPermissions.Write,
                effectiveNotAfter ?? ulong.MaxValue,
                cap.DelegationDepth,
                IsRevocable: true,
                IsRemote: false,
                caveats,
                cap.DisplayLabel);

            return PaymentResult.Ok(new BudgetAndLedgerSnapshot(
                capHandle,
                cap.CurrencyId,
                effectiveMax,
                cap.SpentMicrounits,
                effectiveRemaining,
                effectiveConfirm,
                isRevoked,
                totalExposure,
                channelsBuilder.ToImmutable(),
                descriptor));
        }
    }

    private bool TryGetOrHydrateChannelLocked(ChannelId channelId, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out ChannelLedger? ledger)
    {
        if (_channels.TryGetValue(channelId, out ledger))
        {
            if (_settlementAdapter.TryGetChannel(channelId, out var remoteState) && remoteState is not null)
            {
                if (remoteState.DepositMicrounits > ledger.DepositMicrounits)
                {
                    ledger.DepositMicrounits = remoteState.DepositMicrounits;
                }

                if (remoteState.IsSettling || remoteState.IsFinalized)
                {
                    ledger.IsSettled = true;
                    ledger.SettledMicrounits = remoteState.SettledMicrounits;
                }
            }

            return true;
        }

        if (_settlementAdapter.TryGetChannel(channelId, out var state) && state is not null)
        {
            ledger = new ChannelLedger(state);
            if (state.IsSettling || state.IsFinalized)
            {
                ledger.IsSettled = true;
                ledger.SettledMicrounits = state.SettledMicrounits;
            }

            _channels[channelId] = ledger;
            return true;
        }

        ledger = null;
        return false;
    }

    private PaymentResult<ulong> ValidateVoucherLocked(
        PaymentVoucher voucher,
        PriceQuote? expectedQuote,
        ulong expectedMinDeltaMicrounits,
        ulong now,
        out ChannelLedger? channel)
    {
        channel = null;
        if (((ushort)voucher.Flags & ~AllowedVoucherFlagsMask) != 0)
        {
            return PaymentResult.Fail<ulong>(PaymentErrorCodes.InvalidVoucherSig);
        }

        if (!TryGetOrHydrateChannelLocked(voucher.ChannelId, out channel))
        {
            return PaymentResult.Fail<ulong>(PaymentErrorCodes.InvalidVoucherSig);
        }

        if (channel.IsSettled || now > channel.ExpiryTicks || voucher.IssuedTicks > channel.ExpiryTicks)
        {
            return PaymentResult.Fail<ulong>(PaymentErrorCodes.ChannelExpired);
        }

        if (voucher.Seq <= channel.LastAcceptedSeq || voucher.CumulativeMicrounits <= channel.LastAcceptedCumulative)
        {
            return PaymentResult.Fail<ulong>(PaymentErrorCodes.VoucherReplay);
        }

        if (voucher.CumulativeMicrounits > channel.DepositMicrounits)
        {
            return PaymentResult.Fail<ulong>(PaymentErrorCodes.InsufficientChannelFunds);
        }

        var delta = voucher.CumulativeMicrounits - channel.LastAcceptedCumulative;
        if (expectedQuote is not null)
        {
            if (now > expectedQuote.ValidUntilTicks ||
                expectedQuote.CurrencyId != channel.CurrencyId ||
                expectedQuote.ProviderPrincipalId != channel.Payee ||
                voucher.QuoteHash != expectedQuote.ComputeQuoteHash() ||
                delta < expectedMinDeltaMicrounits ||
                !_identityService.VerifyPrincipalSignature(expectedQuote.ProviderPrincipalId, expectedQuote.SigAlg, expectedQuote.ComputeSigningDigest(), expectedQuote.Signature.Span, now))
            {
                return PaymentResult.Fail<ulong>(PaymentErrorCodes.QuoteExpiredOrInvalid);
            }
        }
        else if (delta < expectedMinDeltaMicrounits)
        {
            return PaymentResult.Fail<ulong>(PaymentErrorCodes.QuoteExpiredOrInvalid);
        }

        var digest = voucher.ComputeSigningDigest();
        if (!_identityService.VerifyPrincipalSignature(channel.Payer, voucher.SigAlg, digest, voucher.Signature.Span, nowTicks: voucher.IssuedTicks))
        {
            return PaymentResult.Fail<ulong>(PaymentErrorCodes.InvalidVoucherSig);
        }

        return PaymentResult.Ok(delta);
    }

    private static ImmutableArray<Caveat> BuildCaveats(
        uint currencyId,
        ulong maxMicrounits,
        ulong? notAfterTicks,
        (uint MaxOps, ulong WindowTicks)? rateLimit)
    {
        var builder = ImmutableArray.CreateBuilder<Caveat>(3);
        builder.Add(Caveat.CreateBudgetCap(currencyId, maxMicrounits));
        if (notAfterTicks is ulong deadline)
        {
            builder.Add(Caveat.CreateNotAfter(deadline));
        }

        if (rateLimit is (var maxOps, var windowTicks))
        {
            builder.Add(Caveat.CreateRateLimit(maxOps, windowTicks));
        }

        return builder.ToImmutable();
    }
}
