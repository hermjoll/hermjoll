---
id: SPEC-HARDWARE-IO-CAP
title: Laeradr Edge-Tile I/O Capability Binding, Bulk Transfer, and Effect Model
status: Accepted
date: 2026-12-06
dag_item: R3-01
tags:
  - spec
  - hardware
  - capabilities
  - io
---

# Laeradr Edge-Tile I/O Capability Binding, Bulk Transfer, and Effect Model

Related: [[Specs/Hardware/README|Hardware Spec Index]] · [[Specs/Laeradr/action-nodes-and-rules|Laeradr Action Nodes & Universal Messaging]] · [[Specs/Laeradr/observability-and-io|Laeradr Observability & Edge-Tile I/O]] · [[Specs/Verdandi/effects-and-concurrency|Verdandi Effects & Concurrency]] · [[Specs/Decisions/bootstrapping-stack|ADR-001]] · [[plan_dag]]

## Goals & Non-Goals

- **One universal hardware/software boundary:** Every hardware peripheral (display framebuffer, keyboard/pointer/6-axis IMU, protocol-agnostic NIC, board clock, entropy, local storage) attaches to a dedicated **Edge I/O Tile** and speaks strictly through Laeradr's universal capability-based actor messaging (`CAP` + `SEND` + `MERGE` + `Later[T]`). There are no MMIO registers, hardware interrupt vectors, privilege rings, or separate `SYSCALL` instructions.
- **Zero-copy linear bulk transfers without cache coherence:** High-bandwidth payloads (RGBA framebuffers, display command buffers, NIC TX/RX frames) move between compute tiles and edge tiles via **linear `BufferCap` / `EXT_MEM` ownership handoff**, preserving strict linearity and eliminating data races and cache-coherence protocols across simulator, FPGA, and ASIC.
- **Bounded-memory asynchronous event streams:** Hardware-originated events (input, sensor samples, NIC RX frames, VSync ticks) use **credit-based push (`Subscribe(sink_cap, credits)`)**, preventing runaway peripherals from overflowing tile mailboxes while remaining 100% deterministic under `(MergeChoice, IoReply)` replay.
- **Idiomatic Verdandi v1 binding:** Hardware interfaces surface as typed `Linear` capability handles (`DisplayCap`, `InputCap`, `NicCap`, `ClockCap`, `BufferCap`) with abortive `does Error[HardwareError]` mapped cleanly from Laeradr `ERR(code)`.
- **Non-goals (deferred):** Device-specific wire schemas live in sibling specs ([[Specs/Hardware/display-interface|Display]], [[Specs/Hardware/input-and-sensors|Input & Sensors]], [[Specs/Hardware/network-interface|NIC]]); OS-level capability policy, caretaker attenuation hierarchies, and multi-tenant multiplexing live in `R4-01` ([[Specs/HermjollOS]]).

## Design Decisions & Rationale

