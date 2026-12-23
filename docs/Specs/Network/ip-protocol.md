---
id: SPEC-NETWORK-IP-PROTOCOL
title: Hermjoll FLIP-Inspired Transport, Peer Discovery, Framing, and Security Protocol
status: Accepted
date: 2026-12-07
dag_item: R3-02
tags:
  - spec
  - network
  - flip
  - transport
  - post-quantum
---

# Hermjoll FLIP-Inspired Transport, Peer Discovery, Framing, and Security Protocol

Related: [[Specs/Network/README|Network Spec Index]] · [[Specs/Network/content-addressing|Content Addressing & Merkle DAG]] · [[Specs/Hardware/network-interface|Protocol-Agnostic NIC Contract]] · [[Specs/Laeradr/action-nodes-and-rules|Laeradr Universal Actor Messaging]] · [[Specs/Decisions/bootstrapping-stack|ADR-001]] · [[Specs/Governance/protocol-versioning-and-reset|R9-03 Versioning & Epoch Reset]] · [[plan_dag]]

## Goals & Non-Goals

- **FLIP-inspired location independence across machines:** Remotely reachable actors and services carry self-certifying, location-independent **`FlipAddr`** addresses backed by a dynamic routing table (`FlipAddr -> next_hop`), allowing actors in a Verdandi `compartment` (`R1-01`) to migrate between machines transparently without breaking senders or coupling software to IP addresses.
- **One unified wire protocol over raw L2 NICs and wide-area IP:** The exact same binary `FlipPacket` format runs natively over `R3-01`'s protocol-agnostic raw NIC frames (`protocol_tag = 0x88F0`, zero IP overhead on local fabrics/FPGA/ASIC) **and** inside UDP/IPv4/IPv6 datagrams (default port `4318`) across WAN routers and `System.Net.Sockets` (`ADR-001`).
- **Post-quantum-ready mutual authentication by default:** Every peer session uses a 1-RTT Noise-inspired handshake with self-certifying `NodeId`s (zero X.509 CA dependency), **hybrid post-quantum key exchange (`X25519 + ML-KEM-768`, FIPS 203)** to defeat harvest-now-decrypt-later attacks, PQ-agile identity signatures (`Ed25519` / `ML-DSA-65` / Hybrid), and per-packet `ChaCha20-Poly1305` AEAD with anti-replay windows.
- **Fast, verifiable `64 KiB` block transfer & causal actor messaging:** Combines dual-scope discovery (LAN/virtual-switch `LOCATE`/`HEREIS` broadcast + WAN seed/XOR-DHT peer & provider routing) with compact single-`u64` bitmap `SACK` transfer for immutable `HermjollObject` blocks (`<= 64 KiB`) and per-sender causal delivery for remote actor `SEND` messages.
- **Non-goals (deferred):** Cache eviction, pinning, replication policies, and multi-tier `network -> disk -> memory -> chip` coherence live in [[Specs/Network/caching-semantics|Multi-Tier Caching Semantics]] (`R3-02 / cache-policy`); human-level identity trust webs, capability attenuation across administrative domains, and micropayment settlement live in `R4-01` (`docs/Specs/HermjollOS/`).

## Design Decisions & Rationale

