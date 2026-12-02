---
id: SPEC-LAERADR-TILE-ARCH
title: Laeradr Tile Pipeline, Local Memory, Spilling, and Interconnect Scheduler
status: Accepted
date: 2026-12-02
dag_item: R2-01
tags:
  - spec
  - laeradr
  - microarchitecture
---

# Laeradr Tile Pipeline, Local Memory, Spilling, and Interconnect Scheduler

Related: [[Specs/Laeradr/README|Laeradr Spec Index]] · [[Specs/Laeradr/interaction-net-model|Interaction-Net Model]] · [[Specs/Laeradr/observability-and-io|Observability & I/O]] · [[plan_dag]]

## Goals & Non-Goals

- **No cache coherence, no register file, no branch predictor:** Each tile is a small, self-contained interaction-net rewrite engine operating strictly on its own local node SRAM.
- **Region locality by default:** Regions stay on a single tile unless work-stealing, queue depth, or memory pressure justifies splitting or spilling across the interconnect.
- **Parameterized for simulation -> FPGA -> ASIC:** Tile count, SRAM capacity, queue depth, and mesh topology are clean configuration parameters in the simulator (`R2-04`) so we can sweep trade-offs before committing to FPGA/ASIC sizing.

## 1. Single-Tile Rewrite Pipeline

Each tile executes a short, hazard-minimal pipeline (~1 local interaction per cycle):

1. **Pop:** Pop an active pair `(slot_a, slot_b)` from the tile's local **FIFO** active-pair queue (ring buffer; spills to local SRAM if full), maximizing exposed breadth-first parallelism.
2. **Read:** Read both node slots from dual-ported local node SRAM.
3. **Dispatch:** Match `(kind_a, kind_b)` against hardwired combinator/math/external rules (or expand `REF` template from the cluster template cache).
4. **Allocate & Free:** Pop needed new slots from the tile's free-slot stack; push consumed slots back onto the free-slot stack (zero GC, zero refcounting).
5. **Link:** Update auxiliary port pointers. Linking two principal ports pushes a new local active pair; linking across a `PROXY` slot enqueues an interconnect message.

*Pipeline hazard note:* Only two in-flight interactions rewriting opposite ends of the same auxiliary wire can collide; a tiny in-flight wire-endpoint scoreboard serializes just those pairs.

## 2. Memory Hierarchy & Zero-Fixup Spilling

| Tier | Contents | Addressing |
|---|---|---|
| **Tile SRAM** | Live regions, node slot arena, free-slot stack, active-pair queue | Local slot index only |
| **Cluster SRAM** | Shared template cache, spilled cold regions, migration staging | Cluster-local block ID |
| **Off-Chip Memory (DRAM/HBM)** | Cold region images, large chunk trees | Content-addressed / region image ID |

- **Zero-fixup region images:** Because ordinary nodes inside a region contain *only* local slot indices and all external wires terminate at `PROXY` slots, spilling or migrating a region copies its contiguous slot block without rewriting internal pointers!
- **Transparent tie-in to HermjollOS (`R4-03`):** Off-chip cold region images integrate directly with HermjollOS's `network -> disk -> memory -> chip` content-addressed caching hierarchy.

## 3. Interconnect & Region Scheduler

Tiles are organized into **clusters** on a configurable **`1x1` up to `NxN` 2D mesh** (default **`4x4` = 16 tiles** in the simulator and Avalonia tile-heatmap visualizer), with no coherence protocol—message-passing only. Actors may **migrate between tiles on the same chip** under load or memory pressure, using a lightweight forwarding table so in-flight `SEND_MSG` deliveries to a migrated actor's `CAP` route transparently without stalling senders.

| Message | Purpose |
|---|---|
| `INTERACT` | Ships a single active node across a `PROXY` wire to the tile owning the larger/pinned region. |
| `SEND_MSG` | Delivers an actor message from a `SEND` node to the tile hosting the target actor's `MERGE` mailbox. |
| `MIGRATE` | Moves a whole child region (or actor) image to another tile for load balancing or spilling. |
| `STEAL_REQ` | Idle tile requests an unstarted child seam from a busy neighbor (Cilk-style work stealing over the seam tree). |
| `MERGE_REQ` | Proposes co-locating two regions that exchange excessive cross-tile traffic (with hysteresis to prevent thrashing). |

## Future Hardware Exploration Note

- **Asynchronous / GALS Tiles:** Because interaction-net tiles share no coherent memory and communicate strictly via message passing, future FPGA/ASIC hardware design should evaluate **Globally Asynchronous, Locally Synchronous (GALS)** or fully **asynchronous (clockless)** tiles—eliminating chip-wide clock distribution power/skew and allowing idle tiles to consume near-zero dynamic power while waiting on interconnect handshakes.

## Open Questions

*(All tile-pipeline, `1x1`..`NxN` (`4x4` default) topology, intra-chip actor migration, and FIFO queue open questions resolved on 2026-12-02; ready for final `R2-01` cross-check.)*
