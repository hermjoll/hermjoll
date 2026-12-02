---
id: SPEC-LAERADR-INDEX
title: Laeradr Processor & Interaction-Net ISA Specification
status: Accepted
date: 2026-12-02
dag_item: R2-01
tags:
  - spec
  - laeradr
  - accepted
---

# Laeradr Processor & Interaction-Net ISA Specification

Related: [[Specs/Laeradr]] · [[The Hermjoll Project]] · [[Specs/Verdandi/README|Verdandi Spec]] · [[Ideas/Some Ideas from Claude]] · [[plan_dag]]

> **Status: Accepted (`R2-01` — Sealed `Done:`)** — All design decisions across the interaction-net model, action nodes/universal messaging, binary ISA encoding, tile/interconnect microarchitecture, and observability/edge-tile I/O have been approved by the human architect and sealed.

## Specification Documents

1. [[Specs/Laeradr/interaction-net-model|Interaction-Net Calculus, Port Model & Native Payloads]] (`R2-01 / net-model` — `Accepted`)
   - 16-bit labeled 2-symmetric combinators (`0 = CON`, `1..65535 = DUP_k`, `ERA`), 16-byte fixed slots (32-bit ports) + 1-slot `NUM64`, single-port checked arithmetic with hardware `ERR(code)` short-circuit propagation, and 64-byte fused chunk leaves
2. [[Specs/Laeradr/action-nodes-and-rules|Action-Node Catalog, Reduction Rules & Universal Actor Messaging]] (`R2-01 / action-nodes` — `Accepted`)
   - Strictly fixed hardwired v1 rules (~15 node kinds) with `REF` net templates; universal capability-based actor messaging (`CAP` + `SEND` + `MERGE` + `Later[T]`) as the sole communication fabric (including spawning via `CompartmentManager` actor); defense-in-depth `CAP` unforgeability (validator + hardware tag bit) and revocation (hardware generation/epoch `ERR(Revoked)` + caretaker actors)
3. [[Specs/Laeradr/isa-encoding|Binary ISA Encoding, Net Templates & Content-Addressed Container]] (`R2-01 / isa-encoding` — `Accepted`)
   - Fixed-width little-endian `.lbc` container, 32-bit local template indices into the SHA-256 import/bundle table (supporting mutual recursion), and lossless `.lasm` textual assembly
4. [[Specs/Laeradr/tile-and-interconnect|Tile Pipeline, Local Memory, Spilling & Interconnect Scheduler]] (`R2-01 / tile-arch` — `Accepted`)
   - Configurable `1x1`..`NxN` (`4x4` default) 2D mesh, FIFO active-pair queue, zero-fixup region spilling, intra-chip actor migration via forwarding table, and future GALS/asynchronous-tile exploration note
5. [[Specs/Laeradr/observability-and-io|Deterministic Replay, Profiling & Edge-Tile I/O Boundary]] (`R2-01 / debug-spec` — `Accepted`)
   - `(MergeChoice, IoReply)` deterministic replay + optional full-trace mode, board-level `Clock` edge-tile actor + per-tile local interaction counters, protocol-agnostic/FLIP-ready NIC edge tile, and first-class fault-injection hooks

## Architectural Through-Line

- **Tiny, uniform hardware core:** Every ordinary combinator has at most 2 auxiliary ports, so almost all nodes fit in a single fixed-width slot and most rewrites are hardwired 1-cycle rules.
- **One universal communication mechanism (no separate syscall ABI):** Everything in Hermjoll—user actors, OS services, hardware edge tiles, and remote-machine actors—communicates through the **exact same** capability-based message-passing primitive (`SEND` + `CAP` + `MERGE` + `Later[T]`). There is no `SYSCALL` trap instruction, no privilege-ring switch, and no distinction between talking to a peer actor and talking to an OS service.
- **Hardware progression:** The exact same ISA binary (`R2-02`) and differential test corpus (`R2-05`) drive the cross-platform C# 15 / Avalonia simulator (`R2-04`, `R3-03`), future FPGA RTL, and eventual custom ASIC.