| Topic | Decision | Rationale |
|---|---|---|
| **Location-independent addressing** | Self-certifying **`NodeId`** (32 B) for machines + cryptographic **`FlipAddr`** (32 B, bound to a migratory endpoint signing key) with dynamic **`FlipRouteTable`** (`FlipAddr -> next_hop`). | Generalizes Amoeba FLIP's `PublicAddr = F(PrivateAddr)` to untrusted WANs: any sender holding only `FlipAddr` can cryptographically verify a `HEREIS` response with zero trusted routers, while migrated actors remain reachable seamlessly. |
| **Underlay binding & MTU** | Unified binary `FlipPacket` over **both** raw `R3-01` NIC L2 frames (`0x88F0`) **and** UDP/IPv4/IPv6 (`4318`); `1200 B` safe WAN MTU default scaling up to NIC `active_mtu` (`1500..9000 B` jumbo on LAN/virtual switch), with indexed MTU fragmentation for `<= 64 KiB` objects. | Avoids maintaining two separate protocols, works identically on local virtual switches (`R3-05`), LAN/WAN physical machines (`System.Net.Sockets`), and future FPGA/ASIC Ethernet/SerDes fabrics, and fits a full `64 KiB` block in `<= 58` fragments (one `u64` SACK bitmask!). |
| **Session security & PQ KEX** | Always-authenticated 1-RTT Noise-inspired handshake with **hybrid `X25519 + ML-KEM-768`** (plus optional classical `X25519` bootstrap suite), PQ-agile `NodeId` authentication, stateless UDP anti-amplification cookies, `ChaCha20-Poly1305` (optional `AES-256-GCM`) AEAD, and 256-packet sliding anti-replay window. | Protects long-lived sessions and actor messages against harvest-now-decrypt-later quantum adversaries with zero PKI/CA complexity; eliminating a cleartext mode prevents misconfiguration leaks while deterministic replay logs (`R2-04`) preserve debuggability. |
| **Discovery & reliability** | **Dual-scope discovery:** LAN/virtual-switch FLIP `LOCATE`/`HEREIS` broadcast + WAN bootstrap seed peers & bounded XOR-distance Kademlia-style DHT (`k = 20`) + **single-`u64` `SACK` sliding-window block transfer**, AIMD/paced congestion control, and per-sender causal `ACTOR_SEND`. | Gives 1-RTT zero-config local discovery on clusters and virtual switches, `O(log N)` scalable WAN peer/provider routing, out-of-order resilient `64 KiB` block pulls, and strict preservation of Laeradr's causal actor-messaging semantics across machines. |

## Normative Specification

### 1. Cryptographic Addresses & Dynamic FLIP Routing

All digests use domain-separated 32-byte `SHA-256` matching [[Specs/Network/content-addressing|Content Addressing]].

#### `NodeId` (32 bytes — Machine Identity)

$$\text{NodeId} = \text{SHA256}(\texttt{"HERMJOLL-NODE-ID-V1\textbackslash 0"} \parallel \text{sig\_alg}_{\text{LE}} \parallel \text{node\_identity\_pubkey})$$

- Self-certifying: knowing a peer's `NodeId` is sufficient to authenticate its session handshake without any external certificate authority.
- Supports the exact same PQ-agile `sig_alg` table as `SignedRoot` (`0x0001 = Ed25519`, `0x0002 = ML-DSA-65`, `0x0003 = Hybrid Ed25519 + ML-DSA-65`).

#### `FlipAddr` (32 bytes — Location-Independent Actor / Service Address)

$$\text{FlipAddr} = \text{SHA256}(\texttt{"HERMJOLL-FLIP-ADDR-V1\textbackslash 0"} \parallel \text{sig\_alg}_{\text{LE}} \parallel \text{endpoint\_pubkey})$$

- Each remotely addressable actor (or compartment service) owns an endpoint keypair whose private key is linear state that **migrates with the actor** when it moves between machines.
- When a node responds to `LOCATE(FlipAddr, nonce)` with `HEREIS(FlipAddr, host_node_id, route_epoch, nonce, endpoint_pubkey, signature)`, any requester verifies both `SHA256(... || endpoint_pubkey) == FlipAddr` and the signature over `("HERMJOLL-FLIP-HEREIS-V1\0" || FlipAddr || host_node_id || route_epoch || nonce)`.
- **Migration flow:**
  1. Actor migrates from Node A to Node B (shipping its linear `RegionImage` + endpoint private key over an authenticated session, bumping `route_epoch`).
  2. Any in-flight `ACTOR_SEND` still arriving at Node A receives `ACTOR_NOTHERE(FlipAddr, optional_hint_node_id)`.
  3. Sender invalidates its cached route, issues `LOCATE(FlipAddr, fresh_nonce)` (trying `hint_node_id` first if present, then broadcast / DHT), verifies Node B's signed `HEREIS` with higher `route_epoch`, updates `FlipRouteTable`, and retransmits transparently.

