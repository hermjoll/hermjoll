---
id: SPEC-GOV-PROTOCOL-RESET
title: FLIP Protocol Versioning, Negotiation & Emergency Network-Epoch Reset
status: Accepted
date: 2026-12-23
dag_item: R9-03
tags:
  - spec
  - governance
  - network
  - flip
  - versioning
  - reset
---

# FLIP Protocol Versioning, Negotiation & Emergency Network-Epoch Reset

Related: [[Specs/Governance/README|Governance Spec Index]] · [[Specs/Network/ip-protocol|FLIP Transport & Security]] · [[Specs/Network/content-addressing|Content Addressing & HJOB]] · [[Specs/HermjollOS/native-boot-and-tcb|Native Boot & TCB]] · [[Planning/Hetzner Cloud FLIP Relay Setup|Hetzner Relay Fleet]] · [[plan_dag]]

> **Status: Accepted (`R9-03` — Sealed `Done:` on 2026-12-23)** — Normative networking and governance specification adopting **Option A** (`3-of-5` `Hybrid Ed25519 + ML-DSA-65` Steward-signed `"HESN"` `EpochSunsetNotice` + Relay/Seed hard-cut + signed `"HNBI"` upgrade, strictly zero remote client bricking/wiping), **`"HDP3"` cleanly replacing `"HDP2"`**, `NetworkId`/`NetworkEpoch` wire and cryptographic domain separation, anti-downgrade `[min_proto_ver, max_proto_ver]` negotiation + `PktVersionAdvisory (0x08)`, and **Selective Local Archive Import** for honest users across epoch resets. Unblocks **`R9-06`**.

---

## 1. Current Protocol Versioning Audit

### Architect's Questions
> *"Is there versioning built in to the network protocol? Could we do a network-wide reset if necessary?"*

### 1.1 What Versioning ALREADY Exists Today

Hermjoll already embeds explicit version fields and cryptographic algorithm agility across its wire and storage layers, failing closed on unrecognized versions:

| Layer / Container | File / Spec | Existing Version / Agility Fields | Current Behavior on Mismatch |
|---|---|---|---|
| **FLIP Outer Packet (`"HF"`)** | `[[Specs/Network/ip-protocol]]` §2, `net_flip_codec.vrd:20` | `version : u8` (`0x01`), `flags : u16` (unknown bits rejected) | Drops packet silently (`ErrCodecInvalidMagic`) |
| **PQ-FLIP Handshake** | `[[Specs/Network/ip-protocol]]` §3, `net_flip_codec.vrd:41` | `suite_id : u16` (`0x0001..0x0003`), `sig_alg : u16` (`0x0001..0x0004`) | Rejects unsupported suite/alg |
| **LAN/UDP Discovery (`"HDP2"`)** | `net_flip_codec.vrd:22` | `magic = "HDP2"`, `version : u16 = 2` | Drops non-v2 beacons silently |
| **WAN NAT/Relay Underlay (`"HRLY"`)** | `UdpRelayProtocol.cs:65` | `Magic = "HRLY"`, `Version : u8 = 1` | Drops non-v1 relay frames silently |
| **Content Objects (`"HJOB"`)** | `[[Specs/Network/content-addressing]]` §2 | `version : u8 = 1`, `hash_alg : u8` (`0x01=SHA-256`, `0x02=BLAKE3`, `0x03=SHA-384` reserved) | Rejects unknown version/alg |
| **Capabilities & Payments** | `"HCAP"`, `"HQUO"`, `"HVCH"` | `version : u8/u16`, `sig_alg : u16` | Fail-closed decode |
| **Signed Native Boot Image (`"HNBI"`)** | `[[Specs/HermjollOS/native-boot-and-tcb]]` §2.1 | `version : u16 = 1` + `NativeBootTrustAnchor` monotonic anti-rollback **`boot_epoch : u64`** | Halts boot on rollback/tamper |

