using Hermjoll.OS.IdentityPayments.Identity;

namespace Hermjoll.OS.IdentityPayments.Payments;

/// <summary>
/// Authoritative settlement state of a bidirectional payment channel.
/// </summary>
public sealed record ChannelSettlementState(
    ChannelId ChannelId,
    PrincipalId Payer,
    PrincipalId Payee,
    uint CurrencyId,
    ulong DepositMicrounits,
    ulong SettledMicrounits,
    ulong HighestSettledSeq,
    ulong ExpiryTicks,
    bool IsSettling,
    bool IsFinalized,
    ulong DisputeWindowEndTicks);

/// <summary>
/// Final or disputed settlement receipt emitted by an ISettlementAdapter.
/// </summary>
public sealed record SettlementReceipt(
    ChannelId ChannelId,
    uint CurrencyId,
    PrincipalId Payer,
    PrincipalId Payee,
    ulong SettledSeq,
    ulong SettledMicrounits,
    ulong RefundedToPayerMicrounits,
    ulong SettledAtTicks,
    bool WasDisputeResolution,
    ulong SlashPenaltyMicrounits);

/// <summary>
/// Double-entry integer conservation snapshot for a CurrencyId.
/// </summary>
public readonly record struct ConservationSnapshot(
    uint CurrencyId,
    ulong TotalAvailableMicrounits,
    ulong TotalChannelLockedMicrounits,
    ulong TotalSettledToPayeesMicrounits)
{
    public ulong GrandTotalMicrounits => checked(TotalAvailableMicrounits + TotalChannelLockedMicrounits + TotalSettledToPayeesMicrounits);
}

/// <summary>
/// Pluggable currency-agnostic &amp; rail-agnostic settlement adapter interface
/// (SPEC-HERMJOLLOS-MICROPAYMENTS Section 1).
/// </summary>
public interface ISettlementAdapter
{
    PaymentResult<ChannelSettlementState> OpenChannel(
        PrincipalId payer,
        PrincipalId payee,
        uint currencyId,
        ulong depositMicrounits,
        ulong expiryTicks,
        ReadOnlySpan<byte> nonce);

    PaymentResult<ulong> TopUpChannel(ChannelId channelId, ulong additionalMicrounits);

    PaymentResult<SettlementReceipt> SettleChannel(ChannelId channelId, PaymentVoucher latestVoucher, ulong nowTicks);

    PaymentResult<SettlementReceipt> DisputeChannel(ChannelId channelId, PaymentVoucher newerVoucher, ulong nowTicks);

    bool TryGetChannel(ChannelId channelId, out ChannelSettlementState? state);
}

/// <summary>
/// Deterministic in-memory settlement rail with exact checked u64 double-entry conservation
/// (payer_available + sum(channel_locked) + sum(settled_to_payees) == initial_funds)
/// and stale-close dispute window enforcement.
/// </summary>
public sealed class InMemorySettlementAdapter : ISettlementAdapter
{
    private sealed class MutableChannel
    {
        public MutableChannel(
            ChannelId id,
            PrincipalId payer,
            PrincipalId payee,
            uint currencyId,
            ulong deposit,
            ulong expiryTicks)
        {
            Id = id;
            Payer = payer;
            Payee = payee;
            CurrencyId = currencyId;
            Deposit = deposit;
            LockedBalance = deposit;
            ExpiryTicks = expiryTicks;
        }

        public ChannelId Id { get; }

        public PrincipalId Payer { get; }

        public PrincipalId Payee { get; }

        public uint CurrencyId { get; }

        public ulong Deposit { get; set; }

        public ulong LockedBalance { get; set; }

        public ulong SettledMicrounits { get; set; }

        public ulong HighestSettledSeq { get; set; }

        public ulong ExpiryTicks { get; }

        public bool IsSettling { get; set; }

        public bool IsFinalized { get; set; }

        public ulong DisputeWindowEndTicks { get; set; }

        public ChannelSettlementState Snapshot() => new(
            Id,
            Payer,
            Payee,
            CurrencyId,
            Deposit,
            SettledMicrounits,
            HighestSettledSeq,
            ExpiryTicks,
            IsSettling,
            IsFinalized,
            DisputeWindowEndTicks);
    }

