---
id: ADR-001
title: Bootstrapping Implementation Stack
status: Accepted
date: 2026-12-01
dag_item: R0-01
tags:
  - adr
  - bootstrapping
  - tooling
---

# ADR-001: Bootstrapping Implementation Stack

Related: [[The Hermjoll Project]] · [[plan_dag]] · [[Specs/Verdandi]] · [[Specs/Laeradr]] · [[Specs/HermjollOS]]

## Context

The Hermjoll Project spans a novel programming language ([[Specs/Verdandi]]), a tiled interaction-net processor ([[Specs/Laeradr]]), simulated hardware peripherals and IP-based content-addressed networking, and a capability-based operating system with 3D spatial workspaces ([[Specs/HermjollOS]]).

Before Verdandi can self-host and before Laeradr exists in silicon, we need a **bootstrapping implementation stack** running on the primary development machine (Debian Linux) to build:

1. The initial Verdandi frontend (lexer, parser, type checker, linearity verifier) and reference interpreter (`R1-02`, `R1-03`).
2. The Laeradr ISA codec/validator, tiled chip simulator, and simulated hardware peripherals (`R2-02`, `R2-04`, `R3-03`).
3. Differential verification harnesses, virtual IP testbeds, and separate-tree `1x -> 8x` scaling benchmarks (`R0-03`, `R2-05`, `R3-05`, `R4-05`, `R5-03`).

The long-term hardware trajectory runs from **software simulation -> FPGA -> custom ASIC -> custom main board with peripherals**. Cross-platform portability for the host bootstrapping tools is explicitly **not** required; Debian Linux is the target host environment.

## Evaluation Criteria

1. **Authorial ergonomics & velocity:** The stack must be congenial to the project's human architect for rapid iteration on compilers, type checkers, simulators, and tooling.
2. **Compiler & language-tooling fit:** Expressive data modeling (algebraic/union-style AST and IR representations, exhaustive pattern matching), strong static typing, and fast incremental build/test cycles.
3. **Simulator performance & predictable scaling:** Ability to represent interaction-net tiles as flat value-type slot arenas with minimal or zero per-interaction heap allocations so `1x -> 8x` scaling benchmarks accurately reflect algorithmic complexity (`<= 9x` ceiling).
4. **Linux peripheral & graphics interop:** Clean, low-overhead interop with Debian Linux system libraries for display/3D preview, keyboard/mouse input, and virtual/host IP networking.
5. **V-model verification tooling:** First-class static analysis/linting, unit and property-based testing, near-perfect line/branch coverage measurement, and isolated `Release`-mode benchmarking.
6. **Single-toolchain simplicity:** One unified bootstrapping toolchain to minimize CI, coverage, and cross-boundary maintenance overhead.

## Options Considered

| Option | Strengths | Tradeoffs |
|---|---|---|
| **C# 15 / .NET 11** *(selected)* | Congenial to the project author; already installed (`dotnet 11.0.100`); fast incremental builds; modern pattern matching and records for compiler/interpreter work; `struct`/`Span<T>`/`NativeMemory`/intrinsics for flat, low-allocation tile simulation; strong Roslyn analyzer, testing, coverage, and allocation-tracking ecosystem; clean Linux P/Invoke (`LibraryImport`) for graphics/input/networking. | Managed GC runtime requires disciplined value-type/arena design in the hot simulator loop so GC pauses do not skew latency or scaling measurements. |
| **Rust** | Algebraic enums and zero-cost memory control without GC; strong graphics (`wgpu`) and systems ecosystem. | Slower incremental compile times; steeper borrow-checker friction for graph-heavy prototypes; less congenial to the project author. |
| **Zig** | Explicit allocators, fast builds, C interop, zero hidden allocations. | Pre-1.0 language churn (`0.17`); lighter ergonomics for a complex dependent-type compiler; smaller coverage and graphics ecosystem. |
| **Split stack (OCaml/Haskell + C/Rust/Zig)** | High compiler ergonomics paired with native simulator speed. | Doubles toolchains, CI pipelines, coverage harnesses, and serialization/FFI boundaries. |
| **C++23** | Maximum hardware-adjacent control and mature graphics/HDL-adjacent tooling. | Weak safety and package/build ergonomics; verbose compiler/AST development. |

