---
id: SPEC-GOV-LEGAL-PROCESS
title: Legal-Process Capabilities, Threshold Custody & Warrant Transparency
status: Accepted
date: 2026-12-23
dag_item: R9-02
tags:
  - spec
  - governance
  - legal
  - ethics
  - capabilities
  - cryptography
---

# Legal-Process Capabilities, Threshold Custody & Warrant Transparency

Related: [[Specs/Governance/README|Governance Spec Index]] · [[Specs/HermjollOS/capability-model|Capability Model]] · [[Specs/HermjollOS/identity|Cryptographic Identity]] · [[Specs/Network/content-addressing|Content Addressing & ReadCap]] · [[Specs/Network/ip-protocol|FLIP Transport & Security]] · [[Specs/HermjollOS/native-boot-and-tcb|Native Boot & TCB]] · [[Specs/UX/capability-and-identity-ux|Capability & Identity UX]] · [[plan_dag]]

> **Status: Accepted (`R9-02` — Sealed `Done:` on 2026-12-23)** — Normative architecture and ADR adopting **Option A** (`Domain`-scoped opt-in `3-of-5` `DomainComplianceAnchor` ONLY; **Personal `Domain`s strictly E2E private with zero global backdoor**), independent `7-day` `StorageEpochKey(e)` rotation, `<= 90-day` single-target read-only `NonDelegatable` `"HLGC"` `LegalReadCap`s, mandatory Warrant Transparency Log (`<= 90-day` max statutory sealing delay), and unspoofable UX disclosure. Unblocks **`R9-05`**.

---

## 1. The Question & The Cryptographic Reality Check

### Architect's Question
> *"Would it be possible to have an offline (in cold storage with a lawyer, say) key which, upon a legitimate request from law enforcement, could be used to mint a read-only capability for some domain or persona for a given span of time?"*

### Direct Technical Answer: Authorization vs. Decryption

In HermjollOS's three-layer capability model ([[Specs/HermjollOS/capability-model]]), **authorization and decryption are mathematically distinct**:

| Layer | Hermjoll Primitive | What an Offline Cold-Storage Key CAN Do *Without* Key Escrow | What It *CANNOT* Do Without Cryptographic Key Escrow |
|---|---|---|---|
| **Layer 3: Service Authorization** | Signed `"HCAP"` `CapToken` | **YES** — If the TCB / microkernel trusts a `LegalProcessTrustAnchor`, an offline key can mint a time-bounded (`[NotBefore, NotAfter]`), read-only (`Read`), `NonDelegatable` `LegalReadCap` authorizing a compliant live node or Directory/Relay service to read **unencrypted** objects, public `SignedRoot`s, Directory entries, peering metadata, or **currently unlocked in-RAM state** of a target `Persona`/`Domain`. | Cannot compel a modified/forked client that removed the trust anchor, nor read an offline powered-off machine. |
| **Layer 2: Encrypted Content** | `ReadCap` (AEAD `ChaCha20-Poly1305` on private `HJOB`s), `HVLT` (`Argon2id` Vault), `HANT` (Private Annotations) | **NO** — Holding a signed `LegalReadCap` proves *permission*, not the 256-bit AEAD decryption key. | **Requires Key Escrow:** Every `Persona`/`Domain` would have to wrap its working storage keys to an offline `LegalEscrowPublicKey` (`X25519 + ML-KEM-768`) at creation/rotation time. |
| **Transport Layer** | `PQ-FLIP` (`X25519 + ML-KEM-768` ephemeral sessions) | **NO** — Ephemeral session keys provide forward secrecy; passive wiretaps remain undecryptable. | Decrypting transit traffic would require either live endpoint cooperation while unlocked OR escrow of session keys (which destroys forward secrecy). |

**Bottom line:**
- **Yes, it is technically buildable** — including genuine cryptographic time-bounding via **epoch-rotated subkeys** (Section 4) so a warrant for `[T_start, T_end]` cannot decrypt data from before `T_start` or after `T_end`!
- **However**, any global key-escrow mechanism carries **five serious security, legal, and open-source trade-offs** that must be weighed honestly before committing to an architecture.

---

## 2. Threat Model & Hard Realities

