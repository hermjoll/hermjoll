---
id: SPEC-HERMJOLLOS-ORTHOGONAL-PERSISTENCE
title: HermjollOS Transparent Caching and Orthogonal Persistence
status: Accepted
date: 2026-12-08
dag_item: R4-01
tags:
  - spec
  - hermjoll-os
  - persistence
  - caching
  - crash-recovery
---

# HermjollOS Transparent Caching and Orthogonal Persistence

Related: [[Specs/HermjollOS/README|HermjollOS Spec Index]] · [[Specs/HermjollOS/capability-model|Object-Capability Model]] · [[Specs/HermjollOS/microkernel-abi|Microkernel ABI]] · [[Specs/Network/content-addressing|Content Addressing & RegionImage]] · [[Specs/Network/caching-semantics|Multi-Tier Cache Semantics]] · [[Specs/Laeradr/tile-and-interconnect|Laeradr Zero-Fixup Spilling]] · [[Specs/Laeradr/observability-and-io|Deterministic Replay Log]] · [[plan_dag]]

## Goals & Non-Goals

- **No traditional file system, no "Save" button:** Applications and workspace objects never open POSIX paths or call `fsync`. Live Laeradr interaction-net regions (`RegionImage`s) and structured content-addressed object graphs persist automatically across **`T0` Chip SRAM <-> `T1` Host RAM <-> `T2` Local Disk <-> `T3` FLIP Network** as one transparent storage hierarchy.
- **Pervasive immutable versioning & Undo for free:** Every compartment checkpoint produces a content-addressed `CheckpointSnapshot` anchored in a causal `SignedRoot` chain (`R3-02`), making time-travel Undo, cross-device workspace continuity, and branch/merge conflict preservation (never silently overwriting concurrent offline edits!) native OS primitives.
- **Crash consistency under arbitrary power loss:** Power cuts at any nanosecond — including mid-checkpoint, mid-spill, or mid-GC — NEVER corrupt persistent state. Unreferenced partial blocks are reclaimed harmlessly by `PinSet` GC, and reboot recovers deterministically from the latest valid `SignedRoot` plus bounded `(MergeChoice, IoReply)` delta replay.
- **Strict scaling & confinement:** Paging, dirty-region tracking, and checkpoint serialization preserve `O(dirty_regions)` / `O(1)` lookup scaling (`<= 9.0x` on `1x -> 8x` Release benchmarks in `R4-03`) and never leak private region plaintext (`ReadCap` encryption on `T2`/`T3`).
- **Non-goals (deferred):** Workspace visual Undo/history timeline UX and metadata search panes live in `R5-01`; peer storage billing lives in [[Specs/HermjollOS/micropayments|Micropayments]] (`R4-01 / payments-spec`).

## Design Decisions & Rationale

| Topic | Decision | Rationale |
|---|---|---|
| **Checkpoint granularity & versioning** | **Epoch-coordinated per-compartment copy-on-write checkpoints + optional multi-compartment causal barriers:** `PersistenceManager` quiesces a compartment at an epoch boundary (`FreezeCompartment`), emits only dirty `RegionImage` blocks into the content-addressed store, and commits a causal `SignedRoot` revision (retaining parent pointers for instant Undo & cross-device sync). | Avoids global stop-the-world stalls on `RealtimeUi` compartments while giving every object automatic immutable versioning and enabling atomic multi-object workspace snapshots when requested. |
| **4-tier paging hierarchy (`T0`–`T3`)** | **Unified `RegionImage` demand-paging directly over `R3-02` `TieredCacheEngine` + `PinSet`:** Zero-fixup Laeradr regions (`R2-04`) spill seamlessly across `T0` (Tile/Cluster SRAM) <-> `T1` (Host RAM `S3-FIFO`) <-> `T2` (Local Disk `DiskContentStore`) <-> `T3` (FLIP Network peers), with `RealtimeUi`/working-set pinning and transparent `ReadCap` encryption on `T2`/`T3`. | Eliminates the impedance mismatch between swap files, memory, disk, and network; one deduplicated content-addressed engine powers both local orthogonal persistence and global single-system image migration. |
| **Crash consistency & power-loss recovery** | **Immutable Merkle DAG + two-phase atomic `SignedRoot` commit + bounded `(MergeChoice, IoReply)` delta log:** Blocks are written and flushed (`T2`) *before* atomically advancing the durable `SignedRoot` pointer; post-checkpoint external inputs are appended to a bounded checksummed delta journal so reboot recovers with zero lost user actions. | Makes partial-write corruption mathematically impossible (verified by SHA-256 `ContentHash`) while eliminating the data-loss window between periodic checkpoints. |