#### `FlipRouteTable` (Bounded `O(1)` Routing Cache)

- Maps `FlipAddr -> (host_node_id, underlay_addr, route_epoch, hop_count, expires_at_ticks)`.
- Bounded capacity (configurable, default `4096` entries, LRU eviction) so route tables scale in `O(1)` lookup and bounded memory.
- Routes with a strictly higher `route_epoch` (and valid `HEREIS` signature) atomically supersede stale entries.

### 2. Underlay Binding & Fixed 32-Byte Outer `FlipWireHeader`

One identical `FlipPacket` (`32-byte header || payload [|| 16-byte AEAD tag if ENCRYPTED]`) travels directly over:

1. **Raw `R3-01` NIC L2 (`protocol_tag = 0x88F0`):** Carried directly in `NicCap` frames (local virtual switch, Ethernet/SerDes LAN, FPGA/ASIC). Effective payload MTU = `nic.active_mtu - 48` (e.g. `1452 B` on `1500 B` Ethernet, up to `8952 B` on `9000 B` jumbo).
2. **Wide-Area UDP/IPv4 & UDP/IPv6 (default UDP port `4318`):** Carried directly as UDP datagram payload over `System.Net.Sockets`. Default safe WAN payload MTU = **`1200` bytes** (`1152 B` inner plaintext per packet after `32 B` header + `16 B` AEAD tag) so IPv4/IPv6 routers never fragment packets.

#### `FlipWireHeader` (32 bytes, little-endian, AAD for encrypted packets)

| Offset | Size | Field | Description |
|---|---|---|---|
| `0` | `2` | `magic : [u8; 2]` | ASCII `"HF"` (`0x48, 0x46`). |
| `2` | `1` | `version : u8` | Protocol version (`0x01`). |
| `3` | `1` | `packet_kind : u8` | `0x01 = HandshakeInit`, `0x02 = HandshakeResp`, `0x03 = HandshakeCookie`, `0x04 = SessionData`, `0x05 = Locate`, `0x06 = HereIs`, `0x07 = SessionClose`, `0x08 = VersionAdvisory` (`R9-03`). |
| `4` | `2` | `flags : u16` | Bit `0`: `ENCRYPTED` (mandatory for `SessionData` & `SessionClose`); Bit `1`: `FRAGMENTED`; Bit `2`: `HAS_SACK`; Bit `3`: `UNDERLAY_L2`. |
| `6` | `1` | `hop_limit : u8` | Decremented on every relay/forward (`0` dropped immediately to prevent loops; default `1` on direct L2, `8` on relayed/WAN). |
| `7` | `1` | `reserved : u8` | Must be `0`. |
| `8` | `8` | `session_id : u64` | Receiver-assigned 64-bit session ID (`0` for unencrypted handshake/discovery). Enables seamless underlay IP/port roaming without re-handshaking. |
| `16` | `8` | `packet_seq : u64` | Strictly monotonic per-direction sequence number (`>= 1` for encrypted packets; forms bytes `4..12` of the 96-bit AEAD nonce with bytes `0..4 = 0`). |
| `24` | `2` | `payload_len : u16` | Exact byte length of `payload` (excluding the 16-byte AEAD tag when `ENCRYPTED` is set). |
| `26` | `6` | `src_hint : [u8; 6]` | First 6 bytes of sender `NodeId` for fast pre-lookup / diagnostics. |

### 3. 1-RTT Hybrid Post-Quantum Handshake & Session Security

#### Supported Cipher Suites (`SuiteId : u16`)

