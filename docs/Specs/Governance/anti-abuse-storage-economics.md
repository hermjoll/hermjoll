---
id: SPEC-GOV-STORAGE-ECONOMICS
title: Anti-Abuse Diminishing-Return Storage & Compute Economics and Trust-Scoped Pinning
status: Accepted
date: 2026-12-23
dag_item: R9-01
tags:
  - spec
  - governance
  - ethics
  - micropayments
  - storage
  - anti-abuse
---

# Anti-Abuse Diminishing-Return Storage & Compute Economics and Trust-Scoped Pinning

Related: [[Specs/Governance/README|Governance Spec Index]] · [[Specs/HermjollOS/micropayments|Micropayments & EnergyCredit]] · [[Specs/Network/caching-semantics|Multi-Tier Caching Semantics]] · [[Specs/Network/content-addressing|Content Addressing & ReadCap]] · [[Specs/HermjollOS/identity|Identity & Introductions]] · [[plan_dag]]

> **Status: Accepted (`R9-01` — Sealed `Done:` on 2026-12-23)** — Normative governance specification adopting **Option A1** (unified storage + compute saturating hyperbolic curve, $R_{\text{cap}} = B_{\text{half}} = 800\text{ J/day}$ / `~24 kJ/month`, `MaxReciprocalReserve = 72 kJ`), `ContactsAndDomainsOnly` default `PinAdmissionPolicy`, `25%` per-counterparty diversity caps, and zero-penalty local `UnpinAndEvict`. Unblocks **`R9-04`**.

---

## 1. Context & Current State Audit

### 1.1 Confirmed Current Behavior: Storage Rewards Are Linear

Today, HermjollOS's reciprocal storage hosting credit is **strictly linear** in `(stored_bytes × duration)`:

- **Normative spec (`[[Specs/HermjollOS/micropayments]]` §1):** Baseline storage hosting credit is **`4 μJ / KiB-hour`** (`~4.2 J / GiB-hour`, `~3.0 kJ / GiB-month`).
- **Native Verdandi implementation (`os-native/payments/Hermjoll.Native.Payments/Sources/pay_energy_ledger.vrd`, `CreditStorageHosting`):**
  ```verdandi
  let credit_uj = kib_hours * BaselineStorageRateUjPerKibHour() // 4u64 * kib_hours (linear)
  ```
- There is currently **no asymptotic curve**, **no per-epoch storage credit ceiling**, **no counterparty diversity cap**, and **no default trust-graph restriction** on which peers may submit `PushBlock` / `PinManifest` storage contracts.

### 1.2 Why Linear Storage Rewards Create a Perverse Incentive

1. **Bulk-Media Skew:** High-value personal and community artifacts in Hermjoll — journals, hypertext documentation, Verdandi `.lbc` code bundles, messages, structured diagrams, and contact graphs — typically occupy **kilobytes to tens of megabytes**. By contrast, abusive bulk media (piracy archives, CSAM, extremist video dumps, spam blobs) occupies **gigabytes to terabytes**. A linear per-KiB-hour reward pays **1,000×–1,000,000× more** to host bulk video than to host text, code, and community knowledge.
2. **Ciphertext Blindness Amplifier:** Because private `HJOB` objects are ciphertext-addressed (`ReadCap`, [[Specs/Network/content-addressing]]), an open anonymous linear storage market would create a financial incentive to operate high-capacity "bulletproof" blind-storage lockers.
3. **Misalignment with Notional Mutual Credit:** Per [[Specs/UX/capability-and-identity-ux]] §4, default `EnergyCredit` (`0x0000_0001`) is **notional reciprocal credit** designed to keep everyday reading, compute, and personal backup roughly self-balancing — **not** a yield-farming asset where industrial disk farms harvest unlimited balances.

### 1.3 Critical Threat Analysis: Why a Diminishing Curve Alone Fails Against Sybils

