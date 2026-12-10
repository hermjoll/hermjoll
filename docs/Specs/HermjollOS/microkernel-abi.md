---
id: SPEC-HERMJOLLOS-MICROKERNEL-ABI
title: HermjollOS Microkernel Boot Sequence, Scheduling, and Compartment Isolation ABI
status: Accepted
date: 2026-12-08
dag_item: R4-01
tags:
  - spec
  - hermjoll-os
  - microkernel
  - abi
  - scheduling
  - isolation
---

# HermjollOS Microkernel Boot Sequence, Scheduling, and Compartment Isolation ABI

Related: [[Specs/HermjollOS/README|HermjollOS Spec Index]] · [[Specs/HermjollOS/capability-model|Object-Capability Model]] · [[Specs/Laeradr/tile-and-interconnect|Laeradr Tile & Interconnect]] · [[Specs/Laeradr/observability-and-io|Laeradr Observability & I/O]] · [[Specs/Hardware/io-capability-model|Edge-Tile I/O Capability Model]] · [[Specs/Network/content-addressing|Content Addressing & CodeBundle]] · [[Specs/Network/ip-protocol|FLIP Transport & ActorSend]] · [[plan_dag]]

## Goals & Non-Goals

- **Minimal hardware-resident TCB (Trusted Computing Base):** The microkernel does **not** embed a file system, IP stack, cache policy, identity store, or 3D compositor. It owns only four mechanisms: (1) verified boot from a signed `BootManifest`, (2) `CompartmentManager` lifecycle & capability seeding, (3) hierarchical budget-based fair scheduling & memory-quota enforcement across Laeradr tiles, and (4) Erlang/OTP-style fault supervision & live inspectability ports.
- **No separate POSIX syscall trap ABI:** Per [[Specs/Laeradr/action-nodes-and-rules|Laeradr Universal Messaging]], all kernel operations are ordinary capability-authenticated actor `SEND` + `Later[T]` messages to `CompartmentManager`, `Supervisor`, `LogStream`, `InspectPort`, and `CodeUpgrade` actors.
- **Hard isolation with live Smalltalk/Unison-grade inspectability:** Every user-space object/app runs in a capability-confined compartment with bounded interaction-step and memory budgets, while still allowing authorized holders of attenuated `LogStream`, `InspectPort`, and versioned `CodeUpgrade` capabilities to inspect logs, view/edit content-addressed source, and roll back cleanly without breaking POLA.
- **Deterministic replay compatibility:** Scheduling preemption points, `BudgetSlice` exhaustions, and `FaultReport` deliveries are strictly deterministic in single-tile and multi-tile replay modes (logged via `R2-04` `(MergeChoice, IoReply)`).
- **Non-goals (deferred):** Transparent multi-tier persistence checkpoints & paging live in [[Specs/HermjollOS/orthogonal-persistence|Orthogonal Persistence]] (`R4-01 / persistence-spec`); user/domain keys live in [[Specs/HermjollOS/identity|Identity Model]] (`R4-01 / identity-spec`); resource pricing & payment channels live in [[Specs/HermjollOS/micropayments|Micropayments]] (`R4-01 / payments-spec`).

## Design Decisions & Rationale