| Code | Key Exchange | AEAD Cipher | KDF / Hash | Post-Quantum Status |
|---|---|---|---|---|
| `0x0001` | **`X25519 + ML-KEM-768`** (FIPS 203) | **`ChaCha20-Poly1305`** | `HKDF-SHA256` | **Mandatory v1 Default (PQ-Hybrid)** |
| `0x0002` | `X25519 + ML-KEM-768` | `AES-256-GCM` | `HKDF-SHA256` | Optional (HW-accelerated PQ-Hybrid) |
| `0x0003` | `X25519` only | `ChaCha20-Poly1305` | `HKDF-SHA256` | Optional classical bootstrap/test suite (must be explicitly allowed by policy) |

#### Handshake Sequence (1-RTT Mutual Auth + Anti-Amplification Cookie)

1. **`HandshakeInit` (Initiator -> Responder):**
   - Carries `(suite_id, init_session_id, init_node_id, init_sig_alg, init_pubkey, eph_x25519_pub [32 B], eph_mlkem768_ek [1184 B], optional_cookie [16 B], timestamp_ticks, transcript_sig)`.
   - Over WAN UDP (`1200 B` MTU), `HandshakeInit` uses standard `FRAGMENTED` reassembly (2 packets, total ~`1.3–5.5 KiB` depending on `Ed25519` vs. `ML-DSA-65`).
2. **Stateless `HandshakeCookie` Retry (Optional, under WAN flood / unverified UDP source):**
   - If the responder is under load or requires return-routability validation before allocating state (or sending a large PQ `HandshakeResp`), it replies with a tiny 48-byte `HandshakeCookie` containing `HMAC-SHA256(rotating_local_secret, src_endpoint || init_session_id || timestamp_bucket)[0..16]`, capping pre-auth amplification strictly `<= 1x`.
3. **`HandshakeResp` (Responder -> Initiator):**
   - Responder verifies `init_node_id == H(init_pubkey)` and `transcript_sig`, computes `ss_x25519 = X25519(eph_r_sk, eph_i_pk)` and `(mlkem_ct [1088 B], ss_mlkem) = ML-KEM-768.Encaps(eph_mlkem768_ek)`, derives directional traffic keys via:
     $$\text{master} = \text{HKDF-Extract}(\text{transcript\_hash}, \text{ss\_x25519} \parallel \text{ss\_mlkem})$$
     $$(\text{key}_{I \to R}, \text{key}_{R \to I}) = \text{HKDF-Expand}(\text{master}, \texttt{"HERMJOLL-FLIP-KEYS-V1"})$$
   - Sends `(resp_session_id, resp_node_id, resp_sig_alg, resp_pubkey, eph_x25519_pub [32 B], mlkem_ct [1088 B], transcript_sig)` encrypted/bound to the handshake transcript.
4. **Session Data Framing & Replay Protection:**
   - Every `SessionData` packet encrypts its inner frame payload with `AEAD(dir_key, nonce = 0x00000000 || packet_seq_le, plaintext, aad = FlipWireHeader[0..32])`.
   - Receivers enforce a **256-packet sliding anti-replay bitmask** on `packet_seq`: duplicate or too-old `packet_seq` packets are dropped before decryption or immediately after tag verification without mutating session state.
   - Sessions rekey cleanly (new `HandshakeInit` -> fresh `session_id`) before `packet_seq >= 2^32` or after `3600 s` (configurable).

### 4. Dual-Scope Discovery (LAN/Switch Broadcast + WAN XOR-DHT)

1. **Local Scope (Raw NIC `0x88F0` / Virtual Switch / LAN UDP Broadcast):**
   - `LOCATE(target_kind: 0=FlipAddr | 1=ContentHash | 2=AnyNode, target_id: [u8; 32], nonce: u64, reply_hint)` is broadcast (`dst_addr = 0xFFFF_FFFF_FFFF_FFFF` on NIC, or LAN multicast/broadcast on UDP) with `hop_limit = 1` (or configured local cluster radius).
   - Matching nodes reply unicast with `HEREIS` (with signed `FlipAddr` proof for actors, or `ProviderRecord(node_id, underlay_addr, rtt_hint)` for `ContentHash` blocks).
