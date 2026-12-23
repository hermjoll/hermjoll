---
id: SPEC-HERMJOLLOS-IDENTITY
title: HermjollOS Cryptographic Identity, Key Management, and Trust Delegation
status: Accepted
date: 2026-12-08
dag_item: R4-01
tags:
  - spec
  - hermjoll-os
  - identity
  - cryptography
  - trust
  - post-quantum
---

# HermjollOS Cryptographic Identity, Key Management, and Trust Delegation

Related: [[Specs/HermjollOS/README|HermjollOS Spec Index]] · [[Specs/HermjollOS/capability-model|Object-Capability Model]] · [[Specs/Network/content-addressing|Content Addressing & PQ SignedRoot]] · [[Specs/Network/ip-protocol|FLIP Transport & NodeId]] · [[Specs/Governance/legal-process-capabilities|R9-02 Domain Compliance Anchors]] · [[plan_dag]]

## Goals & Non-Goals

- **Global single-system image with clean human/organizational separation:** Support a single global content-addressed and capability-routed system image while cleanly separating a person's multiple roles (**`Persona`s**) and organizational boundaries (**`Domain`s**, e.g., Personal, Household, Company -> Divisions).
- **Single-owner `Persona`s with cryptographic ownership transfer & multi-`Domain` association:** Every `Persona` is owned by exactly one `Domain` (e.g., your Personal `Domain`, your employer's Corporate `Domain`, or a Household `Domain`), can be **associated with any number of external `Domain`s or internal sub-domains**, and can have its **ownership cryptographically transferred** to another `Domain` (for example, transferring a child's `Persona` from the Household `Domain` to their own Personal `Domain` when they grow up — preserving their history and contacts seamlessly!).
- **Post-quantum-agile, multi-device-safe key hierarchy:** Match `R3-02`'s PQ-agile cryptography (`Hybrid Ed25519 + ML-DSA-65` default), isolate cold root keys from daily device subkeys so losing an AR headset or laptop requires only a single-device revocation, and support `M-of-N` guardian/device recovery without centralized account servers.
- **Anti-spam by capability construction (Introduction Protocol):** In global scope, nobody can message you or surface annotations on your public content without holding a valid `ContactCap` / `CommentCap` — obtained directly, via shared-`Domain` auto-introduction policy, or via a signed mutual-acquaintance introduction.
- **Zooko-safe human naming:** Never depend on global DNS or centralized CAs; pair canonical self-certifying 32-byte `PrincipalId`s with local user petnames, `Domain`-scoped directory names, and mutual-introduction provenance hints.
- **Non-goals (deferred):** Micropayment accounts & settlement live in [[Specs/HermjollOS/micropayments|Micropayments]] (`R4-01 / payments-spec`); Persona Picker UI, lock-screen / AR biometric UX, recovery ceremony wizards, physical TPM/secure-element drivers, and Journal/Channel thread widgets live in `R5-01` and future hardware milestones.

## Design Decisions & Rationale