| Topic | Decision | Rationale |
|---|---|---|
| **Boot sequence & TCB boundary** | **Minimal verified microkernel (`KernelBoot` -> `RootCompartmentManager` -> user-space OS services):** `KernelBoot` claims `DeviceDirectory` (`actorId = 0`) & `Clock` (`actorId = 1`), verifies the PQ-signed `BootManifest` (`CodeBundle` `ContentHash`es), and spawns `CacheDaemon`, `FlipRouter`, `IdentityService`, `PersistenceManager`, and `WorkspaceCompositor` as strictly attenuated user-space compartments. | Minimizes the TCB to boot verification, compartment isolation, and scheduling; keeps networking, caching, identity, and UI hot-upgradable and fault-isolated. |
| **Scheduling & quotas** | **Hierarchical budget-based fair scheduling (`BudgetSlice`):** Each compartment holds an interaction-step quota per epoch, a memory-slot & `BufferCap`-byte quota, a soft priority class (`RealtimeUi` / `Interactive` / `Background`), and an optional tile-pin/spread mask. Child budgets are strictly carved out of their parent's budget; runaway reductions preempt deterministically with `ERR(QuotaExceeded)` or yield cleanly at epoch boundaries. | Prevents any single compartment from starving the AR/desktop `RealtimeUi` compositor or exhausting chip SRAM, while preserving Laeradr's `O(1)` tile-local active-pair dispatch and Cilk work stealing. |
| **Fault isolation, supervision & live inspectability** | **Erlang/OTP supervised compartment trees + attenuated diagnostic ports:** Every compartment has a parent `Supervisor` receiving structured `FaultReport`s with configurable restart policies (`OneForOne`, `Escalate`, `FreezeForDebug`) plus optional, separately delegatable `LogStream`, `InspectPort`, and content-addressed `CodeUpgrade` capabilities. | Gives rock-solid fault containment and enables the live log pane, live code-editor pane, and instant version rollback envisioned for HermjollOS without granting ambient debugging authority. |
| **Cross-chip compartment IPC** | **Zero-difference actor messaging via `CapBridge`:** Intra-chip IPC uses 16-byte `HardwareCap` `SEND`; cross-chip compartment IPC routes transparently through `CapBridge` -> `FlipRouter` (`ActorSend` with per-sender causal ordering & `FlipAddr` migration). | Delivers a global single-system image where compartments cannot tell — and do not need to care — whether a peer service runs on an adjacent tile or a remote machine. |

## Detailed Specification

### 1. Microkernel Boot Sequence & `BootManifest`

#### 1.1 Fixed Hardware Bootstrap Actors

When a Laeradr chip (`1x1`..`NxN`) resets or a simulator instance initializes:

| Actor ID | Name | Role |
|---|---|---|
| `0` | `DeviceDirectory` | Board-level edge-tile hardware manifest, `ClaimDevice`, `ReclaimAndReset`, hot-plug `Subscribe` (`R3-01`). |
| `1` | `Clock` | Monotonic nanosecond hardware tick counter (`R2-04`, `R3-01`). |
| `2` | `KernelBoot` / `RootCompartmentManager` | Hardware-resident microkernel root actor; the **sole** actor created with root `HardwareCap`s to `DeviceDirectory` and `Clock`. |

No other actor IDs are well-known or ambiently addressable.

#### 1.2 Verified Boot Flow (5 Deterministic Stages)

1. **Stage 0 — Hardware Claim (`KernelBoot`):**
   - `KernelBoot` subscribes to `DeviceDirectory` (`actorId = 0`) and invokes `ListDevices` (race-free `Subscribe`-then-`ListDevices` per `R3-01`).
   - Reads the board's immutable **Boot Trust Anchor** (one or more PQ-agile root public keys, `Hybrid Ed25519 + ML-DSA-65` default; in simulator unit tests an explicit test-mode trust anchor is injected at construction time — never implicit ambient bypass).
2. **Stage 1 — `BootManifest` Verification:**
   - Loads `BootManifest` (a `SignedRoot` object per `R3-02` `content-addressing.md`) from the boot ROM / initial `ContentStore` / simulated host seed.
   - Verifies the PQ signature against the Boot Trust Anchor, checks `version == 1`, verifies monotonic `boot_rollback_epoch >= last_sealed_epoch` (anti-rollback), and validates every listed service's `CodeBundle` `ContentHash` through `IsaValidator` (`R2-02`) before instantiation.
   - Any signature, hash, rollback, or `IsaValidator` failure halts boot immediately with `ERR(BootVerificationFailed)` (fail-closed; zero fallback to unsigned execution).
3. **Stage 2 — Core User-Space Service Instantiation (Strictly Attenuated):**
   - `RootCompartmentManager` spawns the minimal ring of OS services in topological dependency order, handing each **only** the attenuated capabilities required for its role:
     1. **`PersistenceManager` / `CacheDaemon`** (`R4-03`): receives attenuated storage-device `HardwareCap` (if local disk exists), bounded `BufferCap` memory quota, and read-only `Clock`.
     2. **`FlipRouter`** (`R3-04`): receives the claimed `NicCap` (`HardwareCap`), attenuated `CacheDaemon` read/write handle, and `Clock`.
     3. **`IdentityService`** (`R4-04`): receives attenuated `PersistenceManager` vault cap, `Clock`, and `FlipRouter` messaging cap (no raw NIC or Display access).
     4. **`PaymentService`** (`R4-04`): receives attenuated `IdentityService` signing cap, `PersistenceManager` ledger cap, and `FlipRouter` cap.
     5. **`WorkspaceCompositor` / `Shell`** (`R5-02`): receives claimed `DisplayCap`, `KeyboardCap`, `PointerCap`, `ImuCap`, and attenuated handles to `CompartmentManager` (child-spawning slice), `IdentityService` (persona picker), and `PersistenceManager` (workspace roots).