2. **Wide-Area Scope (Bootstrap Seeds + Lightweight XOR-Distance DHT):**
   - Nodes maintain a bounded Kademlia-style routing table over the 256-bit `NodeId` space (`k = 20` peers per bucket, `<= 256` buckets, `alpha = 3` concurrent lookups, `O(log N)` hops).
   - All DHT RPCs (`FIND_NODE`, `FIND_PROVIDERS`, `ANNOUNCE_PROVIDER`, `PEER_EXCHANGE`) run **inside authenticated `SessionData` channels** (preventing forged-source amplification and Eclipse spoofing).
   - `ANNOUNCE_PROVIDER(content_hash, ttl_sec)` lets storage/cache peers advertise pinned/cached blocks without moving block payloads through DHT nodes; `FIND_PROVIDERS` returns up to `k` candidate `(NodeId, underlay_endpoint)` hints.

### 5. Inner Session Frame Types (`SessionData` Multiplexing)

Inside an authenticated `SessionData` packet, inner frames use a fixed 8-byte `InnerFrameHeader(frame_type: u16, flags: u16, length: u32)` so multiple control/SACK/small-data frames can coalesce into one MTU packet:

| `frame_type` | Name | Role |
|---|---|---|
| `0x0001` | `Ping` / `Pong` | RTT measurement, liveness keepalive, path-MTU probe (`DF` / padded probe). |
| `0x0002` | `PeerExchange` / `DhtRpc` | `FIND_NODE`, `FIND_PROVIDERS`, `ANNOUNCE_PROVIDER`, `PEER_EXCHANGE` payloads. |
| `0x0003` | `EndpointObserve` / `EndpointReport` | Lightweight STUN-equivalent reflexive UDP `(ip_ver, ip_bytes, udp_port)` observation over an authenticated session (NAT mapping discovery). |
| `0x0004` | `PunchCoordinate` | Coordinated simultaneous UDP hole-punch signaling `(target_node_id, candidate_endpoints[], punch_nonce, start_offset_ms)` mediated via a mutually reachable peer/relay. |
| `0x0005` | `RelayForward` | Opaque end-to-end PQ-encrypted `FlipPacket` forwarding `(dst_node_id, opaque_flip_packet)` through a mutually reachable relay (`hop_limit` decremented; zero relay plaintext visibility). |
| `0x0010` | `HaveQuery` | Batch query of up to `32` `ContentHash`es to check peer cache presence in 1 RTT. |
| `0x0011` | `HaveResp` | `(query_id: u64, present_mask: u32, cost_hint_mask: u32)` — bit `i` = peer holds `hashes[i]`. |
| `0x0012` | `GetBlock` | Requests an immutable `HermjollObject` by `(transfer_id: u64, content_hash: ContentHash, max_frag_bytes: u16, initial_frag_mask: u64)` (allows resuming partial transfers!). |
| `0x0013` | `BlockFrag` | Delivers `(transfer_id: u64, frag_index: u16, frag_count: u16, total_bytes: u32, data[..])` (`frag_count <= 64`). |
| `0x0014` | `BlockSack` | Single-`u64` selective acknowledgement `(transfer_id: u64, received_mask: u64, status: u16 [`0=InProgress, 1=CompleteVerified, 2=HashMismatch, 3=NotFound, 4=Busy`])`. |
| `0x0015` | `PushBlock` | Proactive block offer/push `(transfer_id: u64, content_hash: ContentHash, object_kind: u8, total_bytes: u32)` (requires peer acceptance / quota per `cache-policy`). |
| `0x0016` | `GetSignedRoot` / `SignedRootResp` | Fetches latest `SignedRoot` object (`ObjectKind = 0x06`) by `(signer_id_hint, root_namespace_hash, min_seq_epoch)`. |
| `0x0020` | `ActorSend` | Remote Laeradr actor message `(dst_flip_addr, src_flip_addr, causal_seq: u64, reply_token: u64, payload_inline_or_hash_flag, body)` — preserves per-sender causal ordering (`causal_seq = 1, 2, ...`). |
| `0x0021` | `ActorAck` | Acknowledges `(dst_flip_addr, acked_causal_seq: u64, credits_remaining: u32)` — provides backpressure matching `R3-01` credit discipline. |
| `0x0022` | `ActorNotHere` | Signals `(dst_flip_addr, optional_new_node_id, new_route_epoch)` so sender transparently re-`LOCATE`s a migrated actor. |