### 1.2 What Is CURRENTLY Missing

Despite good single-version fail-closed headers, **three critical capabilities are missing** for smooth long-term evolution and an emergency network-wide reset:

1. **No Protocol Version Negotiation:** `FlipVersion = 1` is hardcoded with no `(min_proto_ver, max_proto_ver)` capability exchange and no `VersionUnsupported` feedback packet. Upgrading from FLIP v1 to v2 would cause silent connection hangs instead of graceful negotiation or user-visible upgrade prompts.
2. **No `NetworkId` / `NetworkEpoch` Cryptographic Domain Separation:** All FLIP nodes currently share one implicit network namespace (`"HERMJOLL-FLIP-HSHAKE-V1\0"`). Testnets, private enterprise meshes, and post-reset network generations (`Epoch 2`) would collide on UDP `4318`, Relays, and DHTs, and old signed credentials (`SignedRoot`, `CapToken`, `StorageReceipt`, `PaymentVoucher`) could be replayed across generations.
3. **No Authenticated Sunset / Reset Signaling:** There is no signed governance advisory (`EpochSunsetNotice`) allowing Relays, Directory seeds, and nodes to coordinate a clean **Flag-Day Epoch Reset** with clear UX notices and zero silent breakage.

---

## 2. What a "Network-Wide Reset" Can (and Must NOT) Do

In a decentralized peer-to-peer system running on user-owned hardware:

- **What MUST NOT exist — Remote Device Bricking / Remote Disk Wipe:**
  - No central authority should ever hold a remote kill-switch capable of erasing users' local `.hdsk` files or bricking offline machines. Such a switch would be an unacceptable single point of catastrophic attack, accidental outage, or authoritarian coercion.
- **What CAN cleanly achieve a full Network-Wide Reset — Coordinated `NetworkEpoch` Cutover ("Flag-Day Reset"):**
  - By cryptographically binding a **`NetworkId (u32)`** and **`NetworkEpoch (u32)`** into every wire handshake, Relay, Directory seed, and signed object domain, incrementing `NetworkEpoch` from `E -> E + 1` creates a **mathematically sealed brand-new network**:
    1. **Total Cryptographic Quarantine:** Nodes on `Epoch E + 1` **cannot** handshake with, route through, or accept `SignedRoot`s, `CapToken`s, `EnergyCredit` balances, `StorageReceipt`s, or `PinManifest`s from `Epoch E`.
    2. **Clean Slate for Abuse / Economic / Crypto Recovery:** Whether triggered by a broken cryptographic primitive (e.g., catastrophic lattice break), a runaway economic exploit, or severe network-wide abuse, `Epoch E + 1` starts with fresh trust anchors, fresh `EnergyCredit` ledgers, fresh Directory/Relay registries, and optional bumped crypto suites!
    3. **Relay & Seed Enforcement:** Official headless `Hermjoll.FlipRelay` nodes and Directory seeds switch to `--network-epoch E+1` on the cutover date, immediately ending WAN NAT traversal and global discovery for the deprecated `Epoch E`.
    4. **Preservation of Honest Users' Local Work:** Users' local files/documents/code on disk remain safely readable offline. When upgrading to the signed `Epoch E + 1` `"HNBI"` image, the user chooses either a **Clean-Slate Reset** or **Selective Local Archive Import** (copying *only* their own local documents/notes/Verdandi code into a freshly generated `Epoch E + 1` Persona/vault — never importing old balances, unverified remote caches, or compromised keys).

---

## 3. Normative Specification

### 3.1 `NetworkId` and `NetworkEpoch` Domain Separation

Define two immutable 32-bit network-domain coordinates anchored in the signed `"HBMF"` `BootManifest` (and mirrored on `Hermjoll.FlipRelay`):

