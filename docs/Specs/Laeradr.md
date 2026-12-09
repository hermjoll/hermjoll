---
id: MOC-LAERADR
title: Laeradr Tiled Interaction-Net Processor
status: Accepted
date: 2026-12-02
dag_item: R2-01
tags:
  - moc
  - laeradr
---

# Laeradr Tiled Interaction-Net Processor

Related: [[The Hermjoll Project]] · [[Specs/README|Spec Conventions]] · [[Specs/Verdandi]] · [[Specs/HermjollOS]] · [[plan_dag]]

**Laeradr** is Hermjoll's tiled processor architecture that executes partitioned interaction nets, progressing from a cross-platform C# 15 / .NET 11 + Avalonia software simulator to an FPGA implementation and ultimately a custom ASIC and main board (see [[Specs/Decisions/bootstrapping-stack|ADR-001]]).

## Accepted Specifications (`R2-01` — Sealed `Done:`)

- [[Specs/Laeradr/README|Laeradr Specification Index & Overview]] (`Accepted`)
- [[Specs/Laeradr/interaction-net-model|Interaction-Net Calculus, Port Model & Native Payloads]] (`R2-01 / net-model` — `Accepted`)
- [[Specs/Laeradr/action-nodes-and-rules|Action-Node Catalog, Reduction Rules & Universal Actor Messaging]] (`R2-01 / action-nodes` — `Accepted`)
- [[Specs/Laeradr/isa-encoding|Binary ISA Encoding, Net Templates & Container Format]] (`R2-01 / isa-encoding` — `Accepted`)
- [[Specs/Laeradr/tile-and-interconnect|Tile Pipeline, Local Memory, Spilling & Interconnect Scheduler]] (`R2-01 / tile-arch` — `Accepted`)
- [[Specs/Laeradr/observability-and-io|Deterministic Replay, Profiling & Edge-Tile I/O Boundary]] (`R2-01 / debug-spec` — `Accepted`)
- [[Specs/Hardware/README|Hardware Device Interfaces]] — Edge-tile capability/hot-plug model, custom RGBA display framebuffer, keyboard/pointer/6-axis IMU, protocol-agnostic NIC (`R3-01` — `Accepted`), and [[Specs/Hardware/audio-dsp-interface|Audio DSP peripheral]] (`R3-06` — `Accepted`)

## Implementation & Verification Roadmap

- `R2-02` — ISA binary codec, assembler/disassembler, and net validator
- `R2-04` — Tiled chip simulator with interconnect, spilling, and deterministic replay
- `R2-05` — Differential verification against the [[Specs/Verdandi|Verdandi]] reference interpreter
- `R3-03` — Cross-platform Avalonia simulator workbench and simulated peripherals (framebuffer display, keyboard, mouse, accelerometers, simulated + real IP NIC)
- `R3-06` / `R3-07` — Audio DSP edge-tile peripheral spec and simulated multi-stream mixer + programmatic UI audio stream tap
- *Future hardware rings:* FPGA RTL implementation -> custom ASIC -> custom main board with peripherals