| Topic | Decision | Rationale |
|---|---|---|
| **Terminology & ownership model** | **Hierarchical `Domain` + single-owner transferable `Persona`:** A `Domain` is a hierarchical administrative/organizational bucket (Personal, Household, Company -> Sub-Domains/Divisions). Each `Persona` has **exactly one owning `Domain`** (transferable via signed `OwnershipTransferCert`) and may hold **multiple `MembershipCert` associations** across any number of external `Domain`s or sub-domains. | Maps naturally to personal, family, and corporate real-world relationships; cleanly models employer-owned work personas vs. personal personas participating in a household or open-source group; supports life-stage ownership handoff without breaking identity continuity. |
| **Cryptographic key hierarchy & recovery** | **Three-tier PQ-agile key hierarchy (`Hybrid Ed25519 + ML-DSA-65` default):** (1) cold **Root Identity Key** backed by `M-of-N` guardian/device recovery shares + optional offline recovery key, (2) individually revocable per-device **`DeviceSubkey`** bound to `NodeId` (`R3-02`), and (3) short-lived **`SigningSubkey`**s for daily `CapToken`/`SignedRoot` issuance. | Losing one device never compromises the `Persona` or `Domain` root; aligns directly with `R3-02` `SignedRoot` PQ signature agility (`Ed25519`, `ML-DSA-65`, `Hybrid`, reserved `SLH-DSA`). |
| **Messaging & annotation trust** | **Capability-enforced Introduction Protocol:** Global messaging and visible annotations require a valid `ContactCap` / `CommentCap`, granted either (a) directly out-of-band/in-person, (b) automatically by a shared `Domain`'s `AutoIntroPolicy`, or (c) via a signed `IntroductionRequest` -> `IntroductionGrant` mediated by a mutual contact. | Eliminates unsolicited spam and comment abuse across a global single-system image without central gatekeepers or global moderation monopolies. |
| **Human-readable naming** | **Zooko-safe Petname + `Domain`-Scoped Directory:** Every `Domain` and `Persona` has a canonical immutable 32-byte **`PrincipalId`**, rendered via local user **petnames**, signed `Domain` directory entries (e.g., `alice` within `tisher-household`), and verifiable mutual-introducer hints. | Simultaneously achieves global uniqueness, cryptographic security, and human memorability without global first-come-first-served name squatting or central CAs. |

## Detailed Specification

### 1. Core Entities: `PrincipalId`, `Domain`, and `Persona`

#### 1.1 Canonical Self-Certifying `PrincipalId` (32 Bytes)

Every `Domain` and `Persona` is permanently identified by its immutable 32-byte **`PrincipalId`**, computed once at genesis using `R3-02` domain-separated SHA-256:

```
PrincipalId = SHA-256("hermjoll:principal:v1\0" || principal_kind_u8 || sig_alg_u8 || genesis_root_pubkey_bytes || creation_nonce_16B)
```

- `principal_kind_u8`: `0x01 = Domain`, `0x02 = Persona`.
- **Stability across key rotation & ownership transfer:** Because `PrincipalId` hashes the immutable *genesis* identity record, rotating the active root key or transferring a `Persona` to a new owning `Domain` **preserves the `PrincipalId` permanently** (verified via the causal chain of signed `IdentityLogEntry` objects anchored in a `R3-02` `SignedRoot`).

#### 1.2 Hierarchical `Domain`s