Replacing `R(S) = 4 * S` with a concave/asymptotic curve `R(S)` per `Persona` or per `NodeId` is necessary, **but insufficient on its own**:

- **The Sybil-Splitting Attack:** If an attacker can generate `10,000` free `Persona`s or `NodeId`s at zero cost and split `10 TiB` of abusive video into `1 GiB` per Sybil identity, total earnings become `10,000 × R(1 GiB)` — restoring **exact linear scaling** and completely bypassing the curve!
- **The Self-Mining Collusion Attack:** Even with a cap per identity, two Sybil identities controlled by the same attacker could exchange fake `StorageReceipt`s for random noise to mint reciprocal `EnergyCredit` up to the cap for free.

Therefore, this specification pairs a **pure-integer `u64` asymptotic storage curve** with **three structural anti-Sybil & anti-abuse defenses**.

---

## 2. Goals & Non-Goals

### Goals
1. **Diminishing / Asymptotic Storage Rewards:** Make marginal storage hosting credit approach `0 μJ` rapidly beyond normal personal/community backup volumes (`~1–10 GiB`), while keeping small/medium hosting (journals, code, family/team backups) well-rewarded.
2. **Path-Independent Exact Integer `u64` Arithmetic:** Zero floating-point math on Laeradr silicon (`O(1)` per receipt), preserving exact double-entry conservation (`EnergyLedger.CheckConservation`) and guaranteeing that splitting 1 large receipt into 1,000 small receipts yields **never more** than 1 combined receipt.
3. **Sybil & Anonymous-Locker Prevention:** Eliminate the open anonymous bulk-file dropbox vector by making **trust-scoped pinning** the default `IStorageQuotaPolicy` and binding reciprocal storage credit to introduced non-self counterparties with per-counterparty caps.
4. **Local Operator Sovereignty:** Preserve every node operator's unconditional right to refuse or unpin any remote `PinManifest` at any time without penalty.

### Non-Goals
- Client-side plaintext content scanning (incompatible with private ciphertext-addressed `ReadCap` blocks and introduces surveillance/false-positive hazards; abuse prevention operates via economic disincentives, trust-graph admission, and operator sovereignty).
- Changing creator-set paid-content quotes (`PriceQuote`) or `Domain`-internal commercial storage agreements backed by external `ISettlementAdapter` rails (those remain explicitly opt-in and user-approved per [[Specs/HermjollOS/micropayments]]).

---

## 3. Normative Reciprocal Reward Curve — Option A1 (Unified Storage + Compute, Exact Integer `u64`)

### 3.1 Unified Baseline Hosting Work Unit (`base_uj`)

Per architect decision (`R9-01`), **both** reciprocal storage hosting (`CreditStorageHosting`) and reciprocal compute hosting (`CreditComputeWork`) share a single Domain-aggregated diminishing-return curve so an adversary cannot double-dip across bulk storage and bulk compute farms:

- **Verified Storage Receipt (`StorageReceipt`):** $\Delta B_{\text{storage}} = \text{kib\_hours} \times 4\,\mu\text{J}$ (baseline `4 μJ / KiB-hour`).
- **Verified Compute Receipt (`ExecutionReceipt`):** $\Delta B_{\text{compute}} = \lfloor \text{rewrite\_steps} / 200 \rfloor\,\mu\text{J}$ (baseline `5 mJ / 1,000,000` rewrite steps).

Let $B$ be the cumulative baseline-valued reciprocal work (`storage_base_uj + compute_base_uj`, exact integer `u64`) credited to an owning **`Domain`** during the current **Daily Accounting Epoch** (keyed by `JulianDayNumber`, resetting deterministically at UTC day rollover).

### 3.2 Approved Curve: Saturating Rational Hyperbolic Curve (Option A1 — Michaelis–Menten)

$$R_{\text{epoch}}(B) = \left\lfloor \frac{R_{\text{cap}} \cdot B}{B + B_{\text{half}}} \right\rfloor$$

