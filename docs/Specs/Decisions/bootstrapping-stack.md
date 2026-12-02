---
id: ADR-001
title: Bootstrapping Implementation Stack
status: Accepted
date: 2026-12-02
dag_item: R0-01
tags:
  - adr
  - bootstrapping
  - tooling
---

# ADR-001: Bootstrapping Implementation Stack

Related: [[The Hermjoll Project]] · [[plan_dag]] · [[Specs/Verdandi]] · [[Specs/Laeradr]] · [[Specs/HermjollOS]]

> **Amended 2026-12-02:** Expanded the simulator target from Debian-Linux-only to a **cross-platform desktop application (Linux, macOS, Windows)** built with **Avalonia UI** presenting a pure managed RGBA framebuffer (keeping 3D rendering custom to Hermjoll with zero OpenGL/Vulkan/Metal API dependencies), adding virtual **accelerometers**, and supporting both **simulated multi-instance local networking** and **real multi-machine IP networking**.

## Context

The Hermjoll Project spans a novel programming language ([[Specs/Verdandi]]), a tiled interaction-net processor ([[Specs/Laeradr]]), simulated hardware peripherals and IP-based content-addressed networking, and a capability-based operating system with 3D spatial workspaces ([[Specs/HermjollOS]]).

Before Verdandi can self-host and before Laeradr exists in silicon, we need a **bootstrapping implementation stack** to build:

1. The initial Verdandi frontend (lexer, parser, type checker, linearity verifier) and reference interpreter (`R1-02`, `R1-03`).
2. The Laeradr ISA codec/validator, tiled chip simulator, and cross-platform hardware simulator workbench (`R2-02`, `R2-04`, `R3-03`) simulating video/display, keyboard, mouse, accelerometers, local multi-instance virtual networking, and real multi-machine IP networking.
3. Differential verification harnesses, virtual IP testbeds, and separate-tree `1x -> 8x` scaling benchmarks (`R0-03`, `R2-05`, `R3-05`, `R4-05`, `R5-03`).

The long-term hardware trajectory runs from **cross-platform software simulation -> FPGA -> custom ASIC -> custom main board with peripherals**. Because the 3D rendering pipeline is also custom to Hermjoll (rather than wrapping OpenGL/Vulkan/Metal), the simulator host only needs to present a raw RGBA pixel framebuffer.

## Evaluation Criteria

1. **Authorial ergonomics & velocity:** The stack must be congenial to the project's human architect for rapid iteration on compilers, type checkers, simulators, and tooling.
2. **Compiler & language-tooling fit:** Expressive data modeling (algebraic/union-style AST and IR representations, exhaustive pattern matching), strong static typing, and fast incremental build/test cycles.
3. **Simulator performance & predictable scaling:** Ability to represent interaction-net tiles as flat value-type slot arenas with minimal or zero per-interaction heap allocations so `1x -> 8x` scaling benchmarks accurately reflect algorithmic complexity (`<= 9x` ceiling).
4. **Cross-platform desktop workbench UI & networking:** First-class Linux, macOS, and Windows desktop UI for presenting a raw RGBA framebuffer alongside simulator controls (virtual accelerometers, tile heatmaps, replay/breakpoints, network switch controls), plus built-in cross-platform IP sockets (`System.Net.Sockets`).
5. **V-model verification tooling:** First-class static analysis/linting, unit and property-based testing, near-perfect line/branch coverage measurement, and isolated `Release`-mode benchmarking.
6. **Single-toolchain simplicity:** One unified bootstrapping toolchain to minimize CI, coverage, and cross-boundary maintenance overhead.

## Options Considered

| Option | Strengths | Tradeoffs |
|---|---|---|
| **C# 15 / .NET 11 + Avalonia UI** *(selected)* | Congenial to the project author; already installed (`dotnet 11.0.100`); fast incremental builds; modern pattern matching and records for compiler/interpreter work; `struct`/`Span<T>`/`NativeMemory`/intrinsics for flat, low-allocation tile simulation; **Avalonia UI** provides true Linux/macOS/Windows desktop UI and pure managed `WriteableBitmap` RGBA framebuffer display with zero OpenGL/Vulkan/Metal dependencies; cross-platform `System.Net.Sockets` for real IP networking; strong Roslyn analyzer, testing, coverage, and allocation-tracking ecosystem. | Managed GC runtime requires disciplined value-type/arena design in the hot simulator loop so GC pauses do not skew latency or scaling measurements. |
| **C# 15 / .NET 11 + SDL3 / Dear ImGui** | Lightweight emulator/debugger chrome and raw input handling. | Immediate-mode developer aesthetic rather than native-feeling desktop workbench UI; introduces native SDL3/ImGui binding dependencies. |
| **Rust** | Algebraic enums and zero-cost memory control without GC. | Slower incremental compile times; steeper borrow-checker friction for graph-heavy prototypes; less congenial to the project author. |
| **Zig** | Explicit allocators, fast builds, C interop, zero hidden allocations. | Pre-1.0 language churn (`0.17`); lighter ergonomics for a complex dependent-type compiler; smaller UI and coverage ecosystem. |
| **Split stack (OCaml/Haskell + C/Rust/Zig)** | High compiler ergonomics paired with native simulator speed. | Doubles toolchains, CI pipelines, coverage harnesses, and serialization/FFI boundaries. |

## Decision