4. **Stage 3 — Hardware Root Attenuation:**
   - Once Stage 2 services claim their hardware devices via `KernelBoot`, `KernelBoot` retains `ReclaimAndReset` authority solely for crash recovery / hot-plug rebinding; no user-space compartment ever holds the raw `DeviceDirectory` admin capability.
5. **Stage 4 — Live Steady State:**
   - `KernelBoot` transitions into `RootCompartmentManager` handling `SpawnCompartment`, `MigrateActor`, `BudgetSlice` accounting, and root supervision.

#### 1.3 `BootManifest` Binary Payload (`"HBMF"`, inside `SignedRoot` payload)

| Offset | Field | Type | Description |
|---:|---|---|---|
| `0` | `magic` | `[u8; 4]` | `"HBMF"` (`0x48, 0x42, 0x4D, 0x46`) |
| `4` | `version` | `u16` | `1` (little-endian) |
| `6` | `flags` | `u16` | Reserved (`0`; unknown non-zero fails closed) |
| `8` | `boot_rollback_epoch` | `u64` | Monotonic anti-rollback epoch |
| `16` | `service_count` | `u16` | Number of `BootServiceEntry` records (`1..64`) |
| `18` | `reserved` | `u16` | Must be `0` |
| `20` | `entries` | `BootServiceEntry[]` | Ordered list of `(service_name_utf8[32], code_bundle_hash: [u8; 32], initial_budget: BudgetSlice, device_grants_mask: u32, restart_policy: u8, priority_class: u8, reserved: u16)` |

---

### 2. Compartment Model & `CompartmentManager` ABI

A **Compartment** is the unit of memory isolation, capability confinement, resource accounting, and fault supervision (corraling one or more single-chip Verdandi `actor`s per `R1-01`).

#### 2.1 `CompartmentId` & Tree Hierarchy

- Every compartment receives a monotonically allocated 64-bit **`CompartmentId`** (`0` = `RootCompartmentManager`, `1..` = spawned compartments) plus a 32-bit `generation` counter.
- Compartments form a strict rooted tree: every compartment (except root `0`) has exactly one parent `CompartmentId`.
- **Confinement invariant:** A newly spawned compartment starts with **zero** capabilities except those explicitly listed in `SpawnRequest.initial_caps` (every one of which the caller must already hold, optionally wrapped in a parent `Membrane` per `R4-01 / cap-model`).

#### 2.2 `CompartmentManager` Command Table (`SEND` Message Opcodes)