- **Normative Parameters (`R9-01` Accepted):**
  - **Daily asymptotic ceiling ($R_{\text{cap}}$):** **`800,000,000 μJ / day`** (`800 J / day`, equivalent to **`24 kJ / 30-day month`** — covering `~13.3 hours/day` of continuous content reading at `1 mJ/min`).
  - **Half-saturation work ($B_{\text{half}}$):** **`800,000,000 μJ / day`** (`B_half == R_cap`), which mathematically guarantees:
    1. **Exact `100%` initial slope at $B \to 0$:** $\left.\frac{dR}{dB}\right|_{B=0} = \frac{R_{\text{cap}}}{B_{\text{half}}} = 1$, preserving the exact baseline rates (`4 μJ / KiB-h` storage and `5 mJ / 1M steps` compute) for everyday human-scale participation.
    2. **Half-saturation (`50%` of `R_cap`)** at `~8 GiB` sustained storage (`~201M KiB-h/day`) OR `160 × 10^9` hosted rewrite steps/day (`~1.85M` steps/sec), or any linear combination of both.
    3. **Pure `O(1)` overflow-safe integer math:** `MulDivU64(R_cap, B, B + R_cap)` using a 128-bit intermediate product (zero floating-point operations, zero lookup tables).
- **Path-Independent Marginal Payout (Anti-Split Invariant):**
  Every incremental verified receipt adding $\Delta B$ to the owning `Domain`'s daily accumulator $B_{\text{prev}}$ pays the exact telescoping difference:
  $$\Delta R = R_{\text{epoch}}(B_{\text{prev}} + \Delta B) - R_{\text{epoch}}(B_{\text{prev}})$$
  For any partition $\sum \Delta B_i = B_{\text{total}}$, $\sum \Delta R_i \equiv R_{\text{epoch}}(B_{\text{total}})$ exactly — splitting a receipt into 1,000 micro-receipts yields **zero** rounding gain.

*(Alternative curves considered and rejected during `R9-01` review: Option A2 integer `ilog2` Q8.8 lacked a natural hard asymptote without a separate clamp and had a steeper small-volume knee; Option A3 progressive brackets introduced discontinuous rate cliffs.)*

### 3.3 Payout Behavior Across Scale (30-Day Equivalent Sustained Hosting)

| Sustained Hosted Storage (or Equivalent Compute) | Legacy Linear (`4 μJ/KiB-h`) | **Approved Option A1 (`B_half = R_cap = 24 kJ/mo`)** | Effective Marginal Share |
|---|---:|---:|---:|
| `100 MiB` *(text/code)* | `0.295 kJ` | **`0.291 kJ`** | `98.8%` of baseline |
| `1 GiB` *(personal)* | `3.02 kJ` | **`2.68 kJ`** | `88.8%` of baseline |
| `8 GiB` *(household / `160B` steps/day)* | `24.16 kJ` | **`12.04 kJ`** | `50.0%` of `R_cap` |
| `32 GiB` *(community)* | `96.64 kJ` | **`19.23 kJ`** | `80.1%` of `R_cap` |
| `100 GiB` *(small video)* | `302.0 kJ` | **`22.23 kJ`** | `92.6%` of `R_cap` |
| `1 TiB` *(video host)* | `3,092 kJ` | **`23.81 kJ`** | `99.2%` of `R_cap` |
| `10 TiB` *(bulk farm)* | `30,924 kJ` | **`23.98 kJ`** | **`99.9%` (`~0` marginal)** |

Going from `32 GiB` to `10 TiB` (**320× more disk & bandwidth**) increases earnings by **`320×`** under legacy linear pricing vs. only **`+4.75 kJ` (`+1.25×`)** under Option A1!

---

## 4. Structural Anti-Sybil & Anti-Abuse Safeguards

To close the Sybil-splitting and anonymous-locker loopholes, `R9-01` proposes four complementary mechanisms layered over existing `R3-02` / `R4-01` / `R8-17` primitives:

### 4.1 Trust-Scoped Default Pinning (`PinAdmissionPolicy`)

Update `IStorageQuotaPolicy` ([[Specs/Network/caching-semantics]] §5) with an explicit default admission enum:

| Policy Mode | Who Can Pin (`PushBlock` / `PinManifest`) on This Node | Default? |
|---|---|---|
| `SelfDomainOnly` (`0`) | Only devices enrolled in the user's own `Domain`s. | Optional (strictest) |
| **`ContactsAndDomainsOnly` (`1`)** | Own `Domain`s + explicitly introduced `Contacts` (mutual vouch or offline invite, `R8-16`/`R8-17`) + explicitly joined `Domain`s / subscribed Directory publishers. | **YES (Normative Default)** |
| `OpenPublicCache` (`2`) | Any peer (subject to local byte quota & rate limits). Requires explicit `MachineAdminCapSet` opt-in + UX legal-responsibility warning. | No (Opt-in only) |

- **Why this matters:** Under `ContactsAndDomainsOnly`, a random criminal actor **cannot** spray encrypted bulk video across strangers' Hermjoll machines. Every remote byte you host comes from a real human Contact or Domain you chose to peer with — and you always know *which* Contact or Domain owns each `PinManifest`.

### 4.2 Domain-Aggregated Epoch Accounting & Counterparty Diversity Cap

1. **Aggregate at Owning `Domain`, Not Per-`Persona` or Per-`NodeId`:**
   - All `Persona`s owned by the same `Domain` share one `DomainStorageEpochAccumulator`, preventing trivial multi-`Persona` splitting inside one personal `Domain`.
2. **Counterparty-Bound Verified `StorageReceipt`s:**
   - To earn reciprocal `EnergyCredit`, a `StorageReceipt` MUST be co-signed by a **distinct introduced counterparty** (`counterparty_domain_id != host_domain_id`), verified against the local introduced-Contacts / joined-Domains trust table.
   - **Per-Counterparty Diversity Cap (`MaxSingleCounterpartyShare = 25%` of `R_cap`):** No single counterparty `Domain` may contribute more than `R_cap / 4` of your epoch storage ceiling. Reaching `100%` of `R_cap` requires genuinely serving **at least 4 distinct introduced counterparties** (defeating 2-node Sybil self-mining pairs).
3. **Optional Reciprocal Credit Balance Soft-Cap (`MaxReciprocalReserve`):**
   - Because default `EnergyCredit` (`0x0000_0001`) is **notional mutual credit** (non-transferable to fiat/crypto exchanges, strictly for offsetting usage inside Hermjoll), cap positive storage-minted reciprocal reserve at **`3 × R_cap_monthly`** (e.g., `72 kJ`).
   - Once a `Domain`'s `EnergyCredit` balance is at or above `MaxReciprocalReserve`, additional storage hosting earns **`0 μJ`** until the user actually *spends* energy reading/computing on the network. (Creator royalties paid by other humans via `PeerTransfer` are **never** capped by `MaxReciprocalReserve` — only system-minted storage/compute credits are!)

### 4.3 Local Right to Unpin & Refuse (`UnpinAndEvict`)

- Any node operator or `MachineAdmin` may inspect hosted `PinManifest`s grouped by owning Contact/`Domain` (size, object count, lease expiry) in `System -> Machine` and click **`Unpin & Evict`** at any time.
- Unpinning immediately removes the `PinManifest` from `PinSet`, zeroes/reclaims its `T2` blocks, notifies the peer with `StorageLeaseTerminated` (best-effort), and incurs **zero debt penalty** (the host simply stops accruing future storage receipts for those blocks).

---

## 5. Exact Wire & Ledger Changes (Preview for `R9-04`)

