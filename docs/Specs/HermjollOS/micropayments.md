---
id: SPEC-HERMJOLLOS-MICROPAYMENTS
title: HermjollOS Micropayment Protocol, Resource Metering, and Settlement Architecture
status: Accepted
date: 2026-12-08
dag_item: R4-01
tags:
  - spec
  - hermjoll-os
  - micropayments
  - metering
  - settlement
  - capabilities
---

# HermjollOS Micropayment Protocol, Resource Metering, and Settlement Architecture

Related: [[Specs/HermjollOS/README|HermjollOS Spec Index]] · [[Specs/HermjollOS/capability-model|Object-Capability Model]] · [[Specs/HermjollOS/identity|Identity Model]] · [[Specs/Network/caching-semantics|Cache StorageReceipt & IStorageQuotaPolicy]] · [[Specs/Network/ip-protocol|FLIP Transport]] · [[Specs/Governance/anti-abuse-storage-economics|R9-01 Diminishing Reciprocal Economics]] · [[plan_dag]]

## Goals & Non-Goals

- **Sub-cent, zero-latency resource exchange across the global single-system image:** Enable peers to meter and compensate each other for remote content-addressed storage (`R3-02` `StorageReceipt` / `RF = k` pinning), FLIP relay/bandwidth, and remote Laeradr compute slices without blocking the hot path on slow external payment rails.
- **Currency-agnostic & rail-agnostic (pluggable `ISettlementAdapter`):** HermjollOS does **not** mandate a single proprietary cryptocurrency. The same capability-scoped voucher protocol works over Lightning/L2 channels, fiat/stablecoin clearing rails, OR zero-fee internal `Domain` credit (e.g., Household or Company cost-center budgets!).
- **Zero surprise bills via capability-scoped `BudgetCap`:** There is no ambient access to a user's wallet. A compartment can **only** spend up to the explicit `BudgetCap(currency_id, max_microunits)` attenuated onto its `PaymentCap` (`R4-01 / cap-model`), and every paid resource action begins with a signed `PriceQuote`.
- **Bounded risk & cryptographic double-spend safety:** Monotonic PQ-signed cumulative `PaymentVoucher`s bound credit exposure strictly to `channel_deposit` (and optional peer credit limit), verify proof-of-delivery against `StorageReceipt` / block `ContentHash`es, and reject replays or over-drafts deterministically in `O(1)`.
- **Non-goals (deferred):** Specific third-party blockchain/Lightning/bank wire integrations live behind `ISettlementAdapter` plugins outside core `R4-04` (which ships a deterministic `InMemorySettlementAdapter` + `DomainCreditSettlementAdapter` for full V-model testing); wallet/spend-approval UI cards live in `R5-01 / cap-ux`.

## Design Decisions & Rationale

| Topic | Decision | Rationale |
|---|---|---|
| **Off-chain micropayment protocol** | **Currency-agnostic PQ-signed bidirectional Payment Channels + `O(1)` monotonic cumulative `PaymentVoucher`s backed by pluggable `ISettlementAdapter`:** Channel open/top-up/close runs asynchronously on any settlement rail (external crypto/fiat clearing or internal `Domain` credit), while hot-path micro-transfers exchange single cumulative PQ-signed vouchers in `O(1)`. | Achieves sub-millisecond per-request micropayments with zero external rail latency on the hot path, while keeping HermjollOS completely independent of any single currency or blockchain. |
| **Resource metering & spend limits** | **Explicit `BudgetCap(currency_id, max_microunits)` caveats + signed `PriceQuote`s before spending:** Storage (`R3-02` `IStorageQuotaPolicy`), bandwidth (`FlipRouter`), and compute (`CompartmentManager`) advertise signed `PriceQuote`s; compartments spend only through attenuated `PaymentCap`s with strict monotonic `BudgetCap` ceilings and optional human confirmation thresholds (`R5-01`). | Prevents rogue compartments from draining a user's wallet (strict POLA), allows transparent cost previews, and integrates cleanly with `R4-01 / cap-model`'s `CapDescriptor`. |
| **Settlement, proof-of-delivery & double-spend safety** | **Monotonic `(channel_id, seq, cumulative_microunits, receipt_hash, PQ_sig)` vouchers + `StorageReceipt` binding + bounded `channel_deposit` + periodic batch settlement (with zero-fee `Domain` peering policies):** Every new voucher supersedes earlier sequences; peers settle only the latest cumulative voucher on close or threshold; trusted `Domain` peers (Household/Company) can configure `ZeroFeePeering`. | Makes double-spending mathematically impossible within a channel, eliminates per-transfer settlement overhead, and lets families/companies share resources freely without payment friction. |