### 6. Reliability, Congestion Control & Backpressure

- **Single-`u64` SACK Block Transfer:** Because `HermjollObject` is capped at `65568 B` (`64 KiB + 32 B` header) and minimum effective payload MTU is `>= 1152 B` (`1200 B` WAN UDP), every block fits in at most **`57` fragments** (`<= 64`). A single `u64` bitmask in `BlockSack` represents exact fragment reception state in `O(1)` time and 8 bytes — receiver reassembles out-of-order fragments directly into a pre-allocated buffer and runs `ContentHash` verification as soon as `popcnt(received_mask) == frag_count`.
- **Congestion Control (AIMD + Pacing):** Each active peer session maintains `cwnd` (initial `10` MTU packets, min `2`, slow-start up to `ssthresh`, additive increase `+1 MTU/RTT`, multiplicative decrease `0.5x` on loss/RTO), EWMA RTT (`srtt`, `rttvar`, `rto = clamp(srtt + 4*rttvar, 50ms, 5s)`), and paced fragment transmission so bursty `64 KiB` fetches never collapse the local switch or WAN link.
- **Per-Peer Resource Caps:** Bounded concurrent transfers (`max_concurrent_transfers`, default `32`), bounded reassembly memory per peer, and explicit `ActorAck` credits prevent slow-loris and memory-exhaustion DoS attacks.
- **Deterministic Simulation & Replay (`R3-04` / `R3-05`):** All timers (`rto`, `rekey`, `dht_refresh`) derive strictly from the board `Clock` (`ClockEdgeActor` / injected virtual clock) and all randomness derives from an injectable `IRng` / entropy edge actor — ensuring multi-node network partition, drop, reorder, and actor-migration suites run 100% deterministically under `IFaultInjector`!

### 7. WAN NAT Traversal, Encrypted Relay Fallback & Bare-Metal IP/UDP Shim

Because real-world Internet paths frequently place peers behind consumer IPv4 NATs, carrier-grade NAT (CGNAT), or restrictive Wi-Fi/corporate firewalls, FLIP specifies a three-step WAN connectivity ladder that preserves **100% end-to-end hybrid PQ encryption** and requires zero trusted intermediaries:

1. **Direct Reachability & Seamless Roaming (Preferred Path):**
   - Peers first attempt direct UDP (`4318`) over IPv6 or publicly reachable IPv4.
   - Because `FlipWireHeader.session_id` identifies sessions independently of source `(IP, port)` and every packet is AEAD-authenticated, a peer whose NAT rebinds its outer UDP port or roams from Wi-Fi to cellular updates its active underlay endpoint automatically upon receiving any valid authenticated `SessionData` packet (verified return-routability before switching outbound path to prevent spoofed-source redirection).
