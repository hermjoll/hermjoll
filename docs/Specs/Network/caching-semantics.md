---
id: SPEC-NETWORK-CACHING-SEMANTICS
title: Hermjoll Multi-Tier Cache Coherence, Eviction, Pinning, and Replication Semantics
status: Accepted
date: 2026-12-07
dag_item: R3-02
tags:
  - spec
  - network
  - caching
  - persistence
---

# Hermjoll Multi-Tier Cache Coherence, Eviction, Pinning, and Replication Semantics

Related: [[Specs/Network/README|Network Spec Index]] · [[Specs/Network/content-addressing|Content Addressing & Merkle DAG]] · [[Specs/Network/ip-protocol|FLIP-Inspired Transport & Security]] · [[Specs/Laeradr/tile-and-interconnect|Laeradr Memory & Spilling]] · [[Specs/HermjollOS]] · [[plan_dag]]

## Goals & Non-Goals

- **One transparent caching continuum (`network -> disk -> memory -> chip`):** Hermjoll has no traditional POSIX file system. Every immutable `HermjollObject` (`CodeBundle`, `RegionImage`, `StructNode`, `MerkleBranch`, `RawLeaf`, `SignedRoot`) flows transparently across four tiers — **Chip SRAM (`T0`) <-> Host RAM (`T1`) <-> Local Non-Volatile Disk (`T2`) <-> Peer Network (`T3`)** — fetched on demand by `ContentHash` and verified at every tier.
- **Scan-resistant `O(1)` eviction & predictable `1x -> 8x` scaling:** Streaming a multi-gigabyte media blob MUST NOT evict hot `.lbc` `CodeBundle`s or active Laeradr `RegionImage`s, and every cache admission, promotion, eviction, and lookup step runs in amortized `O(1)` time (preserving `1x -> 8x <= 9x` scaling in `R3-04` and `R4-03`).
- **Crash-safe pinning & explicit fork-preserving coherence:** Durable local `PinSet`s distinguish permanent user/OS state from evictable cache copies without a file system; immutable blocks need zero invalidation, while mutable `SignedRoot` heads converge causally by `(seq_epoch, prev_hash)` and preserve offline/partition conflicts explicitly rather than silently dropping edits.
- **Durability replication & clean `R4-04` micropayment boundary:** Combines opportunistic caching on read with configurable `RF = k` proactive replication backed by signed `StorageReceipt` proofs and a pluggable `IStorageQuotaPolicy` hook so `R4-04` can layer micropayment metering without changing `R3-02` / `R3-04` cache mechanics.
- **Non-goals (deferred):** Atomic system-wide orthogonal persistence snapshots and power-loss journal recovery belong to `R4-01` / `R4-03` (`docs/Specs/HermjollOS/orthogonal-persistence.md`); micropayment currency/settlement ledgers belong to `R4-01` / `R4-04` (`docs/Specs/HermjollOS/micropayments.md`).

## Design Decisions & Rationale

| Topic | Decision | Rationale |
|---|---|---|
| **Eviction & tier movement** | **Kind-aware S3-FIFO** (`Small` 10% / `Main` 90% / `Ghost` queues, amortized `O(1)`) weighting `CodeBundle` & active `RegionImage` > `StructNode`/`MerkleBranch` > `RawLeaf`; demand-fetch promotion (`T3 -> T2 -> T1 -> T0`), bounded Merkle-sibling lookahead prefetch, and lazy async spill/write-back. | S3-FIFO matches or beats W-TinyLFU with pure `O(1)` ring/FIFO operations (zero lock-heavy LRU pointer chasing or frequency-sketch tuning hazards) and naturally rejects one-shot sequential scan pollution from evicting hot code/regions. |
| **Pinning & reachability GC** | Durable local **`PinSet`** (`LocalPersistent`, `RecursiveDag`, `EphemeralLease`) + iterative mark-and-sweep GC over plaintext `links[]` + optional flat signed **`PinManifest`** for untrusted remote pinners holding `ENCRYPTED` ciphertext blocks. | Guarantees pinned persistent roots (and all transitively reachable DAG blocks) are never evicted from local disk (`T2`), avoids crash-prone per-block refcount leaks, and lets untrusted relays pin private encrypted subgraphs without seeing internal structure. |
| **Coherence & partition handling** | Immutable objects are permanently coherent by `ContentHash`. Mutable **`SignedRoot`** heads use **causal monotonic convergence (`seq_epoch` + `links[1] = prev_hash`)** with **explicit fork preservation** on divergent writes + caller-selected freshness (`CacheOnly`, `StaleWhileRevalidate`, `QuorumFresh`). | Offline-first local commits work with zero network latency, single-writer updates converge deterministically in 1 RTT, and concurrent partitioned writes never silently lose user data. |
| **Replication & `R4-04` hooks** | **Opportunistic caching on read** + configurable **Replication Factor (`RF = k`)** via `PushBlock` with PQ-agile signed **`StorageReceipt`** proofs & background anti-entropy repair + pluggable **`IStorageQuotaPolicy`** interface. | Delivers real multi-node durability in `R3-04` / `R3-05` using simple peer quotas/allowlists while giving `R4-04` a clean metering/payment admission point with zero wire-format churn. |