Any proposal for offline legal-process capabilities MUST confront these five realities head-on:

1. **Single-Key Catastrophe ("One Lawyer's Safe"):**
   - A single private key held by one lawyer or organization is an existential honeypot for nation-state intelligence agencies, organized crime, insider coercion, or accidental loss.
   - **Mandatory Engineering Invariant:** If *any* legal-process authority exists in Hermjoll, it MUST NEVER be a single key. It MUST use **`M-of-N` threshold custody** (e.g., `3-of-5` independent fiduciaries holding air-gapped hardware security modules across independent institutions — e.g., legal counsel, independent civil-liberties ombudsman, security foundation steward — so no single compromised or coerced custodian can mint a capability).
2. **Multi-Jurisdiction & Secret Gag-Order Conflict:**
   - "Legitimate request from law enforcement" is jurisdiction-dependent. If a global escrow key exists, courts and intelligence services in *multiple* countries — including authoritarian regimes or democratic agencies issuing secret gag orders — can legally compel the custodians under threat of contempt/imprisonment.
3. **The Open-Source Forkability Paradox (Crucial!):**
   - HermjollOS is open-source, self-hosted, and intentionally malleable (`R5-01` live system coding).
   - If global key escrow is built into the client, **sophisticated criminal adversaries can simply recompile a 5-line fork that skips wrapping their keys to the escrow key** — leaving *only* honest, law-abiding users exposed to the golden-key attack surface!
   - The *only* way to prevent clients from omitting escrow is **mandatory remote hardware attestation + refusing unattested/modified binaries from peering** — which would convert Hermjoll into a closed, locked-down platform incompatible with open-source user sovereignty.
4. **The Time-Span Leakage Trap (Static Key vs. Epoch-Sliced Keys):**
   - If an escrow key wraps a `Persona`'s **long-term master key**, unwrapping it for a 30-day warrant would mathematically allow reading *all past and future* data forever.
   - True cryptographic time-bounding `[T_start, T_end]` requires **epoch-sliced storage keys** (`StorageEpochKey(e)` rotated daily/weekly with independent CSPRNG entropy) AND an **air-gapped custodian ceremony** that returns ONLY the unwrapped `StorageEpochKey(e)` values for `e ∈ [T_start, T_end]` — never the escrow private key itself.
5. **Silent Mass-Surveillance Risk:**
   - Without public verifiability, users have zero assurance that a legal-process key is only used for narrow, lawful warrants rather than bulk dragnet access.
   - Any legal-process key MUST therefore enforce **structural single-target scope** (wildcard/global tokens rejected in code) AND publish every issuance into a **cryptographic Warrant Transparency Log** (allowing a bounded statutory sealing delay, e.g., `<= 90 days`, after which non-secret warrant issuance metadata is publicly auditable).

---

## 3. Four Architectural Options