    private readonly Lock _gate = new();
    private readonly Dictionary<(PrincipalId Principal, uint CurrencyId), ulong> _availableBalances = [];
    private readonly Dictionary<(PrincipalId Principal, uint CurrencyId), ulong> _settledBalances = [];
    private readonly Dictionary<ChannelId, MutableChannel> _channels = [];
    private readonly ulong _disputeWindowTicks;
    private readonly ulong _staleCloseSlashMicrounits;

    public InMemorySettlementAdapter(ulong disputeWindowTicks = 60_000, ulong staleCloseSlashMicrounits = 0)
    {
        _disputeWindowTicks = disputeWindowTicks;
        _staleCloseSlashMicrounits = staleCloseSlashMicrounits;
    }

    /// <summary>
    /// Credits a principal's available balance in exact checked u64 microunits.
    /// </summary>
    public PaymentResult FundAccount(PrincipalId principalId, uint currencyId, ulong amountMicrounits)
    {
        if (principalId.IsZero)
        {
            return PaymentResult.Fail(PaymentErrorCodes.SettlementFailed);
        }

        lock (_gate)
        {
            var key = (principalId, currencyId);
            var current = _availableBalances.GetValueOrDefault(key);
            if (!TryCheckedAdd(current, amountMicrounits, out var updated))
            {
                return PaymentResult.Fail(PaymentErrorCodes.InsufficientChannelFunds);
            }

            _availableBalances[key] = updated;
            return PaymentResult.Ok();
        }
    }

    public ulong GetAvailableBalance(PrincipalId principalId, uint currencyId)
    {
        lock (_gate)
        {
            return _availableBalances.GetValueOrDefault((principalId, currencyId));
        }
    }

    public ulong GetSettledBalance(PrincipalId principalId, uint currencyId)
    {
        lock (_gate)
        {
            return _settledBalances.GetValueOrDefault((principalId, currencyId));
        }
    }

    public ConservationSnapshot GetConservationSnapshot(uint currencyId)
    {
        lock (_gate)
        {
            ulong totalAvail = 0;
            foreach (var (key, bal) in _availableBalances)
            {
                if (key.CurrencyId == currencyId)
                {
                    totalAvail = checked(totalAvail + bal);
                }
            }

            ulong totalLocked = 0;
            foreach (var ch in _channels.Values)
            {
                if (ch.CurrencyId == currencyId)
                {
                    totalLocked = checked(totalLocked + ch.LockedBalance);
                }
            }

            ulong totalSettled = 0;
            foreach (var (key, bal) in _settledBalances)
            {
                if (key.CurrencyId == currencyId)
                {
                    totalSettled = checked(totalSettled + bal);
                }
            }

            return new ConservationSnapshot(currencyId, totalAvail, totalLocked, totalSettled);
        }
    }

    public PaymentResult<ChannelSettlementState> OpenChannel(
        PrincipalId payer,
        PrincipalId payee,
        uint currencyId,
        ulong depositMicrounits,
        ulong expiryTicks,
        ReadOnlySpan<byte> nonce)
    {
        if (payer.IsZero || payee.IsZero || depositMicrounits == 0 || expiryTicks == 0)
        {
            return PaymentResult.Fail<ChannelSettlementState>(PaymentErrorCodes.SettlementFailed);
        }

        var channelId = ChannelId.Derive(payer, payee, currencyId, nonce);
        lock (_gate)
        {
            if (_channels.ContainsKey(channelId))
            {
                return PaymentResult.Fail<ChannelSettlementState>(PaymentErrorCodes.SettlementFailed);
            }

            var payerKey = (payer, currencyId);
            var avail = _availableBalances.GetValueOrDefault(payerKey);
            if (avail < depositMicrounits)
            {
                return PaymentResult.Fail<ChannelSettlementState>(PaymentErrorCodes.InsufficientChannelFunds);
            }

            _availableBalances[payerKey] = avail - depositMicrounits;
            var ch = new MutableChannel(channelId, payer, payee, currencyId, depositMicrounits, expiryTicks);
            _channels[channelId] = ch;
            return PaymentResult.Ok(ch.Snapshot());
        }
    }

