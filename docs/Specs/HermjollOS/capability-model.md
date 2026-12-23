---
id: SPEC-HERMJOLLOS-CAPABILITY-MODEL
title: HermjollOS Object-Capability Model, Attenuation, Delegation, and Revocation
status: Accepted
date: 2026-12-08
dag_item: R4-01
tags:
  - spec
  - hermjoll-os
  - capabilities
  - security
---

# HermjollOS Object-Capability Model, Attenuation, Delegation, and Revocation

Related: [[Specs/HermjollOS/README|HermjollOS Spec Index]] · [[Specs/Laeradr/action-nodes-and-rules|Laeradr Action Nodes & Universal Messaging]] · [[Specs/Hardware/io-capability-model|Edge-Tile I/O Capability Model]] · [[Specs/Network/content-addressing|Content Addressing & ReadCap]] · [[Specs/Network/ip-protocol|FLIP Transport & FlipAddr]] · [[Specs/Verdandi/effects-and-concurrency|Verdandi Linearity & Compartments]] · [[Specs/Governance/legal-process-capabilities|R9-02 Domain-Scoped LegalReadCap]] · [[plan_dag]]

## Goals & Non-Goals

- **Strict Principle of Least Authority (POLA) — zero ambient authority:** There are no POSIX root UIDs, no global ambient file system, no ambient network socket creation, and no ambient wall-clock access. A compartment can only interact with resources for which it holds an explicit, unforgeable capability granted by its parent (`CompartmentManager`).
- **One unified capability programming model across chip and network:** Software interacts with local actors, hardware edge tiles, immutable content-addressed objects, and remote-machine services through one uniform object-capability discipline (`SEND` + `Later[T]` + `Linear` handles), backed underneath by the fastest safe representation for each scope.
- **Composable monotonic attenuation & principled revocation:** Coarse hardware permission checks run in 1 cycle (`CAP_ATTENUATE`), parametric OS/application restrictions compose cleanly via inspectable `Caveat` chains, and revocation spans instant `O(1)` hardware epoch bumps, transitive `O(1)` membrane actors (`RevokeHandle`), and bounded-lease signed revocation epochs across machines.
- **Human-legible security for 3D spatial workspaces (`R5-01 / cap-ux`):** Every OS capability exposes truthful, inspectable `CapDescriptor` metadata derived directly from its authoritative caveats so the 3D UX never drifts from enforced reality.
- **Non-goals (deferred):** Microkernel boot & compartment scheduling live in [[Specs/HermjollOS/microkernel-abi|Microkernel ABI]] (`R4-01 / kernel-abi`); cryptographic user identities & trust webs live in [[Specs/HermjollOS/identity|Identity Model]] (`R4-01 / identity-spec`); micropayment vouchers & ledger settlement live in [[Specs/HermjollOS/micropayments|Micropayments]] (`R4-01 / payments-spec`); 3D visual card design lives in `R5-01`.

## Design Decisions & Rationale

| Topic | Decision | Rationale |
|---|---|---|
| **Capability representation** | **Three-layer unified `OsCap` model:** (1) 16-byte hardware-tagged **`HardwareCap`** for intra-chip actors & edge tiles, (2) 68-byte immutable **`ReadCap`** (`(ContentHash, AEAD key)`) for offline-cacheable private data, and (3) PQ-signed **`CapToken`** for cross-machine/offline-delegatable services, transparently wrapped in a local **`CapBridge` proxy actor**. | Preserves 1-cycle zero-crypto hardware `SEND` locally, zero-online-authority caching for immutable content across `T0`–`T3`, and offline-delegatable multi-machine sharing without exposing three incompatible APIs to application code. |
| **Fine-grained attenuation** | **Coarse 6-bit hardware `CAP_ATTENUATE` fast path** (`Send`, `Receive`, `Attenuate`, `Read`, `Write`, `Admin`) + **composable structured `Caveat` chains** (`NotAfter`, `MaxUses`, `RateLimit`, `QuotaBytes`, `NamespacePrefix`, `MethodAllowlist`, `BudgetCap`) enforced locally by caretaker actors and remotely via PQ-chained `CapToken`s. | Keeps hot-path bitmask enforcement single-cycle while giving HermjollOS inspectable, strictly monotonic parametric constraints (expiry, byte quotas, spending limits, method subsets) needed by services and `R5-01` UX. |
| **Revocation model** | **Three-tier principled revocation:** (1) `O(1)` hardware generation bump (`ERR(Revoked)`), (2) linear **`RevokeHandle` membrane actors** cutting an entire transitive delegation graph in `O(1)`, and (3) short-lived `NotAfter` leases + issuer `SignedRoot` **`revocation_epoch`** for offline `CapToken`s. | Delivers instant local & transitive revocation without scanning tiles, avoids global CRL broadcast storms across peers, and guarantees offline tokens fail closed promptly. |
| **Authority & UX introspection** | **Strict POLA** (explicit initial capability bundle at compartment spawn; zero ambient authority) + inspectable **`CapDescriptor`** metadata (resource kind, active caveats, expiry, revocability) readable via a standard non-authoritative `Inspect` query. | Eliminates confused-deputy bugs and covert ambient channels while allowing `R5-01 / cap-ux` to render truthful permission cards directly from the live capability chain. |

