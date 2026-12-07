---
id: SPEC-NETWORK-INDEX
title: Hermjoll FLIP-Inspired Networking & Content-Addressed Caching Specifications
status: Accepted
date: 2026-12-07
dag_item: R3-02
tags:
  - spec
  - network
  - index
---

# Hermjoll FLIP-Inspired Networking & Content-Addressed Caching Specifications

Related: [[Specs/HermjollOS]] · [[Specs/Hardware/network-interface|NIC Edge-Tile Contract]] · [[Specs/Laeradr/observability-and-io|Laeradr Edge-Tile I/O]] · [[Specs/Decisions/bootstrapping-stack|ADR-001]] · [[The Hermjoll Project]] · [[plan_dag]]

> **Status: Accepted (`R3-02` — Sealed `Done:`)** — All normative content-addressing, FLIP-inspired transport & post-quantum security, and multi-tier caching (`network -> disk -> memory -> chip`) specifications have been approved by the human architect and sealed, feeding directly into `R3-04`, `R3-05`, and `R4-01`/`R4-03`.

## Specification Documents

1. [[Specs/Network/content-addressing|Content-Addressing Hash Scheme, Chunking & Immutable Object Graph]] (`R3-02 / addressing` — `Accepted`)
   - Domain-separated 32-byte SHA-256 (`ContentHash`, `HashAlg` agility byte), Fixed 4 KiB structured chunking + deterministic FastCDC (`4..64 KiB`, `64 KiB` hard cap), 6-kind fixed-width canonical Merkle DAG (`RawLeaf`, `MerkleBranch`, `StructNode`, `CodeBundle`, `RegionImage`, post-quantum-agile `SignedRoot` supporting `Ed25519` / `ML-DSA-65` / Hybrid), and ciphertext-addressed private objects with `ReadCap` capabilities.
2. [[Specs/Network/ip-protocol|FLIP-Inspired Transport, Peer Discovery, Framing & Security]] (`R3-02 / ip-protocol` — `Accepted`)
   - Self-certifying `NodeId` + migratory cryptographic `FlipAddr` with dynamic `FlipRouteTable`; unified 32-byte-header `FlipPacket` natively over both raw `R3-01` NIC L2 (`0x88F0`) and UDP/IP (`4318`); 1-RTT Noise-inspired mutual-auth handshake with hybrid post-quantum `X25519 + ML-KEM-768` + `ChaCha20-Poly1305` AEAD + stateless anti-amplification cookie; dual-scope LAN `LOCATE`/`HEREIS` + WAN XOR-DHT discovery, single-`u64` `SACK` `64 KiB` block transfers, and causal `ActorSend`.
3. [[Specs/Network/caching-semantics|Multi-Tier Cache Coherence, Eviction, Pinning & Replication]] (`R3-02 / cache-policy` — `Accepted`)
   - Kind-aware `O(1)` S3-FIFO scan-resistant eviction across `T0` Chip SRAM <-> `T1` Host RAM <-> `T2` Local Disk <-> `T3` Peer Network with singleflight demand fetch and bounded sibling prefetch; durable local `PinSet` (`LocalPersistent`, `RecursiveDag`, `EphemeralLease`) + iterative mark-and-sweep GC + flat signed `PinManifest` for untrusted encrypted pinners; causal `SignedRoot` convergence with explicit fork preservation and `CacheOnly`/`StaleWhileRevalidate`/`QuorumFresh` modes; opportunistic caching + `RF = k` push replication with signed `StorageReceipt` proofs and pluggable `IStorageQuotaPolicy` for `R4-04`.

## Architectural Through-Line

- **Immutable by default, mutable only via signed roots:** Immutable content-addressed objects require zero cache invalidation across tiers; mutable state is explicitly versioned via `SignedRoot` heads pointing into the Merkle DAG.
- **Zero-trust caching:** Every tier verifies `ContentHash` independently, and private data is ciphertext-addressed so untrusted peers/relays never see plaintext.
- **Clean layering above `R3-01` NIC:** Sits directly over [[Specs/Hardware/network-interface|Protocol-Agnostic NIC]] raw frames (`0x88F0`) in local/FPGA/ASIC deployments and encapsulates seamlessly over IP/UDP for wide-area multi-machine clusters.