    public PaymentResult<ulong> TopUpChannel(ChannelId channelId, ulong additionalMicrounits)
    {
        if (additionalMicrounits == 0)
        {
            return PaymentResult.Fail<ulong>(PaymentErrorCodes.SettlementFailed);
        }

        lock (_gate)
        {
            if (!_channels.TryGetValue(channelId, out var ch) || ch.IsSettling || ch.IsFinalized)
            {
                return PaymentResult.Fail<ulong>(PaymentErrorCodes.ChannelExpired);
            }

            var payerKey = (ch.Payer, ch.CurrencyId);
            var avail = _availableBalances.GetValueOrDefault(payerKey);
            if (avail < additionalMicrounits || !TryCheckedAdd(ch.Deposit, additionalMicrounits, out var newDeposit))
            {
                return PaymentResult.Fail<ulong>(PaymentErrorCodes.InsufficientChannelFunds);
            }

            _availableBalances[payerKey] = avail - additionalMicrounits;
            ch.Deposit = newDeposit;
            ch.LockedBalance = checked(ch.LockedBalance + additionalMicrounits);
            return PaymentResult.Ok(newDeposit);
        }
    }

    public PaymentResult<SettlementReceipt> SettleChannel(ChannelId channelId, PaymentVoucher latestVoucher, ulong nowTicks)
    {
        ArgumentNullException.ThrowIfNull(latestVoucher);
        if (latestVoucher.ChannelId != channelId)
        {
            return PaymentResult.Fail<SettlementReceipt>(PaymentErrorCodes.InvalidVoucherSig);
        }

        lock (_gate)
        {
            if (!_channels.TryGetValue(channelId, out var ch))
            {
                return PaymentResult.Fail<SettlementReceipt>(PaymentErrorCodes.SettlementFailed);
            }

            if (ch.IsFinalized || ch.IsSettling)
            {
                return PaymentResult.Fail<SettlementReceipt>(PaymentErrorCodes.ChannelExpired);
            }

            if (latestVoucher.CumulativeMicrounits > ch.Deposit)
            {
                return PaymentResult.Fail<SettlementReceipt>(PaymentErrorCodes.InsufficientChannelFunds);
            }

            var settled = latestVoucher.CumulativeMicrounits;
            var escrowOrRefund = ch.Deposit - settled;
            var payerKey = (ch.Payer, ch.CurrencyId);
            var payeeKey = (ch.Payee, ch.CurrencyId);

            if (!TryCheckedAdd(_settledBalances.GetValueOrDefault(payeeKey), settled, out var newPayeeSettled))
            {
                return PaymentResult.Fail<SettlementReceipt>(PaymentErrorCodes.InsufficientChannelFunds);
            }

            if (_disputeWindowTicks == 0)
            {
                if (!TryCheckedAdd(_availableBalances.GetValueOrDefault(payerKey), escrowOrRefund, out var newPayerAvail))
                {
                    return PaymentResult.Fail<SettlementReceipt>(PaymentErrorCodes.InsufficientChannelFunds);
                }

                _availableBalances[payerKey] = newPayerAvail;
                _settledBalances[payeeKey] = newPayeeSettled;
                ch.LockedBalance = 0;
                ch.SettledMicrounits = settled;
                ch.HighestSettledSeq = latestVoucher.Seq;
                ch.IsFinalized = true;
                ch.DisputeWindowEndTicks = nowTicks;

                return PaymentResult.Ok(new SettlementReceipt(
                    channelId,
                    ch.CurrencyId,
                    ch.Payer,
                    ch.Payee,
                    latestVoucher.Seq,
                    settled,
                    escrowOrRefund,
                    nowTicks,
                    WasDisputeResolution: false,
                    SlashPenaltyMicrounits: 0));
            }

            if (!TryCheckedAdd(nowTicks, _disputeWindowTicks, out var disputeEnd))
            {
                return PaymentResult.Fail<SettlementReceipt>(PaymentErrorCodes.SettlementFailed);
            }

            // Keep the unsettled remainder strictly escrowed in ch.LockedBalance until FinalizeChannel
            // or DisputeChannel so the payer cannot drain/re-lock refunded funds to defeat a dispute!
            _settledBalances[payeeKey] = newPayeeSettled;
            ch.LockedBalance = escrowOrRefund;
            ch.SettledMicrounits = settled;
            ch.HighestSettledSeq = latestVoucher.Seq;
            ch.IsSettling = true;
            ch.DisputeWindowEndTicks = disputeEnd;

            return PaymentResult.Ok(new SettlementReceipt(
                channelId,
                ch.CurrencyId,
                ch.Payer,
                ch.Payee,
                latestVoucher.Seq,
                settled,
                RefundedToPayerMicrounits: 0,
                nowTicks,
                WasDisputeResolution: false,
                SlashPenaltyMicrounits: 0));
        }
    }