## Normative Specification

### 1. Three-Layer Unified `OsCap` Taxonomy

| Layer | Wire / Runtime Form | Scope | Forgery Defense | Typical Use |
|---|---|---|---|---|
| **L1 — `HardwareCap`** | 16-byte Laeradr `CAP(target_id: u32, generation: u32, perms: u16)` with hardware `CapTagBit` (`R2-01`/`R3-01`) | Single Laeradr chip | `R2-02` binary validator + hardware SRAM `CapTagBit` | Intra-chip actors, OS microkernel services, edge-tile peripherals (`Display`, `Input`, `Imu`, `Nic`, `Clock`). |
| **L2 — `ReadCap`** | 68-byte `(ciphertext_hash: ContentHash, aead_key: [u8; 32], cipher_id: u8, key_mode: u8, flags: u16)` (`R3-02`) | Global (`T0`–`T3` cache continuum) | 256-bit AEAD key + SHA-256 `ContentHash` (128-bit PQ security) | Immutable private Merkle subgraphs, sealed `CodeBundle`s, shared read-only snapshots. Freely cacheable with zero online origin check. |
| **L3 — `CapToken`** | PQ-agile signed delegation chain (Section 2) bound to a target `FlipAddr` (`R3-02`) | Cross-machine / offline-delegatable | `Ed25519` / `ML-DSA-65` / `Hybrid Ed25519 + ML-DSA-65` signature chain | Remote actors, shared mutable `SignedRoot`s, remote storage/compute quotas, cross-user workspace shares. |

#### Transparent Local Bridging (`CapBridge` Proxy Actor)

