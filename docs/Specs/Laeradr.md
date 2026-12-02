---
id: MOC-LAERADR
title: Laeradr Tiled Interaction-Net Processor
status: Stub
date: 2026-12-01
dag_item: R0-02
tags:
  - moc
  - laeradr
---

# Laeradr Tiled Interaction-Net Processor

Related: [[The Hermjoll Project]] · [[Specs/README|Spec Conventions]] · [[Specs/Verdandi]] · [[Specs/HermjollOS]] · [[plan_dag]]

**Laeradr** is Hermjoll's tiled processor architecture that executes partitioned interaction nets, progressing from a C# 15 / .NET 11 software simulator to an FPGA implementation and ultimately a custom ASIC and main board (see [[Specs/Decisions/bootstrapping-stack|ADR-001]]).

## Planned Specifications (`R2-01` & `R3-01`)

All concrete interaction-net action nodes, reduction rules, ISA encodings, tile microarchitecture, and hardware peripheral interfaces are intentionally deferred to `R2-01` and `R3-01` in [[plan_dag]]:

- `docs/Specs/Laeradr/interaction-net-model.md` — Interaction-net calculus, port model, and native value payloads (`R2-01 / net-model`)
- `docs/Specs/Laeradr/action-nodes-and-rules.md` — Action-node catalog, interaction rule table, and non-confluent primitives (`R2-01 / action-nodes`)
- `docs/Specs/Laeradr/isa-encoding.md` — Binary ISA encoding, net templates, and executable container format (`R2-01 / isa-encoding`)
- `docs/Specs/Laeradr/tile-and-interconnect.md` — Tile rewrite pipeline, local memory/spilling, region partitioning, and interconnect (`R2-01 / tile-arch`)
- `docs/Specs/Laeradr/observability-and-io.md` — Deterministic replay, profiling counters, and hardware-facing I/O boundary (`R2-01 / debug-spec`)
- `docs/Specs/Hardware/` — Screen/custom-3D framebuffer, keyboard, mouse, accelerometer, and networking device interfaces (`R3-01`)

## Implementation & Verification Roadmap

- `R2-02` — ISA binary codec, assembler/disassembler, and net validator
- `R2-04` — Tiled chip simulator with interconnect, spilling, and deterministic replay
- `R2-05` — Differential verification against the [[Specs/Verdandi|Verdandi]] reference interpreter
- `R3-03` — Cross-platform Avalonia simulator workbench and simulated peripherals (framebuffer display, keyboard, mouse, accelerometers, simulated + real IP NIC)
- *Future hardware rings:* FPGA RTL implementation -> custom ASIC -> custom main board with peripherals