| Field | Type | Initial Value | Role |
|---|---|---|---|
| `network_id` | `u32` | `0x484D_4A31` (`"HMJ1"` Mainnet) / `0x484D_4A54` (`"HMJT"` Testnet) / `0x484D_4A4C` (`"HMJL"` Local/Private) | Permanently isolates Mainnet, Testnet, and private LAN/org meshes. |
| `network_epoch` | `u32` | `1u32` (incremented monotonically on every network-wide reset: `1 -> 2 -> 3 ...`) | Cryptographically separates network generations across resets. |

**Mandatory Cryptographic Domain-Separation Binding:**
All protocol signing & key-derivation transcripts incorporate `(network_id, network_epoch)`:
- **PQ-FLIP Handshake Transcript:**
  `"HERMJOLL-FLIP-HSHAKE-V" || ver_u8 || "\0" || network_id_le || network_epoch_le || ...`
- **`SignedRoot`, `CapToken` (`"HCAP"`), `PaymentVoucher` (`"HVCH"`), `StorageReceipt`, and `LegalReadCap` (`"HLGC"`):**
  Each signature transcript prefixes `(network_id_le, network_epoch_le)` so an `Epoch 1` credential can **never** validate on `Epoch 2` (and a Testnet credential can never validate on Mainnet!).
- **Content-Addressed Local Plaintext (`HJOB`):**
  Pure immutable data (`RawLeaf`, `MerkleBranch`, `CodeBundle`) keeps its epoch-independent `ContentHash` so clean local documents and Verdandi source/code can be selectively exported and verified across resets without re-hashing the universe!

### 3.2 Backward-Compatible Wire Protocol Version Negotiation

#### A. Discovery Beacon Upgrade (`"HDP3"`, Cleanly Replacing `"HDP2"` on `0x88F1`)
Replace the pre-launch 64-byte `"HDP2"` beacon cleanly with the 72-byte **`"HDP3"`** beacon (no legacy dual-stack `"HDP2"` fallback in `R9-06`, keeping the native Verdandi wire codec minimal and strictly epoch-isolated):

| Offset | Size | Field | Description |
|---:|---:|---|---|
| `0` | `4` | `magic` | `"HDP3"` (`0x3350_4448` LE) |
| `4` | `2` | `min_proto_ver` | Lowest FLIP protocol version supported by sender (e.g., `1`) |
| `6` | `2` | `max_proto_ver` | Highest FLIP protocol version supported by sender (e.g., `2`) |
| `8` | `4` | `network_id` | `0x484D_4A31` (`HMJ1`), etc. |
| `12` | `4` | `network_epoch` | Active `NetworkEpoch` (`>= 1`) |
| `16` | `32` | `node_id` | Self-certifying `NodeId` |
| `48` | `8` | `boot_count` | Monotonic boot counter |
| `56` | `2` | `udp_port` | Listening UDP port |
| `58` | `2` | `flags` | Bit `0`: `HAS_SUNSET_NOTICE` (peer holds a newer signed `EpochSunsetNotice`!) |
| `60` | `8` | `hw_addr` | 64-bit NIC hardware address |
| `68` | `4` | `crc32` | IEEE CRC-32 over bytes `0..67` |

#### B. FLIP Handshake Negotiation & `PktVersionAdvisory (0x08)`
1. **`FlipWireHeader` (`32 B`):** Keeps `version : u8` at byte `2`. In **`HandshakeInit (0x01)`** (and `version >= 2`), the payload carries `(network_id: u32, network_epoch: u32, min_proto_ver: u8, max_proto_ver: u8, offered_suites_mask: u32)`.
2. **Negotiation Rule (Anti-Downgrade Protected):**
   - Responder selects `chosen_ver = min(initiator.max_proto_ver, responder.max_proto_ver)`.
   - If `chosen_ver < max(initiator.min_proto_ver, responder.min_proto_ver)` OR `initiator.network_id != responder.network_id` OR `initiator.network_epoch != responder.network_epoch`:
     - Responder **aborts handshake** and replies (strictly rate-limited, smaller than initiator packet to preserve anti-amplification!) with **`PktVersionAdvisory (PacketKind = 0x08)`** carrying `(responder_network_id, responder_network_epoch, responder_min_ver, responder_max_ver, optional sunset_notice_hash)`.
   - When negotiation succeeds, the **entire offered `(min_proto_ver, max_proto_ver, offered_suites_mask, network_id, network_epoch)`** is bound into the authenticated PQ-FLIP handshake transcript so a MITM cannot silently downgrade a v2+v2 pair to v1!