## Detailed Specification

### 1. Unified 4-Tier Storage Hierarchy (`T0` -> `T3`)

| Tier | Medium | Addressing & Security | Eviction / Pin Policy | Target Access Latency |
|---|---|---|---|---|
| **`T0`** | Laeradr Tile & Cluster SRAM (`R2-04`) | Raw 16-byte `NodeSlot` regions (`RegionId`); plaintext in chip SRAM, hardware-isolated by compartment. | Active working set + `RealtimeUi` pinned regions (`PinClass.HotChip`); LRU/epoch spill on SRAM pressure. | Cycles (`~ns`) |
| **`T1`** | Host RAM (`R3-04` `S3FifoCache`) | Content-addressed `RegionImage` & Merkle blocks (`ContentHash`). | Kind-aware `O(1)` S3-FIFO (`SignedRoot` / `MerkleBranch` prioritized); active compartment pins (`PinClass.WarmRam`). | `~100 ns` |
| **`T2`** | Local Durable Disk (`R3-04` `DiskContentStore` + `PinSet` journal) | `ReadCap`-encrypted `RegionImage` / `RawLeaf` / `StructNode` blocks + signed `CheckpointRoot`s. | Durable `PinSet` protects latest `K` checkpoints + active Undo pins; iterative mark-and-sweep GC reclaims unpinned orphans. | `~50 us` |
| **`T3`** | FLIP Network Peers (`R3-02` / `R3-04` `FlipPeerNode` + `ReplicationManager`) | Ciphertext-addressed encrypted Merkle DAG + `RF = k` `StorageReceipt` replicas + flat `PinManifest`. | Demand-fetched via singleflight `TieredCacheEngine` (`ReadCap` decrypts locally on arrival); zero plaintext ever exposed to untrusted pinners. | `~1–50 ms` |

#### 1.1 Transparent `EXT_MEM` / `PROXY` Demand-Paging Path

When a Laeradr tile evaluates a wire crossing into an evicted region (`EXT_MEM` or cold `PROXY` stub carrying a `(ContentHash, ReadCapRef)`):
1. The tile stalls **only that actor** (other actors on the tile keep reducing in `O(1)`!) and emits a `RegionFault(compartment_id, region_id, content_hash, read_cap_slot)` message to `PersistenceManager`.
2. `PersistenceManager` resolves `content_hash` transparently through `T1 -> T2 -> T3` via `TieredCacheEngine.FetchAsync` (singleflight deduplicated; verifies SHA-256 `ContentHash` + AEAD `ReadCap` tag).
3. If `T0` SRAM is at the compartment's `max_node_slots` budget (`R4-01 / kernel-abi`), `PersistenceManager` spills the coldest unpinned clean/dirty `T0` region from that compartment down to `T1`/`T2` first (preserving strict compartment quota conservation!).
4. `PersistenceManager` restores the `RegionImage` via `R2-04` zero-fixup `RestoreRegion`, unblocks the stalled actor, and updates the region's `T0` resident table in `O(1)`.

---

### 2. Copy-on-Write Checkpoints & Pervasive Versioning

#### 2.1 `CheckpointSnapshot` Binary Payload (`"HCHK"`, stored as a `StructNode` / `SignedRoot` target)

| Offset | Field | Type | Description |
|---:|---|---|---|
| `0` | `magic` | `[u8; 4]` | `"HCHK"` (`0x48, 0x43, 0x48, 0x4B`) |
| `4` | `version` | `u16` | `1` (little-endian) |
| `6` | `flags` | `u16` | Bit `0`: `IsCausalBarrier` (multi-compartment workspace snapshot); Bit `1`: `IsEncryptedReadCap`; others `0` (unknown fails closed) |
| `8` | `compartment_id` | `u64` | Logical persistent compartment/object ID |
| `16` | `checkpoint_seq` | `u64` | Strictly monotonic sequence number (`1, 2, ...`) |
| `24` | `clock_ticks` | `u64` | `Clock` timestamp at checkpoint freeze boundary |
| `32` | `prev_checkpoint_hash` | `[u8; 32]` | `ContentHash` of parent `CheckpointSnapshot` (`0x00..00` for genesis) — forms the immutable Undo/version history! |
| `64` | `code_bundle_hash` | `[u8; 32]` | Exact `R2-02` `.lbc` `CodeBundle` `ContentHash` active when checkpointed |
| `96` | `region_table_root` | `[u8; 32]` | Merkle root (`MerkleBranch`) mapping `RegionId -> (RegionImage ContentHash, ReadCap slot)` |
| `128` | `cap_table_root` | `[u8; 32]` | Merkle root of persisted `OsCap` bindings (`ReadCap`s, `CapToken`s, and re-bindable logical service references — never raw ephemeral `HardwareCap` actor pointers!) |
| `160` | `delta_log_anchor_seq` | `u64` | Replay log sequence number covered by this checkpoint |
| `168` | `region_count` | `u32` | Total live regions in snapshot |
| `172` | `dirty_region_count` | `u32` | Number of regions newly written since `prev_checkpoint_hash` |