## Detailed Specification

### 1. Currency, Energy-Unit UI Representation & Settlement Abstraction (`CurrencyId` & `ISettlementAdapter`)

- **`CurrencyId` (`u32`):** Identifies the unit of account and settlement rail (e.g., `0x0000_0001 = EnergyCredit` [default abstract/reciprocal energy credit, **`1 microunit = 1 μJ`**], `0x0000_0002 = MicroUsd`, `0x0000_0003 = Millisat`, `0x8000_0000.. = Custom/Domain-Scoped`).
- All underlying protocol quantities are exact unsigned 64-bit integer **`microunits`** (`u64`) — **never floating-point** — eliminating rounding drift and cross-platform determinism hazards.
- **Default UI Representation — Micro-Joules (`μJ`) & SI Scaling (`R5-01 / cap-ux`):**
  - Purely for human-legible UI representation (while underlying protocol math stays abstract integer `u64`), HermjollOS defaults to an **energy-based unit** where **`1 microunit = 1 μJ` (micro-Joule)**:
    - `u64.MaxValue ≈ 1.84 × 10¹⁹ μJ ≈ 5.12 × 10⁶ kWh` — huge headroom with zero overflow, while the smallest billable quanta (`1 KiB-hour` storage, `1,000` rewrite steps) sit cleanly at `1–10 μJ`.
    - Gallery UI elements (Persona Picker, message thread Persona identifiers, `PriceQuote` previews, Notification Drawer approvals) auto-scale using standard SI prefixes: **`μJ`**, **`mJ`**, **`J`**, **`kJ`**, **`MJ`**, **`GJ`** (e.g., `Personal — Gordon · +42.8 kJ`, `Quote: 250 mJ / 64 KiB`), with signed `+`/`-` indicators for reciprocal mutual-credit / `DomainCredit` balances.
  - **Notional Reciprocal Baseline Rates (`1 kWh = 3.6 MJ`):**
    - **Notional Content Viewing (`ContentViewing`, automatic after `5 s` grace period):** `100 μJ / second` (`360 mJ / hour`) while the compartment is focused, debiting the reader's Persona and crediting the creator's Persona without approval prompts; stops automatically and grays out the compartment after `3 min` unfocused ([[Specs/UX/capability-and-identity-ux|Capability & Identity UX]] §4). Creators may publish a signed `"HQUO"` fee/rate **above** this system baseline, which requires explicit Notification Drawer approval.
    - **Provable Storage Credit & Rate (`StoragePinEpoch`):** Initial baseline slope `4 μJ / KiB-hour` (`~4.2 J / GiB-hour`, `~3.0 kJ / GiB-month`), subject to the **`R9-01` unified diminishing-return hyperbolic curve** below.
    - **WAN Bandwidth / Relay (`BandwidthBlock`):** `250 mJ` (`250,000 μJ`) per `64 KiB` block (`~4.1 kJ / GiB`; `10 mJ` LAN; `0 J` inside `FreeWithinDomain`).
    - **Provable Compute Credit & Rate (`ComputeSteps`):** Initial baseline slope `5 mJ` (`5,000 μJ`) per `1,000,000` Laeradr rewrite steps (`1 μJ / 200 steps`), sharing the **`R9-01` unified diminishing-return hyperbolic curve** below.
    - **System-Set Diminishing Reciprocal Credit (`R9-01` — [[Specs/Governance/anti-abuse-storage-economics]]):** Nodes providing provable storage (`StorageReceipt` leases) or provable compute (`ExecutionReceipt`s) for distinct introduced non-self counterparties convert verified work into unified baseline units (`delta_base_uj = storage_kibh * 4` or `rewrite_steps / 200`) feeding a single `Domain`-aggregated daily saturating hyperbolic curve:
      $$R_{\text{epoch}}(B) = \left\lfloor \frac{R_{\text{cap}} \cdot B}{B + B_{\text{half}}} \right\rfloor,\quad R_{\text{cap}} = B_{\text{half}} = 800{,}000{,}000\,\mu\text{J/day}\;(\approx 24\text{ kJ/month})$$
      with path-independent telescoping payout $\Delta R = R_{\text{epoch}}(B_{\text{prev}} + \Delta B) - R_{\text{epoch}}(B_{\text{prev}})$, a `25%` per-counterparty diversity cap, and a shared **`MaxReciprocalReserve = 72 kJ`** ceiling on system-minted reciprocal balances (human-to-human creator royalties via `PeerTransfer` remain uncapped). This keeps small/household hosting near `100%` baseline while eliminating perverse incentives to operate bulk media or compute farms.