## Decision

Adopt **C# 15 on .NET 11** (`net11.0`, `LangVersion=15`) as the unified bootstrapping implementation stack on **Debian Linux** (`linux-x64`).

### Concrete Tooling & Engineering Baseline (to be wired in `R0-03`)

- **SDK & Runtime:** `.NET 11` (`11.0.100`, pinned via `global.json` with `rollForward: latestFeature`).
- **Workspace & Project Layout:** Unified `.slnx` / `Directory.Build.props` solution with strict compiler and Roslyn analyzer settings (`Nullable=enable`, `TreatWarningsAsErrors=true`, `AnalysisLevel=latest-all`, `EnforceCodeStyleInBuild=true`).
- **Testing & Coverage:** Standard unit/integration tests + property-based testing (e.g., `CsCheck` / `FsCheck`), with line and branch coverage enforced via `Microsoft.Testing.Platform` / `coverlet`.
- **Separate-Tree `1x -> 8x` Scaling Benchmarks:** Isolated benchmark projects under `benchmarks/` built in `Release` configuration, measuring both wall/CPU work and allocations (`GC.GetAllocatedBytesForCurrentThread()`) against the `<= 9x` scaling ceiling.
- **Hot-Path Simulator Discipline:** Represent Laeradr tile SRAM, node slots, free-slot stacks, and active-pair queues using contiguous value-type arrays (`struct[]`, `Span<T>`, `Memory<T>`, or `NativeMemory`) to avoid per-interaction heap allocations and mirror the eventual hardware layout.
- **Debian Linux Peripheral & Graphics Interop:** Use source-generated `[LibraryImport]` bindings (e.g., SDL3 / Vulkan / OpenGL / Linux sockets) without cross-platform abstraction overhead.

## Self-Hosting & Hardware Evolution Path

1. **Bootstrap Phase (`R1-02`, `R1-03`):** Implement the initial Verdandi frontend and reference interpreter in C# 15 / .NET 11.
2. **Early Self-Hosting (`R1-03` -> `R2-03` onward):** Begin self-hosting Verdandi components **as soon as a functioning Verdandi interpreter exists** (`R1-03`). The Verdandi-to-Laeradr compiler (`R2-03`) and subsequent language tooling can transition to Verdandi itself once the interpreter provides a reliable bootstrap execution environment.
3. **OS & UX in Verdandi (`R4`–`R5`):** Write HermjollOS (`R4-02`–`R4-04`) and the 3D spatial workspace UX (`R5-02`) in Verdandi targeting the Laeradr ISA once differential verification (`R2-05`) proves the compiler and chip simulator agree with the reference interpreter.
4. **Hardware Progression (beyond initial software rings):**
   - **Stage 1 (Current Plan):** C# 15 / .NET 11 Laeradr chip simulator + simulated Debian-hosted peripherals (`R2-04`, `R3-03`).
   - **Stage 2 (FPGA):** Synthesizable HDL/RTL implementation of Laeradr tiles and interconnect validated against the same ISA binary format (`R2-02`) and differential test corpus (`R2-05`).
   - **Stage 3 (Custom Silicon & Board):** Custom Laeradr ASIC and custom main board with physical screen, keyboard, mouse, and IP networking peripherals conforming to the hardware interface specs (`R3-01`).

## Consequences & Mitigations

- **Positive:** High author productivity, a single cohesive toolchain (`dotnet`), fast edit-build-test loops, and immediate readiness on the existing Debian development machine.
- **Risk — GC interference in chip simulator & scaling benchmarks:** Mitigated by requiring flat value-type arenas, zero-allocation hot loops, and allocation assertions in the separate-tree `1x -> 8x` benchmark harness (`R0-03`).
- **Risk — Early self-hosting bootstrap friction:** Starting self-hosting right after `R1-03` means the reference interpreter must be deterministic, well-tested, and fast enough to run compiler passes; `R1-03`'s conformance suite and scaling benchmarks explicitly guard this.
- **Risk — Simulator-to-FPGA drift:** Mitigated by keeping the Laeradr ISA (`R2-01`, `R2-02`) and hardware device contracts (`R3-01`) strictly specified in `docs/Specs/` and verified by differential tests (`R2-05`) that can later drive RTL/FPGA co-simulation.