## Normative Specification

### 1. The Four-Tier Caching Hierarchy (`T0`–`T3`)

| Tier | Backing Store | Typical Latency | Primary Contents | Eviction / Persistence Rule |
|---|---|---|---|---|
| **`T0` Chip SRAM** | Tile SRAM + Cluster SRAM (`R2-04`) | `1–10` cycles | Active regions, hot `.lbc` template cache, hot 64-byte `CHUNK` leaves | Managed by tile spiller (`R2-04`); cold regions spill zero-fixup to `T1`/`T2` as `RegionImage` objects. |
| **`T1` Host RAM** | In-process/kernel `BufferCap` & object cache (`R3-04`) | `~100 ns` | Decoded/verified `HermjollObject`s, hot `MerkleBranch`es, `SignedRoot` index | Strictly bounded byte quota; **kind-aware S3-FIFO** eviction; pinned items may evict from `T1` only once safely persisted in `T2`. |
| **`T2` Local Disk** | Local non-volatile content-addressed store (`R3-04` / `R4-03`) | `~50 µs – 1 ms` | All locally pinned DAGs (`PinSet`) + unpinned opportunistic cache up to disk quota | Pinned objects are **non-evictable**; unpinned cache portion uses **kind-aware S3-FIFO**; every write verifies `ContentHash` before atomic index commit. |
| **`T3` Peer Network** | LAN/Virtual-Switch peers (`LOCATE`) + WAN peers (`XOR-DHT` / `R3-02 ip-protocol`) | `0.2 – 200 ms` | Remote replicas, shared public `CodeBundle`s, personal backup peers, future `R4-04` storage relays | Fetched via `HaveQuery` + `GetBlock` (single-`u64` `SACK`); verified by `ContentHash` before insertion into `T1`/`T2`. |

#### Transparent Lookup & Promotion Path (`Lookup(hash, freshness)`)

1. Check `T0` -> `T1` -> `T2` in order (`O(1)` hash-table index lookup per tier).
2. On a `T2` hit: verify integrity (on initial load or paranoid mode; fast CRC/hash index when sealed on disk), promote into `T1`, and return.
3. On a `T2` miss (unless `CacheOnly`):
   - **Request coalescing (singleflight):** Concurrent requests for the same `ContentHash` share **one** outbound network fetch, preventing thundering-herd duplicate pulls.
   - Query local LAN/switch peers via `LOCATE(ContentHash)` (or connected peers via batch `HaveQuery`); if not found locally, query WAN `FIND_PROVIDERS(ContentHash)` over the XOR-DHT (`R3-02 / ip-protocol`).
   - Fetch via `GetBlock` + `BlockSack`, verify `ContentHash` (rejecting any peer that sends corrupted data and decrementing its peer score), admit into `T1` and (subject to S3-FIFO admission / pin status) write asynchronously to `T2`.
4. **Bounded Merkle-Sibling Lookahead Prefetch:** When reading sequentially across a `MerkleBranch` (`0x02`), the cache engine may prefetch up to `prefetch_window` (configurable, default `4`, max `16`) adjacent sibling `ContentHash`es in the background using batch `HaveQuery` + `GetBlock`, strictly capped by a dedicated prefetch byte budget so speculative prefetches never evict demand-fetched or pinned entries.

### 2. Kind-Aware S3-FIFO Eviction Policy (`T1` & Unpinned `T2`)

Each cacheable tier (`T1` RAM, and the unpinned quota of `T2` Disk) maintains three FIFO queues totaling the tier's byte budget `B` (amortized **`O(1)`** per lookup/insert/evict):