#### 2.2 Per-Compartment Checkpoint Protocol (Zero-Corruption Two-Phase Commit)

1. **Dirty tracking (`O(1)` per write):** Each tile marks a region's 1-bit `dirty` flag in the compartment's `RegionHeader` whenever any rewrite mutates a `NodeSlot` inside that region. Clean regions reuse their existing immutable `ContentHash` from `prev_checkpoint_hash` with zero re-serialization!
2. **Phase 1 — Quiesce & Stage (`FreezeCompartment` -> `T1`/`T2`):**
   - `PersistenceManager` calls `FreezeCompartment(compartment_id)` (`R4-01 / kernel-abi`), pausing the compartment deterministically at the next epoch boundary.
   - Serializes **only dirty regions** into canonical `RegionImage` blocks (`R3-02`), encrypts each with a fresh AEAD `ReadCap` derived from the compartment's storage key, writes all new `RegionImage` + `MerkleBranch` + `CheckpointSnapshot` blocks to `T2` (`DiskContentStore`), and clears `dirty` bits.
   - Calls `ResumeCompartment(compartment_id)` immediately (typically `< 1 ms` for incremental dirty deltas!).
3. **Phase 2 — Atomic `SignedRoot` Commit & `PinSet` Swap:**
   - Signs a new `SignedRoot` revision pointing to `CheckpointSnapshot` (`prev_hashes = [old_root_hash]`, `seq = old_seq + 1`) via `IdentityService.SignObject` (or local machine persistence key for ephemeral/unauthenticated system compartments).
   - Durably flushes the `SignedRoot` + updated `PinSet` entry (`fsync` atomic journal append) in `T2`, then truncates the superseded `(MergeChoice, IoReply)` delta log entries with `seq <= delta_log_anchor_seq`.
   - Optionally replicates the encrypted `PinManifest` + dirty blocks to `T3` peers (`RF = k` per `R3-02` `ReplicationManager`).