- Whenever a compartment receives a remote `CapToken`, the local microkernel's `CapBridge` service wraps it in a lightweight local proxy actor and hands the caller an ordinary **`HardwareCap`**.
- Sending a message via `SEND` + `Later[T]` to that `HardwareCap` automatically attaches the `CapToken` over an authenticated `R3-02` FLIP session (`ActorSend` to the target's `FlipAddr`), verifies `expectedResponderNodeId`, and routes the reply back into `Later[T]` — making local vs. remote invocation transparent (while surfacing network/revocation errors cleanly via Verdandi `does Error[CapError]`).

### 2. Canonical `CapToken` Binary Format (Cross-Machine & Offline Delegation)

A `CapToken` is a fixed-header little-endian, post-quantum-agile signed capability chain (analogous to UCAN / Macaroons, sized to fit cleanly inside a `64 KiB` `HermjollObject` envelope):

#### Root `CapToken` Header (`CapTokenHeader` — 96 bytes)

| Offset | Size | Field | Description |
|---|---|---|---|
| `0` | `4` | `magic : [u8; 4]` | ASCII `"HCAP"` (`0x48, 0x43, 0x41, 0x50`). |
| `4` | `1` | `version : u8` | Format version (`0x01`). |
| `5` | `1` | `flags : u8` | Bit `0`: `DELEGATABLE` (holder may append attenuation link); Bit `1`: `BEARER` (no holder key binding; else bound to `holder_pubkey_hash`); Bit `2`: `MEMBRANE_WRAPPED`. |
| `6` | `2` | `base_perms : u16` | Initial `CapPermissions` bitmask (`Send`, `Receive`, `Attenuate`, `Read`, `Write`, `Admin`). |
| `8` | `32` | `target_flip_addr : FlipAddr` | Cryptographic location-independent address of the target service/actor (`R3-02`). |
| `40` | `32` | `issuer_id : ContentHash` | Self-certifying identity hash of the root authority (`R4-01 / identity-spec`). |
| `72` | `8` | `revocation_epoch : u64` | Minimum issuer `SignedRoot` revocation epoch under which this token remains valid. |
| `80` | `8` | `not_after_ticks : u64` | Mandatory upper-bound board/UTC expiry (`0` forbidden for remote tokens; default max lease `24 h`). |
| `88` | `4` | `token_nonce : u32` | Unique per-grant nonce (prevents duplicate token IDs). |
| `92` | `2` | `resource_kind : u16` | Standardized OS resource class (`Actor`, `DisplaySurface`, `StorageScope`, `SignedRoot`, `NetworkPeer`, `PaymentChannel`, etc.). |
| `94` | `2` | `link_count : u16` | Number of attenuation/delegation links (`1..16`; hard cap `MaxDelegationDepth = 16` prevents verification DoS). |

#### Delegation Link (`CapDelegationLink`, repeated `link_count` times)

Each link strictly narrows the previous link (offline attenuation without contacting the issuer!):
1. `attenuated_perms : u16` — MUST satisfy `(link.attenuated_perms & prev_perms) == link.attenuated_perms` (strictly monotonic!).
2. `delegated_not_after : u64` — MUST satisfy `delegated_not_after <= prev_not_after` (strictly monotonic!).
3. `holder_pubkey_hash : ContentHash` (32 B, zero if `BEARER` and allowed by parent).
4. `caveat_count : u16` followed by `caveat_count` canonical `Caveat` records (Section 3, total caveats across chain `<= 64`).
5. `sig_alg : u16`, `signer_pubkey_len : u16`, `sig_len : u16`, `signer_pubkey[]`, `signature[]` — PQ-agile signature (`Ed25519` / `ML-DSA-65` / `Hybrid Ed25519 + ML-DSA-65`) covering `SHA256("HERMJOLL-CAP-LINK-V1\0" || prev_link_hash || link_body)`.

#### Verification Rules (Strict Fail-Closed)

A target service or `CapBridge` accepts a `CapToken` **iff ALL hold**:
1. `link_count` in `1..16`, total caveats `<= 64`, total token size `<= 65536` bytes.
2. Link 0's `signer_pubkey` hashes to `issuer_id` (and matches an authorized root key for `target_flip_addr`).
3. Every subsequent link `i` (`1..link_count-1`) is signed by link `i - 1`'s `holder_pubkey_hash`, parent had `DELEGATABLE` and `CapPermissions.Attenuate`, permissions & `not_after` shrink monotonically, and every signature verifies.
4. `clock_ticks <= effective_not_after` and `token.revocation_epoch >= service.current_revocation_epoch`.
5. Every `Caveat` across **all** links in the chain evaluates to `Allow` (conjunctive AND — an unrecognized `CaveatKind` MUST fail closed with `ERR(CapError.UnsupportedCaveat)`!).

### 3. Composable Structured `Caveat` Grammar

All caveats use fixed-header little-endian encoding `(kind: u16, length: u16, body[length])` and compose by **intersection (strictly conjunctive AND)** in both local caretaker actors and remote `CapToken`s:

| `CaveatKind : u16` | Name | Payload | Enforcement Semantics |
|---|---|---|---|
| `0x0001` | `NotAfter` | `(deadline_ticks: u64)` | Fails with `ERR(CapError.Expired)` once `Clock.Now > deadline_ticks`. |
| `0x0002` | `MaxUses` | `(remaining_uses: u64)` | Caretaker/service decrements monotonically; fails with `ERR(CapError.Exhausted)` at `0`. (For offline `CapToken`, enforced stateful at target.) |
| `0x0003` | `RateLimit` | `(max_ops: u32, window_ticks: u64)` | Token-bucket limit per window; fails with `ERR(CapError.RateLimited)`. |
| `0x0004` | `QuotaBytes` | `(max_bytes: u64)` | Caps cumulative storage/transfer bytes; fails with `ERR(CapError.QuotaExceeded)`. |
| `0x0005` | `NamespacePrefix` | `(prefix_utf8_bytes)` | Restricts `SignedRoot` / storage / workspace path operations strictly to matching prefix. |
| `0x0006` | `MethodAllowlist` | `(count: u16, opcodes: u64[count])` | Permits only listed actor command tags; any other tag fails with `ERR(CapError.PermissionDenied)`. |
| `0x0007` | `BudgetCap` | `(currency_id: u32, max_microunits: u64)` | Caps micropayment spending authorized via this capability (integrates directly with `R4-01 / payments-spec`). |
| `0x0008` | `DisplayRegion` | `(x: u32, y: u32, w: u32, h: u32)` | Clips display/compositor surface writes strictly to the delegated sub-region (`R5-01`). |
| `0x8000..0xFFFF` | Service-Custom | Opaque fixed-prefix extension | Only accepted by the owning service; unknown kinds MUST fail closed! |

### 4. Three-Tier Principled Revocation

1. **Tier 1 — Instant Hardware Generation Bump (`O(1)` Local Bulk Revocation):**
   - Terminating an actor/compartment or calling `ReclaimAndReset` increments the target's 32-bit hardware `generation` in `ActorDirectory`, causing every stale `HardwareCap` `SEND` to fail immediately in hardware with `ERR(Revoked)`.
2. **Tier 2 — Linear `RevokeHandle` & Transitive Membrane Actors (`O(1)` Per-Delegation Revocation):**
   - Any actor can wrap a capability (or an entire bundle of capabilities handed to an untrusted child compartment or collaborator) behind a **Membrane Actor**:
     ```verdandi
     let (wrapped_bundle, revoke_handle) = Membrane.Wrap(caps = child_caps)
     -- Hand `wrapped_bundle` to untrusted child; retain linear `revoke_handle`!
     ```
   - **Transitive wrapping invariant:** Any new capability returned *through* a live membrane is automatically wrapped by that same membrane (classic Miller/E-language transitive membrane semantics!).
   - Calling `revoke_handle.Revoke()` consumes the linear `RevokeHandle`, terminates the membrane actor (bumping its hardware generation in `O(1)`), and **atomically cuts all capabilities inside and transitively derived through that membrane** with zero graph scanning!
3. **Tier 3 — Remote `CapToken` Revocation (`NotAfter` + `SignedRoot` `revocation_epoch`):**
   - Every cross-machine `CapToken` carries a mandatory bounded `not_after_ticks` lease and an issuer `revocation_epoch`.
   - For fine-grained remote revocation, the issuer delegates through a server-side caretaker `FlipAddr` (whose `RevokeHandle` revokes just that collaborator in `O(1)`).
   - For bulk emergency revocation (e.g., lost device or revoked compartment key), bumping `revocation_epoch` on the issuer's `SignedRoot` immediately invalidates all tokens with `token.revocation_epoch < current_revocation_epoch` as soon as peers refresh (`QuorumFresh` / `StaleWhileRevalidate`).

### 4.1 `Domain`-Scoped Legal-Process Capability (`LegalReadCap` `"HLGC"`, `R9-02`)

Per [[Specs/Governance/legal-process-capabilities]] (`R9-02`, Option A Accepted), **Personal `Domain`s NEVER carry any global backdoor or escrowed read capability**. Strictly for **organizational/institutional/hosted `Domain`s** that explicitly declare a `3-of-5` `DomainComplianceAnchor` in their `DomainManifest` (disclosed transparently in UX before joining), those `Domain` custodians may mint a time-bounded (`<= 90 days`), single-`PrincipalId`, `READ_ONLY`, `NON_DELEGATABLE` **`"HLGC"` `LegalReadCap`** bound to `(network_id, network_epoch, anchor_id, warrant_log_commitment)`. Wildcard targets, write/delegatable bits, `< 3` distinct custodian signatures, or cross-`Domain` anchor mismatches MUST fail closed (`LegalError` `0x8500..0x853F`).

### 5. Human-Legible Introspection (`CapDescriptor`) & Standardized `CapError` Codes

Every OS-managed caretaker, membrane, and `CapBridge` proxy supports a standard read-only **`0x0008` `InspectCap`** query (requiring only `CapPermissions.Send`, returning **zero** secret keys or `target_id` internals) that returns a `CapDescriptor`:
- `(resource_kind: u16, effective_perms: u16, effective_not_after_ticks: u64, delegation_depth: u16, is_revocable: u8, is_remote: u8, caveats: Caveat[], display_label_utf8[64])`.
- Because `CapDescriptor` is computed directly from the enforced caretaker/token caveat chain, `R5-01 / cap-ux` displays exact, unspoofable permission summaries to the user.

#### Standardized `CapError` Codes (`0x8200..0x823F`)

| Code | Variant | Meaning |
|---|---|---|
| `0x0004` | `Revoked` *(core ISA)* | Hardware generation bumped, membrane revoked, or `revocation_epoch` superseded. |
| `0x8200` | `PermissionDenied` | Missing required `CapPermissions` bit or disallowed by `MethodAllowlist`. |
| `0x8201` | `Expired` | `Clock.Now > effective_not_after_ticks` (`NotAfter` caveat). |
| `0x8202` | `Exhausted` | `MaxUses` counter reached `0`. |
| `0x8203` | `RateLimited` | Exceeded `RateLimit` caveat window. |
| `0x8204` | `QuotaExceeded` | Exceeded `QuotaBytes` or `BudgetCap` caveat. |
| `0x8205` | `ScopeViolation` | Target outside `NamespacePrefix` or `DisplayRegion`. |
| `0x8206` | `InvalidToken` | Malformed `HCAP` header, bad PQ signature, non-monotonic attenuation, or `link_count > 16`. |
| `0x8207` | `UnsupportedCaveat` | Unrecognized `CaveatKind` (strict fail-closed). |
| `0x8208` | `NonDelegatable` | Attempted to attenuate/delegate a token lacking `DELEGATABLE` / `Attenuate`. |

### 6. Verdandi Surface Types Sketch

```verdandi
module Hermjoll.OS.Capabilities

linear struct RevokeHandle
    -- Exclusive linear token that revokes a Caretaker or Membrane in O(1)
end

struct CapDescriptor
    resource_kind : u16
    effective_perms : u16
    not_after_ticks : u64
    delegation_depth : u16
    is_revocable : bool
    is_remote : bool
end
```

## Invariants & Verification Criteria

1. **Zero ambient authority (confinement):** A compartment spawned with an empty initial capability bundle MUST have zero paths to read/write storage, touch peripherals, read wall-clock time, or send network packets.
2. **Strict monotonicity:** No attenuation step (`CAP_ATTENUATE`, caretaker wrapping, or `CapToken` link chaining) can ever widen `CapPermissions`, extend `not_after_ticks`, remove a parent `Caveat`, or bypass `!DELEGATABLE`.
3. **Transitive `O(1)` membrane revocation:** Wrapping a root capability in a `Membrane`, deriving a child capability through it, and invoking `revoke_handle.Revoke()` MUST invalidate **both** the wrapped root and the transitively derived child capability immediately with `ERR(Revoked)`.
4. **Fail-closed unknown caveats & PQ verification:** Any `CapToken` carrying an unrecognized `CaveatKind`, `link_count > 16`, forged `Ed25519`/`ML-DSA-65`/`Hybrid` link signature, or expired `not_after_ticks` MUST fail closed (`ERR(UnsupportedCaveat)` / `ERR(InvalidToken)` / `ERR(Expired)`).
5. **Negative controls (for `R4-02` & `R4-05`):**
   - Attempting to append a `CapDelegationLink` widening `Read` -> `Read | Write` or extending `not_after_ticks` MUST fail verification with `ERR(InvalidToken)`.
   - Attempting to delegate a `CapToken` without `DELEGATABLE` MUST fail with `ERR(NonDelegatable)`.
   - Invoking a capability `N + 1` times under `MaxUses(N)` MUST fail on call `N + 1` with `ERR(Exhausted)`.
   - Passing an unknown `CaveatKind = 0x7FFF` MUST fail closed with `ERR(UnsupportedCaveat)`.
   - Sending to a membrane-wrapped or transitively-returned capability after `RevokeHandle.Revoke()` MUST fail deterministically with `ERR(Revoked)`.

## Open Questions

*(All `R4-01 / cap-model` architectural decisions — unified 3-layer `OsCap` model with `CapBridge`, coarse hardware bitmasks + composable structured `Caveat` chains, 3-tier revocation with transitive linear `RevokeHandle` membranes and remote `revocation_epoch` leases, and strict POLA + `CapDescriptor` UX introspection — were approved and accepted by the human architect on 2026-12-08.)*