- **`Small` queue (`10%` of `B`):** Admission probation FIFO. Newly fetched `RawLeaf` (`0x01`) blocks enter `Small` with `freq = 0`.
- **`Main` queue (`90%` of `B`):** Protected working-set FIFO. Objects are admitted directly to `Main` if they are:
  1. High-priority kinds — **`CodeBundle` (`0x04`)**, **`RegionImage` (`0x05`)**, or **`SignedRoot` (`0x06`)** — or
  2. Present in the `Ghost` queue (seen recently and requested a second time!), or
  3. Promoted from `Small` with `freq >= 1` (`StructNode` / `MerkleBranch` start in `Small` with `freq = 1` bonus so metadata trees survive single scans).
- **`Ghost` queue (metadata-only `ContentHash` ring, size `<= 90%` of capacity in entries, zero payload bytes):** Tracks hashes recently evicted from `Small` without re-access so second-hit items promote directly to `Main`.
- **Hit update (`O(1)`):** Increment `entry.freq = min(entry.freq + 1, 3)` — zero list relinking!
- **Eviction (`O(1)` amortized):**
  - If `Small` exceeds `10%` of `B`, pop from `Small`: if `freq > 0`, move to `Main` tail (`freq = 0`); else evict payload and record `ContentHash` in `Ghost`.
  - Otherwise pop from `Main`: if `freq > 0`, decrement `freq -= 1` and re-insert at `Main` tail (second chance); else evict!
- **Pin guard:** An entry marked pinned in `T2` is **never placed on an evictable queue** (and in `T1`, a dirty newly-created pinned object cannot be evicted until flushed durably to `T2`).

### 3. Durable Local `PinSet`, Reachability GC & Encrypted `PinManifest`

Because Hermjoll has no traditional file system, persistence is defined strictly by **reachability from pinned roots**:

#### Pin Types (`PinKind : u8`)

| Code | Name | Semantics |
|---|---|---|
| `0x01` | `LocalPersistent` | Pins a single `ContentHash` permanently on `T2` until explicitly unpinned. |
| `0x02` | `RecursiveDag` | Pins the root `ContentHash` **and every object transitively reachable via plaintext `links[]`** (iterative BFS/DFS over `MerkleBranch`, `StructNode`, `CodeBundle`, `RegionImage`, `SignedRoot`). Default for workspaces, compartments, and user objects. |
| `0x03` | `EphemeralLease` | Pins a `ContentHash` (or `PinManifest`) until `lease_expiry_ticks` (used for in-flight actor migrations, active computations, and peer replication leases). Automatically eligible for GC once `clock_ticks > lease_expiry_ticks`. |

#### Iterative Epoch Mark-and-Sweep GC (on `T2`)

1. **Mark phase:** Iteratively traverse all active `PinSet` roots (following `links[]` for `RecursiveDag` pins and flat hashes for `PinManifest`s; skipping expired `EphemeralLease`s), marking reachable `ContentHash`es in a compact bitset/hash-set in **`O(V + E)`** time (zero recursion, cycle-safe even against malformed input, depth-bounded per `content-addressing.md`).
2. **Sweep phase:** Unmarked objects in `T2` transition from protected to **evictable S3-FIFO cache** (not necessarily deleted immediately if disk space is plentiful — keeping recently unpinned objects hot for fast reuse while freeing them smoothly under quota!).
3. **Crash consistency:** `PinSet` mutations write to an append-only checksummed pin journal before updating the in-memory index; `Pin(RecursiveDag, root)` MUST verify all transitively referenced blocks exist in `T2` (fetching missing blocks first) before committing the pin record, guaranteeing **zero dangling pinned roots**.

#### Encrypted `PinManifest` (For Untrusted Remote Pinners)

- Because `ENCRYPTED` blocks have `link_count == 0` in their outer header (`content-addressing.md` Section 5), an untrusted remote peer cannot walk an encrypted Merkle DAG on its own.
- To pin a private encrypted subgraph on an untrusted peer/relay without leaking keys or graph structure, the owner creates a flat signed **`PinManifest`** listing `(manifest_id, owner_signer_id, lease_expiry_ticks, count, ciphertext_hashes[], signature)` and pushes it alongside the ciphertext blocks. The remote pinner pins that exact flat set under an `EphemeralLease` (or quota contract) and can later garbage-collect the whole set cleanly when the manifest expires or is superseded.

### 4. `SignedRoot` Coherence, Fork Preservation & Read Freshness

Immutable objects require **zero** coherence protocol — any cached copy matching `ContentHash` is forever valid. Mutable state is represented exclusively by **`SignedRoot` (`0x06`)** heads pointing into the immutable Merkle DAG:

#### Causal Ordering & Explicit Fork Detection

Given two valid, signature-verified `SignedRoot` objects $A$ and $B$ for the same `(signer_pubkey, root_namespace)`:
1. **Dominance (fast-forward):** $B$ supersedes $A$ iff $B.\text{seq\_epoch} > A.\text{seq\_epoch}$ **and** $A$'s `ContentHash` is reachable via $B$'s causal parent chain (`links[1] = prev_signed_root_hash`, verified directly or within bounded ancestry depth).
2. **Explicit Fork (concurrent partitioned writes):** If neither $A$ nor $B$ is an ancestor of the other (e.g., two offline devices both signed `seq_epoch = 42` from parent `41`, or diverged across a partition), **the cache MUST NOT silently drop either root**. Instead, the local `SignedRootTable` records **both heads** (`ForkSet = {A, B}`) and marks the root state `Conflicted`.
3. **Resolution:** The owning actor/OS (`R4-03` / `R5-01`) resolves the conflict by constructing a merged immutable DAG and signing a new `SignedRoot` $M$ with `seq_epoch = max(A.epoch, B.epoch) + 1` carrying **both** `A` and `B` in `links[1..]` (multi-parent causal merge), cleanly collapsing `ForkSet` back to `{M}`!

#### Caller-Selected Read Freshness (`FreshnessMode : u8`)

| Mode | Behavior | Typical Use |
|---|---|---|
| `0` `CacheOnly` | Returns local `T1`/`T2` `SignedRoot` (or `ForkSet`) immediately; zero network traffic. Fails with `NotFound` if absent locally. | Offline work, deterministic local snapshots, ultra-low-latency reads. |
| `1` `StaleWhileRevalidate` *(default)* | Returns local `SignedRoot` immediately and triggers an asynchronous background `GetSignedRoot` refresh from connected peers; notifies subscriber if a newer epoch or fork is discovered. | Responsive interactive UI / workspace loading (`R5-02`). |
| `2` `QuorumFresh` | Queries `>= quorum_k` (default `min(3, known_replicas)`) replicas via `GetSignedRoot` before returning the highest causal frontier (or `ForkSet`). Fails with `ERR(NetworkTimeout)` / `ERR(QuorumUnavailable)` if quorum is unreachable. | Security-sensitive state, cross-machine actor handoff, payment/settlement state (`R4-04`). |

### 5. Replication Durability, `StorageReceipt` Proofs & `IStorageQuotaPolicy` (`R4-04` Hook)