| Dimension | **Option A *(Recommended)*: `Domain`-Scoped Opt-In Compliance Escrow + Zero Global Personal Backdoor** | **Option B: Global `M-of-N` Threshold Escrow + Epoch Keys + Warrant Transparency Log** | **Option C: Metadata & Live-Node Authorization-Only `LegalReadCap` (Zero At-Rest Key Escrow)** | **Option D: Pure Zero-Backdoor E2E Encryption (No Legal Key in Protocol)** |
|---|---|---|---|---|
| **Personal `Domain`s** | Strictly E2E encrypted; **zero** global escrow key. | Escrowed to global `M-of-N` cold-storage custodians. | Strictly E2E encrypted; only public/metadata/live-unlocked scope. | Strictly E2E encrypted; zero protocol hook. |
| **Organizational / Hosted `Domain`s** | **First-class `M-of-N` `DomainComplianceAnchor`** (explicitly shown in UX before joining!). | Escrowed to global `M-of-N` (+ optional org anchor). | Org may hold own `Domain` keys per `R4-01`. | Org may hold own `Domain` keys per `R4-01`. |
| **Time-Bounded Read-Only Capability (`[T_start, T_end]`)** | **YES** (for any `Domain` that configures a `DomainComplianceAnchor`, using epoch-sliced keys!). | **YES** (globally across honest clients, using epoch-sliced keys). | Partial (authorization only; cannot decrypt offline `ReadCap`s). | No protocol minting; relies on endpoint device/owner compulsion. |
| **Global Golden-Key Honeypot?** | **NO** (each institutional `Domain` has its own isolated anchor). | **YES** (global `M-of-N` target, mitigated by threshold + transparency log). | Medium (live-node read authority on honest unlocked nodes). | **NO**. |
| **Open-Source Forkability Paradox** | **Avoided!** An org `Domain` can validly require its own employees/members to wrap `Domain`-owned objects to the `DomainComplianceAnchor` before the `Domain` accepts/pins them! | **Exposed** (malicious forks can strip global escrow unless attestation locks down the OS). | **Exposed** (forks can ignore `LegalReadCap`). | **Avoided**. |
| **Multi-Jurisdiction Compulsion** | **Localized** (each org/community `Domain` lives in its own legal jurisdiction). | **Severe** (global custodians exposed to conflicting international warrants). | **Severe**. | **Eliminated** at protocol level. |
| **Anti-Abuse Effectiveness ("Wretched Hive")** | **Strong** when paired with `R9-01` (asymptotic storage + trust-scoped pinning) + `R9-03` (Relay/Directory governance & epoch reset). | **Moderate** (helps against unsophisticated abusive users on stock clients; bypassed by forked clients). | **Limited** (metadata & Relay logs only). | **Strong on economics** via `R9-01` + `R9-03`; standard legal process at endpoints/relays. |

### Normative Decision: Option A (`Domain`-Scoped Opt-In `ComplianceAnchor` Only)

On 2026-12-23, the human architect selected **Option A**:

1. **Enterprises, schools, public institutions, regulated services, and hosted community `Domain`s** get a first-class, cryptographically sound **`DomainComplianceAnchor`** requiring **`3-of-5` independent cold-storage custodians** (`threshold_m >= 3, total_n >= 5`, default `3-of-5`; single-key `1-of-1` custody is strictly forbidden in code and wire validation) that can mint **time-bounded `[T_start, T_end]`, read-only, single-`Persona`/`Domain` `"HLGC"` `LegalReadCap`s** backed by independent epoch-sliced keys and a mandatory Warrant Transparency Log.
2. **Every user sees the compliance policy transparently in the UX** (in `Directory`, `System -> Personas`, and `Capability Inspector`, before joining a `Domain` or creating/migrating a `Persona` inside it: e.g., `"Personal Domain · Private E2E"` vs. `"Acme Corp Domain · 3-of-5 Legal Compliance Anchor"`).
3. **Personal `Domain`s remain strictly free of any global backdoor** (no global escrow key exists in `NativeBootTrustAnchor`, `BootManifest`, or any Personal `DomainManifest`), avoiding both the multi-jurisdiction compulsion trap and the open-source forkability paradox — while `R9-01` (Option A1 unified storage+compute diminishing curve + `ContactsAndDomainsOnly` pinning) and `R9-03` (Relay/Seed governance & epoch resets) prevent Hermjoll from becoming an anonymous abuse hosting network.

---

## 4. Normative Technical Architecture (Option A — `Domain`-Scoped Compliance)

### 4.1 Epoch-Sliced Content Encryption Keys (True Cryptographic Time-Bounding)

To guarantee that a warrant for `[T_start, T_end]` **cannot** decrypt data written before `T_start` or after `T_end`:

1. **Epoch Granularity:** Time is partitioned into fixed **`KeyEpoch`** buckets derived from `JulianDayNumber` (proposed: **`7 days` per epoch**, or **`1 day` per epoch**).
2. **Independent Per-Epoch Root Key:**
   - At the start of each `KeyEpoch e`, an unlocked `Persona` generates a fresh independent 256-bit `StorageEpochKey(e)` from `EntropyEdgeActor` (`CSPRNG`).
   - All new private `HJOB` `ReadCap`s and `HANT` updates created during epoch `e` are wrapped under `StorageEpochKey(e)` (never a single eternal static key!).
   - Because `StorageEpochKey(e)` is generated independently per epoch, disclosing `StorageEpochKey(e)` reveals **zero** cryptographic information about `StorageEpochKey(e - 1)` or `StorageEpochKey(e + 1)`.