    /// <summary>
    /// Finalizes a settling channel after its dispute window elapses, releasing escrowed remainder to the payer.
    /// </summary>
    public PaymentResult<SettlementReceipt> FinalizeChannel(ChannelId channelId, ulong nowTicks)
    {
        lock (_gate)
        {
            if (!_channels.TryGetValue(channelId, out var ch))
            {
                return PaymentResult.Fail<SettlementReceipt>(PaymentErrorCodes.SettlementFailed);
            }

            if (!ch.IsSettling || ch.IsFinalized || nowTicks <= ch.DisputeWindowEndTicks)
            {
                return PaymentResult.Fail<SettlementReceipt>(PaymentErrorCodes.ChannelExpired);
            }

            var refund = ch.LockedBalance;
            var payerKey = (ch.Payer, ch.CurrencyId);
            if (!TryCheckedAdd(_availableBalances.GetValueOrDefault(payerKey), refund, out var newPayerAvail))
            {
                return PaymentResult.Fail<SettlementReceipt>(PaymentErrorCodes.InsufficientChannelFunds);
            }

            _availableBalances[payerKey] = newPayerAvail;
            ch.LockedBalance = 0;
            ch.IsSettling = false;
            ch.IsFinalized = true;

            return PaymentResult.Ok(new SettlementReceipt(
                channelId,
                ch.CurrencyId,
                ch.Payer,
                ch.Payee,
                ch.HighestSettledSeq,
                ch.SettledMicrounits,
                refund,
                nowTicks,
                WasDisputeResolution: false,
                SlashPenaltyMicrounits: 0));
        }
    }

    public PaymentResult<SettlementReceipt> DisputeChannel(ChannelId channelId, PaymentVoucher newerVoucher, ulong nowTicks)
    {
        ArgumentNullException.ThrowIfNull(newerVoucher);
        if (newerVoucher.ChannelId != channelId)
        {
            return PaymentResult.Fail<SettlementReceipt>(PaymentErrorCodes.InvalidVoucherSig);
        }

        lock (_gate)
        {
            if (!_channels.TryGetValue(channelId, out var ch))
            {
                return PaymentResult.Fail<SettlementReceipt>(PaymentErrorCodes.SettlementFailed);
            }

            if (!ch.IsSettling || ch.IsFinalized || nowTicks > ch.DisputeWindowEndTicks)
            {
                return PaymentResult.Fail<SettlementReceipt>(PaymentErrorCodes.ChannelExpired);
            }

            if (newerVoucher.Seq <= ch.HighestSettledSeq || newerVoucher.CumulativeMicrounits <= ch.SettledMicrounits)
            {
                return PaymentResult.Fail<SettlementReceipt>(PaymentErrorCodes.VoucherReplay);
            }

            if (newerVoucher.CumulativeMicrounits > ch.Deposit)
            {
                return PaymentResult.Fail<SettlementReceipt>(PaymentErrorCodes.InsufficientChannelFunds);
            }

            var delta = newerVoucher.CumulativeMicrounits - ch.SettledMicrounits;
            if (ch.LockedBalance < delta)
            {
                return PaymentResult.Fail<SettlementReceipt>(PaymentErrorCodes.SettlementFailed);
            }

            var payerKey = (ch.Payer, ch.CurrencyId);
            var payeeKey = (ch.Payee, ch.CurrencyId);
            var remainingEscrow = ch.LockedBalance - delta;

            // Draw any configured slash penalty from remaining escrow first, then payer available balance.
            var slashFromEscrow = Math.Min(_staleCloseSlashMicrounits, remainingEscrow);
            var refundToPayer = remainingEscrow - slashFromEscrow;
            var remainingSlashTarget = _staleCloseSlashMicrounits - slashFromEscrow;
            var payerAvail = _availableBalances.GetValueOrDefault(payerKey);
            var slashFromAvail = Math.Min(remainingSlashTarget, payerAvail);
            var totalSlash = checked(slashFromEscrow + slashFromAvail);

            if (!TryCheckedAdd(payerAvail - slashFromAvail, refundToPayer, out var newPayerAvail) ||
                !TryCheckedAdd(_settledBalances.GetValueOrDefault(payeeKey), checked(delta + totalSlash), out var newPayeeSettled))
            {
                return PaymentResult.Fail<SettlementReceipt>(PaymentErrorCodes.InsufficientChannelFunds);
            }

            _availableBalances[payerKey] = newPayerAvail;
            _settledBalances[payeeKey] = newPayeeSettled;
            ch.LockedBalance = 0;
            ch.HighestSettledSeq = newerVoucher.Seq;
            ch.SettledMicrounits = newerVoucher.CumulativeMicrounits;
            ch.IsSettling = false;
            ch.IsFinalized = true;

            return PaymentResult.Ok(new SettlementReceipt(
                channelId,
                ch.CurrencyId,
                ch.Payer,
                ch.Payee,
                newerVoucher.Seq,
                newerVoucher.CumulativeMicrounits,
                refundToPayer,
                nowTicks,
                WasDisputeResolution: true,
                SlashPenaltyMicrounits: totalSlash));
        }
    }