| Topic | Decision | Rationale |
|---|---|---|
| **Boot discovery, hot-plug & provisioning** | Board-level **`DeviceDirectory` edge actor (`actorId = 0`)** alongside built-in **`Clock` (`actorId = 1`)**; supports both `ListDevices` (with `manifest_epoch`) and credit-based **`Subscribe` hot-plug/unplug events** (`DeviceAttached`, `DeviceDetached`, zero-credit `ManifestResyncRequired`), monotonic `device_id`s, single-claim `ClaimDevice`, and automatic generation revocation on detach. | Preserves `R2-04` compatibility (`Clock` at `actorId = 1`), unifies boot discovery and live hot-plug on one code path, gives per-device capability isolation for removable/virtual peripherals across simulator, FPGA, and custom mainboards, and fails closed on sudden unplug. |
| **Bulk data transport** | **Linear `BufferCap` / `EXT_MEM` region ownership handoff** (zero-copy DMA-style move to edge tile, returned via `Later[BufferCap]` on completion) + inline `SEND` payloads for small control messages (`<= 64 B` / small `CHUNK` trees). | Avoids pushing multi-megabyte framebuffers across the 2D tile mesh while maintaining strict single-owner linearity—an edge tile and a compute tile can never concurrently access the same buffer. |
| **Asynchronous event delivery** | **Credit-based push (`Subscribe(sink_cap, credits)`)** for unsolicited event streams (input, NIC RX, VSync) + **`Later[T]`** for request/response queries and DMA completion. | Fits Laeradr's actor mailbox (`MERGE`) model naturally, enables caretaker/membrane forwarding, bounds hardware-to-tile memory pressure via explicit credits, and logs cleanly into `(MergeChoice, IoReply)` replay. |
| **Verdandi surface binding** | **Typed `Linear` device handles** (`DisplayCap`, `InputCap`, `NicCap`, `BufferCap`) with `borrow!` / linear return-threading and abortive **`does Error[HardwareError]`** mapped from Laeradr `ERR(code)`. | Matches `R1-01` v1 semantics (abortive effects + explicit `Linear` I/O handles + `\` right-rail handlers) and leaves clean room for future v2 resumable effect wrappers without changing the hardware wire contract. |

## Normative Specification

### 1. Edge-Tile Topology & Reserved Boot Actor IDs

Every hardware peripheral is hosted by an **Edge I/O Tile** on the perimeter of the Laeradr tile mesh and registered in the chip's `ActorDirectory` as a non-migrating edge actor (`IEdgeTileActor` in the `R2-04` simulator).

| `actorId` | Role | Initial Generation | Notes |
|---|---|---|---|
| `0` | **`DeviceDirectory`** | `1` | Board-level hardware manifest & single-claim initial `CAP` dispenser. Boot root receives the sole `CAP(target=0, gen=1, perms=Send \| Read \| Admin \| Attenuate)`. |
| `1` | **`Clock`** | `1` | Board-level monotonic oscillator & Julian Date UTC RTC (`ClockEdgeActor`, sealed in `R2-04`, extended with `GetUtcJulianDate` / `SetUtcCalibration`). Also listed in `DeviceDirectory` manifest. |
| `2 .. 65535` | **Board Peripherals** | `1` | Dynamically assigned by the board / simulator manifest (display, keyboard/mouse/accelerometer, NICs, entropy, local non-volatile cache). Software MUST discover these via `DeviceDirectory` rather than hardcoding IDs. |
| `>= 65536` | **Software Actors** | `1` | Dynamically allocated by HermjollOS (`CompartmentManager`, `R4-01`). |

#### Device Kinds (`DeviceKind : u16`)

| Code | Name | Owning Spec |
|---|---|---|
| `0x0000` | `DeviceDirectory` | This spec (`R3-01 / io-cap-model`) |
| `0x0001` | `Clock` | [[Specs/Laeradr/observability-and-io|Laeradr Observability & I/O]] (`R2-01` / `R2-04`) |
| `0x0002` | `Display` | [[Specs/Hardware/display-interface|Display Interface]] (`R3-01 / display-spec`) |
| `0x0003` | `InputAndSensors` | [[Specs/Hardware/input-and-sensors|Input & Sensors]] (`R3-01 / input-spec`) |
| `0x0004` | `NetworkInterface` | [[Specs/Hardware/network-interface|Network Interface]] (`R3-01 / nic-spec`) |
| `0x0005` | `Entropy` | Reserved (`R4-01` / `R4-04`) |
| `0x0006` | `LocalStorage` | Reserved (`R4-01` / `R4-03`) |
| `0x0007` | `AudioDsp` | [[Specs/Hardware/audio-dsp-interface|Audio DSP Interface]] (`R3-06`) |
| `0x8000..0xFFFF` | Vendor / Test Devices | Custom simulator or FPGA test peripherals |

### 2. Capability Permissions & Revocation for Edge I/O Tiles

Edge-tile capabilities reuse Laeradr's 16-byte hardware-tagged `CAP(target_id: u32, generation: u32, permissions: u16)` slot and `CapPermissions` bitmask (`R2-01` / `R2-04`):

| Bit | Flag | Edge-Tile Meaning |
|---|---|---|
| `0` (`0x0001`) | `Send` | Required on every `CAP` to deliver any `SEND` message to the edge tile (enforced in tile hardware). |
| `1` (`0x0002`) | `Receive` | Permits registering an event subscription (`Subscribe`) or replenishing credits (`GrantCredits`) to receive asynchronous event streams from the device. |
| `2` (`0x0004`) | `Attenuate` | Permits deriving a strictly narrower `CAP` via `CAP_ATTENUATE`. |
| `3` (`0x0008`) | `Read` | Permits querying device descriptors, capabilities, status, counters, and read-only DMA inspection (`EXT_MEM` read on a `BufferCap`). |
| `4` (`0x0010`) | `Write` | Permits mutating device state, submitting frames/packets/commands, and writing buffer contents (`EXT_MEM` write on a `BufferCap`). |
| `5` (`0x0020`) | `Admin` | Permits exclusive administrative operations: claiming devices from `DeviceDirectory`, resetting a peripheral, changing video mode / MTU / sample rates, revoking/bumping device capability generation, and allocating/freeing `BufferCap` regions. |
| `6..15` | *Reserved* | Must be `0` in v1; future hardware extensions must fail closed if unrecognized bits are required. |

#### Revocation Semantics

1. **Hardware generation bump (`O(1)` bulk revocation):** Sending `ResetAndBumpGeneration` with `Admin` permission increments the edge tile's active `generation`, immediately invalidating all previously issued `CAP`s (returning `ERR(Revoked)` on any subsequent `SEND`), cancels all active `Subscribe` sinks, and returns a fresh `Admin` `CAP` with the new generation via `Later[CAP]`.
2. **Fine-grained per-client revocation:** HermjollOS (`R4-01`) wraps edge-tile `CAP`s in lightweight caretaker/compositor actors (e.g., per-workspace display surface caretakers or focused input routers) rather than proliferating hardware permission tables on edge tiles.

### 3. `DeviceDirectory` Edge-Tile Protocol (`actorId = 0`)

All edge-tile messages use fixed-width little-endian binary payloads matching `.lbc` / `EdgeIoRequest` conventions (`CommandOrTag: u64`, `Argument: u64`, `Payload: bytes`). `DeviceDirectory` maintains a monotonic **`manifest_epoch: u64`** (incremented on every device attach, detach, or state transition) and a monotonic **`device_id: u32`** counter (never reused within a boot).

| Command (`u64`) | Required Perms | Request Arguments / Payload | Reply (`Later[T]`) |
|---|---|---|---|
| `0x0000` `ListDevices` | `Send \| Read` | `Argument = 0`, empty payload | `DeviceManifest` — header `(manifest_epoch: u64, count: u32, reserved: u32)` followed by fixed-width little-endian `DeviceDescriptor` records (`device_id: u32`, `actor_id: u32`, `edge_tile_id: u16`, `device_kind: u16`, `flags: u32`, `state: u8` [`0=Unclaimed`, `1=Claimed`, `2=Detached`], `hot_pluggable: u8`, `reserved[2]`, `revision: u32`, `max_buffer_bytes: u64`, `name_utf8[32]`). |
| `0x0001` `ClaimDevice` | `Send \| Admin` | `Argument = device_id` | Returns the peripheral's sole initial `CAP(target=actor_id, gen=current, perms=All)` if `state == Unclaimed`; fails with `ERR(HardwareError.AlreadyClaimed)` if `Claimed`, `ERR(HardwareError.DeviceDisconnected)` if `Detached`, or `ERR(HardwareError.InvalidDevice)` if unknown. |
| `0x0002` `ReclaimAndReset` | `Send \| Admin` | `Argument = device_id` | Hardware-resets the target edge tile (must be present), bumps its `generation` (revoking all existing `CAP`s and `BufferCap`s and clearing active subscriptions), and returns a fresh `CAP(perms=All)`. Fails with `ERR(HardwareError.DeviceDisconnected)` if the device is detached. Used for driver crash recovery and clean compartment teardown. |
| `0x0010` `Subscribe` | `Send \| Receive` | Standard Section 5 subscription (`stream_mask`: bit `0` = `Attached`, bit `1` = `Detached`; `initial_credits` in low 32 bits; `Payload` = `sink_cap`). Exclusive (`ERR(AlreadySubscribed)` if already subscribed until `Unsubscribe` or `ERR(Revoked)`). | Returns `Later[SubscriptionId]` and pushes `DeviceDirectoryEvent` messages (`DeviceAttached`, `DeviceDetached`, or `ManifestResyncRequired`) subject to credit accounting. |
| `0x0011` `GrantCredits` | `Send \| Receive` | Standard Section 5 credit replenishment for `DeviceDirectory` hot-plug stream. | Returns `Later[u32]` (new credit balance). |
| `0x0012` `Unsubscribe` | `Send \| Receive` | Standard Section 5 unsubscribe for `stream_mask`. | Stops hot-plug pushes and returns `Later[None]`. |

#### 3.1 Hot-Plug & Hot-Unplug Lifecycle

1. **Race-free boot-to-live initialization:** The OS device manager first calls `DeviceDirectory.Subscribe(sink_cap, initial_credits)` and then `DeviceDirectory.ListDevices()`. Any pushed event carrying `manifest_epoch <= snapshot.manifest_epoch` is already reflected in the snapshot and ignored idempotently; all events with `manifest_epoch > snapshot.manifest_epoch` apply cleanly in strict epoch order with zero missed attach/detach transitions.
2. **Hot-plug (`DeviceAttached`):**
   - When a peripheral is plugged in (physical hot-plug on FPGA/ASIC mainboard or virtual peripheral added in the Avalonia simulator), hardware assigns a fresh **monotonic `device_id`** (never reused within a boot) and fresh `(actor_id, generation = 1)` (if an `actor_id` slot is ever recycled after an earlier detach, its `generation` MUST be strictly greater than any previous generation for that `actor_id`).
   - Hardware marks the descriptor `state = Unclaimed`, increments `manifest_epoch`, and pushes `DeviceAttached(manifest_epoch: u64, descriptor: DeviceDescriptor)` to the subscribed `sink_cap` (decrementing credits by `1`).
   - Software claims and initializes the new peripheral through the **exact same `ClaimDevice(device_id)` path** used at boot.
3. **Hot-unplug (`DeviceDetached`):**
   - When a peripheral is unplugged or removed, hardware immediately:
     1. Marks the descriptor `state = Detached` and increments `manifest_epoch`.
     2. **Bumps the device's hardware `generation`** — guaranteeing every outstanding `CAP` and `BufferCap` for that device fails closed immediately (returning `ERR(DeviceDisconnected)` while detached, or `ERR(Revoked)` if a slot is ever reused later).
     3. **Aborts all in-flight `Later[T]` promises** (including pending `Later[BufferCap]` DMA handoffs) with `ERR(HardwareError.DeviceDisconnected)` and reclaims the underlying device/DMA buffer tracking state without leaking slots.
     4. **Cancels all active device `Subscribe` sinks** on that peripheral so no stale events can fire post-detach.
     5. Pushes `DeviceDetached(manifest_epoch: u64, device_id: u32, actor_id: u32, reason: u16)` to the `DeviceDirectory` subscriber.
4. **Zero-credit overflow policy on `DeviceDirectory`:**
   - Topology changes MUST NEVER be silently dropped. If attach/detach events occur while `DeviceDirectory` credits are `0`, hardware coalesces all pending topology changes into a single **`ManifestResyncRequired(latest_manifest_epoch: u64, coalesced_events: u32)`** record.
   - As soon as software calls `GrantCredits`, `DeviceDirectory` pushes that single `ManifestResyncRequired` notification, prompting software to call `ListDevices()` and reconcile cleanly against `latest_manifest_epoch`.
5. **Device detach vs. port link-state boundary:**
   - **Removable / dynamic devices** (e.g., USB/Thunderbolt HIDs, removable NICs, dynamically added/removed virtual devices in the simulator) attach and detach through `DeviceDirectory` as distinct `device_id`s, giving each device its own capability isolation boundary.
   - **Fixed onboard controllers** (e.g., an onboard RJ45 Ethernet controller or fixed DisplayPort/HDMI output controller whose silicon remains attached while a cable is unplugged) remain `Claimed` in `DeviceDirectory` and report physical cable/monitor transitions (`LinkUp`/`LinkDown`, `MonitorConnected`/`MonitorDisconnected`) on their own device-specific event streams ([[Specs/Hardware/display-interface|Display]], [[Specs/Hardware/network-interface|NIC]]).

### 4. Bulk Data Transfer: Linear `BufferCap` & `EXT_MEM` Ownership Handoff

To transfer large buffers (e.g., RGBA framebuffers, custom 3D command lists, NIC packet batches) without saturating the 2D compute tile mesh or introducing cache coherence:

1. **Buffer Representation (`BufferCap`):**
   - A `BufferCap` is a hardware-tagged `Linear` capability referencing a contiguous, 64-byte-aligned memory region in off-chip/cluster memory (`buffer_id: u32`, `generation: u32`, `byte_length: u64`, `alignment: u32`, `permissions: Read | Write`).
   - All compute-tile accesses use `EXT_MEM` (`Load` / `Store` / `LoadChunk` / `StoreChunk`, 64-byte aligned bursts) threaded through the linear `BufferCap` token, guaranteeing strictly ordered memory visibility with zero coherence traffic.
2. **Zero-Copy Ownership Transfer (DMA Handoff):**
   - To submit bulk data to an edge tile (e.g., `Display.Present(buf, reply)` or `Nic.Transmit(buf, len, reply)`), the software actor **moves** its `BufferCap` into the `SEND` message along with a `Later[BufferCap]` reply slot.
   - While the edge tile holds the `BufferCap`, **no compute tile holds a reference to it** (enforced statically by Verdandi linearity and dynamically by `BufferCap` ownership tracking in the memory controller / simulator).
   - When the edge tile finishes scanning out, transmitting, or filling the buffer, it fulfills the `Later[BufferCap]` wire, transferring exclusive ownership back to the software actor (which may immediately reuse the buffer in a double/triple-buffered pipeline).
3. **Inline Fast Path:**
   - Small control payloads (`<= 64 B`, or small immutable `CHUNK` trees where zero-copy overhead is unnecessary) travel directly inside `SEND` payloads (`EdgeIoRequest.Payload`).
4. **Buffer Allocation & Lifecycle:**
   - Each edge tile that accepts bulk buffers exposes `AllocBuffer(byte_length, flags, reply: Later[BufferCap])` (`Write` or `Admin`) and `FreeBuffer(buf: BufferCap, reply: Later[None])` (or returns buffers from an OS-managed DMA pool in `R4-01`).
   - Freeing or resetting a device bumps the `BufferCap` generation, ensuring any stale or forged handle fails immediately with `ERR(Revoked)`.
   - On fault or cancellation (e.g., tile power-loss or device reset), in-flight `Later[BufferCap]` promises fail with `ERR(HardwareError.DeviceReset)` and the underlying memory is reclaimed cleanly by the edge tile without leaking slots.

### 5. Asynchronous Event Delivery: Credit-Based Push (`Subscribe`)

All asynchronous hardware event streams (keyboard, pointer, 6-axis IMU, NIC RX frames, Display VSync) share one uniform subscription protocol:

| Command (`u64`) | Required Perms | Arguments / Payload | Reply / Behavior |
|---|---|---|---|
| `0x0010` `Subscribe` | `Send \| Receive` | `Argument = initial_credits` (`u32` in low 32 bits) \| `stream_mask` (`u32` in high 32 bits); `Payload` carries `sink_cap` (`CAP` with `Send` permission to the receiving actor's `MERGE` mailbox). | Returns `Later[SubscriptionId]`. Replaces any prior subscription on the same stream (or returns `ERR(AlreadySubscribed)` if exclusive—specified per device). Hardware validates `sink_cap` carries `CapTagBit` and `CapPermissions.Send`. |
| `0x0011` `GrantCredits` | `Send \| Receive` | `Argument = (stream_mask << 32) \| delta_credits` (`u32`, saturating at device's `max_credits`). | Returns `Later[u32]` (new credit balance). Immediately allows the edge tile to resume pushing buffered/subsequent events. |
| `0x0012` `Unsubscribe` | `Send \| Receive` | `Argument = stream_mask`. | Stops event pushes for `stream_mask`, drops hardware reference to `sink_cap`, and returns `Later[None]`. |

#### Flow-Control & Overflow Invariants

- **Strict credit accounting:** Every event message pushed by an edge tile to `sink_cap` decrements the stream's credit counter by `1`. An edge tile MUST NEVER push a message when `credits == 0`.
- **Zero-credit overflow behavior (per-device policy):** When hardware produces events while `credits == 0`, each device spec declares one deterministic policy:
  - **Coalesce** (e.g., mouse relative motion deltas, latest accelerometer sample, VSync counter) — merges into a single pending summary record with a `coalesced_count` field.
  - **Drop with counter** (e.g., NIC RX frames, excess keystroke bursts) — drops excess records and increments a monotonic `dropped_count` reported in the next delivered event header so software always observes loss explicitly.
- **Dead or revoked sink:** If pushing to `sink_cap` returns `ERR(Revoked)` (subscriber actor terminated or caretaker revoked), the edge tile automatically cancels the subscription and stops pushing without faulting the hardware.

### 6. Deterministic Replay & Fault-Injection Contract

This model preserves `R2-01` / `R2-04`'s two-stream deterministic replay (`MergeChoice`, `IoReply`) with zero extra non-deterministic primitives:

1. **Request/Response & DMA Completion:** Every edge-tile reply to a `SEND` request (including `DeviceDirectory`, `AllocBuffer`, `Display.Present`, `Nic.Transmit`) is recorded as an `IoReply(edge_tile_id, req_seq, payload_bytes, succeeded, error_code)`. During replay, the simulator serves the recorded `IoReply` directly without touching host peripherals.
2. **Pushed Hardware Events:** Every event pushed by an edge tile to a `sink_cap` is recorded as:
   - An `IoReply(edge_tile_id, event_seq, event_payload_bytes)` capturing the exact external hardware input bytes (keystroke, mouse delta, accelerometer vector, RX packet, VSync timestamp, or `DeviceDirectory` `DeviceAttached`/`DeviceDetached`/`ManifestResyncRequired` event), and
   - The corresponding `MergeChoice(target_actor_id, seq, edge_actor_id, msg_hash)` capturing the exact mailbox arrival position at the receiving actor.
3. **Fault Injection (`IFaultInjector`):** All edge tiles honor `IFaultInjector` hooks from `R2-04`:
   - `GetIoDelaySteps(edgeTileId, reqSeq)` — deterministically delays `Later[T]` completion or event push by `N` simulation steps.
   - `ShouldFailIo(edgeTileId, reqSeq, out errorCode)` — injects deterministic `ERR(errorCode)` replies (`DeviceDisconnected`, `BufferFault`, `QueueFull`, `DeviceReset`).
   - `ShouldDropFrame` / `ShouldReorderFrame` — applies to NIC edge-tile packet queues and interconnect messages.
   - `IsTilePoweredOff(tileId, globalStep)` — simulates sudden edge-tile or compute-tile power loss (triggering the Section 3.1 hot-unplug / detach path on affected peripherals) for `R3-05`, `R4-03`, and `R4-05` recovery testing.

### 7. Standardized Hardware Error Codes (`ERR(code)`)

Per `R2-02` (`ErrCodes.UserBase = 0x8000`), hardware edge-tile errors occupy the reserved range `0x8100..0x81FF` (leaving `0x0001..0x0004` for core ISA errors `Overflow`, `DivByZero`, `ContractViolation`, `Revoked`):

| Code | `HardwareError` Variant | Meaning |
|---|---|---|
| `0x0004` | `Revoked` *(core ISA)* | Stale `CAP` generation or revoked `BufferCap` / `sink_cap`. |
| `0x0003` | `ContractViolation` *(core ISA)* | Unknown command opcode or malformed fixed-width payload length. |
| `0x8100` | `PermissionDenied` | `CAP` lacks required `CapPermissions` bit (`Read`, `Write`, `Receive`, or `Admin`). |
| `0x8101` | `InvalidDevice` | Referenced `device_id` does not exist in `DeviceDirectory`. |
| `0x8102` | `AlreadyClaimed` | `ClaimDevice` called on a peripheral already claimed since boot/reset. |
| `0x8103` | `InvalidArgument` | Out-of-range mode, resolution, sample rate, MTU, or unaligned offset/length. |
| `0x8104` | `QueueFull` | Bounded hardware submission queue is full (caller should back off / await `Later`). |
| `0x8105` | `OutOfDeviceMemory` | `AllocBuffer` exceeded device's `max_buffer_bytes` budget. |
| `0x8106` | `BufferFault` | `BufferCap` size, alignment (64-byte), or ownership state is invalid for the operation. |
| `0x8107` | `DeviceDisconnected` | Peripheral unplugged, host backend closed, or simulated fault-injected disconnect. |
| `0x8108` | `DeviceReset` | In-flight operation aborted due to `ReclaimAndReset` or simulated power loss. |
| `0x8109` | `AlreadySubscribed` | Exclusive event stream already has an active subscriber. |
| `0x810A` | `Timeout` | Hardware operation exceeded device-configured deadline. |

### 8. Verdandi v1 Surface Binding

In Verdandi (`R1-01`), hardware capabilities are exposed as `Linear` structs wrapping the underlying hardware-tagged `CAP`, with abortive `does Error[HardwareError]` mapped directly from Laeradr `ERR(code)`:

```verdandi
module Hermjoll.Hardware

type HardwareError =
    | Revoked
    | PermissionDenied
    | InvalidDevice
    | AlreadyClaimed
    | InvalidArgument
    | QueueFull
    | OutOfDeviceMemory
    | BufferFault
    | DeviceDisconnected
    | DeviceReset
    | AlreadySubscribed
    | Timeout

linear struct BufferCap
    -- Opaque hardware-tagged EXT_MEM region handle (64-byte aligned)
end

linear struct DeviceDirectoryCap
    -- Root handle bound to actorId = 0
end

-- Illustrative Verdandi usage (happy-path-left + right-rail error handling):
func ClaimDisplay
    dir : borrow! DeviceDirectoryCap
    display_id : u32
yields DisplayCap
does Error[HardwareError]
    let reply = dir.ClaimDevice(device_id = display_id)
    ret reply.Await()
end
```

- **Linearity enforces ownership:** Moving a `BufferCap` into `DisplayCap.Present(buf = frame)` consumes `frame` at the call site; the caller cannot read or write the framebuffer again until the returned `Later[BufferCap]` resolves—eliminating tearing and data races at compile time.
- **Explicit cleanup:** Because device and buffer handles are `Linear`, any function exiting via `Error[HardwareError]` must explicitly release or return live handles using `defer` / `errdefer`.
- **Forward compatibility with Verdandi v2:** If a later Verdandi revision adds one-shot resumable algebraic effects, thin library handlers can wrap `DisplayCap` / `InputCap` / `NicCap` without altering any hardware message encoding or edge-tile silicon contract.

## Invariants & Verification Criteria

1. **Zero privilege escalation / unforgeability:** No unprivileged template can construct a `DeviceDirectory`, peripheral `CAP`, or `BufferCap`; `CAP_ATTENUATE` is strictly monotonic (permission bits can only be cleared, never added).
2. **Single-claim boot & hot-plug exclusivity:** `DeviceDirectory.ClaimDevice(id)` succeeds at most once per `device_id` until an explicit `Admin` `ReclaimAndReset(id)` bumps the device's generation; `device_id`s are strictly monotonic and never reused within a boot.
3. **Fail-closed hot-unplug & exclusive buffer ownership:** A `BufferCap` handed off to an edge tile cannot be read or written by any compute tile until ownership is returned via `Later[BufferCap]`; on hot-unplug, hardware immediately bumps the device generation, aborts all in-flight `Later[T]` promises with `ERR(DeviceDisconnected)` (reclaiming DMA tracking cleanly), cancels device subscriptions, and pushes `DeviceDetached`.
4. **Strict credit bound & lossless topology notification:** An edge tile never pushes more than `credits` events to a `sink_cap` without a `GrantCredits` replenishment; zero-credit behavior matches each device's documented coalesce or drop-with-counter contract, and `DeviceDirectory` coalesces zero-credit topology changes into `ManifestResyncRequired(manifest_epoch)` so attach/detach events are never silently lost.
5. **Exact cross-grid deterministic replay:** Recording `(MergeChoice, IoReply)` on a `1x1` chip with simulated peripherals (including hot-plug/unplug sequences) and replaying on a `4x4` chip produces bit-identical results and identical output buffers without invoking live host peripherals.
6. **Negative controls (for `R3-03` & `R3-05` verification):**
   - Attempting `ClaimDevice` twice without `ReclaimAndReset` MUST fail with `ERR(AlreadyClaimed)`.
   - Attempting `ClaimDevice` or `SEND` on a hot-unplugged device (or submitting an in-flight `BufferCap` during unplug) MUST fail closed with `ERR(DeviceDisconnected)` (or `ERR(Revoked)` if recycled), never silently hanging or corrupting memory.
   - Sending a `Write`/`Admin` command with a `Read`-attenuated `CAP` MUST fail with `ERR(PermissionDenied)`.
   - Submitting a revoked `CAP` after `ReclaimAndReset` MUST fail with `ERR(Revoked)`.
   - Generating `credits + 10` hardware events without calling `GrantCredits` MUST deliver at most `credits` messages and report coalesced/dropped counts accurately; exhausting `DeviceDirectory` credits across multiple hot-plug/unplug cycles MUST deliver `ManifestResyncRequired(latest_manifest_epoch)` once credits are replenished.

## Open Questions

*(All `R3-01 / io-cap-model` architectural decisions — `DeviceDirectory` boot provisioning & credit-based hot-plug/unplug lifecycle with monotonic IDs and automatic detach revocation, linear `BufferCap`/`EXT_MEM` bulk handoff, credit-based `Subscribe` push + `Later[T]`, and Verdandi `Linear` handles with `does Error[HardwareError]` — were reviewed and accepted by the human architect on 2026-12-06.)*