- **`ISettlementAdapter` (pluggable settlement backend):**
  - `OpenChannel(payer_principal, payee_principal, currency_id, deposit_microunits, expiry_ticks) -> ChannelId`
  - `TopUpChannel(channel_id, additional_microunits) -> new_deposit_microunits`
  - `SettleChannel(channel_id, latest_voucher) -> SettlementReceipt` (submits the highest-`seq` valid cumulative voucher for final clearing)
  - `DisputeChannel(channel_id, newer_voucher) -> SettlementReceipt` (if a counterparty attempts to settle a stale `seq_old < seq_new`, submitting `newer_voucher` within `dispute_window_ticks` immediately supersedes it and enforces the rail's slash/penalty policy).
- **Zero-Fee `Domain` Peering Policy (`PeeringPolicy`):**
  - When two peers share a trusted `Domain` (verified via `MembershipCert`, `R4-01 / identity-spec`) configured with `PeeringPolicy = FreeWithinDomain` or `DomainCreditAccount`, `PaymentService` satisfies `IStorageQuotaPolicy` with zero external fees (optionally recording internal departmental accounting counters!).

---

### 2. Core Protocol Objects (Canonical Little-Endian Binary Layouts)

All signed payment structures use `R3-02` PQ-agile signatures (`Hybrid Ed25519 + ML-DSA-65` default) signed via `IdentityService.SignObject` (raw private keys never leave `IdentityService`).

#### 2.1 `PriceQuote` (`"HQUO"`)

Published by a provider (`CacheDaemon` / `FlipRouter` / remote `CompartmentManager`) before metered work begins:

| Offset | Field | Type | Description |
|---:|---|---|---|
| `0` | `magic` | `[u8; 4]` | `"HQUO"` (`0x48, 0x51, 0x55, 0x4F`) |
| `4` | `version` | `u16` | `1` |
| `6` | `resource_kind` | `u16` | `1 = StoragePinEpoch`, `2 = BandwidthBlock`, `3 = ComputeSteps`, `4 = ContentViewing` |
| `8` | `provider_principal_id` | `[u8; 32]` | Provider's `PrincipalId` (`R4-01 / identity-spec`) |
| `40` | `currency_id` | `u32` | Unit of account |
| `44` | `unit_size` | `u32` | Metering quantum (e.g., `65536` bytes per block, `1_000_000` rewrite steps, or `1 KiB-hour` storage) |
| `48` | `price_per_unit_microunits` | `u64` | Exact price per quantum |
| `56` | `valid_until_ticks` | `u64` | Quote expiration timestamp |
| `64` | `sig_alg` | `u8` | `R3-02` `SigAlg` |
| `65` | `sig_len` | `u16` | Signature length |
| `67` | `signature` | `[u8; sig_len]` | Provider signature over bytes `0..64` |

#### 2.2 `PaymentVoucher` (`"HVCH"`)

Monotonic cumulative state update exchanged between payer and payee over an open channel:

| Offset | Field | Type | Description |
|---:|---|---|---|
| `0` | `magic` | `[u8; 4]` | `"HVCH"` (`0x48, 0x56, 0x43, 0x48`) |
| `4` | `version` | `u16` | `1` |
| `6` | `flags` | `u16` | Bit `0`: `IsFinalClose`; others `0` (unknown fails closed) |
| `8` | `channel_id` | `[u8; 32]` | Unique channel identifier (`SHA-256("hermjoll:chan:v1\0" \|\| payer \|\| payee \|\| currency \|\| nonce)`) |
| `40` | `seq` | `u64` | Strictly increasing sequence number (`seq > last_accepted_seq`) |
| `48` | `cumulative_microunits` | `u64` | Cumulative total paid to payee on this channel (`last_cumulative < cumulative <= channel_deposit`) |
| `56` | `quote_hash` | `[u8; 32]` | `ContentHash` of the governing `PriceQuote` |
| `88` | `receipt_hash` | `[u8; 32]` | `ContentHash` of the delivered block, `StorageReceipt` (`R3-02`), or compute completion digest |
| `120` | `issued_ticks` | `u64` | `Clock` timestamp (`<= channel.expiry_ticks`) |
| `128` | `sig_alg` | `u8` | `R3-02` `SigAlg` |
| `129` | `sig_len` | `u16` | Signature length |
| `131` | `signature` | `[u8; sig_len]` | Payer signature over bytes `0..128` (domain-separated `"hermjoll:voucher:v1\0"`) |

**Voucher Validation Rules (Strict Fail-Closed, `O(1)`):**
1. `magic == "HVCH"`, `version == 1`, unknown `flags == 0`.
2. `channel_id` matches an open, non-expired channel (`Clock.Now <= channel.expiry_ticks`).
3. `seq > channel.last_accepted_seq` (otherwise `ERR(VoucherReplay)`).
4. `cumulative_microunits > channel.last_cumulative_microunits` (strict progress) AND `cumulative_microunits <= channel.deposit_microunits` (otherwise `ERR(InsufficientChannelFunds)`).
5. Delta `cumulative_microunits - channel.last_cumulative_microunits` covers the agreed `PriceQuote` delta AND PQ signature verifies against `payer_principal_id`'s active `SigningSubkey` (`ERR(InvalidVoucherSig)`).

---

### 3. Capability-Scoped Metering (`PaymentCap` & `IStorageQuotaPolicy` Integration)

#### 3.1 `PaymentCap` Attenuation (`BudgetCap` Caveat)

No compartment holds ambient wallet access. To pay for storage, bandwidth, or compute, a parent (or the Workspace shell on user consent) hands the compartment an attenuated **`PaymentCap`** (`R4-01 / cap-model` caretaker or `CapToken`) carrying:
- `BudgetCap(currency_id, max_microunits)` — hard cumulative spend ceiling (enforced atomically inside `PaymentService`; every spend decrements `remaining_microunits` before emitting a `PaymentVoucher`!).
- Optional `RateLimit(max_calls, window_ticks)` — caps spend velocity.
- Optional `NotAfter(ticks)` — bounds spend lifetime.
- Optional `ConfirmAboveMicrounits(threshold)` — if a single quote exceeds `threshold`, `PaymentService` pauses and returns `ERR(ConfirmationRequired)` so `R5-01 / cap-ux` can prompt the human!
- **Revocability:** Wrapping a `PaymentCap` in a `Membrane` (`RevokeHandle`) cuts all spending authority for that compartment immediately in `O(1)`!

#### 3.2 Concrete Hook into `R3-02` / `R3-04` `IStorageQuotaPolicy`

In `R3-02` `caching-semantics.md` and `R3-04` `ReplicationManager`, peer storage pinning is gated by `IStorageQuotaPolicy`:
1. **Before pinning/replicating (`RF = k`):** Requester fetches provider's signed `PriceQuote(StoragePinEpoch)`, checks it against its attenuated `PaymentCap`'s `BudgetCap`, and streams blocks + `PinManifest`.
2. **Proof-of-delivery exchange:** Provider stores/verifies the blocks and returns a signed `R3-02` `StorageReceipt(root_hash, replica_node_id, epoch, expires_ticks)`.
3. **Voucher release:** Requester verifies `StorageReceipt`, atomically deducts `cost_microunits` from its `PaymentCap` (and channel headroom), and sends `PaymentVoucher(receipt_hash = hash(StorageReceipt))` to the provider.
4. **Renewal & eviction:** On each storage epoch renewal, the provider returns a fresh challenge/receipt and receives the next monotonic `PaymentVoucher`. If payment stops, the provider cleanly drops the remote pin after `expires_ticks` (zero global lock-in!).

---

### 4. `PaymentService` Actor ABI & Standardized `PaymentError` Codes

| Opcode | Command | Required Perm | Summary |
|---:|---|---|---|
| `0x0400` | `MintPaymentCap` | `Admin` (on `wallet_cap`) | Creates an attenuated `PaymentCap` caretaker with mandatory `BudgetCap(currency_id, max_microunits)` + optional `NotAfter`/`RateLimit`/`ConfirmAbove`. |
| `0x0401` | `OpenChannel` / `TopUpChannel` | `Admin` (on `wallet_cap`) | Opens or tops up a payment channel with a peer via the configured `ISettlementAdapter`. |
| `0x0402` | `AuthorizeSpend` | `Write` (on `payment_cap`) | Validates `PriceQuote` + `receipt_hash`, decrements `PaymentCap` remaining budget atomically, and issues the next monotonic `PaymentVoucher`. |
| `0x0403` | `AcceptVoucher` | `Write` (on `provider_channel_cap`) | Validates an inbound `PaymentVoucher` in `O(1)` and credits the provider's channel ledger. |
| `0x0404` | `SettleChannel` / `DisputeChannel` | `Admin` (on `wallet_cap`) | Submits the highest-`seq` `PaymentVoucher` to `ISettlementAdapter` for batch settlement or stale-close dispute. |
| `0x0405` | `QueryLedgerAndBudget` | `Read` (on `payment_cap` or `wallet_cap`) | Returns exact integer `remaining_microunits`, channel balances, unsettled exposure, and `CapDescriptor` summary for `R5-01`. |

#### Standardized `PaymentError` Codes (`0x8300..0x833F`)

| Code | Variant | Meaning |
|---:|---|---|
| `0x8300` | `BudgetExhausted` | Spend exceeds the compartment's attenuated `BudgetCap` ceiling. |
| `0x8301` | `InsufficientChannelFunds` | Voucher `cumulative_microunits > channel.deposit_microunits` or integer overflow. |
| `0x8302` | `VoucherReplay` | Inbound voucher `seq <= last_accepted_seq` or `cumulative_microunits <= last_cumulative_microunits`. |
| `0x8303` | `InvalidVoucherSig` | Failed PQ signature verification or unknown `channel_id` / malformed `"HVCH"`. |
| `0x8304` | `ChannelExpired` | `Clock.Now > channel.expiry_ticks` or channel already closed/settled. |
| `0x8305` | `QuoteExpiredOrInvalid` | `PriceQuote` expired, bad signature, or `currency_id` mismatch with `PaymentCap`. |
| `0x8306` | `ConfirmationRequired` | Spend exceeds `ConfirmAboveMicrounits` threshold; human approval required (`R5-01`). |
| `0x8307` | `SettlementFailed` | Underlying `ISettlementAdapter` rejected open/top-up/settle/dispute. |

---

### 5. Accounting Invariants, Dispute Safety & Complexity Budgets (`R4-04` `1x -> 8x` Benchmarks `<= 9.0x`)

- **Complexity budgets:**
  - `AuthorizeSpend` / `AcceptVoucher` ledger & `BudgetCap` checks: **`O(1)`** indexed by `channel_id` / `payment_cap_id` (plus constant-time PQ signature).
  - Batch settlement of `N` vouchers on a channel: **`O(1)`** on-rail (only the single highest-`seq` cumulative voucher is submitted!).
- **Exact conservation of integer `microunits`:** All arithmetic MUST use checked `u64` operations (`checked` overflow guards; zero floating point).

## Invariants & Verification Criteria

1. **Strict `BudgetCap` confinement (zero wallet overrun):** A compartment holding a `PaymentCap` capped at `B` microunits MUST NEVER be able to cause cumulative charges `> B` across any number of concurrent or sequential `AuthorizeSpend` calls; call exceeding `B` MUST fail atomically with `ERR(BudgetExhausted)` leaving state unchanged.
2. **Exact double-entry conservation:** Across any sequence of `OpenChannel`, `AuthorizeSpend`, `AcceptVoucher`, and `SettleChannel` operations, `payer_available + sum(channel_locked) + sum(settled_to_payees) == initial_funds` MUST hold to the exact microunit.
3. **Strict voucher monotonicity & replay rejection:** Replaying an old `seq`, reusing a `seq` with a different amount, or attempting to decrease `cumulative_microunits` MUST fail with `ERR(VoucherReplay)`.
4. **Over-deposit & stale-close dispute protection:** A voucher exceeding `channel_deposit` MUST fail with `ERR(InsufficientChannelFunds)`; if a counterparty tries to settle a stale voucher `seq_old`, calling `DisputeChannel` with `seq_new > seq_old` MUST supersede it cleanly via `ISettlementAdapter`.
5. **Currency isolation:** Attempting to pay a `MicroUsd` `PriceQuote` using a `DomainCredit` `PaymentCap` MUST fail closed with `ERR(QuoteExpiredOrInvalid)`.
6. **Negative controls (for `R4-04` & `R4-05`):**
   - Concurrent `AuthorizeSpend` calls racing to spend `0.6 * B` twice on a `BudgetCap(B)` -> exactly one succeeds, the second fails with `ERR(BudgetExhausted)`.
   - Tampering with 1 byte of `PaymentVoucher` (`cumulative_microunits` or `receipt_hash`) -> `ERR(InvalidVoucherSig)`.
   - Submitting `seq == last_accepted_seq` or `cumulative == last_cumulative` -> `ERR(VoucherReplay)`.
   - Submitting a voucher with `cumulative_microunits == u64.MaxValue` or `> channel_deposit` -> `ERR(InsufficientChannelFunds)`.
   - Spending on a revoked `PaymentCap` membrane -> `ERR(Revoked)`.

## Open Questions

*(All `R4-01 / payments-spec` architectural decisions — currency-agnostic PQ-signed bidirectional Payment Channels with `O(1)` monotonic cumulative `PaymentVoucher`s over pluggable `ISettlementAdapter` rails, micro-Joule `μJ`–`GJ` energy-based UI representation with physically grounded reference debit & reciprocal hosting-credit rates, explicit capability-scoped `BudgetCap` caveats + signed `PriceQuote` metering integrated with `R3-02` `IStorageQuotaPolicy`/`StorageReceipt`, and bounded-deposit periodic batch settlement with stale-close dispute protection & zero-fee `Domain` peering — were approved and accepted by the human architect.)*