    public bool TryGetChannel(ChannelId channelId, out ChannelSettlementState? state)
    {
        lock (_gate)
        {
            if (_channels.TryGetValue(channelId, out var ch))
            {
                state = ch.Snapshot();
                return true;
            }

            state = null;
            return false;
        }
    }

    private static bool TryCheckedAdd(ulong a, ulong b, out ulong result)
    {
        if (b > ulong.MaxValue - a)
        {
            result = 0;
            return false;
        }

        result = a + b;
        return true;
    }
}

/// <summary>
/// Internal zero-fee Domain credit settlement adapter verified via IdentityService MembershipCerts
/// (SPEC-HERMJOLLOS-MICROPAYMENTS Section 1: Household/Company cost-center budgets).
/// </summary>
public sealed class DomainCreditSettlementAdapter : ISettlementAdapter
{
    private readonly Lock _gate = new();
    private readonly IdentityService _identityService;
    private readonly InMemorySettlementAdapter _ledger;
    private readonly Dictionary<PrincipalId, PeeringPolicy> _domainPeeringPolicies = [];
    private readonly Dictionary<PrincipalId, ulong> _domainDepartmentalSettledTotals = [];

    public DomainCreditSettlementAdapter(IdentityService identityService, ulong disputeWindowTicks = 60_000)
    {
        ArgumentNullException.ThrowIfNull(identityService);
        _identityService = identityService;
        _ledger = new InMemorySettlementAdapter(disputeWindowTicks);
    }

    public void ConfigureDomainPeeringPolicy(PrincipalId domainId, PeeringPolicy policy)
    {
        lock (_gate)
        {
            _domainPeeringPolicies[domainId] = policy;
        }
    }

    public PeeringPolicy GetDomainPeeringPolicy(PrincipalId domainId)
    {
        lock (_gate)
        {
            return _domainPeeringPolicies.GetValueOrDefault(domainId, PeeringPolicy.StandardPaid);
        }
    }

    public PaymentResult AllocateDepartmentBudget(PrincipalId memberPersonaId, ulong creditMicrounits) =>
        _ledger.FundAccount(memberPersonaId, CurrencyIds.DomainCredit, creditMicrounits);

    public ulong GetDepartmentSettledTotal(PrincipalId domainId)
    {
        lock (_gate)
        {
            return _domainDepartmentalSettledTotals.GetValueOrDefault(domainId);
        }
    }