2. **Reflexive Discovery & Coordinated UDP Hole Punching (`EndpointObserve` + `PunchCoordinate`):**
   - Every WAN node maintains lightweight authenticated sessions to one or more publicly reachable **Relay / Seed Peers** (which may be user-owned VPS/home servers, `Domain`-operated relays, or community/metered peers).
   - Via `EndpointObserve` (`0x0003`), a node learns its observed external `(ip, udp_port)` mapping and NAT behavior (endpoint-independent vs. symmetric).
   - When Node A wants to reach NAT-bound Node B directly, both hold sessions to a mutually reachable Relay R (advertised in Node B's `ProviderRecord` / `HEREIS` hints):
     1. Node A sends `PunchCoordinate` (`0x0004`) to R naming `Node B` and A's candidate `(LAN, reflexive WAN)` endpoints.
     2. R forwards the authenticated `PunchCoordinate` to B and replies to A with B's candidates.
     3. Both A and B simultaneously emit low-rate UDP `Ping` / `HandshakeInit` probes to each other's candidate endpoints to open stateful NAT pinholes; once direct bidirectional `SessionData` succeeds, both transparently promote the path from relayed -> direct with zero session reset (`session_id` unchanged!).
3. **Zero-Trust Encrypted Relay Fallback (`RelayForward`, DERP/TURN-Style):**
   - If symmetric CGNAT or a hostile firewall blocks direct UDP hole-punching, traffic flows immediately (even during hole-punch negotiation, so first-byte latency stays 1 RTT!) via `RelayForward` (`0x0005`) over the relay session:
     - **Zero plaintext exposure:** The inner payload of `RelayForward` is a standard end-to-end PQ-encrypted `FlipPacket` between Node A and Node B (`X25519 + ML-KEM-768` + `ChaCha20-Poly1305`). The relay sees only `(src_node_id, dst_node_id, packet_len)` — never actor messages, `ReadCap`s, or content payloads.
     - **Firewall-traversal transport binding:** Relays MAY listen on **UDP `4318`**, **UDP `443`**, and an optional **TLS-over-TCP `443` framing tunnel** (`2-byte length prefix || FlipPacket`) strictly as a last-resort underlay carrier when networks drop all outbound UDP.
     - **Anti-abuse & micropayment metering:** Relays enforce strict per-`NodeId` rate limits, decrement `FlipWireHeader.hop_limit` (max `hop_limit = 1` for single-hop relay forwarding by default, preventing relay loops), and may advertise signed `PriceQuote(BandwidthBlock)` offers settled via `R4-01` [[Specs/HermjollOS/micropayments|Micropayments]] (`PaymentVoucher`) or free peering inside a shared `Domain`!
4. **Future Bare-Metal Hardware IP/UDP Shim (FPGA / ASIC Milestone):**
   - In the C# simulator (`ADR-001`), the host OS supplies Ethernet ARP/NDP, DHCP/SLAAC, and IPv4/IPv6/UDP beneath `System.Net.Sockets`.
   - When HermjollOS runs natively on bare-metal FPGA/ASIC Ethernet connected to standard Internet routers, the user-space `FlipRouter` compartment wraps `FlipPacket` inside a minimal stateless IP/UDP shim (**ARP / IPv6 NDP + DHCPv4 / SLAAC + IPv4/IPv6/UDP header wrap/unwrap** — requiring **zero TCP stack, zero HTTP, and zero DNS** in the core OS, unless an optional TLS-443 relay fallback plugin is enabled).

### 8. Protocol Version Negotiation, `NetworkEpoch` Isolation & Emergency Reset (`R9-03`)

Per [[Specs/Governance/protocol-versioning-and-reset]] (`R9-03`, Accepted):
- **Discovery (`"HDP3"`):** The 72-byte `"HDP3"` beacon cleanly replaces `"HDP2"` on `0x88F1`, advertising `(min_proto_ver, max_proto_ver, network_id, network_epoch, HAS_SUNSET_NOTICE)`.
- **Cryptographic Domain Separation & Anti-Downgrade Negotiation:** `(network_id: u32, network_epoch: u32, min_proto_ver: u8, max_proto_ver: u8, offered_suites_mask: u32)` are carried in `HandshakeInit` and bound into the PQ-FLIP handshake transcript (and into `SignedRoot`, `CapToken`, `PaymentVoucher`, `StorageReceipt`, and `LegalReadCap` signing domains). Incompatible versions or epochs abort fail-closed and emit at most a rate-limited, anti-amplification **`PktVersionAdvisory (0x08)`**.
- **Coordinated Flag-Day Epoch Reset (Option A — Zero Remote Brick):** `3-of-5` (`Hybrid Ed25519 + ML-DSA-65`) Governance Steward keys may sign an `"HESN"` `EpochSunsetNotice` gossiped via `HAS_SUNSET_NOTICE` / `PktVersionAdvisory` to warn users in UX, while Relays (`Hermjoll.FlipRelay --network-epoch E+1`) and signed `"HNBI"` releases execute the clean epoch cutover without ever remotely wiping or bricking offline local disks.

## Invariants & Verification Criteria

1. **Zero-trust integrity & authenticity:** Every received `HermjollObject` MUST pass `ContentHash` verification before entering any cache tier (`BlockSack.status = HashMismatch` on tamper); every `SessionData` packet MUST pass AEAD + anti-replay checks; every `HEREIS` for a `FlipAddr` MUST verify its cryptographic ownership signature.
2. **Transparent actor migration:** Moving an actor (and its `FlipAddr` private key) from Node A to Node B while Node C streams `ActorSend` messages MUST deliver all messages in exact `causal_seq` order after `ActorNotHere` -> `LOCATE` -> `HEREIS` with zero lost or duplicated deliveries.
3. **Underlay parity:** The identical `R3-04` / `R3-05` fetch, DHT, and `ActorSend` test suite passes over raw `R3-01` NIC L2 (`0x88F0` on `VirtualSwitchBackend`) AND over UDP/IP (`4318` loopback / multi-machine `System.Net.Sockets`).
4. **Linear `1x -> 8x` scaling (`<= 9x`):** Framing/AEAD encryption, SACK fragment reassembly, `FlipRouteTable` lookup, and XOR-DHT routing scale in `O(n)` / `O(n log n)` across `1x -> 8x` block/peer counts in `R3-04` benchmarks.
5. **Negative controls (for `R3-04` & `R3-05`):**
   - Replaying any already-accepted `packet_seq` (or tampering with any byte of `FlipWireHeader` AAD or ciphertext) MUST be dropped deterministically.
   - Sending a spoofed `HEREIS` with a wrong signature or stale `route_epoch` MUST be rejected without poisoning `FlipRouteTable`.
   - Corrupting 1 bit in a `BlockFrag` payload MUST fail `ContentHash` verification on reassembly and emit `BlockSack(status = HashMismatch)` without polluting the cache.
   - Flooding unauthenticated `HandshakeInit` packets over UDP MUST trigger stateless `HandshakeCookie` retry with zero session-table allocation and `<= 1x` bandwidth amplification.
   - Under `IFaultInjector` 20% deterministic frame drop + reordering, `GetBlock` (64 KiB) MUST still complete and verify bit-identically via `BlockSack` retransmissions.
   - A `RelayForward` packet with `hop_limit == 0` MUST be dropped immediately without forwarding; tampering with 1 byte inside an opaque relayed `FlipPacket` MUST fail end-to-end AEAD authentication at the destination peer (zero relay trust).

## Open Questions

*(All `R3-02 / ip-protocol` architectural decisions — true FLIP cryptographic location-independent `FlipAddr` + `NodeId` & dynamic routing table, unified binary `FlipPacket` over both raw `R3-01` NIC `0x88F0` and UDP/IP `4318`, 1-RTT hybrid post-quantum `X25519 + ML-KEM-768` + PQ-agile `NodeId` authentication + `ChaCha20-Poly1305` AEAD, dual-scope LAN `LOCATE`/`HEREIS` + WAN XOR-DHT discovery with single-`u64` `SACK` block transfer & causal `ActorSend`, plus Section 7 WAN NAT traversal, zero-trust encrypted relay fallback, and bare-metal IP/UDP shim — were reviewed and accepted by the human architect.)*