3. **Relay Underlay (`"HRLY"` v2):**
   - Bump `UdpRelayProtocol` or include `(network_id, network_epoch)` in `Keepalive` and `EndpointObserve` so `Hermjoll.FlipRelay` enforces strict `--network-epoch` isolation and returns an advisory error to stale-epoch peers.

### 3.3 Signed `EpochSunsetNotice` (`"HESN"`) & Steward Governance

To announce a planned protocol upgrade or emergency network-wide reset cleanly across the mesh:

- **Governance Steward Key Set (`StewardTrustAnchor`):**
  - Anchored in `NativeBootTrustAnchor` (alongside the boot image signing key, and **strictly separate** from any `R9-02` legal-process key!).
  - Requires **`M-of-N` threshold PQ signatures** (recommended: **`3-of-5`** `Hybrid Ed25519 + ML-DSA-65`) held by independent project stewards/maintainers so no single compromised developer key can disrupt the network.
- **`"HESN"` (`EpochSunsetNotice`) Fields:**
  - `magic = "HESN"`, `version = 1`
  - `network_id : u32`, `old_epoch : u32`, `new_epoch : u32` (`new_epoch == old_epoch + 1`)
  - `issued_jd_ticks : u64`, `sunset_jd_ticks : u64`
  - `severity : u8`:
    - `1 = AdvisoryUpgrade` (soft notice; `old_epoch` continues working indefinitely),
    - `2 = ScheduledMigration` (grace period e.g. `30–90 days` before Relays cut over to `new_epoch`),
    - `3 = EmergencyReset` (immediate Relay cutover & urgent UX banner due to critical crypto break or catastrophic abuse).
  - `migration_policy : u8`: `1 = CleanSlateOnly` | `2 = SelectiveLocalArchiveAllowed`.
  - `min_new_hnbi_boot_epoch : u64` (binds the reset to a specific minimum signed `"HNBI"` release via `NativeBootTrustAnchor` anti-rollback!).
  - `reason_utf8[<= 256]` (concise human-readable explanation displayed in `System -> Network`).
  - `steward_sigs[M]` (`>= M` distinct Steward signatures over canonical domain-separated hash).
- **Gossip & UX Display:**
  - Any node or Relay that receives a signature-verified `"HESN"` caches it and sets `HAS_SUNSET_NOTICE` in `"HDP3"` / `PktVersionAdvisory`.
  - Receiving nodes verify all `M` Steward signatures locally on-chip before displaying a non-spoofable banner in `System -> Network` and the Login Screen (rejecting any forged or `< M` notice silently).

---

## 4. Normative Governance Enforcement Mode — Option A (Accepted)

On 2026-12-23, the human architect selected **Option A** (with **Selective Local Archive Import** enabled for honest users):