3. **Optional Escrow Wrapping (ONLY when the owning `Domain` declares a `ComplianceAnchor`):**
   - When `DomainManifest.compliance_anchor` is present (Option A: institutional/opt-in `Domain`s; Option B: all `Domain`s), the `Persona` creates a `KeyEpochEscrowRecord(principal_id, epoch_id, kem_ciphertext, wrapped_epoch_key)` encapsulating `StorageEpochKey(e)` to the anchor's hybrid PQ public key (`X25519 + ML-KEM-768`), binding `(principal_id, domain_id, epoch_id)` in AEAD AAD.
   - **Pre-existing data created before `[T_start, T_end]`** remains under older `KeyEpoch` keys outside the warrant window; **future data created after `T_end`** uses fresh `KeyEpoch` keys outside the warrant window!

### 4.2 `M-of-N` Offline Cold-Storage Custodian Ceremony

- A `DomainComplianceAnchor` (strictly optional, permitted ONLY on explicitly declared organizational/hosted `Domain`s; **forbidden on Personal `Domain`s**!) specifies:
  - `anchor_id : [u8; 32]`
  - `threshold_m : u8` (**MUST satisfy `>= 3`**, standard **`3`** — `1-of-1` and `2-of-N` rejected fail-closed!)
  - `total_n : u8` (**MUST satisfy `>= 5`**, standard **`5`**, `threshold_m <= total_n <= 16`)
  - `custodian_sig_pubkeys[total_n]` (`Hybrid Ed25519 + ML-DSA-65`)
  - `escrow_kem_pubkey` (distributed / threshold `X25519 + ML-KEM-768` or multi-recipient Shamir-split KEM encapsulation so **no single custodian** can unwrap a `KeyEpochEscrowRecord` alone!)
  - `transparency_log_id : [u8; 32]`
- **Issuing a Time-Bounded Read-Only Legal Capability:**
  1. Law enforcement submits a verified court order naming a specific `target_principal_id` (single `Persona` or single `Domain`), legal basis, and explicit time window `[not_before_jd, not_after_jd]` (hard protocol maximum: **`<= 90 days`** per token!).
  2. At least `M` independent custodians independently review the order offline and contribute threshold signatures / decryption shares on air-gapped hardware.
  3. The ceremony emits:
     - A **`LegalReadCap` (`"HLGC"`)** signed by `>= M` distinct custodians, **strictly read-only (`CapPermissions.Read`)**, **`NonDelegatable`**, bound to **one exact `target_principal_id`** (zero wildcards!), and strictly valid only for `[not_before_jd, not_after_jd]`,
     - *(If escrow enabled)* Only the unwrapped `StorageEpochKey(e)` values for epochs overlapping `[not_before_jd, not_after_jd]`, and
     - A signed **Warrant Transparency Log Entry** (immediately logged in an append-only Merkle log; optionally carrying a `sealed_until_jd <= not_after_jd + 90 days` delayed-disclosure commitment so non-disclosure orders can be respected temporarily without permitting permanent secret surveillance).

### 4.3 `"HLGC"` Wire Format Sketch (`LegalReadCap`)

| Offset | Size | Field | Description |
|---:|---:|---|---|
| `0` | `4` | `magic` | `"HLGC"` (`0x4347_4C48` LE) |
| `4` | `1` | `version` | `1` |
| `5` | `1` | `scope_kind` | `1 = SinglePersona`, `2 = SingleDomain` (`0` / wildcard **forbidden — fail closed!**) |
| `6` | `2` | `flags` | Bit `0`: `READ_ONLY` (**must be `1`**); Bit `1`: `NON_DELEGATABLE` (**must be `1`**); Bits `2..15`: must be `0`. |
| `8` | `4` | `network_id` | Bound to `R9-03` `NetworkId` |
| `12` | `4` | `network_epoch` | Bound to `R9-03` `NetworkEpoch` |
| `16` | `32` | `anchor_id` | Target `ComplianceAnchor` hash |
| `48` | `32` | `target_principal_id` | Exact `Persona` or `Domain` `PrincipalId` (**all-zero rejected!**) |
| `80` | `8` | `not_before_jd_ticks` | Start of authorized read window (UTC/Julian ticks) |
| `88` | `8` | `not_after_jd_ticks` | End of authorized read window (`not_after > not_before`, `not_after - not_before <= 90 days`) |
| `96` | `32` | `warrant_log_commitment` | SHA-256 commitment to Warrant Transparency Log entry (mandatory!) |
| `128` | `1` | `sig_count` | Number of distinct custodian signatures (`sig_count >= anchor.threshold_m`) |
| `129` | `3` | `reserved` | Must be `0` |
| `132` | `var` | `custodian_sigs[]` | `(custodian_index: u8, sig_alg: u16, sig_len: u16, signature[])` — strictly ascending unique `custodian_index` |