    public bool TryFindSharedPeeringDomain(PrincipalId peerA, PrincipalId peerB, out PrincipalId sharedDomainId, out PeeringPolicy policy)
    {
        lock (_gate)
        {
            PeeringPolicy foundPolicy = PeeringPolicy.StandardPaid;
            if (_identityService.TryFindSharedDomain(
                    peerA,
                    peerB,
                    out sharedDomainId,
                    d =>
                    {
                        var p = _domainPeeringPolicies.GetValueOrDefault(d.DomainId, PeeringPolicy.StandardPaid);
                        if (p is PeeringPolicy.FreeWithinDomain or PeeringPolicy.DomainCreditAccount)
                        {
                            foundPolicy = p;
                            return true;
                        }

                        return false;
                    }))
            {
                policy = foundPolicy;
                return true;
            }

            policy = PeeringPolicy.StandardPaid;
            return false;
        }
    }

    public PaymentResult<ChannelSettlementState> OpenChannel(
        PrincipalId payer,
        PrincipalId payee,
        uint currencyId,
        ulong depositMicrounits,
        ulong expiryTicks,
        ReadOnlySpan<byte> nonce)
    {
        if (currencyId != CurrencyIds.DomainCredit)
        {
            return PaymentResult.Fail<ChannelSettlementState>(PaymentErrorCodes.SettlementFailed);
        }

        if (!TryFindSharedPeeringDomain(payer, payee, out _, out _))
        {
            return PaymentResult.Fail<ChannelSettlementState>(PaymentErrorCodes.SettlementFailed);
        }

        return _ledger.OpenChannel(payer, payee, currencyId, depositMicrounits, expiryTicks, nonce);
    }

    public PaymentResult<ulong> TopUpChannel(ChannelId channelId, ulong additionalMicrounits) =>
        _ledger.TopUpChannel(channelId, additionalMicrounits);

    public PaymentResult<SettlementReceipt> SettleChannel(ChannelId channelId, PaymentVoucher latestVoucher, ulong nowTicks)
    {
        if (!_ledger.TryGetChannel(channelId, out var state) || state is null)
        {
            return PaymentResult.Fail<SettlementReceipt>(PaymentErrorCodes.SettlementFailed);
        }

        if (!TryFindSharedPeeringDomain(state.Payer, state.Payee, out var domainId, out _))
        {
            return PaymentResult.Fail<SettlementReceipt>(PaymentErrorCodes.SettlementFailed);
        }

        var res = _ledger.SettleChannel(channelId, latestVoucher, nowTicks);
        if (res.Succeeded)
        {
            lock (_gate)
            {
                var prev = _domainDepartmentalSettledTotals.GetValueOrDefault(domainId);
                _domainDepartmentalSettledTotals[domainId] = checked(prev + res.Value!.SettledMicrounits);
            }
        }

        return res;
    }

    public PaymentResult<SettlementReceipt> FinalizeChannel(ChannelId channelId, ulong nowTicks) =>
        _ledger.FinalizeChannel(channelId, nowTicks);

    public PaymentResult<SettlementReceipt> DisputeChannel(ChannelId channelId, PaymentVoucher newerVoucher, ulong nowTicks)
    {
        if (!_ledger.TryGetChannel(channelId, out var prevState) || prevState is null)
        {
            return PaymentResult.Fail<SettlementReceipt>(PaymentErrorCodes.SettlementFailed);
        }

        var prevSettled = prevState.SettledMicrounits;
        var res = _ledger.DisputeChannel(channelId, newerVoucher, nowTicks);
        if (res.Succeeded && TryFindSharedPeeringDomain(prevState.Payer, prevState.Payee, out var domainId, out _))
        {
            var added = checked((res.Value!.SettledMicrounits - prevSettled) + res.Value.SlashPenaltyMicrounits);
            lock (_gate)
            {
                var prev = _domainDepartmentalSettledTotals.GetValueOrDefault(domainId);
                _domainDepartmentalSettledTotals[domainId] = checked(prev + added);
            }
        }

        return res;
    }

    public bool TryGetChannel(ChannelId channelId, out ChannelSettlementState? state) =>
        _ledger.TryGetChannel(channelId, out state);

    public ConservationSnapshot GetConservationSnapshot() =>
        _ledger.GetConservationSnapshot(CurrencyIds.DomainCredit);
}
