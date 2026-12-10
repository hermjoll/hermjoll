---
id: SPEC-LAERADR-OBSERVABILITY-IO
title: Laeradr Deterministic Replay, Profiling, and Edge-Tile I/O Boundary
status: Accepted
date: 2026-12-02
dag_item: R2-01
tags:
  - spec
  - laeradr
  - observability
  - io
---

# Laeradr Deterministic Replay, Profiling, and Edge-Tile I/O Boundary

Related: [[Specs/Laeradr/README|Laeradr Spec Index]] · [[Specs/Laeradr/action-nodes-and-rules|Action Nodes & Rules]] · [[Specs/Decisions/bootstrapping-stack|ADR-001]] · [[plan_dag]]

## Goals & Non-Goals

- **Exact deterministic replay (with optional full-trace mode):** Recording non-deterministic events (`MERGE` mailbox arrival order + external edge-tile I/O replies) reproduces any execution identically across any tile count (`1` tile or `4,096`), and an optional **full-trace mode** records every interaction for deep debugging and small unit tests.
- **Edge-tile I/O actors:** Hardware peripherals (display framebuffer, keyboard, mouse, 3-axis accelerometers, raw-frame/FLIP-ready NIC, clock/RNG) attach to dedicated **edge I/O tiles** and participate directly in universal capability-based actor messaging (`CAP` + `SEND` + `Later[T]`).
- **Asynchronous-tile-friendly timing:** Keep real/monotonic time cleanly isolated at a single board-level `Clock` edge-tile actor so tiles never require a global synchronized clock tree.
- **First-class fault injection & live workbench observability:** Expose per-tile counters, rule breakpoints, and deterministic fault-injection hooks cleanly to the cross-platform Avalonia simulator workbench (`R3-03`) and to profile-guided Verdandi builds.

## 1. Edge-Tile I/O Boundary (Uniform with Universal Actor Messaging)

On both the C# / Avalonia simulator (`R3-03`) and eventual FPGA/ASIC hardware:

- Dedicated **Edge I/O Tiles** sit on the perimeter of the tile mesh and own the hardware queues for:
  - **Display / Custom 3D Framebuffer Tile** (pure RGBA framebuffer + optional custom display command queue — no OpenGL/Vulkan/Metal)
  - **Input & Sensor Tile** (keyboard, mouse, and 3-axis accelerometer event streams)
  - **Network Interface Tile (NIC)** (protocol-agnostic raw frame/packet queues designed for Hermjoll's own FLIP-inspired networking protocol in `R3-02` — without assuming IP — bridged in the simulator to either a local multi-instance virtual switch or host UDP/IP encapsulation for multi-machine testing)
  - **System / Clock / Storage Tile** (board-level monotonic `Clock` actor, hardware entropy, local non-volatile cache)
- Software interacts with every edge tile via standard `SEND` messages to its `CAP` handle—the exact same universal actor-messaging fabric used for peer actors, OS services, and remote machines.
- Detailed per-device message schemas and timing contracts are deferred to **`R3-01`** (`docs/Specs/Hardware/`).

### Clocks & Timers for Asynchronous / GALS Tiles

- **One dedicated `Clock` edge-tile actor (`actorId = 1`, board crystal oscillator + RTC):** Provides both strictly monotonic timers and canonical **Julian Date** UTC wall-clock time strictly via `CAP` + `SEND` + `Later[T]`. This eliminates chip-wide clock-tree synchronization across asynchronous tiles, guarantees exact replay (all clock replies are ordinary `IoReply` records), and prevents ambient timing side-channels for untrusted compartments:
  - **`Now (0)` / `After (1)`:** Strictly monotonic board oscillator ticks (never jump backward).
  - **`GetUtcJulianDate (2)` (`Read` cap):** Returns a 32-byte little-endian `JulianDateClockReading` using a fixed-point split **Julian Date** base unit — `julian_day_number: i64` (continuous count of days since noon UTC, January 1, 4713 BC proleptic Julian, e.g., `J2000.0` = `2451545`, Unix epoch `1970-01-01T00:00:00Z` = `2440587` + `0.5` day) plus `day_fraction_ns: u64` (exact nanoseconds elapsed since noon UTC, in `[0, 86_400_000_000_000)`), co-latched with `monotonic_ticks: u64`, `uncertainty_ns: u32`, and `flags: u32` (`RtcValid`, `NetworkSynced`, `HostBacked`). This preserves exact nanosecond resolution across millennia while keeping decimal Julian Date (`JDN + day_fraction_ns / 86_400_000_000_000.0`) trivial to compute.
  - **`SetUtcCalibration (3)` (`Admin` / `TimeSync` cap):** 16-byte payload `(offset_ns: i64, slew_ppm: i32, flags: u32)` with bounded slew (`|slew_ppm| <= 500`) used exclusively by the OS `TimeService` to calibrate or smoothly slew UTC without abrupt backward jumps.
- **Per-tile local interaction counters:** Each asynchronous tile maintains its own cheap local interaction count (rewrites executed) for profiling heatmaps and scheduler hysteresis/residency, requiring zero cross-tile clock synchronization.

## 2. Deterministic Replay Log & Optional Full-Trace Mode

A standard replay log records two compact event streams:

1. **`MergeChoice(actor_id, seq, sender_id, msg_hash)`:** The exact order in which each hardware `MERGE` node accepted concurrent incoming messages.
2. **`IoReply(edge_tile_id, req_seq, payload_bytes)`:** The external response returned by an edge I/O tile (keystroke, accelerometer reading, network frame, clock/timer reply).

In addition, the simulator (`R2-04`) supports an **optional full-trace mode** recording every interaction `(tile_id, local_step, kind_a, kind_b, region_id)` for fine-grained debugging and unit-test inspection.

## 3. Profiling Counters, Rule Breakpoints & Fault Injection

- **Per-tile & per-region counters:** Local interaction counts, annihilations, commutations, erasures, template expansions, peak live slots, active-pair queue depth, region splits/steals/merges, spills, and cross-tile messages.
- **Rule & actor breakpoints:** Halt a region or tile cleanly when a specified `(kind_a, kind_b)` interaction fires, when a template `@name` expands, or when a specific actor receives a message—allowing live net inspection in the Avalonia workbench.
- **First-class fault-injection hooks:** The edge-tile I/O boundary includes deterministic simulator hooks for dropped/reordered network frames, delayed or failing I/O replies, and simulated power-loss/tile crashes to test HermjollOS's networking (`R3-05`), capability confinement, and orthogonal persistence recovery (`R4-03`, `R4-05`).

## Open Questions

*(All observability, optional full-trace, asynchronous-tile `Clock` actor, protocol-agnostic NIC, and fault-injection open questions resolved on 2026-12-02; ready for final `R2-01` cross-check.)*