4. **Cross-Compartment Causal Barrier (Workspaces):**
   - For multi-object workspaces (`R5-01`), `CreateWorkspaceBarrier(compartment_ids[])` coordinates a lightweight Lamport-epoch cut across the participating compartments (recording any in-flight inter-compartment messages in the barrier's `cap_table_root` / `delta_log`), committing one atomic `WorkspaceSnapshot` referencing all member `CheckpointSnapshot` hashes.

---

### 3. Crash Recovery, Delta Replay & Time-Travel Undo

#### 3.1 Bounded `(MergeChoice, IoReply)` Delta Journal

Between periodic checkpoints (e.g., every `5 s` or `N` dirty regions), every non-deterministic external input delivered to a persistent compartment (`MergeChoice`, `IoReply`, `Keyboard`/`Pointer`/`Imu` event, or inbound `ActorSend` message) is appended to a **checksummed, bounded append-only delta journal** in `T2`:
- Record format: `(len: u32, magic: "HDLT", compartment_id: u64, log_seq: u64, payload_bytes, crc32c: u32)`.
- If the delta journal reaches its configured byte cap (default `4 MiB`), it triggers an immediate background checkpoint to bound recovery time to `O(delta_cap)`.

#### 3.2 Power-Loss Recovery Procedure (Deterministic & Idempotent)

On reboot after an abrupt power cut:
1. `PersistenceManager` scans the durable `T2` `SignedRootTable` journal (ignoring any torn trailing record via CRC/length validation, as already proven in `R3-04`).
2. For each persistent compartment, it loads the highest valid `SignedRoot` whose full `CheckpointSnapshot` Merkle DAG passes `VerifyCompleteDag` (if a power cut happened during Phase 1 before `SignedRoot` commit, the previous `SignedRoot` is 100% intact and unreferenced Phase-1 blocks are safely swept by `PinSet` GC!).
3. Restores the compartment's `CodeBundle` (`code_bundle_hash`, re-validated by `IsaValidator`) and lazily binds its `region_table_root` (restoring only `PinClass.HotChip` regions into `T0`; cold regions stay demand-paged from `T2`/`T3`!).
4. Replays any valid post-checkpoint `HDLT` `(MergeChoice, IoReply)` records with `log_seq > delta_log_anchor_seq` through `R2-04`'s deterministic `ReplayPlayer` — recovering **every single user keystroke and committed actor message** without corrupting state!
5. **Re-binding `OsCap`s on recovery:** `ReadCap`s and `CapToken`s remain valid directly; logical OS service handles are re-bound via `CompartmentManager`, while ephemeral crashed-session `HardwareCap`s to vanished hardware devices deterministically return `ERR(DeviceDisconnected)` / `ERR(Revoked)` (zero dangling pointers!).

#### 3.3 Pervasive Time-Travel Undo & Fork Preservation

- **Undo / Restore:** Because `prev_checkpoint_hash` forms an immutable DAG, rolling an object back to any retained historical revision `H` simply pins `H` and commits a new `SignedRoot` revision pointing to `H`'s `region_table_root` (preserving non-destructive history — you can even "Undo an Undo"!).
- **Multi-device concurrent offline edits:** When two devices edit the same workspace offline and reconnect over FLIP, `R3-02` `SignedRootTable` **preserves both causal heads as an explicit fork** (never silently clobbering either device's work), surfacing a structured `ForkDetected` event for application/workspace merge!

---

### 4. `PersistenceManager` Actor ABI & Standardized `PersistenceError` Codes

| Opcode | Command | Required Perm | Summary |
|---:|---|---|---|
| `0x0300` | `TriggerCheckpoint` | `Write` (on `persist_cap`) | Initiates immediate incremental checkpoint for a compartment; returns `(checkpoint_hash, checkpoint_seq)`. |
| `0x0301` | `CreateWorkspaceBarrier` | `Write` (on `workspace_persist_cap`) | Captures a causally consistent snapshot across a set of compartments. |
| `0x0302` | `ListCheckpointHistory` | `Read` (on `persist_cap`) | Traverses `prev_checkpoint_hash` chain (`limit`, `cursor`) for Undo / version browser (`R5-01`). |
| `0x0303` | `RestoreCheckpoint` | `Admin` (on `persist_cap`) | Non-destructively restores a compartment to an earlier `checkpoint_hash` (`Undo`). |
| `0x0304` | `SetPinClass` | `Write` (on `persist_cap`) | Adjusts `PinClass` (`HotChip`, `WarmRam`, `DurableDisk`, `ReplicatedNet(rf)`) within compartment quota. |
| `0x0305` | `QueryTierStats` | `Read` (on `persist_cap`) | Returns per-tier (`T0`..`T3`) resident bytes, hit rates, dirty region count, and GC reclaimable bytes. |
| `0x0306` | `RunGarbageCollect` | `Admin` (on `persist_admin_cap`) | Runs bounded iterative mark-and-sweep GC on unpinned `T2` blocks (`R3-04` `PinSet`). |

#### Standardized `PersistenceError` Codes (`0x82C0..0x82FF`)

| Code | Variant | Meaning |
|---:|---|---|
| `0x82C0` | `RegionFaultFailed` | Required `RegionImage` missing across `T0`..`T3` or `HashMismatch` / AEAD tag failure. |
| `0x82C1` | `CheckpointCorrupted` | `CheckpointSnapshot` failed `"HCHK"` validation, `VerifyCompleteDag`, or `SignedRoot` signature verification. |
| `0x82C2` | `DeltaLogCorrupted` | `HDLT` replay journal entry failed CRC32C or monotonic `log_seq` validation. |
| `0x82C3` | `StorageQuotaExceeded` | Checkpoint or pin request exceeds compartment `QuotaBytes` (`R4-01 / cap-model`) or `T2` disk budget. |
| `0x82C4` | `ForkConflict` | Multiple concurrent `SignedRoot` heads exist for this compartment/workspace; explicit merge required. |
| `0x82C5` | `UnknownCheckpoint` | Requested Undo/restore `checkpoint_hash` is not retained in `PinSet` or reachable on `T3`. |

---

### 5. Deterministic Fault Injection & Complexity Budgets (`R4-03` `1x -> 8x` Benchmarks `<= 9.0x`)

- **Fault-injection hooks (for `R4-03` & `R4-05`):**
  - `InjectPowerCut(phase)` — halts writes abruptly mid-`RegionImage` write (Phase 1), mid-`SignedRoot` journal append (Phase 2), or mid-`HDLT` delta record to prove zero-corruption recovery!
  - `InjectT2BitFlip(block_hash)` — corrupts 1 byte on local disk to verify `HashMismatch` detection and automatic transparent self-healing from `T3` peer replicas!
  - `InjectT0SramPressure(max_slots)` — forces aggressive `T0 <-> T1 <-> T2` paging thrash under strict quota caps.
- **Scaling & complexity budgets:**
  - Incremental checkpoint work: **`O(dirty_regions)`** (independent of total clean region count!).
  - `T0 <-> T1` region table lookup & dirty-bit tracking: **`O(1)`**.
  - `T2` GC & `PinSet` verification: **`O(live_blocks)`** iterative traversal (zero recursive stack overflow).

---

### 6. Offline Eventual Consistency, Anti-Entropy Sync & Tiered Convergence

When network connectivity (`T3`) is cut off for minutes, hours, or weeks, every Hermjoll node continues operating locally over `T0`–`T2` (`FreshnessMode.CacheOnly` / `StaleWhileRevalidate`) and converges cleanly upon reconnection without silent data loss through three coordinated layers:

#### 6.1 Background Anti-Entropy Reconciliation (`RootSync`)

- **Merkle Search Tree (MST) Root Index:** Each `Persona` and `Domain` maintains a deterministic, content-addressed **Merkle Search Tree** indexing `(namespace_hash -> latest_signed_root_hash[])` for all shared workspaces, journals, and vaults.
- **Reconnection sync (`O(log N + diff)`):** When two devices or `Domain` peers reconnect over authenticated FLIP (`R3-02`), they exchange top-level MST root hashes inside `SessionData`. Equal subtrees are skipped in 0 RTT; differing subtrees walk down in `O(log N + diff)` to discover every `SignedRoot` created while offline, then pull missing `SignedRoot`s and `HermjollObject` blocks through the existing singleflight `TieredCacheEngine`.
- **Capabilities & Micropayments across partitions:** `CapToken`s remain usable offline within their bounded `NotAfter` leases (`revocation_epoch` bumps propagate via `RootSync` on reconnect), and pre-funded `PaymentChannel`s continue accepting monotonic `PaymentVoucher`s up to `channel_deposit` with batch settlement on reconnect.

#### 6.2 Three-Tier Convergence Strategy

Upon ingesting a concurrent remote `SignedRoot` head (`prev_hashes` divergent from local head), `PersistenceManager` and object-type handlers apply the highest applicable convergence tier before ever interrupting the user:

| Tier | Applicable Object Types | Convergence Rule | User Friction |
|---|---|---|---|
| **Tier 1 — Automatic CRDT Merge** | **Journal Channels & Threads** (causal DAG of immutable entries), **Notes / Tags / PetnameBook / Multi-Item Clipboard / Contacts / Directory** (OR-Set / causal-append), and **WYSIWYG rich-text documents** (sequence CRDT such as Fugue/RGA). | Deterministically merges both causal heads into a converged multi-parent `SignedRoot` (`prev_hashes = [head_A, head_B]`) using pure commutative/associative CRDT semantics. | **Zero** — converges silently in background. |
| **Tier 2 — Semantic Structural 3-Way Merge** | **Verdandi Code (`Code` pane)** and structured object trees (`StructNode`s / ASTs). | Performs 3-way structural merge against the lowest common ancestor (`LCA`) in the immutable Merkle DAG: edits to disjoint functions/nodes auto-merge cleanly; concurrent edits to the *same* node trigger a side-by-side semantic merge prompt in the compartment's Notification Drawer. | **Minimal** — only on true same-node overlap. |
| **Tier 3 — Explicit Fork Preservation (`ERR(ForkConflict)`)** | Opaque live compartment `RegionImage` state and conflicting security/administrative transitions (e.g., concurrent `Persona` key or ownership changes). | Durably preserves **both** causal `SignedRoot` heads in `SignedRootTable` (`R3-04` / `R4-03`), surfaces `ERR(ForkConflict)` + a soft bloomy attention glow in the compartment's Notification Drawer (`R5-01`), and resolves cleanly via `ResolveForkMergeAsync` once the user chooses or merges. | **Explicit & safe** — zero silent last-write-wins loss. |

#### 6.3 Delay-Tolerant Encrypted Outbox / Mailbox (Offline Messaging & Introductions)

- If a recipient `Persona` is offline when a sender transmits a direct message, Journal invite, or `IntroductionVouch` (`R4-01 / identity-spec`), the sender's node:
  1. Persists the signed, end-to-end encrypted envelope (`ReadCap` + recipient `X25519 + ML-KEM-768` key wrap) in a durable local **Outbox** (`T2`), and
  2. Optionally replicates the opaque ciphertext envelope to the recipient's advertised `RF = k` **`Domain` / Peer Mailbox Pinners** (compensated via `R4-04` `PaymentVoucher` or zero-fee within a shared `Domain`) with a bounded `NotAfter` TTL.
- When the recipient reconnects — even if the original sender has since gone offline — `RootSync` / mailbox pull delivers every queued message in causal order with zero plaintext visibility to intermediate pinners.

## Invariants & Verification Criteria

1. **Power-loss crash consistency (all phases):** Injecting an abrupt power cut at any byte boundary during Phase 1, Phase 2, or `HDLT` append MUST NEVER corrupt the compartment; reboot MUST recover cleanly to either the exact prior checkpoint or the exact new checkpoint (plus any complete committed `HDLT` entries) with bit-identical state.
2. **Incremental `O(dirty)` checkpointing:** Modifying 1 region inside a compartment with `N` total regions MUST serialize only 1 new `RegionImage` block and reuse `N - 1` existing `ContentHash`es identically.
3. **Zero-plaintext `T2`/`T3` confidentiality:** Inspecting raw `T2` disk files or `T3` FLIP packets for a `ReadCap`-encrypted compartment MUST reveal zero plaintext `NodeSlot` or application string bytes.
4. **Automatic self-healing on `T2` corruption:** Flipping 1 byte in a local `T2` `RegionImage` block when a `T3` peer holds a valid replica MUST detect `HashMismatch`, discard the corrupt local block, fetch the verified replica from `T3`, and complete the `RegionFault` transparently.
5. **Non-destructive Undo & fork preservation:** Restoring checkpoint `S1` from `S3` MUST produce a new causal revision `S4` without destroying `S2`/`S3`; concurrent offline edits on two nodes MUST surface `ERR(ForkConflict)` / dual `SignedRoot` heads rather than silent last-write-wins loss (or converge deterministically into a multi-parent `SignedRoot` for Tier-1 CRDT / disjoint Tier-2 structural types).
6. **Offline partition convergence & delay-tolerant delivery (`R4-05` / `R5-02`):** Partitioning two nodes for an extended period while both create Journal entries, Petnames, or Compartment checkpoints, then healing the partition, MUST discover all divergent roots via `RootSync` in `O(log N + diff)`, auto-converge Tier-1 CRDT types identically on both peers, preserve Tier-3 forks without data loss, and deliver queued Outbox/Mailbox encrypted envelopes once the recipient reconnects.
7. **Negative controls (for `R4-03` & `R4-05`):**
   - Corrupting a `T2` block with no `T3` replica -> `ERR(RegionFaultFailed)` (never silently loads corrupt `NodeSlot`s).
   - Truncating the tail of the `HDLT` journal mid-record -> torn tail ignored safely; earlier valid records replayed deterministically.
   - Pinning beyond compartment `QuotaBytes` -> `ERR(StorageQuotaExceeded)`.
   - Supplying an unknown `flags` bit in `"HCHK"` -> `ERR(CheckpointCorrupted)` (fail-closed).

## Open Questions

*(All `R4-01 / persistence-spec` architectural decisions — epoch-coordinated per-compartment copy-on-write checkpoints with automatic immutable versioning/Undo and optional workspace barriers, unified `RegionImage` `T0`–`T3` demand-paging over `R3-02` `TieredCacheEngine`/`PinSet`, immutable Merkle DAG + two-phase atomic `SignedRoot` commit + bounded `(MergeChoice, IoReply)` delta-log crash recovery, and Section 6 offline eventual consistency with `RootSync` MST anti-entropy, 3-tier CRDT/structural/fork convergence, and delay-tolerant encrypted Outbox/Mailbox delivery — were approved and accepted by the human architect.)*