| Opcode | Command | Required Perm | Request Payload | Reply (`Later[T]`) |
|---:|---|---|---|---|
| `0x0100` | `SpawnCompartment` | `Send \| Write` | `(code_bundle_hash: ContentHash, entry_template_idx: u32, budget: BudgetSlice, policy: RestartPolicy, initial_caps: OsCap[], label_utf8[64])` | `(compartment_id: u64, control_cap: HardwareCap, log_cap: HardwareCap, inspect_cap: HardwareCap, upgrade_cap: HardwareCap)` |
| `0x0101` | `TerminateCompartment` | `Admin` (on `control_cap`) | `(compartment_id: u64, reason_code: u16)` | `()` (terminates entire subtree in `O(subtree_actors)`, bumps hardware generations, reclaims `BufferCap`s & budget back to parent) |
| `0x0102` | `QueryCompartmentStats` | `Read` (on `control_cap`) | `(compartment_id: u64)` | `CompartmentStats` (live state, step/memory usage, active actor count, `code_bundle_hash`, uptime ticks) |
| `0x0103` | `AdjustBudget` | `Admin` (on `control_cap`) | `(compartment_id: u64, new_budget: BudgetSlice)` | `()` (may shrink or grow within parent's available headroom; fails `ERR(QuotaExceeded)` if parent lacks headroom) |
| `0x0104` | `BindSupervisor` | `Admin` (on `control_cap`) | `(compartment_id: u64, supervisor_cap: HardwareCap, policy: RestartPolicy)` | `()` |
| `0x0105` | `FreezeCompartment` | `Admin` (on `control_cap`) | `(compartment_id: u64)` | `()` (quiesces active pairs deterministically at next epoch/step boundary; used by debugger & `R4-03` atomic checkpoints) |
| `0x0106` | `ResumeCompartment` | `Admin` (on `control_cap`) | `(compartment_id: u64)` | `()` |
| `0x0107` | `UpgradeCode` | `Admin` (on `upgrade_cap`) | `(new_code_bundle_hash: ContentHash, entry_template_idx: u32, preserve_state_checkpoint: bool)` | `(prev_code_bundle_hash: ContentHash, revision: u32)` (validates via `IsaValidator` before atomic swap; retains `prev_code_bundle_hash` for 1-step rollback) |

---

### 3. Hierarchical Budget-Based Fair Scheduling & Quotas

#### 3.1 `BudgetSlice` Structure (Fixed 40 Bytes, Little-Endian)

| Offset | Field | Type | Description |
|---:|---|---|---|
| `0` | `steps_per_epoch` | `u64` | Maximum interaction-net rewrite steps per scheduling epoch (`0` = inherit default minimum `1024`). |
| `8` | `max_node_slots` | `u32` | Hard cap on live 16-byte `NodeSlot`s across all actors in the compartment (including children). |
| `12` | `max_buffer_bytes` | `u64` | Hard cap on live `BufferCap` (`EXT_MEM`) bytes owned by the compartment (including children). |
| `20` | `max_actors` | `u32` | Hard cap on concurrent actors inside the compartment subtree. |
| `24` | `max_mailbox_msgs` | `u32` | Hard cap on queued inbound actor messages (prevents unbounded mailbox OOM; excess `SEND`s return `ERR(MailboxFull)`). |
| `28` | `priority_class` | `u8` | `0 = RealtimeUi`, `1 = Interactive`, `2 = Background`. |
| `29` | `tile_placement` | `u8` | `0 = AutoSpread`, `1 = PinTile`, `2 = TileMask` (honors Verdandi `@together`/`@spread`/`@pin` hints). |
| `30` | `reserved` | `u16` | Must be `0`. |
| `32` | `tile_mask` | `u64` | Bitmask of allowed tiles (`0` = all tiles on chip). |

#### 3.2 Strict Hierarchical Conservation Invariant

When parent compartment $P$ spawns child $C$ with `budget_C`:
- $C$'s `steps_per_epoch`, `max_node_slots`, `max_buffer_bytes`, and `max_actors` are **carved out** of $P$'s unallocated headroom (never conjured from nothing).
- $C$'s `priority_class` MUST be `>= P.priority_class` (a `Background` compartment cannot spawn a `RealtimeUi` child — monotonic priority attenuation!).
- $C$'s `tile_mask` (when non-zero) MUST be a subset of $P$'s allowed tiles (`(C.tile_mask & ~P.tile_mask) == 0`).
- When $C$ terminates, 100% of its carved budget returns immediately to $P$ in `O(1)`.

#### 3.3 Scheduling Algorithm (`O(1)` Per-Tile Dispatch)

- Time is divided into fixed deterministic **Scheduling Epochs** (configurable; default `100_000` tile rewrite steps or `1 ms` simulated hardware tick boundary).
- Each tile maintains three `O(1)` FIFO run-queues (`RealtimeUi`, `Interactive`, `Background`).
- Within an epoch, tiles execute ready active pairs in strict priority order (`RealtimeUi` -> `Interactive` -> `Background`) subject to each compartment's remaining `epoch_steps_remaining`:
  - **Normal slice exhaustion:** When a compartment reaches `epoch_steps_remaining == 0` while still having active pairs, it is preempted cleanly at the next rewrite boundary and parked in the next-epoch ready queue (zero lost work, zero starvation of higher-priority UI frames).
  - **Hard quota exhaustion:** If a compartment exceeds `max_node_slots`, `max_buffer_bytes`, `max_actors`, or a `MaxStepBurst` hard watchdog (configured via `SpawnRequest`), the offending reduction halts deterministically and raises `ERR(QuotaExceeded)` to the compartment's `Supervisor`.
- **Work stealing (`R2-04`):** Idle tiles may only steal ready work from compartments whose `tile_mask` permits that tile and whose `epoch_steps_remaining > 0`.

---

### 4. Fault Isolation, Supervision & Live Inspectability

#### 4.1 `RestartPolicy` Enum (`u8`)

| Value | Policy | Behavior on Compartment Fault |
|---:|---|---|
| `0` | `OneForOne` | Reclaim leaked `BufferCap`s, increment compartment generation, restart the faulted compartment from its `CodeBundle` (or last checkpoint if configured) up to `max_restarts_per_window`; escalate to parent if exceeded. |
| `1` | `Escalate` | Immediately terminate the faulted compartment and forward `FaultReport` to the parent's `Supervisor`. |
| `2` | `FreezeForDebug` | Freeze all actors in the faulted compartment (`State = FrozenFault`), preserve its live graph & `InspectPort` snapshot, and deliver `FaultReport` to the `Supervisor` so a developer/user can open the live Code/Log pane, inspect state, patch code, or terminate. |
| `3` | `TerminateSilent` | Cleanly terminate and reclaim all resources without restarting (for ephemeral worker tasks). |

#### 4.2 `FaultReport` Structure

Delivered asynchronously via `SEND` to the compartment's `Supervisor`:
- `(compartment_id: u64, actor_id: u64, fault_code: u16, clock_ticks: u64, code_bundle_hash: [u8; 32], template_idx: u32, node_slot_idx: u32, restart_count: u16, reserved: u16, diagnostic_utf8[128])`.

#### 4.3 Live Diagnostic Ports (Capability-Gated, Zero Ambient Access)

Every `SpawnCompartment` returns three **separately delegatable, attenuatable** capabilities to the parent (which may retain them, hand them to the 3D Workspace shell for the object's Log / Code panes, or drop them entirely for sealed compartments):

1. **`LogStream` (`log_cap`):**
   - Bounded ring buffer (default `64 KiB`, configurable within compartment's `max_buffer_bytes`) of structured timestamped log entries `(clock_ticks: u64, severity: u8, topic_id: u16, payload_utf8)`.
   - Uses the exact same credit-gated `Subscribe` push pattern as `R3-01` edge-tile peripherals (slow log viewers never backpressure or stall the producing compartment; dropped count is reported accurately).
2. **`InspectPort` (`inspect_cap`):**
   - Read-only queries (`GetCodeBundleHash`, `ListActors`, `GetMemoryAndStepProfile`, `ReadCapabilityInventory` returning `CapDescriptor[]` with zero secrets, `GetReplayCheckpointHash`).
   - Cannot mutate compartment state or extract secret keys/capabilities (even holding `inspect_cap` preserves confinement!).
3. **`CodeUpgrade` (`upgrade_cap`):**
   - Authorizes `UpgradeCode(new_code_bundle_hash)` and `RollbackCode()` against the compartment's immutable content-addressed version history (`R3-02` `CodeBundle` DAG), enabling Smalltalk/Unison-style live code editing with instant undo/rollback!

#### 4.4 Machine Administrator Capabilities (`MachineAdminCapSet`), System Log & Watchdog Hot-Swap

1. **First-Boot `MachineAdminCapSet`:** During initial machine provisioning, `KernelBoot` mints a composable, delegatable administrator bundle handed exclusively to the initial machine-owner `Persona` (`MachineConfigCap`, `SystemCodeAdminCap` / `TcbUpgradeCap`, and `SystemLogAdminCap`), which may be narrowed per subsystem and delegated via revocable `Membrane`s ([[Specs/UX/capability-and-identity-ux|Capability & Identity UX]] §6).
2. **Machine-Wide `SystemLog` (`SystemLogReadCap`):** Local authenticated users on the machine receive an attenuated read-only `SystemLogReadCap` aggregating verified boot, `DeviceDirectory` hot-plug, FLIP networking, persistence checkpoint, Audio DSP XRun, and compartment fault events with secrets and private compartment payloads strictly redacted.
3. **System Module & TCB Hot-Swap Safety:** User-space system services support live `CodeUpgradePort` hot-swaps guarded by a `15`-second dead-man's-switch watchdog auto-rollback; core TCB upgrades require Vault re-authentication, nested virtual-chip preview verification (`TcbPreviewSandbox`), and A/B `BootManifest` (`Slot A` <-> `Slot B`) warm-quiesce handoff with hardware/boot watchdog rollback ([[Specs/UX/live-coding-and-debugging|Live Coding & Debugging]] §6).

---

### 5. Standardized `KernelError` Codes (`0x8240..0x827F`)

| Code | Variant | Meaning |
|---:|---|---|
| `0x8240` | `BootVerificationFailed` | Invalid `BootManifest` PQ signature, rollback epoch regression, or `IsaValidator` failure. |
| `0x8241` | `QuotaExceeded` | Compartment exceeded `steps_per_epoch` burst, `max_node_slots`, `max_buffer_bytes`, `max_actors`, or parent headroom. |
| `0x8242` | `InvalidBudget` | Attempted to widen `priority_class` or `tile_mask` beyond parent compartment's bounds. |
| `0x8243` | `CompartmentNotFound` | Target `CompartmentId` does not exist or already terminated. |
| `0x8244` | `CompartmentFrozen` | Operation rejected because compartment is in `Frozen` / `FrozenFault` state. |
| `0x8245` | `MailboxFull` | Target actor/compartment exceeded `max_mailbox_msgs`. |
| `0x8246` | `InvalidCodeBundle` | `CodeBundle` `ContentHash` missing or rejected by `IsaValidator`. |
| `0x8247` | `RestartLimitExceeded` | Compartment exceeded `max_restarts_per_window` under `OneForOne` policy. |

---

### 6. Deterministic Replay, Fault Injection & Complexity Budgets

- **Replay determinism:** Every epoch preemption boundary, `FaultReport` delivery, and `SpawnCompartment` ID assignment is deterministic given the same initial `BootManifest` and `(MergeChoice, IoReply)` log (`R2-04`).
- **Fault-injection hooks (for `R4-02` & `R4-05`):**
  - `InjectBootTamper` (flip 1 byte in `BootManifest` or `CodeBundle`)
  - `InjectQuotaExhaustion` (force deterministic `max_node_slots` / `max_buffer_bytes` hit)
  - `InjectCompartmentTrap` (trigger synthetic `FaultReport` to test `OneForOne`/`Escalate`/`FreezeForDebug`)
- **Scaling & complexity budgets (`R4-02` `1x -> 8x` benchmarks `<= 9.0x`):**
  - Ready-queue enqueue/dequeue & step-budget accounting: strict **`O(1)`**.
  - Compartment lookup & capability validation: **`O(1)`** indexed table.
  - Subtree termination & budget reclamation: **`O(subtree_size)`** (never `O(total_compartments)`).

## Invariants & Verification Criteria

1. **Verified-boot fail-closed invariant:** Tampering with 1 byte of `BootManifest`, downgrading `boot_rollback_epoch`, or referencing an invalid `.lbc` `CodeBundle` MUST halt boot with `ERR(BootVerificationFailed)` and spawn zero user-space services.
2. **Strict hierarchical budget conservation:** Across any sequence of spawns, budget adjustments, and subtree terminations, `sum(child_allocated) + parent_available == parent_total` MUST hold identically with zero leaked slots, bytes, or actors.
3. **Priority & tile-mask monotonicity:** A child compartment can NEVER acquire a higher `priority_class` (lower numeric value) or a tile outside its parent's `tile_mask`; violating requests MUST fail with `ERR(InvalidBudget)`.
4. **No starvation of `RealtimeUi`:** A `Background` compartment executing an infinite reduction loop MUST be preempted at its `steps_per_epoch` boundary while a sibling `RealtimeUi` compartment continues meeting every epoch deadline.
5. **Confinement across diagnostic ports:** Holding `log_cap` and `inspect_cap` MUST NEVER allow extracting an unwrapped `HardwareCap`, `ReadCap` key, or `CapToken` secret from the target compartment.
6. **Negative controls (for `R4-02` & `R4-05`):**
   - Unsigned or hash-mismatched `BootManifest` -> `ERR(BootVerificationFailed)`.
   - `Background` compartment attempting to spawn a `RealtimeUi` child -> `ERR(InvalidBudget)`.
   - Child requesting `max_buffer_bytes > parent.available_buffer_bytes` -> `ERR(QuotaExceeded)`.
   - Sending `max_mailbox_msgs + 1` messages to a paused compartment -> `ERR(MailboxFull)`.
   - `UpgradeCode` pointing to a malformed `.lbc` bundle -> `ERR(InvalidCodeBundle)` with zero disruption to the running compartment.

## Open Questions

*(All `R4-01 / kernel-abi` architectural decisions — minimal verified microkernel TCB with user-space OS services, hierarchical `BudgetSlice` fair scheduling with soft priority classes & tile masks, and Erlang/OTP supervised compartment trees with attenuated `LogStream`/`InspectPort`/`CodeUpgrade` ports — were approved and accepted by the human architect on 2026-12-08.)*