- **Ledger (`os-native/payments/.../pay_energy_ledger.vrd`):**
  - Replace linear `kib_hours * 4u64` in `CreditStorageHosting` AND linear `rewrite_steps / 200u64` in `CreditComputeWork` with a single shared `ComputeMarginalReciprocalCredit(epoch_base_uj, delta_base_uj, counterparty_accum_uj, current_balance_uj)` using pure `u64` overflow-safe `MulDivU64(R_cap, B, B + R_cap)`.
  - Track per-`Domain` `(epoch_day : u64, epoch_base_uj : u64)` plus compact bounded per-counterparty epoch tally (`<= 16` slots per epoch), reset deterministically when `julian_day_index` advances, and clamp system-minted credits at `MaxReciprocalReserve = 72_000_000_000u64` (`72 kJ`).
  - Keep `CheckConservation()` exact (`sum(bal) + sum(escrow) == total_initial + total_reciprocal_minted`).
- **Persistence / Cache (`os-native/persistence/`):**
  - Enforce `PinAdmissionPolicy` (`ContactsAndDomainsOnly` default) on inbound `PushBlock` / `PinManifest` before writing to `T2` `DiskEdgeActor`.
- **Error Codes (`0x8320..0x832F` under `PaymentError`):**
  - `0x8320 ErrStorageUntrustedCounterparty` — Counterparty is neither self-Domain, introduced Contact, nor joined Domain.
  - `0x8321 ErrStorageSelfReceiptRejected` — Self-signed or same-`Domain` receipt cannot mint reciprocal storage credit.
  - `0x8322 ErrStorageEpochCapReached` — Epoch or reciprocal reserve ceiling reached (`0 μJ` marginal credit; storage still permitted on goodwill/reciprocal basis without minting).

---

## 6. Invariants & Verification Criteria (for `R9-04` & `R9-07`)

1. **Asymptotic Bound:** For any sequence of valid receipts totaling up to `100 TiB-months`, total minted storage credit in an epoch MUST strictly satisfy `0 <= minted <= R_cap`.
2. **Path Independence (Anti-Split):** Crediting `N` receipts of `ΔS` each MUST produce `<=` (and within `<= N` truncation units, or exact equality with cumulative accumulator) the credit of a single receipt of `N * ΔS` — zero rounding-arbitrage profit!
3. **Zero Self-Mining & Counterparty Diversity:** Same-`Domain` receipts MUST fail with `ErrStorageSelfReceiptRejected`; a single counterparty `Domain` MUST never mint more than `R_cap / 4` in an epoch; unintroduced strangers MUST be rejected under default `ContactsAndDomainsOnly` `PinAdmissionPolicy`.
4. **Conservation & Scaling:** `EnergyLedger.CheckConservation()` holds after every operation; `1x -> 8x` Release benchmarks in `benchmarks/os-native-idpay/` MUST stay `<= 9.0x` work & allocations (`O(1)` per receipt).
5. **Unified Storage + Compute Curve:** Verify that combined storage (`CreditStorageHosting`) and compute (`CreditComputeWork`) receipts for the same `Domain` share one `epoch_base_uj` accumulator, one `R_cap = 800 J/day` asymptote, one `MaxSingleCounterpartyShare = 25%` cap, and one `MaxReciprocalReserve = 72 kJ` reserve ceiling (while `PeerTransfer` creator royalties remain uncapped).

---

## 7. Open Questions

*(All `R9-01` architectural decisions — Option A1 saturating rational hyperbolic curve `R_epoch(B) = floor(R_cap * B / (B + B_half))` with `R_cap = B_half = 800 J/day` (`24 kJ/month`) and `MaxReciprocalReserve = 72 kJ` shared uniformly across both storage hosting and compute hosting, `ContactsAndDomainsOnly` strict default `PinAdmissionPolicy` blocking anonymous bulk storage unless explicitly opted in by a `MachineAdmin`, Domain-aggregated epoch accounting with `25%` per-counterparty diversity caps, and zero-penalty local `UnpinAndEvict` — were reviewed and accepted by the human architect on 2026-12-23.)*