### 4.4 Mandatory UX Transparency (`SPEC-UX-CAPABILITY-IDENTITY` Extension)

- **Zero Silent Escrow:** Whenever a `Domain` has an active `ComplianceAnchor`, HermjollOS MUST display an unmistakable, non-spoofable indicator in `Directory`, `System -> Personas`, and `Capability Inspector` (e.g., `Escrow: 3-of-5 Domain Anchor [Inspect Custodians & Log]`), and require explicit user confirmation before joining or migrating a `Persona` into that `Domain`.
- **Automatic Post-Expiry Rotation:** If a compliant live node processes a valid `LegalReadCap`, it immediately rotates `StorageEpochKey` once `clock_ticks > not_after_jd_ticks` and records an auditable entry in the `System Log` (subject to any active statutory sealing delay).

---

## 5. Error Codes & Negative Controls (for `R9-05` & `R9-07`)

Reserved under `LegalError` (`0x8500..0x853F`):
- `0x8501 ErrLegalWildcardForbidden` — `target_principal_id == 0` or unsupported `scope_kind`.
- `0x8502 ErrLegalWriteOrDelegateForbidden` — Attempt to mint or exercise write/admin/delegatable permissions in `"HLGC"`.
- `0x8503 ErrLegalThresholdNotMet` — Fewer than `M` valid signatures from *distinct* custodians (duplicate `custodian_index` rejected!).
- `0x8504 ErrLegalWindowInvalidOrExpired` — `not_after <= not_before`, duration `> 90 days`, or `clock_ticks` outside `[not_before, not_after]`.
- `0x8505 ErrLegalMissingTransparencyLog` — All-zero `warrant_log_commitment` rejected fail-closed.
- `0x8506 ErrLegalAnchorMismatch` — `"HLGC"` `anchor_id` does not match the target `Domain`'s declared `ComplianceAnchor`.

**Required Security Negative Controls:**
1. Minting with `M - 1` signatures, or `M` copies of the *same* custodian's signature -> MUST reject (`ErrLegalThresholdNotMet`).
2. Attempting a wildcard `target_principal_id = 0` or a `91-day` window or clearing `READ_ONLY` / `NON_DELEGATABLE` -> MUST reject fail-closed.
3. Exercising an expired `LegalReadCap` (`clock_ticks = not_after + 1`) -> MUST reject (`ErrLegalWindowInvalidOrExpired`).
4. Holding `StorageEpochKey(e)` for epoch `e` MUST mathematically fail AEAD decryption on any `HJOB`/`HANT` object created in epoch `e - 1` or `e + 1`.
5. Applying an institutional `Domain A` `LegalReadCap` against a `Personal Domain B` -> MUST reject (`ErrLegalAnchorMismatch`).

---

## 6. Open Questions

*(All `R9-02` ethical, legal, and cryptographic decisions — Option A `Domain`-scoped opt-in `DomainComplianceAnchor` ONLY with zero global Personal `Domain` backdoor, strict `3-of-5` minimum independent cold-storage custodian threshold forbidding `1-of-1`, independent `7-day` `StorageEpochKey(e)` rotation [configurable down to `1-day`], `<= 90-day` maximum `"HLGC"` `LegalReadCap` duration with strict `READ_ONLY` + `NON_DELEGATABLE` + single-`PrincipalId` enforcement, mandatory Warrant Transparency Log with `<= 90-day` maximum statutory sealing delay, and mandatory non-spoofable UX disclosure — were reviewed and accepted by the human architect on 2026-12-23.)*