A `Domain` is a cryptographic administrative namespace whose authoritative state is stored as a content-addressed `DomainManifest` pointed to by the `Domain`'s `SignedRoot`:
- **Root `Domain`:** `parent_domain_id == 0x00..00` (e.g., a human's Personal `Domain`, a Household `Domain`, or a Company root `Domain`).
- **Sub-`Domain` (Division):** `parent_domain_id != 0x00..00`, authorized by a signed `SubDomainCert` from the parent `Domain`. Sub-`Domain`s inherit optional policy defaults (such as intra-company `AutoIntroPolicy`) and form an acyclic tree (`max_depth = 16`, verified fail-closed to prevent cycles).
- **Capabilities & workspaces are orthogonal to `Domain`:** Per `R4-01 / cap-model`, a Workspace (`R5-01`) or object can grant read/write capabilities to any combination of `Persona`s and `Domain`s without forcing data into a rigid per-org silo.
- **Optional `DomainComplianceAnchor` (`R9-02` — [[Specs/Governance/legal-process-capabilities]]):** Organizational, institutional, and hosted `Domain`s MAY declare an explicit, user-visible **`DomainComplianceAnchor`** (`>= 3-of-5` independent cold-storage custodians; `1-of-1` strictly forbidden) in their `DomainManifest` paired with independent `7-day` (configurable down to `1-day`) **`StorageEpochKey(e)`** rotation and a mandatory Warrant Transparency Log. **Personal `Domain`s strictly forbid any compliance escrow anchor (zero global backdoor)**, and UX MUST prominently display any `DomainComplianceAnchor` and obtain explicit consent before a user joins or migrates a `Persona` into that `Domain`.

#### 1.3 Single-Owner `Persona`s, Multi-`Domain` Associations & Ownership Transfer

Each `Persona`'s authoritative `PersonaManifest` (anchored in its `SignedRoot`) records:
- `persona_id: PrincipalId` (`kind = 0x02`)
- `owner_domain_id: PrincipalId` (`kind = 0x01`) — **exactly one** owning `Domain` at any causal revision!
- `active_root_pubkey` & `key_epoch: u32`
- `revocation_epoch: u64` (synchronizes directly with `R4-01 / cap-model` Tier-3 `CapToken` revocation!)
- `device_certs: ContentHash[]` (active `DeviceDelegationCert`s)
- `memberships: ContentHash[]` (active `MembershipCert`s associating this `Persona` with zero or more external `Domain`s or internal sub-domains)
- `contact_policy: ContactPolicy` (direct, shared-domain, and mutual-introduction rules)

**Cryptographic Ownership Transfer (`OwnershipTransferCert`):**
To transfer `Persona P` from `OldDomain` to `NewDomain` (e.g., moving a child's `Persona` from the Household `Domain` to their new Personal `Domain`):
1. `OldDomain` signs a `TransferOffer(persona_id = P, from_domain = OldDomain, to_domain = NewDomain, from_seq, not_after_ticks)`.
2. `NewDomain` countersigns a `TransferAccept(offer_hash, new_root_pubkey_if_rotated)`.
3. `Persona P` publishes a new causal `SignedRoot` revision referencing both signatures and setting `owner_domain_id = NewDomain` (optionally rotating `active_root_pubkey` and bumping `revocation_epoch` so `OldDomain` loses administrative control while `P`'s `PrincipalId`, workspaces, and contacts remain intact!).
4. Verifiers reject any `owner_domain_id` change lacking **both** valid `OldDomain` release and `NewDomain` acceptance signatures (`ERR(InvalidTransfer)`).

**Multi-`Domain` Association (`MembershipCert`):**
- Any `Domain D` (or sub-domain) may associate an external `Persona P` by issuing a PQ-signed `MembershipCert(domain_id = D, persona_id = P, role_tags, permissions_template, issued_ticks, not_after_ticks, domain_revocation_epoch)`.
- `P` retains its original `owner_domain_id`; `D` can revoke `P`'s membership at any time (via `D`'s `SignedRoot` membership revocation list or `domain_revocation_epoch`) without affecting `P`'s ownership or other `Domain` memberships.

---

### 2. Three-Tier Post-Quantum-Agile Key Hierarchy & Recovery

All identity certificates reuse `R3-02` `SigAlg` values (`0x01 = Ed25519`, `0x02 = ML-DSA-65`, `0x03 = Hybrid Ed25519 + ML-DSA-65` **[default]**, `0x04 = reserved SLH-DSA`).

```
Tier 1: Cold Root Identity Key (Domain or Persona root; offline / M-of-N guardian protected)
   │  signs DeviceDelegationCert (bounded lease, revocable individually)
   ▼
Tier 2: Per-Device DeviceSubkey (bound to device's R3-02 FLIP NodeId; stored in device keystore/TPM)
   │  signs SigningSubkeyCert (short-lived, e.g. 24 h..7 d)
   ▼
Tier 3: Ephemeral SigningSubkey (hot in IdentityService compartment; signs CapTokens, SignedRoots, Messages)
```

#### 2.1 Key Compromise, Owned-`Persona` Recovery & `Domain` Root Recovery

- **Lost/stolen single device:** Revoke that device's `DeviceDelegationCert` from any other authorized device (or via Root Key) and publish the updated `PersonaManifest` (`revocation_epoch += 1` if needed). Other devices keep working uninterrupted; the stolen device can no longer renew `SigningSubkey`s or mint valid `CapToken`s.
- **Owned-`Persona` recovery via owning `Domain` (`PersonaKeyResetCert`):**
  - If a `Persona` loses **all** of its devices while its owning `Domain` remains intact (e.g., a child loses their tablet or an employee loses a work laptop), the owning `Domain` can sign a **`PersonaKeyResetCert(persona_id, new_root_pubkey, new_device_cert, min_delay_ticks, issued_ticks)`** to rotate the `Persona`'s key and enroll a fresh device while preserving `PrincipalId`, workspaces, and contacts.
  - If `min_delay_ticks > 0`, an active uncompromised device holding the prior `Persona` key may broadcast a signed `CancelKeyReset` within the window to block silent compromise.
  - Verifiers MUST reject any `PersonaKeyResetCert` not signed by the `Persona`'s current `owner_domain_id` (`ERR(InvalidCertChain)`).
- **`Domain` root key rotation & `M-of-N` Recovery (`RecoveryPolicy`):**
  - Every root `Domain` (and optionally any self-owned `Persona`) may configure an encrypted `RecoveryPolicy` containing `N` guardian shares (`M <= N`, `M >= 2` for social/multi-device recovery) encrypted to guardian `Persona`s or offline recovery keys using `R3-02` `X25519 + ML-KEM-768` hybrid encapsulation (or Shamir secret sharing over `GF(256)` protecting a 32-byte root seed).
  - Reconstructing `M` valid shares authorizes a `RootKeyRotationCert` (subject to an optional **time-lock delay**, e.g. `24–72 h`, during which the live Root Key can cancel a coerced recovery attempt!).

#### 2.2 Local Machine Authentication (`Locked` / `Unlocked` Vault Gate)

- **At-rest sealing:** A machine's local `DeviceSubkey` and cached `IdentityVault` root key are **never** stored in plaintext on local disk; they are sealed under a 32-byte `LocalVaultWrappingKey` with `ChaCha20-Poly1305` AEAD.
- **State machine:** `IdentityService` boots in **`Locked`** state (and transitions back to `Locked` on explicit `LockDeviceVault` or configurable idle timeout, zeroizing decrypted key material in memory). While `Locked`, `SignObject`, `MintCapToken`, `SwitchActivePersona`, and administrative cert commands fail closed with `ERR(VaultLocked)`.
- **Pluggable `AuthFactorKind` (`UnlockDeviceVault`):**
  - `0x01 = Passphrase` *(mandatory in `R4-04`)* — derives the `LocalVaultWrappingKey` via **Argon2id** (domain-separated per-device 16-byte salt, memory-hard parameters stored in the sealed header).
  - `0x02 = HardwareToken` *(reserved)* — external FIDO2/PQ hardware-key challenge-response unwrapping.
  - `0x03 = BiometricGate` *(reserved)* — future hardware secure-enclave / AR biometric unsealing (UI and hardware drivers deferred to `R5-01` / hardware milestones).
- **Multi-user / shared machine isolation:** Multiple local device vaults (keyed by `PrincipalId` / local slot) may coexist on one machine; unlocking one vault never exposes key material from another.

#### 2.3 Multi-Device Vault Sync (Global Single-System Image)

- A user's `IdentityVault` (petname book, active `Persona` list, encrypted `MembershipCert`s, workspace `ReadCap`s) is stored as an encrypted content-addressed Merkle DAG (`R3-02` `ReadCap`), where the vault's symmetric root key is wrapped separately for each authorized `DeviceSubkey` (via hybrid `X25519 + ML-KEM-768` per-device key slots).
- Adding a device adds one wrapped key slot; revoking a device rotates the vault epoch key so the revoked device cannot decrypt future vault revisions.

---

### 3. Capability-Enforced Introduction Protocol & Trust Delegation

To eliminate unsolicited global spam and unwanted annotations without a central authority, communication and visible commenting are governed by two standard `CapToken` resource kinds (`R4-01 / cap-model`):
- **`ContactCap`** — authorizes sending direct messages or channel invites to `recipient_persona_id`.
- **`CommentCap`** — authorizes publishing annotations visible to `author_persona_id` (and their audience) on a specified `NamespacePrefix` (e.g., a public Journal channel).

#### 3.1 Three Ways to Obtain a `ContactCap` / `CommentCap`

1. **Direct Grant & Offline Nonce-Passphrase Introduction (Out-of-Band / Verbal / QR / Link):**
   - `Bob` either directly hands an attenuated, revocable `CapToken` (`ContactCap` or `CommentCap`, with optional `RateLimit` and `NotAfter` caveats) to `Alice`, **or** generates a **single-use, time-bounded human-pronounceable nonce passphrase** (`OfflineIntroToken`, backed by a 128-bit cryptographic nonce, optionally QR/NFC-encoded) and shares it out-of-band (in person, by phone, or on paper).
   - When `Alice` enters the passphrase, both peers authenticate via a salted PAKE/commitment handshake over `X25519 + ML-KEM-768` (queuing cleanly via the delay-tolerant Outbox/Mailbox from [[Specs/HermjollOS/orthogonal-persistence|Orthogonal Persistence]] §6 if either side is temporarily offline), verify each other's 3-tier PQ `Persona` certificates, exchange reciprocal `ContactCap`/`CommentCap` capabilities, and immediately burn the single-use nonce so it cannot be replayed.
2. **Shared-`Domain` Auto-Introduction (`AutoIntroPolicy`):**
   - A `Domain` (e.g., a company or household) may set `AutoIntroPolicy = AllowMembersToContact` (or scoped to a sub-domain).
   - When `Alice` holds a valid `MembershipCert(D, Alice)` and `Bob` holds `MembershipCert(D, Bob)`, `Alice` presents her `MembershipCert` to `Bob`'s `IdentityService` (over authenticated FLIP), which verifies both memberships against `D`'s `SignedRoot` and automatically mints a scoped `ContactCap` for `Alice`.
   - If `Alice` leaves `D`, revoking her `MembershipCert` cuts future auto-introductions and optionally revokes `D`-derived `ContactCap`s via a per-`Domain` `Membrane` (`R4-01 / cap-model`).
3. **Mutual-Acquaintance Introduction (`IntroductionRequest` -> `IntroductionGrant`):**
   - Suppose `Alice` wants to contact `Charlie` (neither shares a `Domain`), and both know `Bob`:
     1. `Alice` sends `IntroductionRequest(target = Charlie, reason_utf8[256], requested_caps = ContactCap | CommentCap)` to `Bob` (using `Alice`'s existing `ContactCap` to `Bob`).
     2. `Bob` (if willing) signs an `IntroductionVouch(requester = Alice, target = Charlie, introducer = Bob, note_utf8[256], not_after_ticks)` and delivers it to `Charlie` (using `Bob`'s `ContactCap` to `Charlie`).
     3. `Charlie` sees a verifiable, human-legible prompt ("`Bob` (your petname) wants to introduce `Alice` — *note*") and either **Accepts** (minting a `ContactCap`/`CommentCap` back to `Alice`, optionally wrapped in a `RevokeHandle` membrane) or **Declines** (zero capability issued; `Alice` still cannot reach `Charlie`).

---

### 4. Zooko-Safe Naming: Petnames & `Domain`-Scoped Directories

Every `IdentityService` resolves a `PrincipalId` into a structured `DisplayIdentity` for `R5-01` UI rendering (so impersonation is visually obvious):

| Layer | Source | Trust Semantics | Example Display |
|---|---|---|---|
| **1. Local Petname** | User's own encrypted `PetnameBook` (inside `IdentityVault`) | **Highest trust** — strictly user-controlled, globally unique within the user's book. | `Mom` |
| **2. `Domain` Directory Name** | Signed `DomainDirectoryEntry` in a `Domain` the user trusts or belongs to | **Scoped trust** — unique within that `Domain` (`name@domain_petname`). | `gordon@tisher-household` |
| **3. Introduction Provenance** | Verified `IntroductionVouch` from a petnamed acquaintance | **Contextual cue** — shows *who* vouched before the user assigns a petname. | `Alex (introduced by Bob)` |
| **4. Unverified Self-Claim + Fingerprint** | Self-declared display hint + short base32 prefix of `PrincipalId` | **Unverified** — visually flagged as unknown/untrusted until petnamed. | `~alex [7k4m-9p2q]` |

---

### 5. `IdentityService` Actor ABI & Standardized `IdentityError` Codes

`IdentityService` runs as an isolated user-space compartment (`R4-01 / kernel-abi`) exposing capability-scoped actor commands:

| Opcode | Command | Required Perm | Summary |
|---:|---|---|---|
| `0x0200` | `CreateDomain` | `Write` (on `identity_admin_cap`) | Generates PQ genesis root key + `DomainManifest` + `PrincipalId`. |
| `0x0201` | `CreatePersona` | `Write` (on `domain_admin_cap`) | Creates a new `Persona` owned by the target `Domain`. |
| `0x0202` | `TransferPersonaOwnership` | `Admin` (on `OldDomain` + `NewDomain`) | Executes two-party `TransferOffer` + `TransferAccept` -> new `PersonaManifest`. |
| `0x0203` | `IssueMembershipCert` / `RevokeMembership` | `Admin` (on `domain_admin_cap`) | Associates or disassociates an internal/external `Persona` with a `Domain`/sub-domain. |
| `0x0204` | `EnrollDevice` / `RevokeDevice` | `Admin` (on `persona_admin_cap`) | Binds or revokes a per-device `DeviceSubkey` + `NodeId` and rotates vault key epoch. |
| `0x0205` | `SignObject` / `MintCapToken` | `Sign` (attenuated to a single `Persona`) | Signs a `SignedRoot` or `CapToken` using the active `SigningSubkey` — **raw private keys NEVER leave `IdentityService`**! |
| `0x0206` | `RequestIntroduction` / `VouchIntroduction` / `AcceptIntroduction` | `Send` | Runs the 3-step mutual-acquaintance Introduction Protocol. |
| `0x0207` | `ResolveDisplayIdentity` / `SetPetname` | `Read` / `Write` | Resolves `PrincipalId` -> `DisplayIdentity` (Petname -> Domain directory -> Introducer -> Fingerprint). |
| `0x0208` | `SwitchActivePersona` | `Write` (on `persona_picker_cap`) | Updates the active `Persona` context for the workspace shell (`R5-01`) with strict capability isolation between personas (requires `Unlocked`). |
| `0x0209` | `UnlockDeviceVault` / `LockDeviceVault` | `Admin` (on `local_auth_cap`) | Transitions `IdentityService` between `Locked` and `Unlocked` via pluggable `AuthFactorKind` (Argon2id `Passphrase` in `R4-04`), zeroizing keys on lock. |
| `0x020A` | `ResetOwnedPersonaKey` | `Admin` (on `owner_domain_admin_cap`) | Issues a `PersonaKeyResetCert` to recover an owned `Persona` that lost all its devices. |

#### Standardized `IdentityError` Codes (`0x8280..0x82BF`)

| Code | Variant | Meaning |
|---:|---|---|
| `0x8280` | `UnknownPrincipal` | `PrincipalId` not found in local store or peer resolution. |
| `0x8281` | `InvalidCertChain` | Bad PQ signature, expired subkey/device cert, non-owner `PersonaKeyResetCert`, or broken causal manifest link. |
| `0x8282` | `DeviceRevoked` | `DeviceSubkey` was revoked in the `PersonaManifest`. |
| `0x8283` | `InvalidTransfer` | Missing or invalid dual-signature (`OldDomain` release + `NewDomain` accept) on ownership transfer. |
| `0x8284` | `DomainCycle` | Attempted to form a `Domain` hierarchy cycle or exceed `max_depth = 16`. |
| `0x8285` | `IntroductionRequired` | Attempted global message/annotation without a valid `ContactCap`/`CommentCap` or shared-`Domain` auto-intro. |
| `0x8286` | `RecoveryThresholdNotMet` | Fewer than `M` valid guardian shares or recovery time-lock still active. |
| `0x8287` | `KeyIsolationViolation` | Attempted raw private key export (strictly forbidden by `IdentityService`). |
| `0x8288` | `VaultLocked` | Operation rejected because local `IdentityService` vault is `Locked` or authentication proof failed. |

---

### 6. Complexity & Verification Budgets (`R4-04` `1x -> 8x` Benchmarks `<= 9.0x`)

- `PrincipalId` resolution & `PetnameBook` lookup: **`O(1)`** hash lookup.
- Subkey / `DeviceDelegationCert` chain verification: **`O(1)`** (strictly 3-tier fixed depth: Root -> Device -> Signing).
- `Domain` hierarchy ancestry check: **`O(depth)`** with hard cap `max_depth = 16` (`O(1)` bounded).
- Vault sync & manifest lookup: leverages `R3-02`/`R3-04` `O(1)` S3-FIFO + `O(log n)` Merkle proofs.

## Invariants & Verification Criteria

1. **Private key non-extractability:** No actor outside `IdentityService` can ever obtain raw Root, Device, or Signing private key bytes; all signing happens inside `IdentityService` behind attenuated `Sign` capabilities.
2. **Single-owner `Persona` & dual-signed transfer:** A `Persona` MUST have exactly one `owner_domain_id` at every revision; changing `owner_domain_id` without valid signatures from **both** `OldDomain` and `NewDomain` MUST fail with `ERR(InvalidTransfer)`.
3. **Cross-device revocation isolation:** Revoking `DeviceSubkey B` MUST invalidate future `CapToken`s/`SignedRoot`s signed by `B` (`ERR(DeviceRevoked)`) while keeping `DeviceSubkey A` fully operational.
4. **Introduction enforcement (zero unsolicited global contact):** Sending a message or publishing a visible annotation to a `Persona` in global scope without a `ContactCap`/`CommentCap` or valid shared-`Domain` `MembershipCert` MUST fail with `ERR(IntroductionRequired)`.
5. **Petname anti-spoofing:** A remote self-declared display name matching a local petname MUST NEVER override or visually masquerade as a user-assigned petname in `ResolveDisplayIdentity`.
6. **Local vault lock enforcement:** Calling `SignObject`, `MintCapToken`, or `SwitchActivePersona` while `IdentityService` is `Locked` (before `UnlockDeviceVault` or after `LockDeviceVault`) MUST fail closed with `ERR(VaultLocked)`.
7. **Negative controls (for `R4-04` & `R4-05`):**
   - Unilateral ownership transfer signed only by `OldDomain` or only by `NewDomain` -> `ERR(InvalidTransfer)`.
   - `Domain` sub-domain cycle `A -> B -> A` or depth `17` -> `ERR(DomainCycle)`.
   - Expired `DeviceDelegationCert` or revoked `DeviceSubkey` attempting to mint a `CapToken` -> `ERR(InvalidCertChain)` / `ERR(DeviceRevoked)`.
   - Unintroduced stranger attempting direct message or comment visibility -> `ERR(IntroductionRequired)`.
   - `M - 1` guardian shares attempting root key recovery -> `ERR(RecoveryThresholdNotMet)`.
   - Wrong passphrase or signing/switching personas while `Locked` -> `ERR(VaultLocked)`.
   - `PersonaKeyResetCert` signed by a non-owning `Domain` (e.g., an external `Domain` where the `Persona` only holds a `MembershipCert`) -> `ERR(InvalidCertChain)`.

## Open Questions

*(All `R4-01 / identity-spec` architectural decisions — hierarchical `Domain` + single-owner transferable `Persona` with multi-`Domain` associations, 3-tier PQ-agile key hierarchy with owned-`Persona` `PersonaKeyResetCert` & `M-of-N` guardian recovery, local machine `Locked`/`Unlocked` Argon2id vault gate, capability-enforced Introduction Protocol, and Zooko-safe Petname + `Domain`-Scoped Directory naming — were approved and accepted by the human architect on 2026-12-08.)*