| Aspect | **Approved Option A: `3-of-5` Steward Advisory + Relay/Seed Hard-Cut + Voluntary Client Upgrade** |
|---|---|
| **How Reset Works** | `3-of-5` (`Hybrid Ed25519 + ML-DSA-65`) Steward-signed `"HESN"` warns users in UX (`System -> Network` and Login Screen); Relays & Directory seeds switch to `--network-epoch E+1`; users upgrade to signed `"HNBI"` (`Epoch E+1`, `NativeBootTrustAnchor.min_epoch` bumped). |
| **Honest User Data Migration** | **Selective Local Archive Import** permitted: users export their own verified local documents, notes, and Verdandi code from an `Epoch E` disk into a freshly generated `Epoch E+1` Persona/vault (`EnergyCredit = 0`, fresh keys, zero old balances/remote caches/compromised keys carried over). |
| **Steward Key Compromise Blast Radius** | **Strictly Bounded** — even if `3-of-5` Steward keys were compromised, an attacker can only display an unverified-upgrade banner; they **cannot** brick nodes, erase local `.hdsk` disks, or halt direct LAN/peer communication. |
| **Local Offline Data Safety** | **100% preserved** (zero remote wipe or remote client kill-switch). |

*(Options considered and rejected during `R9-03` review: Option B pure out-of-band hard fork left users on older builds with generic mismatch errors and no verified reason; Option C TCB-enforced client cutoff created a Steward-key DoS blast radius across honest peers.)*

---

## 5. Error Codes & Negative Controls (for `R9-06` & `R9-07`)

Reserved under `ProtocolGovError` (`0x8540..0x857F`):
- `0x8541 ErrNetworkIdMismatch` — Peer belongs to a different `network_id` (e.g., Testnet vs. Mainnet).
- `0x8542 ErrNetworkEpochMismatch` — Peer is on an incompatible `network_epoch` (triggers rate-limited `PktVersionAdvisory`).
- `0x8543 ErrProtocolVersionUnsupported` — Empty intersection between `[min_proto_ver, max_proto_ver]` ranges.
- `0x8544 ErrVersionDowngradeDetected` — Handshake transcript verification failed due to altered offered version/suite list.
- `0x8545 ErrInvalidSunsetNotice` — `"HESN"` has `< M` distinct valid Steward signatures, non-monotonic `new_epoch`, or invalid `network_id`.

**Required Security Negative Controls:**
1. **Cross-Epoch Cryptographic Quarantine:** An `Epoch 1` node attempting PQ-FLIP handshake, `ActorSend`, `SignedRoot`, `CapToken`, or `StorageReceipt` against an `Epoch 2` node MUST fail closed (`ErrNetworkEpochMismatch`) and receive at most a rate-limited `PktVersionAdvisory` smaller than the request packet (anti-amplification preserved!).
2. **MITM Version Downgrade Defense:** Modifying `max_proto_ver` in transit between two `v1..v2` nodes MUST fail authenticated handshake transcript verification (`ErrVersionDowngradeDetected`).
3. **Relay Isolation:** `Hermjoll.FlipRelay --network-epoch 2` MUST drop/advise `Epoch 1` `Keepalive` and `RelayForward` frames without forwarding a single byte to `Epoch 2` peers.
4. **Sunset Notice Forgery Resistance:** An `"HESN"` with `M - 1` signatures, duplicate custodian indices, or 1-bit tampered `reason_utf8` MUST be rejected (`ErrInvalidSunsetNotice`) and NEVER displayed in UX.
5. **Local Archive Survival:** Exporting a clean local document/note from an `Epoch 1` disk and importing it into a fresh `Epoch 2` vault MUST succeed while leaving `Epoch 1` balances, remote caches, and `Epoch 1` peer keys strictly quarantined.

---

## 6. Open Questions

*(All `R9-03` architectural decisions — Option A `3-of-5` `Hybrid Ed25519 + ML-DSA-65` Steward-signed `"HESN"` `EpochSunsetNotice` + Relay/Seed hard-cut + signed `"HNBI"` upgrade with zero remote client kill-switch, Selective Local Archive Import allowing honest users to migrate their own verified local documents/notes/code into a fresh `Epoch E+1` Persona/vault, Steward key separation from any `R9-02` `DomainComplianceAnchor`, and `"HDP3"` cleanly replacing `"HDP2"` pre-launch — were reviewed and accepted by the human architect on 2026-12-23.)*