1. **Opportunistic Read Caching:** Any node that serves or fetches a public/allowed `HermjollObject` may cache it in its unpinned S3-FIFO budget and optionally call `ANNOUNCE_PROVIDER(content_hash, ttl)` on the XOR-DHT (opt-out flag `NO_ANNOUNCE` supported for private/ephemeral objects so metadata isn't broadcast unnecessarily!).
2. **Proactive Durability Replication (`RF = k`):**
   - Each `LocalPersistent` / `RecursiveDag` pin may specify a target replication factor `target_rf` (default `1` local-only; `>= 2` for replicated personal/cluster durability).
   - The replication manager selects `target_rf - 1` distinct remote peers (preferring distinct failure domains / peer groups), checks presence via `HaveQuery`, transfers missing blocks via `PushBlock`, and obtains a signed **`StorageReceipt`**:
     - `StorageReceipt = (content_hash: ContentHash, peer_node_id: NodeId, lease_expiry_ticks: u64, byte_size: u32, sig_alg: u16, flags: u16, peer_signature)`
   - **Background Anti-Entropy Repair:** Periodically audits active receipts against `clock_ticks` and peer liveness (`Ping` / spot `HaveQuery` challenges). Whenever live replicas drop below `target_rf` (due to peer departure, lease expiry, or partition healing), the manager automatically pushes missing blocks to replacement peers until `target_rf` is restored.
3. **Pluggable `IStorageQuotaPolicy` Hook (Clean Bridge to `R4-04` Micropayments):**
   - Every inbound `PushBlock`, `GetBlock` (egress), and `PinManifest` lease request passes through a single synchronous/async policy interface:
     - `AdmitPush(peer_node_id, content_hash, byte_size, lease_ticks, payment_token?) -> Allow(granted_lease_ticks) | Reject(QuotaExceeded | PaymentRequired | Unauthorized)`
     - `AdmitFetch(peer_node_id, content_hash, byte_size, payment_token?) -> Allow | Reject(RateLimited | PaymentRequired)`
   - In **`R3-04`**, the default implementation enforces simple per-peer byte quotas, allowlists, and token-bucket rate limits.
   - In **`R4-04`**, HermjollOS swaps in a micropayment-backed `IStorageQuotaPolicy` that validates signed micropayment vouchers/channels on `PushBlock`/`GetBlock` without altering any `R3-02` wire frame or cache-engine invariant!
   - **Trust-Scoped Default Pinning & Operator Sovereignty (`R9-01` — [[Specs/Governance/anti-abuse-storage-economics]]):** By default, `IStorageQuotaPolicy` enforces **`PinAdmissionPolicy.ContactsAndDomainsOnly`** — admitting inbound `PushBlock` / `PinManifest` storage strictly from the user's own `Domain`s, explicitly introduced `Contacts`, and explicitly joined `Domain`s / subscribed Directory publishers. Anonymous stranger bulk storage (`OpenPublicCache`) is **blocked by default** unless a `MachineAdmin` explicitly opts in. Every node operator retains an unconditional, zero-penalty right to `UnpinAndEvict` any remote `PinManifest` at any time.

### 6. Verdandi Surface Types Sketch

```verdandi
module Hermjoll.Network.Cache

type FreshnessMode =
    | CacheOnly
    | StaleWhileRevalidate
    | QuorumFresh

type PinKind =
    | LocalPersistent
    | RecursiveDag
    | EphemeralLease

type RootResolution =
    | Clean(root : ContentHash, seq_epoch : u64)
    | Forked(heads : Array[ContentHash])
```

## Invariants & Verification Criteria

1. **Zero eviction of pinned objects:** Under arbitrary unpinned read/write flood exceeding `T1` and `T2` quotas by `10x`, **zero** locally pinned objects (including all transitively reachable `RecursiveDag` children and valid `PinManifest` hashes) may ever be evicted from `T2`.
2. **Scan-resistance (`S3-FIFO`):** Streaming `4x` the cache capacity of one-shot `RawLeaf` blocks MUST NOT evict repeatedly accessed `CodeBundle` / `RegionImage` working-set entries from `T1`/`T2` `Main`.
3. **Singleflight request coalescing:** `N` concurrent misses for the same `ContentHash` issue at most `1` outbound `GetBlock` network transfer.
4. **Fork preservation & merge convergence:** Creating two concurrent `SignedRoot` updates on partitioned nodes (`epoch = 2` from common parent `epoch = 1`) and healing the partition MUST surface `RootResolution.Forked({A, B})` (never silently dropping either); signing a merge `SignedRoot` (`epoch = 3` referencing both `A` and `B`) MUST converge all nodes back to `RootResolution.Clean(M, 3)`.
5. **Linear `1x -> 8x` scaling (`<= 9x`):** S3-FIFO lookup/insert/evict, iterative `RecursiveDag` mark-and-sweep GC, singleflight lookup, and `SignedRoot` fork resolution scale in `O(n)` / `O(n log n)` across `1x -> 8x` object counts in `R3-04` benchmarks.
6. **Negative controls (for `R3-04` & `R3-05`):**
   - Attempting `Pin(RecursiveDag, root)` when a referenced child block is missing and unreachable MUST fail cleanly without committing a dangling pin record.
   - Presenting a `SignedRoot` with a forged signature or lower/disjoint invalid `seq_epoch` MUST be rejected without mutating `SignedRootTable`.
   - Returning a `StorageReceipt` signed by the wrong `peer_node_id` or for a mismatched `ContentHash` MUST fail receipt verification and NOT count toward `target_rf`.
   - Exceeding a peer's `IStorageQuotaPolicy` byte budget on `PushBlock` MUST reject with `QuotaExceeded` without evicting existing pinned data.

## Open Questions

*(All `R3-02 / cache-policy` architectural decisions — kind-aware `O(1)` S3-FIFO eviction across `network -> disk -> memory -> chip` with demand promotion & bounded sibling prefetch, durable local `PinSet` + iterative mark-and-sweep GC + flat signed `PinManifest` for untrusted encrypted pinners, causal monotonic `SignedRoot` convergence with explicit fork preservation & `CacheOnly`/`StaleWhileRevalidate`/`QuorumFresh` freshness modes, and opportunistic caching + `RF = k` push replication with signed `StorageReceipt`s & pluggable `IStorageQuotaPolicy` for `R4-04` — were reviewed and accepted by the human architect on 2026-12-07.)*