Adopt **C# 15 on .NET 11** (`net11.0`, `LangVersion=15`) as the unified bootstrapping implementation stack, with **Avalonia UI** for the cross-platform (**Linux, macOS, Windows**) hardware simulator workbench.

### Concrete Tooling & Engineering Baseline (`R0-03` & `R3-03`)

- **SDK & Runtime:** `.NET 11` (`11.0.100`, pinned via `global.json` with `rollForward: latestFeature`).
- **Workspace & Project Layout:** Unified `.slnx` / `Directory.Build.props` solution with strict compiler and Roslyn analyzer settings (`Nullable=enable`, `TreatWarningsAsErrors=true`, `AnalysisLevel=latest-all`, `EnforceCodeStyleInBuild=true`).
- **Headless Core vs. Avalonia Workbench Split:** Keep the Laeradr chip simulator (`R2-04`), peripheral models (`R3-03`), and networking stack (`R3-04`) strictly headless and UI-free so CI, differential tests (`R2-05`), and multi-node cluster suites (`R3-05`, `R4-05`) run identically on every platform.
- **Custom 3D & Pure Managed Framebuffer Presentation:** Hermjoll's 3D rendering is custom to the Hermjoll system (no OpenGL/Vulkan/Metal host APIs). The Avalonia workbench presents the simulated display as a pure managed RGBA framebuffer (`WriteableBitmap`) alongside dockable controls for keyboard/mouse capture, virtual 3-axis accelerometers, live tile heatmaps, replay/breakpoints, and network topology.
- **Dual-Mode Networking:** Behind a single virtual NIC interface, support both (1) a **simulated local virtual switch** for testing multiple Hermjoll instances on the same machine (with deterministic fault injection: latency, loss, partitions) and (2) **real cross-platform IP networking** via `System.Net.Sockets` for testing across multiple physical machines.
- **Testing & Coverage:** Standard unit/integration tests + property-based testing, with line and branch coverage enforced via `coverlet`.
- **Separate-Tree `1x -> 8x` Scaling Benchmarks:** Isolated benchmark projects under `benchmarks/` built in `Release` configuration, measuring both thread-CPU work and allocations (`GC.GetAllocatedBytesForCurrentThread()`) against the `<= 9x` scaling ceiling.
- **Hot-Path Simulator Discipline:** Represent Laeradr tile SRAM, node slots, free-slot stacks, and active-pair queues using contiguous value-type arrays (`struct[]`, `Span<T>`, `Memory<T>`, or `NativeMemory`) to avoid per-interaction heap allocations and mirror the eventual hardware layout.

## Self-Hosting & Hardware Evolution Path

1. **Bootstrap Phase (`R1-02`, `R1-03`):** Implement the initial Verdandi frontend and reference interpreter in C# 15 / .NET 11.
2. **Early Self-Hosting (`R1-03` -> `R2-03` onward):** Begin self-hosting Verdandi components **as soon as a functioning Verdandi interpreter exists** (`R1-03`). The Verdandi-to-Laeradr compiler (`R2-03`) and subsequent language tooling can transition to Verdandi itself once the interpreter provides a reliable bootstrap execution environment.
3. **OS, Custom 3D & UX in Verdandi (`R4`–`R5`):** Write HermjollOS (`R4-02`–`R4-04`) and the custom 3D spatial workspace renderer/UX (`R5-02`) in Verdandi targeting the Laeradr ISA once differential verification (`R2-05`) proves the compiler and chip simulator agree with the reference interpreter.
4. **Hardware Progression (beyond initial software rings):**
   - **Stage 1 (Current Plan):** Cross-platform C# 15 / .NET 11 + Avalonia Laeradr chip & peripheral simulator (`R2-04`, `R3-03`) supporting video framebuffer, keyboard, mouse, virtual accelerometers, simulated local multi-instance networking, and real multi-machine IP networking.
   - **Stage 2 (FPGA):** Synthesizable HDL/RTL implementation of Laeradr tiles and interconnect validated against the same ISA binary format (`R2-02`) and differential test corpus (`R2-05`).
   - **Stage 3 (Custom Silicon & Board):** Custom Laeradr ASIC and custom main board with physical screen, keyboard, mouse, accelerometer, and IP networking peripherals conforming to the hardware interface specs (`R3-01`).

## Consequences & Mitigations

- **Positive:** High author productivity, a single cohesive cross-platform toolchain (`dotnet` + Avalonia), zero OpenGL/Vulkan/Metal driver complexity, and seamless testing from single-machine multi-instance virtual networks to real multi-machine LAN/IP setups.
- **Risk — GC interference in chip simulator & scaling benchmarks:** Mitigated by requiring flat value-type arenas, zero-allocation hot loops, and allocation assertions in the separate-tree `1x -> 8x` benchmark harness (`R0-03`).
- **Risk — Software-simulated 3D framerate before FPGA/ASIC:** Mitigated by designing a clean custom display/rasterizer edge-tile interface in `R3-01` that can run either cycle-accurately in Laeradr or via a fast host-C# software implementation of the exact same custom rasterizer, still outputting a plain RGBA framebuffer to Avalonia.
- **Risk — Simulator-to-FPGA drift:** Mitigated by keeping the Laeradr ISA (`R2-01`, `R2-02`) and hardware device contracts (`R3-01`) strictly specified in `docs/Specs/` and verified by differential tests (`R2-05`) that can later drive RTL/FPGA co-simulation.
