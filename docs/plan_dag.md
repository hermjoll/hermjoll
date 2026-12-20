# Hermjoll Project Implementation Plan DAG

Tentative three-level development plan for the Hermjoll computing system
(Verdandi language, Laeradr tiled interaction-net processor, simulated hardware
and content-addressed networking, HermjollOS capability microkernel, 3D spatial
UX, desktop experience polish, and full self-hosting on Laeradr silicon),
organized into strictly nested architectural rings (`R0`–`R7`).

Design decisions are intentionally deferred into explicit specification and ADR
tasks whose outputs live in the Obsidian vault under `docs/Specs/` so humans
can read and navigate the evolving architecture directly.

Current wave: Wave 34 Ready — `R8-10` Sealed (`Done`, `48/51` Milestones Done; `R8-11` Ready)

## Status

### Wave 34 Ready — `R8-10` Sealed (`Done`, `48/51` Milestones Done; `R8-11` Ready)

- **Sealed (`R8-10`):** Implemented interactive half-height **`System`** (`Personas | Network | Machine` + multi-Persona balances/filters/default-creation/partial & full `Lock`/fail-closed Argon2id `U3` drag-to-add/`Open System Log`) and 4-tab **`Directory`** (`Personas | Domains | Meshes | Tools` + scope filter, live search, multi-column sort, `+ New Domain` root/sub-domain/`AutoIntroPolicy`, `+ New Mesh` visibility, Tool/Mesh spawn, typed DnD, and `Note` column) in `os-native/apps/Hermjoll.Native.Apps/Sources/app_system_directory.vrd` (`AllowExternLasm: false`), `ux_input_router.vrd`, `ux_h3dc_compositor.vrd`, and `os_runtime.vrd` (switched default unlocked Gallery to Option C 4-compartment layout + `"HGAL"` v2 + `8192`-byte volatile zeroization; zero C# OS logic changes). Passed 2-pass independent V-model security audit (`auditor-r8-10`, `APPROVED, 0 remaining defects`), `dotnet format --verify-no-changes` (`exit 0`), full Release build (`0` warnings/errors), **`830/830`** tests across all `24` assemblies (`25/25` Native UX, `50/50` Peripherals, `13/13` Acceptance including Gate 12), `3/3` `Hermjoll.Native.Ux.Benchmarks` PASS `<= 9.0x` (`7.67x`/`7.36x`, `3.82x`/`5.25x`, `8.29x`/`7.64x`), visually verified `1920×1080` live `16×16` chip render, and freshly rebuilt `./hermjoll-os.hnbi` + `./hermjoll-os.trust`.
- **Ready Next (`R8-11`):** Native full-height `Documentation` (Hypertext Mesh + left-gutter paragraph annotations + `TransientOverlayCap` Guided Tour), `Contacts` (tags, threaded message tree, multi-Persona composer, `Offline Passphrase` & `Unintroduced` views), and orthogonally persisted private `Annotations`.

## Rings

| Ring | Title |
|---|---|
| R0 | Foundation, Stack Decision & Vault Structure |
| R1 | Verdandi Language & Reference Interpreter |
| R2 | Laeradr ISA, Compiler & Chip Simulator |
| R3 | Hardware Interfaces, Networking & Content Caching |
| R4 | HermjollOS Capability Microkernel & Persistence |
| R5 | HermjollOS 3D UX & Full-Stack System |
| R6 | Desktop Experience & Visual Polish |
| R7 | Native Self-Hosted HermjollOS on Laeradr ChipSimulator |
| R8 | UX Refinements & Native Polish |

## Items by level

| Level | Id | Title | Size | Hard | Needs | Files |
|---|---|---|---|---|---|---|
| 0 | R0-01 | Done: Decide bootstrapping implementation stack and tooling ADR | S | no | none | `docs/Specs/Decisions/bootstrapping-stack.md` |
| 0 | R0-02 | Done: Establish Obsidian vault architecture index and spec conventions | S | no | none | `README.md`, `AGENTS.md`, `docs/The Hermjoll Project.md`, `docs/Specs/README.md`, `docs/Specs/Verdandi.md`, `docs/Specs/Laeradr.md`, `docs/Specs/HermjollOS.md` |
| 1 | R0-03 | Done: Initialize bootstrapping workspace, CI, lint, and 1x->8x scaling harness | M | no | R0-01 | `global.json`, `Directory.Build.props`, `Directory.Packages.props`, `.editorconfig`, `Hermjoll.slnx`, `tooling/`, `.github/workflows/`, `benchmarks/harness/` |
| 1 | R1-01 | Done: Design Verdandi language syntax, type system, linearity, and effect semantics | L | yes | R0-02 | `docs/Specs/Verdandi/` |
| 2 | R1-02 | Done: Build Verdandi frontend: lexer, parser, type checker, and linearity verifier | L | yes | R0-03, R1-01 | `verdandi/frontend/`, `benchmarks/verdandi-frontend/` |
| 2 | R2-01 | Done: Design Laeradr interaction-net action nodes, reduction rules, ISA, and tile model | L | yes | R1-01 | `docs/Specs/Laeradr/` |
| 3 | R1-03 | Done: Build Verdandi reference interpreter/simulator and conformance suite | L | yes | R1-02 | `verdandi/interpreter/`, `benchmarks/verdandi-interpreter/` |
| 3 | R2-02 | Done: Build Laeradr ISA binary codec, assembler/disassembler, and net validator | M | no | R1-02, R2-01 | `laeradr/isa/`, `benchmarks/laeradr-isa/` |
| 3 | R3-01 | Done: Design hardware interfaces for custom display, keyboard, mouse, 6-axis IMU, and networking | M | no | R2-01 | `docs/Specs/Hardware/` |
| 3 | R3-02 | Done: Design FLIP-inspired networking protocol and content-addressed caching architecture | L | yes | R2-01 | `docs/Specs/Network/` |
| 4 | R2-03 | Done: Build Verdandi-to-Laeradr compiler: linearization, region partitioning, and ISA codegen | L | yes | R1-03, R2-02 | `verdandi/compiler/`, `benchmarks/verdandi-compiler/` |
| 4 | R2-04 | Done: Build Laeradr tiled chip simulator with interconnect, spilling, and replay | L | yes | R2-02 | `laeradr/simulator/`, `benchmarks/laeradr-simulator/` |
| 4 | R3-04 | Done: Build prototype IP networking and content-addressed caching engine | L | yes | R2-02, R3-02 | `network/cache-engine/`, `benchmarks/network-cache/` |
| 4 | R3-06 | Done: Design Audio DSP edge-tile peripheral (multi-stream input/output mixing and programmatic UI buffer/stream access) | M | no | R3-01 | `docs/Specs/Hardware/audio-dsp-interface.md` |
| 4 | R4-01 | Done: Design HermjollOS capability microkernel, transparent caching hierarchy, identity, and micropayments | L | yes | R3-01, R3-02 | `docs/Specs/HermjollOS/` |
| 5 | R2-05 | Done: Differential verification: Verdandi interpreter vs compiled ISA programs on chip simulator | M | yes | R2-03, R2-04 | `tests/differential/`, `benchmarks/end-to-end-sim/` |
| 5 | R3-03 | Done: Build cross-platform Avalonia simulator workbench and simulated peripherals (display, input, 6-axis IMU, dual-mode NIC) | M | no | R2-04, R3-01 | `laeradr/peripherals/`, `benchmarks/laeradr-peripherals/` |
| 5 | R5-01 | Done: Design HermjollOS UX, 3D spatial workspace model, and interaction semantics | L | yes | R4-01 | `docs/Specs/UX/` |
| 6 | R3-05 | Done: Integrate simulated NIC with content-addressed network caching and hardware I/O suite | M | no | R2-05, R3-03, R3-04 | `tests/hardware-network/`, `benchmarks/hardware-network/` |
| 6 | R3-07 | Done: Build simulated Audio DSP peripheral, multi-stream mixer, and programmatic UI audio stream tap | M | no | R3-03, R3-06 | `laeradr/peripherals/audio/`, `benchmarks/laeradr-audio/` |
| 7 | R4-02 | Done: Build HermjollOS capability microkernel and isolated execution runtime | L | yes | R3-05, R4-01 | `os/microkernel/`, `benchmarks/os-microkernel/` |
| 8 | R4-03 | Done: Build transparent caching and orthogonal persistence manager (network->disk->memory->chip) | L | yes | R4-02 | `os/persistence/`, `benchmarks/os-persistence/` |
| 8 | R4-04 | Done: Build identity management and micropayment capability services | M | yes | R4-02 | `os/identity-payments/`, `benchmarks/os-identity-payments/` |
| 9 | R4-05 | Done: End-to-end headless HermjollOS integration, security invariant, and fault-recovery suite | M | yes | R3-07, R4-03, R4-04 | `tests/os-integration/`, `benchmarks/os-integration/` |
| 10 | R5-02 | Done: Build HermjollOS 3D spatial workspace compositor, input router, and interactive shell | L | yes | R4-05, R5-01 | `os/ux-shell/`, `benchmarks/os-ux-shell/` |
| 11 | R5-03 | Done: Full-stack Hermjoll system showcase, acceptance suite, and Obsidian architecture guide | M | no | R5-02 | `tests/system-acceptance/`, `docs/Specs/Architecture-Overview.md` |
| 12 | R6-01 | Done: Atelier visual polish: rounded corners, drop shadows, antialiased/mipmapped H3DC rasterizer, and Bidi numeric fix | L | yes | R5-03 | `os/ux-shell/Hermjoll.OS.UxShell/Renderer/`, `os/ux-shell/Hermjoll.OS.UxShell.Tests/` |
| 12 | R6-02 | Done: Gallery camera zoom, readable focus-centered framing, interactive 3D compartment controls, and Persona Picker state | M | no | R5-03 | `os/ux-shell/Hermjoll.OS.UxShell/Scene/`, `os/ux-shell/Hermjoll.OS.UxShell/Input/`, `os/ux-shell/Hermjoll.OS.UxShell/Shell/` |
| 13 | R6-03 | Done: Desktop launcher wiring: dynamic Avalonia viewport resize, middle-drag rotate / wheel zoom, three-tier identity, Persona Picker, and live Chip execution | L | yes | R6-01, R6-02 | `os/desktop/Hermjoll.OS.Host/`, `os/desktop/Hermjoll.Desktop/` |
| 14 | R6-04 | Done: R6 desktop visual, interaction, identity, and 1x->8x scaling verification gate | M | no | R6-03 | `os/desktop/Hermjoll.OS.Host.Tests/`, `benchmarks/os-ux-shell/` |
| 15 | R7-01 | Done: Design native self-hosted HermjollOS architecture: TCB IR/Verdandi split, scaled Laeradr mesh profile, and thin Avalonia wrapper contract | L | yes | R6-04 | `docs/Specs/Decisions/native-self-hosted-os.md`, `docs/Specs/HermjollOS/native-boot-and-tcb.md` |
| 16 | R7-02 | Done: Scale Laeradr ChipSimulator (8x8/16x16+ mesh), parallel tile stepping, and raw storage/crypto edge-tile peripherals | L | yes | R7-01 | `laeradr/simulator/scaled/`, `laeradr/peripherals/storage/`, `benchmarks/laeradr-scaled-sim/` |
| 16 | R7-03 | Done: Extend Verdandi compiler, multi-module .lbc linking, and native Verdandi systems stdlib for OS implementation | L | yes | R7-01 | `verdandi/stdlib/`, `verdandi/compiler/linking/`, `benchmarks/verdandi-stdlib/` |
| 17 | R7-04 | Done: Implement native TCB (raw .lasm IR / Verdandi) and capability microkernel running on Laeradr tiles | L | yes | R7-02, R7-03 | `os-native/tcb/`, `os-native/microkernel/`, `benchmarks/os-native-kernel/` |
| 18 | R7-05 | Done: Implement native FLIP networking, content-addressed HJOB cache, and T0-T3 orthogonal persistence in Verdandi | L | yes | R7-04 | `os-native/network/`, `os-native/persistence/`, `benchmarks/os-native-net-persist/` |
| 18 | R7-06 | Done: Implement native three-tier cryptographic identity, Argon2id Vault Gate, and micro-Joule micropayments in Verdandi | L | yes | R7-04 | `os-native/identity/`, `os-native/payments/`, `benchmarks/os-native-idpay/` |
| 19 | R7-07 | Done: Implement native 3D Gallery compositor, HVGF Noto typography, input router, and core shell apps in Verdandi | L | yes | R7-05, R7-06 | `os-native/ux-shell/`, `os-native/apps/`, `benchmarks/os-native-ux/` |
| 20 | R7-08 | Done: Thin Avalonia hardware-only host wrapper, signed native OS boot image, and full-stack on-chip acceptance gate | L | yes | R7-07 | `os-native/boot-image/`, `os/desktop/Hermjoll.NativeDesktop/`, `tests/native-os-acceptance/` |
| 21 | R8-01 | Done: Design zero-default-user Login/Lock screen UX flows (persona creation and existing-persona login) with mockups and spec | M | no | R7-08 | `docs/Specs/UX/login-and-lock-screen.md`, `docs/Specs/UX/capability-and-identity-ux.md` |
| 22 | R8-02 | Done: Implement zero-default-user Login/Lock screen, persona creation, and multi-persona login natively in Verdandi | L | yes | R8-01 | `os-native/identity/`, `os-native/ux-shell/`, `os-native/apps/`, `os-native/boot-image/`, `tests/native-os-acceptance/` |
| 23 | R8-03 | Done: Update UX principles (U3 pending-operation input lock), Login/Gallery Lock spec, and 16x16/1920x1080/UDP host defaults | S | no | R8-02 | `docs/Specs/UX/ux-principles.md`, `docs/Specs/UX/login-and-lock-screen.md`, `docs/Specs/Decisions/native-self-hosted-os.md`, `docs/Specs/HermjollOS/native-boot-and-tcb.md` |
| 24 | R8-04 | Done: Update NativeDesktop host defaults (16x16 mesh, 1920x1080 viewport, full mixed-case HID) and live multi-instance UDP LAN auto-discovery | M | no | R8-03 | `os/desktop/Hermjoll.NativeDesktop/`, `laeradr/peripherals/Laeradr.Peripherals/Nic/` |
| 24 | R8-05 | Done: Implement native lowercase typography, U3 busy-disabled submit controls, Primary Gallery Lock button, and autonomous FLIP peer discovery in Verdandi | L | yes | R8-03 | `os-native/ux-shell/`, `os-native/boot-image/` |
| 25 | R8-06 | Done: Verify live 2-instance UDP mesh discovery/Contacts, mixed-case text, U3 busy-lock, Gallery Lock button, 16x16 & 1920x1080, and 1x->8x scaling | M | no | R8-04, R8-05 | `tests/native-os-acceptance/`, `benchmarks/os-native-ux/` |
| 26 | R8-07 | Done: Upgrade native typography to true proportional Noto Sans HVGF + Noto Sans Mono SDF atlases and bilinear H3DC SDF rasterization | L | yes | R8-06 | `laeradr/peripherals/Laeradr.Peripherals/Display/`, `laeradr/peripherals/Laeradr.Peripherals.Tests/`, `os-native/boot-image/`, `os-native/ux-shell/`, `tests/native-os-acceptance/`, `benchmarks/os-native-ux/` |
| 27 | R8-08 | Done: Specify default Initial Gallery layout (Option C High-Density Drafting Atelier), 4 core compartments, 4-tab Directory, and universal private Annotations | S | no | R8-07 | `docs/Specs/UX/initial-gallery-compartments.md`, `docs/Specs/UX/assets/initial-gallery-option-c-mockup.jpg`, `docs/Specs/UX/README.md`, `docs/Specs/UX/spatial-workspaces.md`, `docs/Specs/UX/ux-principles.md` |
| 28 | R8-09 | Done: Implement native row_span 1..2 3-column Gallery grid, Option C High-Density Atelier typography/chrome, Layer-2 Annotation sheet, Notification Drawer, and typed drag-and-drop router | L | yes | R8-08 | `os-native/ux-shell/`, `laeradr/peripherals/Laeradr.Peripherals/Display/` |
| 29 | R8-10 | Done: Implement native half-height System (Personas/Network/Machine + drag-to-unlock) and 4-tab Directory (Personas/Domains/Meshes/Tools + create/spawn) compartments | L | yes | R8-09 | `os-native/apps/`, `os-native/ux-shell/`, `os-native/boot-image/` |
| 30 | R8-11 | Implement native full-height Documentation (Hypertext Mesh + Guided Tour), Contacts (tags, message tree, multi-Persona compose, Offline Passphrase & Unintroduced), and persistent private Annotations | L | yes | R8-10 | `os-native/apps/`, `os-native/ux-shell/`, `os-native/boot-image/` |
| 31 | R8-12 | Verify Initial Gallery compartments, multi-instance intro/offline-passphrase, persistent annotations, zero-C#-OS-logic Gate 1, 1x->8x scaling, and fresh boot image | M | no | R8-11 | `tests/native-os-acceptance/`, `benchmarks/os-native-ux/` |
| 32 | R8-13 | Implement WAN NAT traversal (--relay, EndpointObserve, UDP hole-punching, zero-trust encrypted RelayForward) and minimal headless FLIP relay/seed server | L | yes | R8-12 | `laeradr/peripherals/Laeradr.Peripherals/Nic/`, `os/desktop/Hermjoll.NativeDesktop/`, `os/relay/`, `os-native/network/`, `os-native/boot-image/`, `tests/native-os-acceptance/` |

## Module sub-DAGs

| Parent | Id | Title | Needs | Files |
|---|---|---|---|---|
| R0-01 | criteria | Done: Define bootstrapping evaluation criteria (perf, ergonomics, FFI, portability, test/bench tooling) | none | `docs/Specs/Decisions/bootstrapping-stack.md` |
| R0-01 | options | Done: Compare candidate implementation stacks against Hermjoll simulator and compiler needs | criteria | `docs/Specs/Decisions/bootstrapping-stack.md` |
| R0-01 | decision | Done: Record final bootstrapping stack ADR and migration path toward self-hosting | options | `docs/Specs/Decisions/bootstrapping-stack.md` |
| R0-02 | conventions | Done: Define Obsidian vault structure, ADR template, and spec status metadata | none | `docs/Specs/README.md` |
| R0-02 | mocs | Done: Create component Maps of Content for Verdandi, Laeradr, and HermjollOS | conventions | `docs/Specs/Verdandi.md`, `docs/Specs/Laeradr.md`, `docs/Specs/HermjollOS.md` |
| R0-02 | hub | Done: Link root project overview, README, and AGENTS guide to specs and live plan DAG | mocs | `README.md`, `AGENTS.md`, `docs/The Hermjoll Project.md` |
| R0-03 | layout | Done: Create stack-appropriate workspace manifest and module directory layout | none | `global.json`, `Directory.Build.props`, `Directory.Packages.props`, `.editorconfig`, `Hermjoll.slnx`, `tooling/` |
| R0-03 | ci | Done: Configure automated build, strict lint, formatting, and coverage CI checks | layout | `.github/workflows/` |
| R0-03 | bench-harness | Done: Build separate-tree 1x->8x scaling benchmark runner and ceiling validator | layout | `benchmarks/harness/` |
| R1-01 | syntax | Done: Decide Wirthian surface syntax, lexical grammar, and module structure | none | `docs/Specs/Verdandi/syntax.md` |
| R1-01 | types | Done: Decide dependent generics, union/intersection types, and interface polymorphism | syntax | `docs/Specs/Verdandi/type-system.md` |
| R1-01 | linearity | Done: Decide linearity/ownership model, duplication/erasure rules, and mutation semantics | types | `docs/Specs/Verdandi/linearity-and-memory.md` |
| R1-01 | effects | Done: Decide algebraic effects, IO capabilities, and concurrency/determinism semantics | linearity | `docs/Specs/Verdandi/effects-and-concurrency.md` |
| R1-01 | semantics-review | Done: Cross-check formal semantics, core examples, and edge cases in Obsidian spec | effects | `docs/Specs/Verdandi/README.md` |
| R1-02 | lexer | Done: Implement Verdandi lexer with spans and diagnostics | none | `verdandi/frontend/lexer/` |
| R1-02 | parser | Done: Implement Verdandi parser and lossless/typed AST | lexer | `verdandi/frontend/parser/` |
| R1-02 | resolver | Done: Implement name resolution, modules, and interface dispatch tables | parser | `verdandi/frontend/resolver/` |
| R1-02 | typecheck | Done: Implement dependent generic, union/intersection, and effect type checker | resolver | `verdandi/frontend/typecheck/` |
| R1-02 | linearity-check | Done: Implement linearity verifier and explicit copy/drop lowering checks | typecheck | `verdandi/frontend/linearity/` |
| R1-02 | frontend-bench | Done: Verify frontend unit/property coverage and 1x->8x scaling benchmarks | linearity-check | `benchmarks/verdandi-frontend/` |
| R1-03 | ir | Done: Define high-level semantic IR for reference evaluation | none | `verdandi/interpreter/ir/` |
| R1-03 | eval | Done: Implement deterministic reduction and algebraic-effect handler evaluator | ir | `verdandi/interpreter/eval/` |
| R1-03 | trace | Done: Add execution tracing, determinism checks, and interactive REPL/CLI runner | eval | `verdandi/interpreter/cli/` |
| R1-03 | conformance | Done: Build Verdandi language conformance suite and 1x->8x scaling benchmarks | trace | `verdandi/interpreter/tests/`, `benchmarks/verdandi-interpreter/` |
| R2-01 | net-model | Done: Decide interaction-net calculus, port model, and native value payloads | none | `docs/Specs/Laeradr/interaction-net-model.md` |
| R2-01 | action-nodes | Done: Decide action-node catalog, interaction rule table, and non-confluent primitives | net-model | `docs/Specs/Laeradr/action-nodes-and-rules.md` |
| R2-01 | isa-encoding | Done: Decide binary ISA encoding, net templates, and executable container format | action-nodes | `docs/Specs/Laeradr/isa-encoding.md` |
| R2-01 | tile-arch | Done: Decide tile pipeline, local memory/spilling, region partitioning, and interconnect model | action-nodes | `docs/Specs/Laeradr/tile-and-interconnect.md` |
| R2-01 | debug-spec | Done: Decide replay recording, profiling counters, and hardware-facing I/O boundary | isa-encoding, tile-arch | `docs/Specs/Laeradr/observability-and-io.md` |
| R2-02 | binary-codec | Done: Implement Laeradr ISA binary encoder and decoder | none | `laeradr/isa/codec/` |
| R2-02 | asm | Done: Implement human-readable textual net/ISA assembler and disassembler | binary-codec | `laeradr/isa/asm/` |
| R2-02 | validator | Done: Implement structural, linearity, and rule-table ISA binary validator | binary-codec | `laeradr/isa/validator/` |
| R2-02 | isa-bench | Done: Verify ISA codec/validator round-trip coverage and 1x->8x scaling benchmarks | asm, validator | `benchmarks/laeradr-isa/` |
| R2-03 | linearize | Done: Lower checked Verdandi AST to linear interaction-net intermediate graph | none | `verdandi/compiler/linearize/` |
| R2-03 | regions | Done: Implement region/seam discovery, cost estimation, and placement hints | linearize | `verdandi/compiler/regions/` |
| R2-03 | codegen | Done: Emit validated Laeradr net templates, rule tables, and executable binaries | regions | `verdandi/compiler/codegen/` |
| R2-03 | compiler-bench | Done: Verify compiler invariant tests and 1x->8x scaling benchmarks | codegen | `benchmarks/verdandi-compiler/` |
| R2-04 | tile-core | Done: Implement single-tile node memory, free-slot allocator, and rewrite pipeline | none | `laeradr/simulator/tile/` |
| R2-04 | memory-spill | Done: Implement region headers, cluster/off-chip spilling, and proxy addressing | tile-core | `laeradr/simulator/memory/` |
| R2-04 | interconnect | Done: Implement multi-tile mesh messaging, splitting, stealing, and merging scheduler | memory-spill | `laeradr/simulator/interconnect/` |
| R2-04 | replay-prof | Done: Implement deterministic replay logging, breakpoints, and cycle/region profiler | interconnect | `laeradr/simulator/observability/` |
| R2-04 | sim-bench | Done: Verify multi-tile confluence tests and 1x->8x scaling benchmarks | replay-prof | `benchmarks/laeradr-simulator/` |
| R2-05 | harness | Done: Build differential runner comparing Verdandi interpreter vs Laeradr simulator | none | `tests/differential/harness/` |
| R2-05 | corpus | Done: Author cross-cutting Verdandi benchmark and edge-case program corpus | harness | `tests/differential/corpus/` |
| R2-05 | multi-tile-check | Done: Verify 1-tile vs N-tile determinism and end-to-end 1x->8x scaling | corpus | `tests/differential/determinism/`, `benchmarks/end-to-end-sim/` |
| R3-01 | io-cap-model | Done: Decide how device capabilities bind to chip I/O tiles and effect handlers | none | `docs/Specs/Hardware/io-capability-model.md` |
| R3-01 | display-spec | Done: Decide custom framebuffer/display edge-tile interface and timing contract (no OpenGL/Vulkan) | io-cap-model | `docs/Specs/Hardware/display-interface.md` |
| R3-01 | input-spec | Done: Decide keyboard, mouse, and 6-axis IMU event streams, focus, and latency contract | io-cap-model | `docs/Specs/Hardware/input-and-sensors.md` |
| R3-01 | nic-spec | Done: Decide network interface packet/frame queues and DMA/message contract | io-cap-model | `docs/Specs/Hardware/network-interface.md` |
| R3-02 | addressing | Done: Decide content-addressing hash scheme, chunking, and immutable object graph | none | `docs/Specs/Network/content-addressing.md` |
| R3-02 | ip-protocol | Done: Decide IP-based transport, peer discovery, framing, and encryption/auth | addressing | `docs/Specs/Network/ip-protocol.md` |
| R3-02 | cache-policy | Done: Decide multi-tier cache coherence, eviction, pinning, and replication semantics | ip-protocol | `docs/Specs/Network/caching-semantics.md` |
| R3-03 | display-dev | Done: Implement simulated framebuffer display peripheral and Avalonia WriteableBitmap viewport | none | `laeradr/peripherals/display/` |
| R3-03 | input-dev | Done: Implement simulated keyboard, mouse, and virtual 6-axis IMU controls and drivers | none | `laeradr/peripherals/input/` |
| R3-03 | nic-dev | Done: Implement dual-mode IP NIC peripheral (local virtual multi-instance switch + real System.Net.Sockets IP) | none | `laeradr/peripherals/nic/` |
| R3-03 | periph-bus | Done: Wire peripherals and Avalonia workbench into Laeradr simulator I/O tiles with tests and 1x->8x benchmarks | display-dev, input-dev, nic-dev | `laeradr/peripherals/bus/`, `benchmarks/laeradr-peripherals/` |
| R3-04 | content-store | Done: Implement content-addressed chunk store and Merkle graph verification | none | `network/cache-engine/store/` |
| R3-04 | transport | Done: Implement IP transport framing, peer sessions, and authenticated fetch/push | content-store | `network/cache-engine/transport/` |
| R3-04 | cache-mgr | Done: Implement tiered eviction, prefetch, and network-transparent lookup engine | transport | `network/cache-engine/cache/` |
| R3-04 | net-bench | Done: Verify network partition/corruption tests and 1x->8x scaling benchmarks | cache-mgr | `benchmarks/network-cache/` |
| R3-05 | virtual-net | Done: Build deterministic multi-node virtual IP testbed over simulated NICs | none | `tests/hardware-network/virtual-net/` |
| R3-05 | io-e2e | Done: Verify end-to-end display/input/NIC and content-addressed fetch on chip simulator | virtual-net | `tests/hardware-network/e2e/`, `benchmarks/hardware-network/` |
| R3-06 | dsp-cap-stream | Done: Decide capability-gated Audio DSP BufferCap stream model, sample formats, and clock/latency contract | none | `docs/Specs/Hardware/audio-dsp-interface.md` |
| R3-06 | dsp-mixer-graph | Done: Decide multi-input to multi-output DSP routing, gain/pan/spatial mixing graph, and deterministic replay | dsp-cap-stream | `docs/Specs/Hardware/audio-dsp-interface.md` |
| R3-06 | dsp-ui-tap | Done: Decide programmatic UI/compartment audio buffer tap, metering, and hot-plug endpoint lifecycle | dsp-mixer-graph | `docs/Specs/Hardware/audio-dsp-interface.md` |
| R3-07 | dsp-core | Done: Implement simulated Audio DSP edge-tile actor, PCM/float ring buffers, and clock-paced frame cadence | none | `laeradr/peripherals/audio/core/` |
| R3-07 | dsp-mixer | Done: Implement multi-stream audio routing/mixing graph and programmatic UI buffer/stream tap capabilities | dsp-core | `laeradr/peripherals/audio/mixer/` |
| R3-07 | dsp-bench | Done: Verify Audio DSP deterministic replay, hot-plug/capability tests, and 1x->8x scaling benchmarks | dsp-mixer | `laeradr/peripherals/audio/tests/`, `benchmarks/laeradr-audio/` |
| R4-01 | cap-model | Done: Decide object-capability representation, attenuation, delegation, and revocation | none | `docs/Specs/HermjollOS/capability-model.md` |
| R4-01 | kernel-abi | Done: Decide microkernel boot sequence, scheduling, and actor/process isolation ABI | cap-model | `docs/Specs/HermjollOS/microkernel-abi.md` |
| R4-01 | persistence-spec | Done: Decide transparent caching and orthogonal persistence across network->disk->memory->chip | kernel-abi | `docs/Specs/HermjollOS/orthogonal-persistence.md` |
| R4-01 | identity-spec | Done: Decide cryptographic identity, key management, and trust delegation model | cap-model | `docs/Specs/HermjollOS/identity.md` |
| R4-01 | payments-spec | Done: Decide micropayment protocol, resource metering, and settlement architecture | identity-spec | `docs/Specs/HermjollOS/micropayments.md` |
| R4-02 | boot | Done: Implement microkernel bootstrap, initial capability root, and device binding | none | `os/microkernel/boot/` |
| R4-02 | cap-table | Done: Implement linear/attenuated capability table and authorization verifier | boot | `os/microkernel/capabilities/` |
| R4-02 | isolation | Done: Implement isolated actor/domain lifecycle, IPC, and resource quotas | cap-table | `os/microkernel/isolation/` |
| R4-02 | kernel-bench | Done: Verify microkernel security invariants and 1x->8x scaling benchmarks | isolation | `benchmarks/os-microkernel/` |
| R4-03 | chip-mem-tier | Done: Implement chip-SRAM <-> host-memory transparent region paging and pinning | none | `os/persistence/chip-mem/` |
| R4-03 | disk-net-tier | Done: Implement memory <-> local-disk <-> IP-network content-addressed cache promotion/eviction | chip-mem-tier | `os/persistence/disk-net/` |
| R4-03 | checkpoints | Done: Implement atomic orthogonal persistence snapshots and crash-consistent recovery | disk-net-tier | `os/persistence/checkpoints/` |
| R4-03 | persist-bench | Done: Verify power-loss replay invariants and 1x->8x scaling benchmarks | checkpoints | `benchmarks/os-persistence/` |
| R4-04 | identity-svc | Done: Implement cryptographic identity store, signing capabilities, and delegation | none | `os/identity-payments/identity/` |
| R4-04 | payment-svc | Done: Implement micropayment ledger, metering hooks, and peer settlement service | identity-svc | `os/identity-payments/payments/` |
| R4-04 | idpay-bench | Done: Verify cryptographic/accounting invariants and 1x->8x scaling benchmarks | payment-svc | `benchmarks/os-identity-payments/` |
| R4-05 | multi-node-os | Done: Boot multi-node HermjollOS cluster on simulated chips over virtual IP | none | `tests/os-integration/cluster/` |
| R4-05 | security-audit | Done: Run capability confinement, persistence recovery, and micropayment fault suites | multi-node-os | `tests/os-integration/security/`, `benchmarks/os-integration/` |
| R5-01 | ux-principles | Done: Decide HermjollOS UX philosophy, information architecture, and mental model | none | `docs/Specs/UX/ux-principles.md` |
| R5-01 | spatial-model | Done: Decide 3D workspace geometry, navigation, object placement, and persistence UX | ux-principles | `docs/Specs/UX/spatial-workspaces.md` |
| R5-01 | input-interaction | Done: Decide keyboard/mouse 3D interaction grammar, focus, and accessibility | spatial-model | `docs/Specs/UX/interaction-grammar.md` |
| R5-01 | cap-ux | Done: Decide human-legible UX for capabilities, identity, sharing, and micropayments | spatial-model | `docs/Specs/UX/capability-and-identity-ux.md` |
| R5-01 | render-spec | Done: Decide 3D scene-graph, typography, and rendering pipeline contract | input-interaction, cap-ux | `docs/Specs/UX/rendering-pipeline.md` |
| R5-02 | scene-graph | Done: Implement 3D spatial workspace scene graph and persistent layout state | none | `os/ux-shell/scene/` |
| R5-02 | renderer | Done: Implement 3D compositor and text/UI renderer targeting simulated display | scene-graph | `os/ux-shell/renderer/` |
| R5-02 | input-router | Done: Implement spatial hit-testing, focus, and keyboard/mouse command routing | scene-graph | `os/ux-shell/input/` |
| R5-02 | shell-apps | Done: Implement core workspace shell, capability/identity inspector, and demo apps | renderer, input-router | `os/ux-shell/shell/` |
| R5-02 | ux-bench | Done: Verify compositor frame/input tests and 1x->8x scene scaling benchmarks | shell-apps | `benchmarks/os-ux-shell/` |
| R5-03 | showcase | Done: Build end-to-end interactive demo running Verdandi apps in 3D HermjollOS | none | `tests/system-acceptance/showcase/` |
| R5-03 | acceptance | Done: Run full-stack V-model acceptance and performance validation suite | showcase | `tests/system-acceptance/suite/` |
| R5-03 | vault-guide | Done: Publish cohesive Obsidian architecture guide linking all specs and decisions | acceptance | `docs/Specs/Architecture-Overview.md` |
| R6-01 | rounded-shadows | Done: Implement analytical SDF rounded corners and soft drop shadows in Surface2DRasterizer and H3dcSoftwareRasterizer | none | `os/ux-shell/Hermjoll.OS.UxShell/Renderer/SurfaceCommandList.cs`, `os/ux-shell/Hermjoll.OS.UxShell/Renderer/H3dcCommandList.cs` |
| R6-01 | aa-seams-mips | Done: Eliminate curved-strip vertical seams, add silhouette edge antialiasing, and add mipmapped/higher-res compartment textures | rounded-shadows | `os/ux-shell/Hermjoll.OS.UxShell/Renderer/H3dcCommandList.cs`, `os/ux-shell/Hermjoll.OS.UxShell/Renderer/GalleryCompositor.cs` |
| R6-01 | bidi-numeric-fix | Done: Fix HvgfTextLayoutEngine UAX #9 neutral/numeric resolution so IP addresses and digits render LTR cleanly | none | `os/ux-shell/Hermjoll.OS.UxShell/Renderer/HvgfTypography.cs` |
| R6-01 | hud-atelier-chrome | Done: Polish Gallery HUD chevrons, top switcher pill, and Atelier compartment chrome with renderer regression tests | aa-seams-mips, bidi-numeric-fix | `os/ux-shell/Hermjoll.OS.UxShell/Renderer/GalleryCompositor.cs`, `os/ux-shell/Hermjoll.OS.UxShell.Tests/` |
| R6-02 | camera-zoom-framing | Done: Add dynamic camera FOV/distance zoom, readable focus-centered default framing, and smooth focus yaw centering | none | `os/ux-shell/Hermjoll.OS.UxShell/Scene/` |
| R6-02 | local-control-hit | Done: Add declarative interactive compartment control hit-regions (LocalU/LocalV buttons, tabs, chrome pills) | none | `os/ux-shell/Hermjoll.OS.UxShell/Input/` |
| R6-02 | persona-picker-surface | Done: Expose interactive Persona Picker compartment state, per-persona micro-Joule balances, and persona filter toggles | local-control-hit | `os/ux-shell/Hermjoll.OS.UxShell/Shell/` |
| R6-03 | viewport-input-host | Done: Wire dynamic Avalonia viewport resize, middle-mouse drag rotate, wheel zoom, and in-3D control click dispatch | none | `os/desktop/Hermjoll.Desktop/`, `os/desktop/Hermjoll.OS.Host/CompartmentSurfacePainter.cs` |
| R6-03 | three-tier-identity | Done: Implement Machine Domain -> Personal Domain -> User Persona(s) startup/disk hierarchy and live Persona Picker compartment | none | `os/desktop/Hermjoll.OS.Host/HermjollOsHostSession.cs`, `os/desktop/Hermjoll.OS.Host/MachineDiskState.cs` |
| R6-03 | live-chip-execution | Done: Step the machine's live ChipSimulator in Tick() and run Verdandi apps on this.Chip for live System Status op counters | viewport-input-host, three-tier-identity | `os/desktop/Hermjoll.OS.Host/HermjollOsHostSession.cs` |
| R6-04 | visual-interaction-tests | Done: Verify dynamic resize, middle-drag rotate, wheel zoom, in-3D Run Verdandi click, rounded corners/shadows, Bidi IP rendering, 3-tier identity, Persona Picker, and live Chip ops | none | `os/desktop/Hermjoll.OS.Host.Tests/` |
| R6-04 | r6-scaling-gate | Done: Verify UX shell 1x->8x Release scaling benchmarks pass <= 9.0x with zero hot-frame allocations | visual-interaction-tests | `benchmarks/os-ux-shell/` |
| R7-01 | tcb-boundary-adr | Done: Decide minimal TCB raw .lasm/IR vs. Verdandi module split and zero-C#-OS invariants | none | `docs/Specs/Decisions/native-self-hosted-os.md` |
| R7-01 | mesh-scale-spec | Done: Decide target scaled Laeradr tile mesh size (8x8/16x16+), per-tile SRAM/spill budgets, and real-time simulator throughput targets | tcb-boundary-adr | `docs/Specs/HermjollOS/native-boot-and-tcb.md` |
| R7-01 | compiler-stdlib-gaps | Done: Specify Verdandi multi-module linking, ISA/stdlib extensions, and storage/crypto edge-tile boundaries | tcb-boundary-adr | `docs/Specs/Decisions/native-self-hosted-os.md` |
| R7-01 | host-wrapper-contract | Done: Specify the thin Avalonia hardware-only wrapper contract (ChipSimulator + simulated peripherals only) | mesh-scale-spec, compiler-stdlib-gaps | `docs/Specs/HermjollOS/native-boot-and-tcb.md` |
| R7-02 | large-mesh-engine | Done: Scale Laeradr ChipSimulator to 8x8/16x16+ tile meshes with high-throughput deterministic tile execution and expanded spill budgets | none | `laeradr/simulator/scaled/` |
| R7-02 | storage-edge-actor | Done: Implement capability-gated raw block/object DiskEdgeActor on PeripheralBus for native OS persistence | none | `laeradr/peripherals/storage/` |
| R7-02 | scaled-sim-bench | Done: Verify 8x8/16x16 confluence, replay determinism, and 1x->8x scaling benchmarks | large-mesh-engine, storage-edge-actor | `benchmarks/laeradr-scaled-sim/` |
| R7-03 | multi-module-link | Done: Implement multi-module Verdandi compilation and content-addressed .lbc bundle linking | none | `verdandi/compiler/linking/` |
| R7-03 | native-stdlib | Done: Implement native Verdandi systems stdlib (collections, byte slices, binary codecs, math, crypto bindings, actor messaging) | multi-module-link | `verdandi/stdlib/` |
| R7-03 | stdlib-verify | Done: Differential-verify native stdlib and multi-module .lbc bundles on ChipSimulator with 1x->8x benchmarks | native-stdlib | `benchmarks/verdandi-stdlib/` |
| R7-04 | tcb-ir-boot | Done: Implement minimal TCB bootstrap, hardware capability root, and scheduler/fault trampoline in raw .lasm IR / Verdandi | none | `os-native/tcb/` |
| R7-04 | native-cap-microkernel | Done: Implement capability table, attenuation/revocation, compartment lifecycle, and DeviceDirectory driver binding in Verdandi | tcb-ir-boot | `os-native/microkernel/` |
| R7-04 | native-kernel-verify | Done: Verify native TCB and microkernel confinement invariants on scaled ChipSimulator against R4-02 parity | native-cap-microkernel | `benchmarks/os-native-kernel/` |
| R7-05 | native-hjob-store | Done: Implement content-addressed HJOB Merkle store, SignedRoot journal, and S3-FIFO cache in Verdandi over DiskEdgeActor | none | `os-native/persistence/` |
| R7-05 | native-flip-stack | Done: Implement native Verdandi FLIP peer actor (PQ handshake, discovery, ActorSend, PushBlock) directly over NicEdgeActor | native-hjob-store | `os-native/network/` |
| R7-05 | native-persistence | Done: Implement orthogonal persistence checkpoints, HGAL snapshots, and power-loss recovery in Verdandi with 1x->8x benchmarks | native-flip-stack | `os-native/persistence/`, `benchmarks/os-native-net-persist/` |
| R7-06 | native-identity-vault | Done: Implement three-tier identity, Argon2id Vault Gate, and sealed vault persistence in Verdandi | none | `os-native/identity/` |
| R7-06 | native-payments-ledger | Done: Implement micro-Joule royalty metering, creator quotes, and reciprocal compute/storage credits in Verdandi | native-identity-vault | `os-native/payments/` |
| R7-06 | native-idpay-verify | Done: Verify cryptographic identity, vault isolation, and ledger invariants natively on ChipSimulator with 1x->8x benchmarks | native-payments-ledger | `benchmarks/os-native-idpay/` |
| R7-07 | native-scene-input | Done: Implement 3D curved Gallery scene graph, camera zoom/rotate, and spatial/in-compartment input router in Verdandi | none | `os-native/ux-shell/` |
| R7-07 | native-hvgf-compositor | Done: Implement HVGF Noto SDF typography and H3DC 3D compositor presenting directly to DisplayEdgeActor BufferCap in Verdandi | native-scene-input | `os-native/ux-shell/` |
| R7-07 | native-shell-apps | Done: Implement Pre-3D Vault Lock, Persona Picker, System Status, Guide, Journal, Contacts, and Live Verdandi Code apps in Verdandi | native-hvgf-compositor | `os-native/apps/`, `benchmarks/os-native-ux/` |
| R7-08 | native-boot-image | Done: Package and sign the complete self-hosted HermjollOS .lbc boot image with embedded Noto HVGF assets | none | `os-native/boot-image/` |
| R7-08 | thin-avalonia-wrapper | Done: Build minimal Avalonia hardware-only host wrapper (ChipSimulator + simulated peripherals only; zero OS logic in C#) | native-boot-image | `os/desktop/Hermjoll.NativeDesktop/` |
| R7-08 | native-acceptance-gate | Done: Run full-stack on-chip acceptance suite (multi-instance PQ-FLIP, disk cold-boot, interactive 3D Gallery, zero C# OS audit, 1x->8x scaling) | thin-avalonia-wrapper | `tests/native-os-acceptance/` |
| R8-01 | login-ux-mockups | Done: Design 3 candidate Login/Lock screen UX flows (mockups for fresh boot, persona creation, and existing-persona login) | none | `docs/Specs/UX/assets/` |
| R8-01 | login-spec | Done: Record approved Login/Lock screen UX and multi-persona vault isolation spec in Obsidian vault | login-ux-mockups | `docs/Specs/UX/login-and-lock-screen.md`, `docs/Specs/UX/capability-and-identity-ux.md` |
| R8-02 | multi-persona-vaults | Done: Support zero-default-user boot and multiple isolated per-persona Argon2id vaults on DiskEdgeActor in native Verdandi | none | `os-native/identity/`, `os-native/boot-image/` |
| R8-02 | login-screen-ui | Done: Implement approved interactive Login/Lock screen (persona list, passphrase unlock, new persona creation) in native H3DC compositor | multi-persona-vaults | `os-native/ux-shell/`, `os-native/apps/` |
| R8-02 | login-acceptance | Done: Verify zero-default-user boot, persona creation, multi-persona login/isolation, and 1x->8x scaling on 8x8 BSP ChipSimulator | login-screen-ui | `tests/native-os-acceptance/` |
| R8-03 | u3-busy-input-spec | Done: Extend UX Invariant U3 for pending-operation input/button disabling and specify Primary Gallery Lock/Login button and mixed-case input | none | `docs/Specs/UX/ux-principles.md`, `docs/Specs/UX/login-and-lock-screen.md` |
| R8-03 | defaults-and-udp-spec | Done: Update ADR-002 and SPEC-OS-NATIVE-BOOT for 16x16 default mesh, 1920x1080 default viewport, and localhost UDP auto-discovery defaults | u3-busy-input-spec | `docs/Specs/Decisions/native-self-hosted-os.md`, `docs/Specs/HermjollOS/native-boot-and-tcb.md` |
| R8-04 | host-16x16-viewport | Done: Switch NativeDesktop default mesh to 16x16 (HighScale) with dynamic title and double initial viewport/window size to 1920x1080 | none | `os/desktop/Hermjoll.NativeDesktop/` |
| R8-04 | host-hid-udp-mesh | Done: Forward full mixed-case/punctuation HID KeySymbol and auto-configure multi-instance UdpEncapBackend localhost discovery (ports 4318..4325 + unique MAC + --peer) | host-16x16-viewport | `os/desktop/Hermjoll.NativeDesktop/`, `laeradr/peripherals/Laeradr.Peripherals/Nic/` |
| R8-05 | lowercase-typography | Done: Add full lowercase a-z 5x7 glyph tables in ux_hvgf_typography.vrd and preserve case across Flow B inputs, headers, and compartments | none | `os-native/ux-shell/` |
| R8-05 | gallery-lock-and-busy-u3 | Done: Add integrated Lock/Login button in Primary Gallery HUD pill and 2-phase U3 busy-disabled input/button states during Vault unlock/create/enroll | lowercase-typography | `os-native/ux-shell/`, `os-native/boot-image/` |
| R8-05 | autonomous-flip-beacons | Done: Emit periodic HDP2 discovery beacons when unlocked and render live discovered peers in the native Contacts compartment | gallery-lock-and-busy-u3 | `os-native/ux-shell/`, `os-native/boot-image/` |
| R8-06 | udp-mesh-acceptance | Done: Verify 2-instance real UDP LAN discovery (Flow B Search + unlocked Contacts), mixed-case text, U3 busy-disabled frame, Gallery Lock button, 16x16 & 1920x1080 | none | `tests/native-os-acceptance/` |
| R8-06 | ux-polish-scaling-gate | Done: Verify zero-C#-OS-logic Gate 1, full-solution tests, 1x->8x scaling benchmarks (<= 9.0x), and fresh local hermjoll-os.hnbi build | udp-mesh-acceptance | `tests/native-os-acceptance/`, `benchmarks/os-native-ux/` |
| R8-07 | bilinear-sdf-rasterizer | Done: Upgrade H3dcEdgeRasterizer.DrawSdfGlyph to bilinear SDF sampling with scale-adaptive antialiasing and unit tests | none | `laeradr/peripherals/Laeradr.Peripherals/Display/`, `laeradr/peripherals/Laeradr.Peripherals.Tests/` |
| R8-07 | hvgf-sdf-atlas-and-layout | Done: Bake NotoSans & NotoSansMono HSDF atlases from real HVGF contours into signed HNBI and wire proportional baseline-aligned layout in native Verdandi | none | `os-native/boot-image/`, `os-native/ux-shell/` |
| R8-07 | typography-acceptance-gate | Done: Verify crisp proportional Noto Sans SDF rendering, HSDF validation negative controls, zero-C#-OS-logic Gate 1, 1x->8x scaling, and fresh hermjoll-os.hnbi | bilinear-sdf-rasterizer, hvgf-sdf-atlas-and-layout | `tests/native-os-acceptance/`, `benchmarks/os-native-ux/` |
| R8-08 | initial-gallery-mockups | Done: Design 3 Atelier visual mockups (Options A, B, C) and review shortcomings of Initial Gallery Compartments notes | none | `docs/Specs/UX/assets/initial-gallery-option-c-mockup.jpg` |
| R8-08 | initial-gallery-spec | Done: Author accepted SPEC-UX-INITIAL-GALLERY specification and link across docs/Specs/UX/ vault | initial-gallery-mockups | `docs/Specs/UX/initial-gallery-compartments.md`, `docs/Specs/UX/README.md`, `docs/Specs/UX/spatial-workspaces.md`, `docs/Specs/UX/ux-principles.md` |
| R8-09 | row-span-grid-and-dnd | Done: Upgrade ux_scene_graph.vrd and ux_input_router.vrd for row_span 1..2 3-column initial layout and typed drag-and-drop source/target routing | none | `os-native/ux-shell/` |
| R8-09 | atelier-density-and-sheets | Done: Tune High-Density Drafting Atelier Noto Sans/Mono scale, slim headers/tabs, left-gutter annotation glyphs, Layer-2 beside-docked Annotation sheet, and Notification Drawer | row-span-grid-and-dnd | `os-native/ux-shell/`, `laeradr/peripherals/Laeradr.Peripherals/Display/` |
| R8-10 | native-system-compartment | Done: Implement half-height System compartment (Personas with balances/filters/drag-to-unlock Argon2id U3 flow, Network FLIP telemetry, Machine 16x16/cache/System Log/Admin) | none | `os-native/apps/`, `os-native/ux-shell/`, `os-native/boot-image/` |
| R8-10 | native-directory-compartment | Done: Implement half-height 4-tab Directory (Personas/Domains/Meshes/Tools, scope filter, sortable search, + New Domain, + New Mesh, spawn/drag semantics, Note column) | native-system-compartment | `os-native/apps/`, `os-native/ux-shell/`, `os-native/boot-image/` |
| R8-11 | native-documentation-mesh | Implement full-height Documentation Hypertext Mesh (multi-tab Overview + index cards, new-tab default links, left-gutter paragraph annotations, TransientOverlayCap Guided Tour) | none | `os-native/apps/`, `os-native/ux-shell/`, `os-native/boot-image/` |
| R8-11 | native-contacts-and-intros | Implement full-height Contacts (sortable searchable #tags + inline tag edit, visible-contacts message tree, From: Persona compose, mutual intro, Offline Passphrase drawer, Unintroduced pre-filtered view) | native-documentation-mesh | `os-native/apps/`, `os-native/ux-shell/`, `os-native/boot-image/` |
| R8-11 | native-private-annotations | Implement orthogonally persisted per-Persona private Annotations store (Directory/paragraph/message targets, empty/populated indicators, beside-docked Pin/Share Cap sheet, zero cross-Persona leak) | native-contacts-and-intros | `os-native/apps/`, `os-native/ux-shell/`, `os-native/boot-image/` |
| R8-12 | initial-gallery-acceptance | Verify 4-compartment initial Gallery, drag-to-unlock, Directory create/spawn, Documentation tabs/tour, Contacts intro/Offline Passphrase/Unintroduced, and persistent private Annotations on-chip | none | `tests/native-os-acceptance/` |
| R8-12 | initial-gallery-scaling-gate | Verify zero-C#-OS-logic Gate 1, full-solution Release tests, 1x->8x scaling benchmarks (<= 9.0x), and fresh local hermjoll-os.hnbi build | initial-gallery-acceptance | `tests/native-os-acceptance/`, `benchmarks/os-native-ux/` |
| R8-13 | udp-relay-underlay | Add --relay <host:port> option, NAT keepalives, reflexive endpoint framing, and relay/hole-punch underlay support in UdpEncapBackend and NativeDesktop | none | `laeradr/peripherals/Laeradr.Peripherals/Nic/`, `os/desktop/Hermjoll.NativeDesktop/` |
| R8-13 | headless-relay-and-router | Build minimal zero-trust headless FLIP UDP relay/seed server (rate limits, hop_limit, EndpointObserve/PunchCoordinate/RelayForward) and wire native Verdandi WAN NAT traversal | udp-relay-underlay | `os/relay/`, `os-native/network/`, `os-native/boot-image/` |
| R8-13 | wan-nat-acceptance-gate | Verify simulated dual-NAT UDP hole punching, symmetric-CGNAT encrypted relay fallback, hop_limit/tamper negative controls, Gate 1 boundary, and 1x->8x scaling | headless-relay-and-router | `tests/native-os-acceptance/` |

## Completion log

### R0-01 — 2026-12-01T16:50Z

Accepted `ADR-001` (`docs/Specs/Decisions/bootstrapping-stack.md`) establishing **C# 15 / .NET 11** (`11.0.100`) on Debian Linux (`linux-x64`) as the unified bootstrapping implementation stack, with early self-hosting starting after `R1-03` (functioning Verdandi interpreter) and a hardware progression from software simulator -> FPGA -> custom ASIC and mainboard. Pure documentation/ADR milestone (unit tests and `1x -> 8x` scaling benchmarks N/A; reviewed and approved by the human architect). Unblocked `R0-03`.

### R0-02 — 2026-12-01T16:56Z

Established Obsidian vault specification conventions (`docs/Specs/README.md`), component Maps of Content (`Verdandi.md`, `Laeradr.md`, `HermjollOS.md`), updated root hub (`docs/The Hermjoll Project.md`), root `README.md`, and `AGENTS.md` workflow guide. Pure documentation/structure milestone (unit tests and `1x -> 8x` scaling benchmarks N/A; reviewed and approved by the human architect). Unblocked `R1-01`, `R2-01`, and `R3-02` in parallel.

### R0-03 — 2026-12-01T17:29Z

Initialized the C# 15 / .NET 11 (`11.0.100`) bootstrapping workspace (`global.json`, `Directory.Build.props`, `Directory.Packages.props`, `.editorconfig`, `Hermjoll.slnx`), local verification script (`tooling/scripts/verify.sh`), GitHub Actions CI (`.github/workflows/ci.yml`), and separate-tree `1x -> 8x` scaling benchmark harness (`benchmarks/harness/`) (`17/17` tests passing across `6/6` consecutive runs, `98.8%` line / `96.8%` branch coverage, `1x -> 8x` scaling `7.20x–8.25x` work for O(n) arena scan / `9.58x–10.20x` work for O(n log n) merge sort / `1.00x` allocations `0 B -> 0 B`). Independent code-review audit caught and resolved 4 real issues: HTTPS rewrite for SSH submodule checkout in CI, switching from wall-clock `Stopwatch` to Linux `CLOCK_THREAD_CPUTIME_ID` with alternating interleaved `1x`/`8x` sampling and `<TieredCompilation>false</TieredCompilation>` to eliminate OS preemption and JIT-tier skew, adding `dotnet restore` to `verify.sh` for clean checkouts, and rejecting `NaN`/`Infinity` measurements in `ComputeRatio`/`Evaluate`. Ring `R0` sealed (`3/3` done).

### R1-01 — 2026-12-02T15:59Z

Accepted the complete Verdandi v1 language specification in the Obsidian vault (`docs/Specs/Verdandi/`: `README.md`, `syntax.md`, `type-system.md`, `linearity-and-memory.md`, `effects-and-concurrency.md`, plus `docs/Specs/Verdandi.md`): Wirthian `end`-delimited syntax with explicit `ret`, parenthesized calls and multi-line expressions, `with ... end` constructors, named-argument punning, no mixed infix operator precedence, `_` namespace-private visibility, and Unison-style content-addressed AST store; separate `where` (dependent value/type parameters) and `needs` (static discharge + elidable runtime checks), `None` as sole 1-value singleton, rich `singleton` types, positional tuples with semantic product-over-union subtyping, ordered DNF union/intersection types, `typealias`, strictly nominal interfaces with F-bounded polymorphism, and checked default integer arithmetic; 2 universes (`Free`/`Linear`) + universe polymorphism (`Type`), orthogonal `let`/`var` vs. `T`/`mut T`, explicit method receiver modes (`func`, `mut func`, `consume func`), lexical `borrow`/`borrow!`, `Later[T]`, `for`/`while` loops with lazy `a..b` ranges, and semantics-preserving region hints; v1 abortive algebraic effects (`does E`), explicit `defer`/`errdefer` linear cleanup, dual-form `handle ... on ... end` + `\` right-rail handlers, and single-chip `actor`s corralled into multi-machine `compartment`s with actor migration. Pure specification milestone (unit tests and `1x -> 8x` scaling benchmarks N/A; iteratively reviewed and approved by the human architect). Unblocked `R1-02`.

### R2-01 — 2026-12-02T19:45Z

Accepted the complete Laeradr processor and interaction-net ISA specification in the Obsidian vault (`docs/Specs/Laeradr/`: `README.md`, `interaction-net-model.md`, `action-nodes-and-rules.md`, `isa-encoding.md`, `tile-and-interconnect.md`, `observability-and-io.md`, plus `docs/Specs/Laeradr.md`): 16-bit labeled 2-symmetric combinators (`0 = CON`, `1..65535 = DUP_k`, `ERA`), 16-byte fixed slots (32-bit ports) + 1-slot `NUM64` leaves, single-port checked arithmetic with hardware `ERR(code)` short-circuit propagation, and 64-byte fused chunk leaves; strictly fixed hardwired v1 action-node rules with `REF` net templates; universal capability-based actor messaging (`CAP` + `SEND` + `MERGE` + `Later[T]`) as the sole communication fabric across peers, OS services, spawning (`CompartmentManager`), edge-tile hardware, and remote machines (no separate syscall ABI), with defense-in-depth `CAP` unforgeability (validator + hardware slot tag bit) and principled revocation (hardware generation/epoch `ERR(Revoked)` + caretaker actors); fixed-width little-endian `.lbc` container with 32-bit local indices into the SHA-256 import/bundle table and lossless `.lasm` textual assembly; configurable `1x1`..`NxN` (`4x4` default) FIFO tile mesh, intra-chip actor migration via forwarding table, zero-fixup spilling, and future GALS/asynchronous-tile exploration note; `(MergeChoice, IoReply)` deterministic replay + optional full-trace mode, board-level `Clock` edge-tile actor + per-tile local interaction counters, protocol-agnostic/FLIP-ready NIC edge tile, and first-class fault-injection hooks. Pure specification milestone (unit tests and `1x -> 8x` scaling benchmarks N/A; iteratively reviewed and approved by the human architect). Unblocked `R3-01` and `R3-02` (and `R2-02` once `R1-02` seals).

### R1-02 — 2026-12-02T19:48Z

Implemented the complete C# 15 / .NET 11 Verdandi v1 frontend (`verdandi/frontend/Verdandi.Frontend/`, `Verdandi.Frontend.Tests/`, and separate-tree `benchmarks/verdandi-frontend/Verdandi.Frontend.Benchmarks/`), wired into `Hermjoll.slnx`, `tooling/scripts/verify.sh`, and `.github/workflows/ci.yml` (`61/61` frontend tests passing / `78/78` total solution tests, `92.05%` line / `87.80%` branch coverage, `0` warnings / `0` errors; `1x -> 8x` Release scaling: `verdandi-lexer` `6.44x` work / `8.07x` alloc, `verdandi-parser-and-hash` `6.97x` work / `7.97x` alloc, `verdandi-type-dnf-algebra` `8.30x` work / `8.01x` alloc, `verdandi-full-pipeline` `5.80x` work / `7.93x` alloc — all PASS `<= 9.0x`). Independent 3-pass code-review audit caught and resolved 12 real soundness/parser/solver defects (branch-local & match-binding linear leaks, loop outer-linear consumption, use-after-move on borrow/member access, `mut func` & call-site borrow exclusivity ordering, `var` linear reassignment & wildcard/ExprStmt/TypeOnlyPattern linear drops, shadowed outer linear & `UseCount` tracking by `_allDeclared` index, method-call named-argument validation, `where t : Free` enforcement & cross-namespace `where` bound resolution, `borrow! T` invariance, `(mut T | None)` parsing, and tuple-index/`ConstraintSolver` overflow guards) with regression tests in `AuditRegressionTests.cs`. Unblocked `R1-03` and `R2-02`.

### R1-03 — 2026-12-02T20:34Z

Implemented the C# 15 / .NET 11 Verdandi reference interpreter, semantic IR lowerer, execution tracer/determinism verifier, CLI/REPL (`verdandi/interpreter/`), conformance suite (`Verdandi.Interpreter.Tests`), and separate-tree `1x -> 8x` scaling benchmarks (`benchmarks/verdandi-interpreter/`), completing **Ring `R1` (`3/3` done)** (`35/35` conformance tests passing, `87.39%` line / `76.52%` branch coverage, `0` warnings / `0` errors; `1x -> 8x` Release scaling: `verdandi-ir-lowering` `8.00x` work / `7.94x` alloc, `verdandi-eval-loop-arith` `7.21x` work / `7.95x` alloc, `verdandi-eval-array-struct` `8.16x` work / `7.94x` alloc, `verdandi-eval-effects-handlers` `8.02x` work / `7.95x` alloc — all PASS `<= 9.0x`). Independent code-review audit caught and resolved 5 real evaluator bugs (deep-cloning `Free` mutable structs/arrays/tuples on value copy to eliminate silent aliasing, normalizing `perform` arguments & name-matching `EvalHandle` parameters, enforcing `Array.set` immutability on immutable slices & read-only borrows, checking `BorrowRefValue`/`ArrayValue` immutability & write forwarding in `ResolveBorrowRef`, and preserving exact signed/unsigned `RangeValue` element types in `ExecFor`) with regression tests in `AuditRegressionTests.cs`. Unblocked `R2-03` and early self-hosting (`ADR-001`).

### R2-02 — 2026-12-02T20:34Z

Implemented the C# 15 / .NET 11 Laeradr ISA binary codec (`.lbc` fixed-width little-endian format with SHA-256 canonical template hashing), lossless `.lasm` textual assembler/disassembler, `O(n)` exact-once wire linearity & defense-in-depth `CAP` unforgeability validator (`laeradr/isa/`), unit/round-trip test suite (`Laeradr.Isa.Tests`), and separate-tree `1x -> 8x` scaling benchmarks (`benchmarks/laeradr-isa/`) (`85/85` tests passing, `95.97%` line / `92.18%` branch coverage, `0` warnings / `0` errors; `1x -> 8x` Release scaling: `laeradr-lbc-encode` `7.75x` work / `7.91x` alloc, `laeradr-lbc-decode` `7.60x` work / `8.02x` alloc, `laeradr-lasm-assemble` `7.77x` work / `7.98x` alloc, `laeradr-lasm-disassemble` `7.36x` work / `8.19x` alloc, `laeradr-isa-validate` `7.85x` work / `7.94x` alloc — all PASS `<= 9.0x`). Independent code-review audit caught and resolved 6 real security/soundness/round-trip defects (monotonic non-overlapping directory cursors in `LbcCodec.Decode` preventing OOM amplification DoS, `RootPortCount > wires.Length * 2` OOM guard `VAL026` in `IsaValidator`, bit-31 guard `ASM069` on numeric `REF(#...)`, `uint.MaxValue` root-index guard `ASM082`, backslash-aware comment stripping & strict string unquoting in `LasmAssembler`, and lossless collision-free anonymous import/chunk/template syntax in `LasmDisassembler`/`LasmAssembler`) with regression tests in `AuditRegressionTests.cs`. Unblocked `R2-03` and `R2-04`.

### R2-03 — 2026-12-02T21:43Z

Implemented the C# 15 / .NET 11 Verdandi-to-Laeradr compiler (`verdandi/compiler/Verdandi.Compiler/`, `Verdandi.Compiler.Tests/`, and separate-tree `benchmarks/verdandi-compiler/Verdandi.Compiler.Benchmarks/`): linear interaction-net lowering with distinct 16-bit `DUP_k` labels per scope and `O(N + W)` `DUP+ERA` simplification, iterative Tarjan SCC region/seam partitioning preserving `@together`/`@spread`/`@pin`/`@frozen` hints, and `.lbc` ISA codegen where every emitted container (including all 5 `examples/verdandi/` programs) passes `IsaValidator.Validate` with 0 errors (`38/38` tests passing, `93.81%` line / `86.54%` branch coverage, `0` warnings / `0` errors; `1x -> 8x` Release scaling: `verdandi-compiler-linearize` `8.33x` work / `7.92x` alloc, `verdandi-compiler-regions` `7.51x` work / `7.83x` alloc, `verdandi-compiler-codegen` `8.09x` work / `7.97x` alloc, `verdandi-compiler-e2e` `8.06x` work / `7.63x` alloc — all PASS `<= 9.0x`). Independent 3-pass code-review audit caught and resolved 13 semantic lowering defects (early `ret`/`perform` status-envelope threading in branches & loops + nested loop/branch status-envelope preservation + gating `alwaysReturns` on `_statusEnvelopeBindings is null`, separate `Return` vs `Abort` `errdefer` dispatch, tagged `handle`/`\` error envelopes & multi-clause dispatch, uniform union discriminator tags + `typealias` union expansion for `match`, read-only & `mut func` linear `self` return-threading, dense 0-based multi-method `LowerActor` dispatch, `obj.field = val` `TAG` updates, `for` over `Range` variables, and `mut func`/`borrow!` return-threading arity consistency) with regression tests in `AuditRegressionTests.cs`. Unblocked `R2-05`.

### R2-04 — 2026-12-02T21:43Z

Implemented the C# 15 / .NET 11 Laeradr tiled chip simulator (`laeradr/simulator/Laeradr.Simulator/`, `Laeradr.Simulator.Tests/`, and separate-tree `benchmarks/laeradr-simulator/Laeradr.Simulator.Benchmarks/`): exact 16-byte value-type `NodeSlot` arena (`Unsafe.SizeOf<NodeSlot>() == 16`) with hardware `CapTagBit`, FIFO active-pair ring queue, 64-byte `ChunkPool`, all ~15 fixed hardwired v1 rules (labeled `CON`/`DUP_k`, `ERA`, `REF`, `SWI`, `TAG`, `NUM64`, `ERR` short-circuit propagation, checked `OP_INT`/`OP_BIT`/`OP_CMP`/`OP_FLT`, `CHUNK`, `PROXY`, `EXT_MEM`, `SEND`/`MERGE`/`CAP` + epoch `ERR(Revoked)` & attenuation), zero-fixup spilling (`Tile SRAM -> Cluster SRAM -> Off-Chip`), configurable `1x1`..`NxN` (`4x4` default) 2D mesh interconnect with Cilk work stealing and intra-chip actor migration forwarding table, `(MergeChoice, IoReply)` replay + optional full-trace mode, rule/actor breakpoints, board-level `Clock` edge-tile actor, and first-class fault-injection hooks (`87/87` tests passing, `89.83%` line / `84.84%` branch coverage, `0` warnings / `0` errors; `1x -> 8x` Release scaling: `laeradr-sim-combinator-1x1` `6.24x` work / `4.67x` alloc, `laeradr-sim-arith-ref-1x1` `7.51x` work / `4.68x` alloc, `laeradr-sim-multitile-4x4` `7.11x` work / `2.83x` alloc, `laeradr-sim-spill-migrate` `6.78x` work / `2.30x` alloc — all PASS `<= 9.0x`). Independent 2-pass code-review audit caught and resolved 10 soundness defects (cross-tile non-zero-arity `PROXY` reverse stubs + `NodeKind.Proxy` `PayloadHiRaw`/`ProxyCount` preservation + curried node inline operand shipping across `PROXY`, collision-safe `RestoreRegion` relocation + gap recycling + `_extendedRefTargets` persistence + boundary root proxying, exact `i8`/`i16`/`u8`/`u16` checked/sat `OP_INT` bounds, non-destructive `ActorMessage` breakpoint peek + `LastBreakpointHit` reset in `ProcessIncomingMessage`, in-flight `SEND_MSG` forwarding on actor migration, full `ReplayPlayer` `MergeChoice` ordering & failed `IoReply` fidelity, and `DUP_k` meeting curried 2-arity nodes) with regression tests in `AuditRegressionTests.cs`. Unblocked `R2-05`.

### R2-05 — 2026-12-02T22:47Z

Completed differential verification (`tests/differential/Hermjoll.Differential.Tests/`) and end-to-end scaling benchmarks (`benchmarks/end-to-end-sim/Hermjoll.EndToEnd.Benchmarks/`), sealing **Ring `R2` (`5/5` done)** (`32/32` differential tests passing / `355/355` total solution tests across 21 projects, `0` warnings / `0` errors; `1x -> 8x` Release scaling: `end-to-end-sim-1x1` `6.74x` work / `6.62x` alloc, `end-to-end-sim-4x4` `5.98x` work / `4.29x` alloc — all `25/25` solution scaling benchmarks PASS). Verified bit-identical equivalence between `Verdandi.Interpreter` and `Verdandi.Compiler -> IsaValidator -> LbcCodec -> Laeradr.Simulator` across `1x1`, `2x2`, and `4x4` tile grids and placement hints (`@together`, `@spread`, `@pin`, `@frozen`), including all 4 pure runnable examples (`examples/verdandi/01..04*.vrd`). Differential execution + independent code-review audit caught and resolved 7 end-to-end bugs (`ImmBool` preservation on `BitOp.And`/`Or`/`Xor`, `ReadPortValue` `PortSlot.Principal` guard, `Later` method scoping, `SymbolKind.Singleton` field projection, `__handled` `does`-callee variants & integer-only `DivByZero` guards inside `handle`, and `LowerHandledLetContinuation` return-threaded unpacking). Rings `R0`, `R1`, and `R2` are now all sealed (`3/6` rings complete).

### R3-01 — 2026-12-07T16:22Z

Accepted the complete edge-tile hardware interface specifications in the Obsidian vault (`docs/Specs/Hardware/`: `README.md`, `io-capability-model.md`, `display-interface.md`, `input-and-sensors.md`, `network-interface.md`, linked from `docs/Specs/Laeradr.md`): board-level `DeviceDirectory` (`actorId = 0`) alongside sealed `Clock` (`actorId = 1`) with single-claim `ClaimDevice`, `ReclaimAndReset`, and full credit-based hot-plug/unplug lifecycle (`DeviceAttached` / `DeviceDetached` / zero-credit `ManifestResyncRequired`, monotonic `device_id` & `manifest_epoch`, automatic generation bump & `Later[BufferCap]` abort on detach); zero-copy 64-byte-aligned linear `BufferCap`/`EXT_MEM` bulk handoff + credit-gated `Subscribe` push + `Later[T]` + standardized `HardwareError` codes (`0x8100..0x81FF`) and Verdandi `Linear` handles with `does Error[HardwareError]`; mandatory `RGBA8888` sRGB (64-byte-aligned stride) + optional `RGBA16F` HDR Display with `VSync`/`Mailbox` `BufferCap` presentation, `dirty_rect`, VSync/mode/connector events, and reserved feature-flagged `SubmitCommandList` hook for `R5-01` (zero OpenGL/Vulkan/Metal); per-unit hot-pluggable `Keyboard` (USB HID Usage IDs + modifiers + optional UTF-8), `Pointer` (switchable Absolute/Relative, coalesced motion, lossless buttons with ordering barrier), and AR-ready unified 6-axis `Imu` (axis-presence flags, co-latched SI `f32` m/s² + rad/s up to `1000 Hz`, `SampleNow`); and protocol-agnostic 64-bit-addressed L2-style NIC (`1500..9000 B` MTU, FLIP `0x88F0`, linear `BufferCap` TX handoff + pre-posted `BufferCap` RX pool + `<= 64 B` inline fast path, dual-mode `VirtualSwitchBackend` + `UdpEncapBackend`). Pure specification milestone (unit tests and `1x -> 8x` scaling benchmarks `n/a (pure specification milestone)`; negative controls defined for `R3-03`/`R3-05`; iteratively reviewed and approved by the human architect). Unblocked `R3-03`.

### R3-02 — 2026-12-07T22:06Z

Accepted the complete FLIP-inspired networking and content-addressed caching specifications in the Obsidian vault (`docs/Specs/Network/`: `README.md`, `content-addressing.md`, `ip-protocol.md`, `caching-semantics.md`, linked from `docs/Specs/HermjollOS.md`): domain-separated 32-byte SHA-256 (`ContentHash` reusing `R2-02`, with `HashAlg` agility byte reserving `BLAKE3` and `SHA-384`), Fixed 4 KiB structured chunking + deterministic FastCDC (`4..64 KiB`, `64 KiB` hard cap), 6-kind canonical binary Merkle DAG (`RawLeaf`, `MerkleBranch`, `StructNode`, `CodeBundle`, `RegionImage`, post-quantum-agile `SignedRoot` supporting `Ed25519` / `ML-DSA-65` / `Hybrid Ed25519 + ML-DSA-65` / reserved `SLH-DSA`), and ciphertext-addressed AEAD private blocks with `ReadCap` capabilities; self-certifying `NodeId` + migratory cryptographic `FlipAddr` with `FlipRouteTable`, unified 32-byte-header `FlipPacket` over both raw `R3-01` NIC L2 (`0x88F0`) and UDP/IP (`4318`), 1-RTT Noise-inspired mutual-auth handshake with hybrid post-quantum `X25519 + ML-KEM-768` + `ChaCha20-Poly1305` AEAD + stateless anti-amplification cookie, dual-scope LAN `LOCATE`/`HEREIS` + WAN XOR-DHT discovery, single-`u64` `SACK` `64 KiB` block transfer, AIMD congestion control, and per-sender causal `ActorSend`; and transparent 4-tier (`T0`–`T3`) caching with kind-aware `O(1)` S3-FIFO scan-resistant eviction, singleflight demand fetch & bounded sibling prefetch, durable `PinSet` + iterative mark-and-sweep GC + flat signed `PinManifest` for untrusted encrypted pinners, causal fork-preserving `SignedRoot` coherence + `CacheOnly`/`StaleWhileRevalidate`/`QuorumFresh` freshness modes, and opportunistic + `RF = k` `StorageReceipt` replication with pluggable `IStorageQuotaPolicy` for `R4-04`. Pure specification milestone (unit tests and `1x -> 8x` scaling benchmarks `n/a (pure specification milestone)`; negative controls defined for `R3-04`/`R3-05`; iteratively reviewed and approved by the human architect). Unblocked `R3-04` and `R4-01`.

### R3-03 — 2026-12-08T18:19Z

Implemented the cross-platform Avalonia 11.3 simulator workbench (`laeradr/peripherals/Laeradr.Workbench/`, pure managed `WriteableBitmap` RGBA viewport with zero GPU APIs, keyboard/pointer capture, 6-axis virtual IMU controls, 4x4 tile heatmap, hot-plug & NIC inspectors), 100% headless simulated peripherals (`laeradr/peripherals/Laeradr.Peripherals/`: `DeviceDirectoryEdgeActor` with Approach 1 hot-plug/unplug & `ManifestResyncRequired`, `BufferCapTable`, `CreditSubscriptionStream`, `PeripheralBus`, `DisplayEdgeActor` with `RGBA8888`/`RGBA16F` + `VSync`/`Mailbox` + `dirty_rect`, `KeyboardEdgeActor`/`PointerEdgeActor`/6-axis `ImuEdgeActor`, and dual-mode `NicEdgeActor` with deterministic `VirtualSwitchBackend` + real `UdpEncapBackend`), unit/integration/negative-control test suite (`Laeradr.Peripherals.Tests`), and separate-tree `1x -> 8x` scaling benchmarks (`benchmarks/laeradr-peripherals/Laeradr.Peripherals.Benchmarks/`), wired into `Hermjoll.slnx`, `verify.sh`, and CI (`38/38` tests passing, `95.98%` line / `90.36%` branch coverage on `Laeradr.Peripherals`, `0` warnings / `0` errors; `1x -> 8x` Release scaling: `laeradr-periph-display-present` `7.64x` work / `8.00x` alloc, `laeradr-periph-input-imu-stream` `8.16x` work / `6.85x` alloc, `laeradr-periph-nic-vswitch-txrx` `7.95x` work / `7.24x` alloc, `laeradr-periph-bus-hotplug-dispatch` `7.41x` work / `8.14x` alloc — all PASS `<= 9.0x`). Independent 3-pass V-model audit (`auditor-periph`) caught and resolved 13 real defects (`CreditSubscriptionStream` reentrancy `uint` underflow, `DeviceManifest.Decode` signed `int` overflow, `PeripheralBus` delayed-command LIFO ordering & hot-unplug abort, `DrainRxBuffers`/`DeviceDirectory` 64->32 truncation, `ComputeAlignedStride` overflow & resize-with-queued-presents `BufferCap` leak, `MainWindow` `Marshal.Copy` bounds, `PointerEdgeActor` partial-unsubscribe head-of-line deadlock, `NicEdgeActor` `AllocPacketBuffer` overflow + `_activeMtu` clamp/TOCTOU + mid-TX `ResetDevice` `_txInFlight` wrap-around, `DeviceDirectoryEdgeActor`/`PeripheralBus`/`UdpEncapBackend` cross-thread synchronization, and `DisplayPresentBenchmark` setup-in-`Run` allocation masking) with regression tests in `AuditRegressionTests.cs`.

### R3-04 — 2026-12-08T18:19Z

Implemented the C# 15 / .NET 11 prototype FLIP-inspired networking and content-addressed caching engine (`network/cache-engine/Hermjoll.Network.CacheEngine/`: `Store/` canonical `"HJOB"` codec + domain-separated SHA-256 `ContentHash` + Fixed 4 KiB & deterministic FastCDC chunkers + balanced fan-out-128 `MerkleBranch` `O(log n)` range reader + PQ-agile `SignedRoot` [`Ed25519`/`ML-DSA-65`/`Hybrid`] + AEAD `ReadCap` [`ChaCha20Poly1305`/`AesGcm`] + `InMemoryContentStore`/`DiskContentStore`; `Transport/` self-certifying `NodeId` & migratory `FlipAddr` + `FlipRouteTable` + 32B `FlipWireHeader` + 1-RTT hybrid PQ `X25519 + ML-KEM-768` handshake with stateless `HandshakeCookie` & 256-packet anti-replay window + LAN `LOCATE`/`HEREIS` & bounded XOR-DHT + single-`u64` `BlockSack` transfer + causal `ActorSend` migration + `SimulatedFlipNetwork`/`UdpFlipUnderlay`; `Cache/` kind-aware `O(1)` `S3FifoCache` + durable `PinSet`/journal/GC/`PinManifest` + fork-preserving `SignedRootTable` + `ReplicationManager`/`StorageReceipt`/`IStorageQuotaPolicy` + `TieredCacheEngine`), test suite (`Hermjoll.Network.CacheEngine.Tests`), and separate-tree `1x -> 8x` scaling benchmarks (`benchmarks/network-cache/Hermjoll.Network.CacheEngine.Benchmarks/`), wired into `Hermjoll.slnx`, `verify.sh`, and CI (`51/51` tests passing / `444/444` full solution tests across `29` projects, `93.99%` line / `87.64%` branch coverage on `Hermjoll.Network.CacheEngine`, `0` warnings / `0` errors; `1x -> 8x` Release scaling: `network-cache-chunk-merkle-fixed` `8.16x` work / `7.74x` alloc, `network-cache-chunk-fastcdc` `8.01x` work / `7.88x` alloc, `network-cache-flip-aead-sack` `8.39x` work / `8.00x` alloc, `network-cache-s3fifo-and-gc` `8.18x` work / `7.85x` alloc — all PASS `<= 9.0x`). Diagnosed out-of-order `BlockFrag` arrival ahead of `PushBlock` offer + independent 2-pass cryptographic/systems audit (`auditor-net`) caught and resolved 19 real defects (shared-DAG height bypass in `ValidateMerkleDag`/`VerifyCompleteDag`, `SeekLeaf` `LogicalSize`/`CompressedZstd`/`localOffset` bounds, fixed-prefix `HandshakeCookie` for 1200 B WAN fragment 0 + `_handshakeFrags` cap/TTL, wrapped BouncyCastle/socket exceptions, `2^32` nonce-exhaustion & rekey guard, random session IDs + unauthenticated `HandshakeResp` DoS + cookie source & `AllowClassicalSuite` checks, `HEREIS` replay & `HostEndpoint` hijack prevention via `expectedResponderNodeId`, `BlockReassembler` pre-latch validation & asymmetric MTU, session-scoped transfers, thread safety, push/actor DoS caps, bounded `XorDht` + saturating TTL, exact `LinkedList` Ghost ring & pin/unpin tombstoning in `S3FifoCache`, `PinSet` journal tail truncation, asymmetric-length `SignedRoot` fork preservation, thread-safe `Lazy<Task>` cancellation-isolated singleflight & T2-only `TryPin` in `TieredCacheEngine`, and `ReplicationManager` expired-receipt rejection + full `RecursiveDag` repair) with regression tests in `AuditRegressionTests.cs`. Together with `R3-03`, unblocked `R3-05`.

### R3-05 — 2026-12-08T19:43Z

Integrated the simulated `Laeradr.Peripherals` NIC (`NicEdgeActor` over both `VirtualSwitchBackend` and real loopback `UdpEncapBackend`), `PeripheralBus`, Display, Keyboard/Pointer/6-axis IMU, `Verdandi.Frontend`/`Verdandi.Compiler`, `Laeradr.Isa`, `Laeradr.Simulator` (`1x1` & `4x4`), and `Hermjoll.Network.CacheEngine` (`IFlipUnderlay` + hybrid PQ FLIP + `TieredCacheEngine` + `ReplicationManager` + `SignedRootTable`), sealing **Ring `R3` (`5/5` done; `4/6` rings complete)**: built `NicFlipUnderlay`, `VirtualHardwareNode`, `VirtualHardwareCluster`, `14/14` end-to-end & audit-regression tests (`tests/hardware-network/Hermjoll.HardwareNetwork.Tests/`, covering 4-node virtual-switch & real-UDP FLIP `LOCATE` + PQ handshake + Merkle DAG fetch + `ReadCap` encryption, packet loss/reorder/partition recovery + `RF = 2` replication repair + causal `SignedRoot` fork preservation, tampered block `HashMismatch` / AEAD bit-flip / attenuated read-only `NicCap` `PermissionDenied` negative controls, Verdandi source -> `.lbc` `CodeBundle` shipped over NIC -> `1x1` & `4x4` `ChipSimulator` -> Display `BufferCap` + `dirty_rect` exact SHA-256 verification, interactive Keyboard/Pointer/6-axis IMU -> compute -> display + deterministic `1x1` vs `4x4` `(MergeChoice, IoReply)` replay verification, hot-unplug `DeviceDetached` + `ERR(DeviceDisconnected)` + zero-leak `ReclaimAndReset`, and causal actor migration), and separate-tree `1x -> 8x` Release scaling benchmarks (`benchmarks/hardware-network/Hermjoll.HardwareNetwork.Benchmarks/`), wired into `Hermjoll.slnx`, `tooling/scripts/verify.sh`, and `.github/workflows/ci.yml` (`458/458` full-solution tests passing across `31` projects, `0` warnings / `0` errors, `dotnet format --verify-no-changes` clean; `1x -> 8x` Release scaling: `hw-net-nic-flip-fetch` `8.59x` work / `8.41x` alloc, `hw-net-e2e-io-pipeline` `7.88x` work / `8.00x` alloc, `hw-net-cluster-routing-scale` `8.21x` work / `7.28x` alloc — all PASS `<= 9.0x`). Independent 3-pass V-model audit (`auditor-hwnet`) caught and resolved 5 concrete defects (`NicFlipUnderlay.Dispose()` passing `_subscriptionId` instead of `NicStreamMask.All` to `Unsubscribe`, `UdpEncapBackend` RX/TX `BufferCap` disposal concurrency races, `VirtualHardwareNode.Dispose()` missing `DetachNic()`, `BenchNicFlipUnderlay.Dispose()` no-op + unchecked `AllocPacketBuffer` + missing partial-init cleanup in `ClusterRoutingScaleBenchmark.Prepare()`, and a pre-start `Task.Run(..., cts.Token)` flake in `AuditRegressionTests.cs`). Ready to unblock `R4-02` as soon as `R4-01` seals.

### R4-01 — 2026-12-08T21:18Z

Accepted the complete HermjollOS core architecture specifications in the Obsidian vault (`docs/Specs/HermjollOS/`: `README.md`, `capability-model.md`, `microkernel-abi.md`, `identity.md`, `orthogonal-persistence.md`, `micropayments.md`, linked in `docs/Specs/HermjollOS.md`): strict POLA (zero ambient authority) unified 3-layer `OsCap` (`HardwareCap` 16 B / `ReadCap` 68 B / PQ-signed `"HCAP"` `CapToken` + `CapBridge`), coarse hardware bitmask + composable fail-closed `Caveat` chains, 3-tier revocation (`O(1)` hardware generation bump, linear `RevokeHandle` transitive membranes, and `NotAfter`/`SignedRoot` `revocation_epoch`), and truthful `CapDescriptor` introspection (`CapError` `0x8200..0x823F`); minimal verified `"HBMF"` `BootManifest` microkernel TCB spawning strictly attenuated user-space OS services, `CompartmentManager`, hierarchical conservative `BudgetSlice` fair scheduling (`RealtimeUi`/`Interactive`/`Background` + tile masks), and Erlang/OTP supervision with attenuated `LogStream`/`InspectPort`/`CodeUpgrade` ports (`KernelError` `0x8240..0x827F`); hierarchical `Domain` + single-owner transferable `Persona` (`OwnershipTransferCert` & multi-`Domain` `MembershipCert`s), 3-tier PQ-agile key hierarchy (`Hybrid Ed25519 + ML-DSA-65`) with owned-`Persona` `PersonaKeyResetCert` & `M-of-N` guardian recovery, local machine `Locked`/`Unlocked` Argon2id vault gate, capability-enforced Introduction Protocol (`ContactCap`/`CommentCap` + shared-`Domain` `AutoIntroPolicy` + mutual-contact vouching), and Zooko-safe Petname + `Domain`-Scoped Directory naming (`IdentityError` `0x8280..0x82BF`); unified `T0`–`T3` `RegionImage` demand-paging over `R3-02` `TieredCacheEngine`/`PinSet`, incremental copy-on-write `"HCHK"` checkpoints + workspace causal barriers, atomic two-phase `SignedRoot` commit + bounded `"HDLT"` `(MergeChoice, IoReply)` delta-log crash recovery, and non-destructive Undo & fork preservation (`PersistenceError` `0x82C0..0x82FF`); and currency-agnostic PQ-signed bidirectional Payment Channels + `O(1)` monotonic `"HVCH"` `PaymentVoucher`s over pluggable `ISettlementAdapter` rails, capability-scoped `BudgetCap` + `"HQUO"` `PriceQuote` metering integrated with `IStorageQuotaPolicy`/`StorageReceipt`, stale-close dispute protection, and zero-fee `Domain` peering (`PaymentError` `0x8300..0x833F`). Pure specification milestone (unit tests and `1x -> 8x` scaling benchmarks `n/a (pure specification milestone)`; negative controls defined for `R4-02`..`R4-05`; iteratively reviewed and approved by the human architect). Unblocked `R4-02` and `R5-01`.

### R4-02 — 2026-12-08T22:01Z

Implemented the C# 15 / .NET 11 HermjollOS capability microkernel and isolated execution runtime (`os/microkernel/Hermjoll.OS.Microkernel/`: `Boot/` verified `"HBMF"` `BootManifest` codec + `BootTrustAnchor` PQ `SignedRoot` verification + anti-rollback + `IsaValidator` check + 5-stage `KernelBoot` + `IKernelFaultInjector`; `Capabilities/` unified 3-layer `OsCap` [`HardwareCap`/`ReadCap`/`CapToken` `"HCAP"` PQ delegation chain up to 16 hops] + all 8 fail-closed `Caveat` kinds with chained ancestor `CaveatSegment` two-phase commit + `O(1)` `CapabilityTable` + parent-chained transitive `Membrane`/`RevokeHandle` + `CapBridge` + zero-secret `InspectCap` `CapDescriptor`; `Isolation/` 40-byte `BudgetSlice` with strict `UncommittedAvailable` conservation & monotonic priority/tile-mask + `CompartmentManager` ABI `0x0100..0x0107` backed by `Laeradr.Simulator.ChipSimulator` + `O(1)` 3-priority `HierarchicalScheduler` [`RealtimeUi`/`Interactive`/`Background`] + Erlang/OTP `Supervisor` [`OneForOne`/`Escalate`/`FreezeForDebug`/`TerminateSilent`] + credit-gated `LogStream`, read-only `InspectPort`, and `IsaValidator`-gated `CodeUpgradePort` with 1-step rollback), test suite (`os/microkernel/Hermjoll.OS.Microkernel.Tests/`), and separate-tree `1x -> 8x` Release scaling benchmarks (`benchmarks/os-microkernel/Hermjoll.OS.Microkernel.Benchmarks/`), wired into `Hermjoll.slnx`, `tooling/scripts/verify.sh`, and `.github/workflows/ci.yml` (`38/38` microkernel tests passing / `496/496` full-solution tests across `34` projects, `94.80%` line / `88.15%` branch coverage on `Hermjoll.OS.Microkernel`, `0` warnings / `0` errors, `dotnet format --verify-no-changes` clean; `1x -> 8x` Release scaling: `os-microkernel-cap-table-auth` `7.94x` work / `8.01x` alloc, `os-microkernel-token-chain-verify` `8.10x` work / `8.00x` alloc, `os-microkernel-compartment-lifecycle` `8.27x` work / `8.09x` alloc, `os-microkernel-scheduler-dispatch` `7.92x` work / `7.96x` alloc — all PASS `<= 9.0x`). Independent 3-pass security & systems audit (`auditor-kernel`) caught and resolved 11 real security/isolation/concurrency defects (chained `CaveatSegment` preventing stateful caveat reset on `Attenuate`, parent-chained `Membrane` & caretaker `RevokeHandle` + partial-insert cleanup, fail-closed `CapToken.Verify` for direct `OsCap.FromToken`, `BudgetSlice` `UncommittedAvailable` & `Available.StepsPerEpoch` conservation across tree depth, non-root `SpawnCompartment` `InitialCapHandles` POLA enforcement + `targetCompartmentId`/`RestartPolicy`/`LogRingCapacityBytes` checks, atomic caretaker+`CapBridge` two-phase commit, `KernelBoot` non-colliding actor ID + Stage-1 `entryIndex` bounds + deferred `ClaimHardwareDevices` guaranteeing zero leaked device claims on Stage 1/2 failure + unconditional `signedRootObj` hash check + duplicate service-name rejection, `preferredTileId >= _chipTileCount` guard + scheduler re-routing after `AdjustBudget`, `CodeUpgradePort` `FrozenFault`/`MaxNodeSlots`/`ContentHash` + `TriggerFault(0)` guard + `OneForOne` secondary-actor cleanup, and acyclic `Lock` synchronization + saturating `LogStream.GrantCredits` + `Caveat.CreateRaw` & `CapToken.Verify` holder/expiry tightening) with dedicated regression tests in `AuditRegressionTests.cs`. Unblocked `R4-03` and `R4-04` in parallel.

### R4-03 — 2026-12-09T00:34Z

Implemented the C# 15 / .NET 11 HermjollOS transparent 4-tier caching and orthogonal persistence manager (`os/persistence/Hermjoll.OS.Persistence/`: `ChipMem/` `"HRGN"` zero-fixup `RegionImage` codec + `ChipMemPager` `T0 <-> T1` demand paging, `O(1)` dirty-bit tracking, `HotChip` pinning, cancellation-safe 3-state CAS fault waiter queue, and `InjectT0SramPressure`; `DiskNet/` Castagnoli `Crc32C` + `TieredRegionStore` bridging `TieredCacheEngine`/`DiskContentStore`/`PinSet`/`SignedRootTable`/`FlipPeerNode` with `ReadCap` ChaCha20-Poly1305 zero-plaintext confidentiality, `QuotaBytes`, strict `CacheOnly`, and automatic `T2` bit-flip self-healing from `T3`; `Checkpoints/` 176-byte `"HCHK"` `CheckpointSnapshot` + sealed key-bag + `"HDLT"` CRC-32C delta journal with torn-tail recovery & sequence-floor seeding + `PersistenceManager` ABI `0x0300..0x0306` with revocable/attenuatable `PersistenceCapability`, `O(dirty)` two-phase copy-on-write checkpoints, encrypted `CreateWorkspaceBarrier`, non-destructive Undo, durable fork preservation & verified `ResolveForkMergeAsync`, and deterministic `RecoverAfterPowerLossAsync`), test suite (`Hermjoll.OS.Persistence.Tests`), and separate-tree `1x -> 8x` Release scaling benchmarks (`benchmarks/os-persistence/Hermjoll.OS.Persistence.Benchmarks/`), wired into `Hermjoll.slnx`, `verify.sh`, and CI (`30/30` tests passing, `94.11%` line / `85.01%` branch coverage, `0` warnings / `0` errors; `1x -> 8x` Release scaling: `os-persist-t0-t1-paging` `8.85x` work / `6.36x` alloc, `os-persist-incremental-checkpoint` `7.92x` work / `7.86x` alloc, `os-persist-delta-journal-recovery` `8.44x` work / `8.43x` alloc, `os-persist-pinset-gc-and-undo` `8.09x` work / `8.08x` alloc — all PASS `<= 9.0x`). Independent 2-pass audit (`auditor-persist`) caught and resolved 9 real crash-consistency/security/concurrency/scaling defects (non-destructive dirty `T0` spill & checkpoint dirty preservation, SHA-256 integrity vs. `ReadCap` auth separation + pin/quota self-heal preservation, `DeltaJournal` sequence floor across reboot & locked `ReadAndRecover`, pin-first Phase-2 commit & recovery re-pinning, `0x0300..0x0306` capability enforcement, signer/namespace binding + durable remote fork heads + delta-before-`T0` recovery + verified merge, canceled-waiter region deadlock fix, encrypted workspace `InFlightMessages`, and deferred-GC retention unpin outside lock + redesigned `os-persist-incremental-checkpoint`) with `AuditRegressionTests.cs`.

### R4-04 — 2026-12-09T00:34Z

Implemented the C# 15 / .NET 11 HermjollOS cryptographic identity management and micropayment capability services (`os/identity-payments/Hermjoll.OS.IdentityPayments/`: `Identity/` immutable 32-byte self-certifying `PrincipalId` + Zooko-safe base32 fingerprint, hierarchical `Domain` [`max_depth = 16`] + single-owner transferable `Persona` [`OwnershipTransferCert` & multi-`Domain` `MembershipCert`s], 3-tier PQ-agile key hierarchy [`Ed25519`/`ML-DSA-65`/`Hybrid Ed25519 + ML-DSA-65`] with historical non-revoked `SigningSubkeyCert` retention, owned-`Persona` `PersonaKeyResetCert`, `GF(256)` Shamir `M-of-N` + `X25519 + ML-KEM-768` guardian recovery with cancelable time-locks, RFC 9106 Argon2id + ChaCha20-Poly1305 `LocalVaultGate` [`Locked`/`Unlocked` + zeroization + multi-user isolation], capability-enforced Introduction Protocol [`ContactCap`/`CommentCap`, shared-`Domain` `AutoIntroPolicy`, mutual-contact vouching], and 4-layer Zooko-safe `DisplayIdentity` inside `IdentityService` ABI `0x0200..0x020A`; `Payments/` `"HQUO"` `PriceQuote` & `"HVCH"` `PaymentVoucher` canonical PQ codecs, `ISettlementAdapter` [`InMemorySettlementAdapter` with escrowed dispute window & `FinalizeChannel` + `DomainCreditSettlementAdapter`], `PaymentService` ABI `0x0400..0x0405` with atomic `BudgetCap`/`ConfirmAboveMicrounits`/`Membrane` revocation & ancestor budget clamping, and concrete `MicropaymentStorageQuotaPolicy : IStorageQuotaPolicy`), test suite (`Hermjoll.OS.IdentityPayments.Tests`), and separate-tree `1x -> 8x` Release scaling benchmarks (`benchmarks/os-identity-payments/Hermjoll.OS.IdentityPayments.Benchmarks/`), wired into `Hermjoll.slnx`, `verify.sh`, and CI (`29/29` tests passing / `556/556` full-solution tests across `40` projects, `97.34%` line / `90.89%` branch coverage, `0` warnings / `0` errors; `1x -> 8x` Release scaling: `os-idpay-principal-and-petname-lookup` `8.22x` work / `8.00x` alloc, `os-idpay-cert-chain-verify` `8.06x` work / `8.00x` alloc, `os-idpay-voucher-spend-accept` `8.13x` work / `7.97x` alloc, `os-idpay-channel-batch-settle` `8.33x` work / `8.00x` alloc — all PASS `<= 9.0x`). Independent 2-pass cryptographic & accounting audit (`auditor-idpay`) caught and resolved 10 real defects (multi-user vault isolation across all privileged opcodes, authoritative `tracking.Grant` + `RevocationEpoch` + symmetric auto-intro revocation, escrowed settlement during dispute window + departmental dispute totals, 3-tier `PrincipalId` binding + post-rotation device revocation + active `TryGetPrincipalByDeviceNodeId`, historical `SigningSubkeyCert` retention for `IssuedTicks` settlement, unknown `PaymentVoucherFlags`/`ProviderPrincipalId`/`Seq`/`ExpiryTicks` & `MicropaymentStorageQuotaPolicy` payee binding, fail-closed ownership transfer rotation & `TransferAccept` consistency, `LocalVaultGate` TOCTOU & Argon2id bounds, `HybridKemKeyPair`/`IdentityCertificates` exception/canonical/overflow hardening, and `QueryLedgerAndBudget` ancestor clamping + `MaxDelegationDepth = 16`) with `AuditRegressionTests.cs`. Together with `R4-03`, unblocked `R4-05`.

## Task status log

### R3-01/io-cap-model — 2026-12-07T02:17Z [Active]

Started `R3-01` hardware interface design with foundational sub-task `io-cap-model` (`docs/Specs/Hardware/io-capability-model.md`). Reviewed accepted upstream specs (`R0-01` `ADR-001`, `R1-01` Verdandi effects/linearity, `R2-01` Laeradr universal actor messaging & edge-tile I/O boundary) and sealed `R2-04` simulator interfaces (`IEdgeTileActor`, `ClockEdgeActor`, `CapPermissions`, `ReplayLog`, `IFaultInjector`); presenting core capability-binding and I/O transport design decisions to the human architect.

### R3-01/io-cap-model — 2026-12-07T02:21Z [Verifying]

Authored `docs/Specs/Hardware/io-capability-model.md` (`status: Proposed`) and `docs/Specs/Hardware/README.md` (`status: Draft`) recording all four architect-approved decisions (`DeviceDirectory` at `actorId = 0` + `Clock` at `actorId = 1`, linear `BufferCap`/`EXT_MEM` zero-copy bulk handoff, credit-based `Subscribe` push + `Later[T]`, and Verdandi `Linear` device handles with `does Error[HardwareError]`). Handed off to the human architect for review before sealing `io-cap-model` and unlocking `display-spec`, `input-spec`, and `nic-spec`.

### R3-01/io-cap-model — 2026-12-07T02:43Z [Verifying]

Incorporated Approach 1 hot-plug and hot-unplug lifecycle into `docs/Specs/Hardware/io-capability-model.md` (Section 3 & 3.1): credit-based `DeviceDirectory` `Subscribe` (`DeviceAttached` / `DeviceDetached` / zero-credit `ManifestResyncRequired`), monotonic `device_id` and `manifest_epoch`, race-free `Subscribe`-then-`ListDevices` initialization, automatic generation bump + `Later[BufferCap]` abort (`ERR(DeviceDisconnected)`) + subscription teardown on detach, device-detach vs. port-link boundary, replay/fault-injection coverage, and negative controls. Ready for final architect sign-off.

### R3-01/io-cap-model — 2026-12-07T02:45Z [Done]

Human architect approved `docs/Specs/Hardware/io-capability-model.md` (`status: Accepted`). Sealed `R3-01/io-cap-model` and unblocked `display-spec`, `input-spec`, and `nic-spec` in parallel.

### R3-01/display-spec — 2026-12-07T02:45Z [Active]

Started `docs/Specs/Hardware/display-interface.md` design interview (pixel format, custom 3D command-list extension boundary, VSync/presentation modes).

### R3-01/input-spec — 2026-12-07T02:45Z [Active]

Started `docs/Specs/Hardware/input-and-sensors.md` design interview (device granularity, scancodes/UTF-8, pointer absolute/relative modes, 3-axis accelerometer units/rates).

### R3-01/nic-spec — 2026-12-07T02:45Z [Active]

Started `docs/Specs/Hardware/network-interface.md` design interview (protocol-agnostic L2 framing/MTU for `R3-02` FLIP-inspired protocol, `BufferCap` TX/RX ring handoff, dual-mode simulator backing).

### R3-01/display-spec — 2026-12-07T02:49Z [Verifying]

Authored `docs/Specs/Hardware/display-interface.md` (`status: Proposed`): mandatory `RGBA8888` sRGB (64-byte-aligned row stride) + optional `RGBA16F` HDR, `VSync` and `Mailbox` linear `BufferCap` presentation with optional `dirty_rect`, credit-gated `VSync` / `ModeChanged` / connector link events, reserved feature-flagged `SubmitCommandList` hook for `R5-01`, deterministic replay/fault hooks, and negative controls. Ready for architect sign-off.

### R3-01/input-spec — 2026-12-07T02:49Z [Verifying]

Authored `docs/Specs/Hardware/input-and-sensors.md` (`status: Proposed`): separate hot-pluggable logical devices (`Keyboard`, `Pointer`, `Accelerometer3Axis`) under `DeviceKind = 0x0003`, common 24-byte timestamped `InputEventHeader`, USB HID Usage IDs + modifiers + optional UTF-8 codepoint, switchable Absolute/Relative pointer with coalesced motion/scroll and lossless discrete buttons/keys + ordering barrier, right-handed SI `f32` `(ax, ay, az)` accelerometer (`0..200 Hz`, coalesce-to-latest + `SampleNow`), and negative controls. Ready for architect sign-off.

### R3-01/nic-spec — 2026-12-07T02:49Z [Verifying]

Authored `docs/Specs/Hardware/network-interface.md` (`status: Proposed`): protocol-agnostic 64-bit-addressed L2-style frames (`1500..9000 B` MTU, FLIP `0x88F0` tag, 48-bit MAC compatible), linear `BufferCap` TX handoff + pre-posted `BufferCap` RX pool + `<= 64 B` inline fast path, strict credit/RX-pool drop counters, dual-mode simulator backing (`VirtualSwitchBackend` + `UdpEncapBackend`), replay/fault hooks, and negative controls. Ready for architect sign-off.

### R3-01/input-spec — 2026-12-07T16:13Z [Verifying]

Updated `docs/Specs/Hardware/input-and-sensors.md` (`InputSubKind = 0x03`) from 3-axis accelerometer to unified AR-ready **6-axis `Imu`** (`IMU_HAS_LINEAR_ACCEL`, `IMU_HAS_ANGULAR_VEL`, reserved `IMU_HAS_MAGNETOMETER`): co-latched SI `f32` `(ax, ay, az)` in m/s² + `(gx, gy, gz)` in rad/s on one shared `clock_ticks`, `GetImuInfo`/`ConfigureImu`/`SampleNow`, configurable `0..1000 Hz` sample rate + accel/gyro full-scale ranges, `ImuSampleEvent` with `valid_axes_mask`, and updated `docs/Specs/Hardware/README.md` and `io-capability-model.md` for consistency. Ready for final architect sign-off.

### R3-01/display-spec — 2026-12-07T16:22Z [Done]

Human architect approved `docs/Specs/Hardware/display-interface.md` (`status: Accepted`). Sealed `R3-01/display-spec`.

### R3-01/input-spec — 2026-12-07T16:22Z [Done]

Human architect approved `docs/Specs/Hardware/input-and-sensors.md` (`status: Accepted`) with the unified 6-axis `Imu` specification. Sealed `R3-01/input-spec`.

### R3-01/nic-spec — 2026-12-07T16:22Z [Done]

Human architect approved `docs/Specs/Hardware/network-interface.md` (`status: Accepted`). Sealed `R3-01/nic-spec`.

### R3-01 — 2026-12-07T16:22Z [Done]

Sealed `R3-01` (all 4 sub-tasks `Done:`, all specs `Accepted` in `docs/Specs/Hardware/`, linked in `docs/Specs/Laeradr.md`). Unblocked `R3-03` alongside `R3-02`.

### R3-02/addressing — 2026-12-07T18:10Z [Active]

Started `R3-02` FLIP-inspired networking and content-addressed caching design with foundational sub-task `addressing` (`docs/Specs/Network/content-addressing.md`). Reviewed sealed `R1-01` Verdandi AST hashing, `R2-01`/`R2-02` `ContentHash` (32-byte SHA-256) & 64-byte `CHUNK` leaves, and `R3-01` protocol-agnostic NIC contract; presenting core content-addressing, chunking, Merkle object-graph, and confidentiality decisions to the human architect.

### R3-02/addressing — 2026-12-07T18:13Z [Verifying]

Authored `docs/Specs/Network/content-addressing.md` (`status: Proposed`) and `docs/Specs/Network/README.md` (`status: Draft`) recording all four architect-approved decisions (domain-separated 32-byte SHA-256 reusing `R2-02` `ContentHash` + `HashAlg` agility byte, Fixed 4 KiB structured chunking + deterministic FastCDC `4..64 KiB` with `64 KiB` hard cap, 6-kind canonical binary Merkle DAG with `O(log n)` seeking & `O(links)` traversal, and ciphertext-addressed AEAD `ReadCap` encryption). Handed off to the human architect for review before sealing `addressing` and proceeding to `ip-protocol`.

### R3-02/addressing — 2026-12-07T20:36Z [Verifying]

Updated `SignedRoot` in `docs/Specs/Network/content-addressing.md` to be post-quantum signature-agile (32-byte `SignedRootHeader` with `sig_alg`, `pubkey_len`, `sig_len`, `signer_id_hint`, and variable-length key/signature bytes supporting `Ed25519`, `ML-DSA-65`, `Hybrid Ed25519 + ML-DSA-65`, and reserved `SLH-DSA-SHA2-128s`), reserved `HashAlg = 0x03` (`SHA-384`) for future `version = 2` CNSA-2.0 envelopes, and added `SignedRoot` length/algorithm negative controls. Ready for final architect sign-off.

### R3-02/addressing — 2026-12-07T21:15Z [Done]

Human architect approved `docs/Specs/Network/content-addressing.md` (`status: Accepted`). Sealed `R3-02/addressing` and unblocked `R3-02/ip-protocol`.

### R3-02/ip-protocol — 2026-12-07T21:15Z [Active]

Started `docs/Specs/Network/ip-protocol.md` design interview (FLIP location-independent addressing, dual raw-NIC `0x88F0` + UDP/IP underlay framing, hybrid PQ session security, and peer discovery / SACK reliability).

### R3-02/ip-protocol — 2026-12-07T21:18Z [Verifying]

Authored `docs/Specs/Network/ip-protocol.md` (`status: Proposed`) recording all four architect-approved decisions (self-certifying `NodeId` + migratory cryptographic `FlipAddr` with `FlipRouteTable`, unified 32-byte-header `FlipPacket` over both raw `R3-01` NIC `0x88F0` and UDP/IP `4318`, 1-RTT Noise-inspired mutual-auth handshake with hybrid PQ `X25519 + ML-KEM-768` + `ChaCha20-Poly1305` AEAD + stateless anti-amplification cookie, dual-scope LAN `LOCATE`/`HEREIS` + WAN XOR-DHT discovery, single-`u64` `SACK` 64 KiB block transfer, AIMD congestion control, and per-sender causal `ActorSend`). Handed off to the human architect for review before sealing `ip-protocol` and proceeding to `cache-policy`.

### R3-02/ip-protocol — 2026-12-07T21:46Z [Done]

Human architect approved `docs/Specs/Network/ip-protocol.md` (`status: Accepted`). Sealed `R3-02/ip-protocol` and unblocked `R3-02/cache-policy`.

### R3-02/cache-policy — 2026-12-07T21:46Z [Active]

Started `docs/Specs/Network/caching-semantics.md` design interview (multi-tier `network -> disk -> memory -> chip` eviction/promotion, Merkle-DAG pinning & GC, `SignedRoot` coherence/fork semantics, and replication / `R4-04` storage quota hooks).

### R3-02/cache-policy — 2026-12-07T22:00Z [Verifying]

Authored `docs/Specs/Network/caching-semantics.md` (`status: Proposed`) recording all four architect-approved decisions (kind-aware `O(1)` S3-FIFO scan-resistant eviction across `T0`–`T3` with singleflight demand promotion & bounded sibling prefetch, durable local `PinSet` + iterative epoch mark-and-sweep GC + flat signed `PinManifest` for untrusted encrypted pinners, causal monotonic `SignedRoot` convergence with explicit fork preservation & `CacheOnly`/`StaleWhileRevalidate`/`QuorumFresh` freshness modes, and opportunistic caching + `RF = k` push replication with signed `StorageReceipt` proofs & pluggable `IStorageQuotaPolicy` for `R4-04`). Handed off to the human architect for final review to seal `cache-policy` and `R3-02`.

### R3-02/cache-policy — 2026-12-07T22:06Z [Done]

Human architect approved `docs/Specs/Network/caching-semantics.md` (`status: Accepted`). Sealed `R3-02/cache-policy`.

### R3-02 — 2026-12-07T22:06Z [Done]

Sealed `R3-02` (all 3 sub-tasks `Done:`, all specs `Accepted` in `docs/Specs/Network/`, linked in `docs/Specs/HermjollOS.md`). Unblocked `R3-04` and `R4-01` alongside `R3-03`.

### R3-03/display-dev — 2026-12-07T22:29Z [Active]

Dispatched parallel `worker-periph` subagent to implement `R3-03` simulated RGBA framebuffer display edge actor (`DisplayEdgeActor`) and Avalonia `WriteableBitmap` viewport per `docs/Specs/Hardware/display-interface.md`.

### R3-03/input-dev — 2026-12-07T22:29Z [Active]

Dispatched parallel `worker-periph` subagent to implement `R3-03` simulated `KeyboardEdgeActor`, `PointerEdgeActor`, and unified 6-axis `ImuEdgeActor` + Avalonia virtual controls per `docs/Specs/Hardware/input-and-sensors.md`.

### R3-03/nic-dev — 2026-12-07T22:29Z [Active]

Dispatched parallel `worker-periph` subagent to implement `R3-03` dual-mode protocol-agnostic `NicEdgeActor` (`VirtualSwitchBackend` + `UdpEncapBackend`) per `docs/Specs/Hardware/network-interface.md`.

### R3-04/content-store — 2026-12-07T22:29Z [Active]

Dispatched parallel `worker-net` subagent to implement `R3-04` content-addressed `"HJOB"` Merkle object store, Fixed 4 KiB + FastCDC chunkers, PQ-agile `SignedRoot`, and ciphertext-addressed AEAD `ReadCap` per `docs/Specs/Network/content-addressing.md`.

### R3-03/display-dev — 2026-12-07T22:59Z [Verifying]

Implemented `DisplayEdgeActor` (`RGBA8888`/`RGBA16F`, 64B-aligned stride, `VSync`/`Mailbox`, `dirty_rect`, `SubmitCommandList` rejection, VSync coalescing) and Avalonia `WriteableBitmap` viewport (`Laeradr.Workbench`). Handed off to independent `auditor-periph`.

### R3-03/input-dev — 2026-12-07T22:59Z [Verifying]

Implemented `KeyboardEdgeActor`, `PointerEdgeActor`, and unified 6-axis `ImuEdgeActor` + Avalonia virtual controls & `WorkbenchViewModel`. Handed off to independent `auditor-periph`.

### R3-03/nic-dev — 2026-12-07T22:59Z [Verifying]

Implemented protocol-agnostic `NicEdgeActor` with `VirtualSwitchBackend` (deterministic learning switch, `IFaultInjector`, partition/heal) and `UdpEncapBackend` (`System.Net.Sockets`). Handed off to independent `auditor-periph`.

### R3-03/periph-bus — 2026-12-07T22:59Z [Verifying]

Implemented `DeviceDirectoryEdgeActor` (hot-plug/unplug, `manifest_epoch`, `ManifestResyncRequired`), `BufferCapTable`, `CreditSubscriptionStream`, and `PeripheralBus` wired into `ChipSimulator` (`26/26` tests passing, `96.22%` line / `91.18%` branch coverage, `4/4` `1x -> 8x` scaling benchmarks PASS `<= 9.0x`, `0` warnings/errors). Handed off to independent `auditor-periph`.

### R3-03/display-dev — 2026-12-07T23:06Z [Active]

Returned for audit fixes: `ComputeAlignedStride` overflow & `SetDynamicViewportSize` `uint*uint` overflow, mode/viewport resize with queued presents leaking `BufferCap`s, and `MainWindow.BlitFramebufferToBitmap` unmanaged `Marshal.Copy` bounds safety.

### R3-03/input-dev — 2026-12-07T23:06Z [Active]

Returned for audit fixes: `PointerEdgeActor` partial `Unsubscribe` head-of-line deadlock and stale queue/counter clearing on `Unsubscribe` in `PointerEdgeActor`/`KeyboardEdgeActor`.

### R3-03/nic-dev — 2026-12-07T23:06Z [Active]

Returned for audit fixes: `HandleDrainRxBuffers` negative `int` crash & 64->32 truncation, `HandleAllocPacketBuffer` `OverflowException`, `_activeMtu > MaxMtu` clamp, RX pool head-of-line wedge after MTU increase, and `UdpEncapBackend` cross-thread/disposal races.

### R3-03/periph-bus — 2026-12-07T23:06Z [Active]

Returned for audit fixes: `CreditSubscriptionStream.TryPush` reentrancy `uint` underflow, `DeviceManifest.Decode` signed `int` overflow, `PeripheralBus` delayed-command LIFO ordering & immediate detach abort, `DeviceDirectoryEdgeActor` 64->32 `device_id` truncation, thread safety across `BufferCapTable`/`PeripheralBus`/`WorkbenchViewModel`, and `DisplayPresentBenchmark` setup-in-`Run` allocation masking.

### R3-03/periph-bus — 2026-12-07T23:18Z [Verifying]

All 11 audit defects fixed across `display-dev`, `input-dev`, `nic-dev`, and `periph-bus` with 10 dedicated regression tests in `AuditRegressionTests.cs` (`36/36` tests passing, `95.79%` line / `90.26%` branch coverage on `Laeradr.Peripherals`, `4/4` `1x -> 8x` Release benchmarks PASS `<= 9.0x` including `8.00x` exact alloc on `laeradr-periph-display-present`, `0` warnings/errors). Returned to `auditor-periph` for Pass-2 verification.

### R3-03/display-dev — 2026-12-07T23:21Z [Verified]

Pass-2 independent audit verified `DisplayEdgeActor`, `DisplayTypes`, `FramebufferBlitter`, `MainWindow`, and `DisplayPresentBenchmark` completely clean.

### R3-03/input-dev — 2026-12-07T23:21Z [Verified]

Pass-2 independent audit verified `KeyboardEdgeActor`, `PointerEdgeActor`, and 6-axis `ImuEdgeActor` completely clean.

### R3-03/nic-dev — 2026-12-07T23:21Z [Active]

Pass-2 audit caught `NicEdgeActor` `HandlePostRxBuffer` `_activeMtu` TOCTOU check outside `_rxLock` and `ushort _txInFlight` wrap-around to `65535` on mid-TX `ResetDevice`; returned to `worker-periph`.

### R3-03/periph-bus — 2026-12-07T23:21Z [Active]

Pass-2 audit caught unsynchronized `DeviceDirectoryEdgeActor` access to `_actorDirectory` and `_devicesByActorId` under concurrent `UdpEncapBackend` RX dispatch; returned to `worker-periph`.

### R3-03/nic-dev — 2026-12-07T23:24Z [Verifying]

Fixed `NicEdgeActor` `HandlePostRxBuffer` `_activeMtu` TOCTOU and mid-TX `ResetDevice` `_txInFlight` wrap-around with regression test (`38/38` tests passing). Returned to `auditor-periph` for Pass-3 sign-off.

### R3-03/periph-bus — 2026-12-07T23:24Z [Verifying]

Fixed `DeviceDirectoryEdgeActor` `_dirLock -> _busLock -> ∅` lock ordering and `_actorDirectory` synchronization with concurrent stress test (`38/38` tests passing, `95.98%` line / `90.36%` branch coverage, `4/4` scaling benchmarks PASS `<= 9.0x`). Returned to `auditor-periph` for Pass-3 sign-off.

### R3-03/nic-dev — 2026-12-07T23:25Z [Verified]

Pass-3 independent audit confirmed PASS (`HandlePostRxBuffer` locked `_activeMtu`, guarded `_txInFlight` under mid-TX reset, zero remaining defects).

### R3-03/periph-bus — 2026-12-07T23:25Z [Verified]

Pass-3 independent audit confirmed PASS (`DeviceDirectoryEdgeActor` acyclic lock hierarchy `_dirLock -> _busLock -> ∅`, `38/38` tests passing, `95.98%` line / `90.36%` branch coverage, `4/4` `1x -> 8x` scaling benchmarks PASS `<= 9.0x`). Queued to land with Wave 7.

### R3-03 — 2026-12-07T23:25Z [Verified]

All 4 sub-tasks (`display-dev`, `input-dev`, `nic-dev`, `periph-bus`) passed 3-pass independent V-model verification (13 real defects caught and resolved with regression tests). Queued for batched Wave 7 seal once `R3-04` verifies.

### R3-04/content-store — 2026-12-08T17:50Z [Verifying]

Implemented `"HJOB"` canonical object codec, domain-separated SHA-256 `ContentHash`, Fixed 4 KiB & deterministic FastCDC chunkers, balanced fan-out-128 `MerkleBranch` + `O(log n)` range reader, PQ-agile `SignedRoot` (`Ed25519`/`ML-DSA-65`/`Hybrid`), AEAD `ReadCap` (`ChaCha20Poly1305`/`AesGcm`), and `InMemoryContentStore`/`DiskContentStore`. Handed off to independent `auditor-net`.

### R3-04/transport — 2026-12-08T17:50Z [Verifying]

Implemented FLIP `NodeId`/`FlipAddr`/`FlipRouteTable`, 32B `FlipWireHeader` + `InnerFrameHeader`, 1-RTT hybrid PQ `X25519 + ML-KEM-768` handshake + stateless `HandshakeCookie` + 256-packet anti-replay window, LAN `LOCATE`/`HEREIS` + XOR-DHT, single-`u64` `BlockSack` transfer, causal `ActorSend` migration, and `SimulatedFlipNetwork`/`UdpFlipUnderlay`. Diagnosed and fixed out-of-order `BlockFrag` arrival ahead of `PushBlock` offer that hung `ReplicationManager` test (`30/30` tests now pass in `479 ms`). Handed off to independent `auditor-net`.

### R3-04/cache-mgr — 2026-12-08T17:50Z [Verifying]

Implemented kind-aware `S3FifoCache`, durable `PinSet` + checksummed journal + iterative GC + `PinManifest`, fork-preserving `SignedRootTable` + freshness modes, `ReplicationManager` + `StorageReceipt` + `IStorageQuotaPolicy`, and `TieredCacheEngine`. Handed off to independent `auditor-net`.

### R3-04/net-bench — 2026-12-08T17:50Z [Verifying]

Built separate-tree `1x -> 8x` Release benchmarks (`3/4` PASS: `fixed` `8.65x`, `fastcdc` `8.18x`, `flip-aead-sack` `8.25x`; `s3fifo-and-gc` at `10.19x` work / `8.01x` alloc to be hardened alongside audit findings and coverage expansion from `84.38%` to `>= 92%`). Handed off to independent `auditor-net`.

### R3-04/content-store — 2026-12-08T17:58Z [Active]

Returned for audit fixes (Defects 1–2): iterative post-order subtree height memoization in `ValidateMerkleDag`/`VerifyCompleteDag`, `SeekLeaf` `LogicalSize == childSize` + `CompressedZstd` + `localOffset` overflow validation.

### R3-04/transport — 2026-12-08T17:58Z [Active]

Returned for audit fixes (Defects 3–12): move `HandshakeCookie` to fixed `HandshakeInit` prefix & cap/expire `_handshakeFrags`, wrap BouncyCastle/socket exceptions in `FlipHandshake`/`UdpFlipUnderlay`, enforce `2^32` rekey/nonce guard, random session IDs + verified `HandshakeResp` before waiter removal + `HandshakeCookie` source check + initiator `AllowClassicalSuite` check, `HEREIS` replay & `expectedResponderNodeId` hijack protection, `BlockReassembler` strict pre-latch validation & asymmetric MTU handling, session-scoped `_inboundPushTransfers`/`_outboundBlockTransfers`, `RouteTable`/`Congestion` thread safety, `totalBytes` bounds + caps/TTLs on push/actor queues, and `XorDht` bounded `_providers` + saturating TTL.

### R3-04/cache-mgr — 2026-12-08T17:58Z [Active]

Returned for audit fixes (Defects 13–19): `S3FifoCache` exact `LinkedList` Ghost queue & tombstone pin/unpin transitions, `PinSet` journal tail truncation & lease pruning, `SignedRootTable` multi-hop causal common-ancestor fork check, `TieredCacheEngine` thread-safe `S3FifoCache` + `Lazy<Task>` cancellation-safe singleflight + T2-only `TryPin` without `O(N^2)` GC, and `ReplicationManager` expired-receipt rejection + full `RecursiveDag` repair.

### R3-04/net-bench — 2026-12-08T17:58Z [Active]

Returned for scaling & coverage hardening: eliminate `InMemoryContentStore.EnumerateHashes` double-copy, pre-size `S3FifoCache`, calibrate `network-cache-s3fifo-and-gc` to avoid L2/L3 cliff (`<= 9.0x` work & alloc), and expand tests to `>= 92%` line / `>= 85%` branch coverage.

### R3-04/content-store — 2026-12-08T18:16Z [Verifying]

Fixed Defects 1–2 (iterative post-order `heightMemo` + cycle guard in `ValidateMerkleDag`/`VerifyCompleteDag`; `SeekLeaf` `LogicalSize == childSize`, `CompressedZstd`, and `localOffset` overflow checks) with regression tests. Returned to `auditor-net` for Pass-2 verification.

### R3-04/transport — 2026-12-08T18:16Z [Verifying]

Fixed Defects 3–12 (fixed-prefix `HandshakeCookie` + `_handshakeFrags` cap/TTL, wrapped BouncyCastle/socket exceptions, `2^32` rekey/nonce guard, random session IDs + verified `HandshakeResp` before waiter removal + `HandshakeCookie` source & `AllowClassicalSuite` checks, `HEREIS` replay & `expectedResponderNodeId` hijack prevention, `BlockReassembler` pre-latch validation & asymmetric MTU, session-scoped transfers, lock synchronization, push/actor DoS caps, and bounded `XorDht` + saturating TTL). Returned to `auditor-net` for Pass-2 verification.

### R3-04/cache-mgr — 2026-12-08T18:16Z [Verifying]

Fixed Defects 13–19 (`S3FifoCache` exact `LinkedList` Ghost queue & pin/unpin tombstoning, `PinSet` journal tail truncation & lease pruning, `SignedRootTable` multi-hop common-ancestor fork preservation & backing-store signature checks, `TieredCacheEngine` synchronized `S3FifoCache` + `Lazy<Task>` cancellation-safe singleflight + T2-only `TryPin` subgraph marking, and `ReplicationManager` expired-receipt rejection + full `RecursiveDag` repair). Returned to `auditor-net` for Pass-2 verification.

### R3-04/net-bench — 2026-12-08T18:16Z [Verifying]

All 4 `1x -> 8x` Release scaling benchmarks PASS `<= 9.0x` across 2 consecutive clean runs (`fixed` `8.52x`, `fastcdc` `8.23x`, `flip-aead-sack` `7.91x`, `s3fifo-and-gc` `8.00x–8.14x` work / `7.85x` alloc) and `Hermjoll.Network.CacheEngine` reaches `51/51` tests passing with `93.99%` line / `87.64%` branch coverage (`0` warnings/errors). Returned to `auditor-net` for Pass-2 verification.

### R3-04/content-store — 2026-12-08T18:18Z [Verified]

Pass-2 independent audit confirmed PASS (iterative post-order height memoization, `SeekLeaf` bounds & compression checks, zero remaining defects).

### R3-04/transport — 2026-12-08T18:18Z [Verified]

Pass-2 independent audit confirmed PASS (fixed-prefix `HandshakeCookie`, BouncyCastle/UDP hardening, `2^32` rekey/nonce guard, random session IDs, `HEREIS` replay & `HostEndpoint` hijack prevention, asymmetric-MTU `BlockReassembler`, session-scoped transfers, thread safety, DoS caps, bounded `XorDht`).

### R3-04/cache-mgr — 2026-12-08T18:18Z [Verified]

Pass-2 independent audit confirmed PASS (`S3FifoCache` exact Ghost ring & pin/unpin tombstoning, `PinSet` journal tail truncation, `SignedRootTable` multi-hop common-ancestor forks, thread-safe `TieredCacheEngine` strict singleflight & T2-only `TryPin`, `ReplicationManager` receipt validation & full `RecursiveDag` repair).

### R3-04/net-bench — 2026-12-08T18:18Z [Verified]

Pass-2 independent audit confirmed PASS (`51/51` tests, `93.99%` line / `87.64%` branch coverage, `4/4` `1x -> 8x` Release scaling benchmarks PASS `<= 9.0x`).

### R3-04 — 2026-12-08T18:18Z [Verified]

All 4 sub-tasks passed 2-pass independent cryptographic/systems V-model verification (19 real defects caught and resolved with regression tests). Queued for batched Wave 7 seal with `R3-03`.

### R3-03 — 2026-12-08T18:19Z [Done]

Sealed `R3-03` (`display-dev`, `input-dev`, `nic-dev`, `periph-bus`) after full-solution format/Release build/444-test gate and 4/4 `1x -> 8x` scaling benchmarks PASS `<= 9.0x`.

### R3-04 — 2026-12-08T18:19Z [Done]

Sealed `R3-04` (`content-store`, `transport`, `cache-mgr`, `net-bench`) after full-solution format/Release build/444-test gate and 4/4 `1x -> 8x` scaling benchmarks PASS `<= 9.0x`. Unblocked `R3-05` alongside `R4-01`.

### R3-05/virtual-net — 2026-12-08T19:16Z [Active]

Dispatched `worker-hwnet` subagent to build deterministic multi-node virtual FLIP/IP testbed bridging `R3-03` simulated `NicEdgeActor`s (`VirtualSwitchBackend` + `UdpEncapBackend`) to `R3-04`'s `IFlipUnderlay` (`tests/hardware-network/`), followed by end-to-end display/input/6-axis IMU/NIC + content-addressed fetch verification and separate-tree `1x -> 8x` scaling benchmarks (`benchmarks/hardware-network/`).

### R4-01/cap-model — 2026-12-08T19:16Z [Active]

Started `R4-01` HermjollOS architecture specification with foundational sub-task `cap-model` (`docs/Specs/HermjollOS/capability-model.md`); presenting core object-capability representation, attenuation, delegation, and revocation decisions to the human architect.

### R4-01/cap-model — 2026-12-08T19:27Z [Verifying]

Authored `docs/Specs/HermjollOS/capability-model.md` (`status: Proposed`) and `docs/Specs/HermjollOS/README.md` (`status: Draft`) recording all four architect-approved decisions (unified 3-layer `OsCap` [`HardwareCap` / `ReadCap` / PQ-signed `CapToken` + `CapBridge`], coarse hardware bitmask + composable structured `Caveat` chains, 3-tier revocation with transitive linear `RevokeHandle` membranes & remote `revocation_epoch` leases, and strict POLA + `CapDescriptor` introspection for `R5-01`). Handed off to the human architect for review before sealing `cap-model` and unlocking `kernel-abi` and `identity-spec` in parallel.

### R3-05/virtual-net — 2026-12-08T19:31Z [Verifying]

Implemented `NicFlipUnderlay`, `VirtualHardwareNode`, `VirtualHardwareCluster`, and 7 multi-node virtual-net/dual-mode/fault-injection/partition/replication E2E tests (`VirtualNetTestbedTests.cs`). Handed off to independent `auditor-hwnet`.

### R3-05/io-e2e — 2026-12-08T19:31Z [Verifying]

Implemented 4 end-to-end Verdandi->CodeBundle-over-NIC->ChipSimulator(1x1&4x4)->Display/Input/6-axis-IMU/replay/hot-unplug/actor-migration tests (`HardwareIoEndToEndTests.cs`, `11/11` total passing in `875 ms`, `0` warnings/errors) and 3 separate-tree `1x -> 8x` Release benchmarks (`hw-net-nic-flip-fetch` `7.99x–8.21x`, `hw-net-e2e-io-pipeline` `7.23x–8.06x`, `hw-net-cluster-routing-scale` `7.79x–8.18x`, all PASS `<= 9.0x`). Handed off to independent `auditor-hwnet`.

### R3-05/virtual-net — 2026-12-08T19:37Z [Active]

Returned from Pass-1 independent audit (`auditor-hwnet`) for Defects 1–3: `NicFlipUnderlay.Dispose()` passing `_subscriptionId` instead of `NicStreamMask.All` to `Unsubscribe`, `UdpEncapBackend` RX/TX `BufferCap` disposal concurrency races (`_rxRefillLock`, sink termination ordering, `TryAllocateFreshTxSlot` & `TransmitFrame` `_disposed` cleanup), and `VirtualHardwareNode.Dispose()` missing `DetachNic()`.

### R3-05/io-e2e — 2026-12-08T19:37Z [Active]

Returned from Pass-1 independent audit (`auditor-hwnet`) for Defect 4: `BenchNicFlipUnderlay.Dispose()` empty no-op leaking NIC subscriptions/sinks/`BufferCap`s, unchecked `alloc.Succeeded` in `BenchNicFlipUnderlay.Transmit`, missing NIC detach in `BenchState.Dispose()`, and missing partial-init cleanup in `ClusterRoutingScaleBenchmark.Prepare()`.

### R3-05/virtual-net — 2026-12-08T19:40Z [Verifying]

Fixed Pass-1 Defects 1–3 (`NicFlipUnderlay` `NicStreamMask.All` unsubscribe, sink-first disposal + `_rxRefillLock` + TX `_disposed` cleanup, `VirtualHardwareNode.Dispose()` idempotent `DetachNic()`) with 3 new regression tests in `AuditRegressionTests.cs`. Returned to `auditor-hwnet` for Pass-2 verification.

### R3-05/io-e2e — 2026-12-08T19:40Z [Verifying]

Fixed Pass-1 Defect 4 (idempotent `BenchNicFlipUnderlay.Dispose()`, checked `AllocPacketBuffer`/`PostRxBuffer`/`Subscribe`/`GetNicInfo`, NIC detach in `BenchState.Dispose()`, partial-failure cleanup in `ClusterRoutingScaleBenchmark.Prepare()`). `14/14` tests pass (`840 ms`, `0` warnings/errors), `3/3` Release `1x -> 8x` scaling benchmarks PASS `<= 9.0x` across 2 runs. Returned to `auditor-hwnet` for Pass-2 verification.

### R3-05/virtual-net — 2026-12-08T19:41Z [Verified]

Pass-3 independent audit (`auditor-hwnet`) confirmed PASS (all Pass-1 Defects 1–3 + Pass-2 `Task.Run` cancellation flake in `AuditRegressionTests.cs` cleanly resolved, zero remaining defects).

### R3-05/io-e2e — 2026-12-08T19:41Z [Verified]

Pass-3 independent audit (`auditor-hwnet`) confirmed PASS (Pass-1 Defect 4 cleanly resolved, `14/14` tests passing, `3/3` Release `1x -> 8x` scaling benchmarks PASS `<= 9.0x`).

### R3-05 — 2026-12-08T19:41Z [Verified]

All `R3-05` sub-tasks verified PASS by independent auditor (`auditor-hwnet`). Running final full-solution format, Release build, test, and scaling gate before sealing `R3-05` and Ring `R3`.

### R3-05 — 2026-12-08T19:43Z [Done]

Sealed `R3-05` (`virtual-net`, `io-e2e`) and **Ring `R3` (`5/5` done; `4/6` rings complete)** after full-solution format (`0` issues), Release build (`31` projects, `0` warnings/errors), full-solution test (`458/458` passing), and `3/3` `1x -> 8x` Release scaling benchmarks PASS `<= 9.0x`.

### R4-01/cap-model — 2026-12-08T19:45Z [Done]

Human architect approved `docs/Specs/HermjollOS/capability-model.md` (`status: Accepted`). Sealed `R4-01/cap-model` and unblocked `R4-01/kernel-abi` and `R4-01/identity-spec` in parallel.

### R4-01/kernel-abi — 2026-12-08T19:45Z [Active]

Started `docs/Specs/HermjollOS/microkernel-abi.md` design interview (boot capability root, scheduling & tile allocation, compartment isolation/quotas/fault supervision, and IPC/observability).

### R4-01/identity-spec — 2026-12-08T19:45Z [Active]

Started `docs/Specs/HermjollOS/identity.md` design interview (Realm/Persona terminology & ownership-transfer model, PQ key hierarchy & recovery, cross-device/global single-system image key sync, and introduction-based trust delegation).

### R4-01/kernel-abi — 2026-12-08T19:57Z [Verifying]

Authored `docs/Specs/HermjollOS/microkernel-abi.md` (`status: Proposed`) recording all architect-approved decisions (minimal verified `BootManifest` microkernel TCB spawning attenuated user-space services, hierarchical `BudgetSlice` fair scheduling with `RealtimeUi`/`Interactive`/`Background` priorities & tile masks, Erlang/OTP supervised compartment trees with attenuated `LogStream`/`InspectPort`/`CodeUpgrade` diagnostic ports, and `KernelError` `0x8240..0x827F` + negative controls). Handed off to the human architect for review before sealing `kernel-abi` and unlocking `persistence-spec`.

### R4-01/identity-spec — 2026-12-08T19:57Z [Verifying]

Authored `docs/Specs/HermjollOS/identity.md` (`status: Proposed`) recording all architect-approved decisions (hierarchical `Domain` + single-owner transferable `Persona` with multi-`Domain` `MembershipCert`s, 3-tier PQ-agile key hierarchy [`Hybrid Ed25519 + ML-DSA-65`] with `M-of-N` guardian recovery & individually revocable per-device `DeviceSubkey`s, capability-enforced Introduction Protocol [`ContactCap`/`CommentCap` + shared-`Domain` `AutoIntroPolicy` + mutual-contact vouching], Zooko-safe Petname + `Domain`-Scoped Directory naming, and `IdentityError` `0x8280..0x82BF` + negative controls). Handed off to the human architect for review before sealing `identity-spec` and unlocking `payments-spec`.

### R4-01/kernel-abi — 2026-12-08T21:05Z [Done]

Human architect approved `docs/Specs/HermjollOS/microkernel-abi.md` (`status: Accepted`). Sealed `R4-01/kernel-abi` and unblocked `R4-01/persistence-spec`.

### R4-01/identity-spec — 2026-12-08T21:07Z [Verifying]

Added Section 2.1 owned-`Persona` recovery (`PersonaKeyResetCert` signed by owning `Domain` with optional cancelable time-lock) and Section 2.2 local machine authentication (`Locked`/`Unlocked` vault state machine, AEAD at-rest sealing, pluggable `AuthFactorKind` with Argon2id `Passphrase` + reserved `HardwareToken`/`BiometricGate`, `UnlockDeviceVault`/`LockDeviceVault` opcodes, `ERR(VaultLocked)`, and negative controls) to `docs/Specs/HermjollOS/identity.md`. Ready for final architect sign-off.

### R4-01/identity-spec — 2026-12-08T21:08Z [Done]

Human architect approved `docs/Specs/HermjollOS/identity.md` (`status: Accepted`). Sealed `R4-01/identity-spec` and unblocked `R4-01/payments-spec`.

### R4-01/persistence-spec — 2026-12-08T21:08Z [Active]

Started `docs/Specs/HermjollOS/orthogonal-persistence.md` design interview (per-compartment copy-on-write checkpoints & Undo versioning, 4-tier `T0..T3` transparent paging over `R3-02` `TieredCacheEngine`, and power-loss crash recovery).

### R4-01/payments-spec — 2026-12-08T21:08Z [Active]

Started `docs/Specs/HermjollOS/micropayments.md` design interview (currency-agnostic PQ payment channels & vouchers, `BudgetCap`/`PriceQuote` metering over `IStorageQuotaPolicy`, and pluggable `ISettlementAdapter` settlement & dispute safety).

### R4-01/persistence-spec — 2026-12-08T21:13Z [Verifying]

Authored `docs/Specs/HermjollOS/orthogonal-persistence.md` (`status: Proposed`) recording all architect-approved decisions (epoch-coordinated per-compartment copy-on-write `"HCHK"` checkpoints + optional workspace causal barriers, unified `T0`–`T3` `RegionImage` demand-paging directly over `R3-02` `TieredCacheEngine`/`PinSet` with `ReadCap` encryption, immutable Merkle DAG + two-phase atomic `SignedRoot` commit + bounded `"HDLT"` `(MergeChoice, IoReply)` delta-log power-loss recovery, non-destructive Undo & fork preservation, and `PersistenceError` `0x82C0..0x82FF` + negative controls). Handed off to the human architect for final sign-off.

### R4-01/payments-spec — 2026-12-08T21:13Z [Verifying]

Authored `docs/Specs/HermjollOS/micropayments.md` (`status: Proposed`) recording all architect-approved decisions (currency-agnostic PQ-signed bidirectional Payment Channels + `O(1)` monotonic cumulative `"HVCH"` `PaymentVoucher`s backed by pluggable `ISettlementAdapter` rails, explicit capability-scoped `BudgetCap` caveats + signed `"HQUO"` `PriceQuote` metering integrated with `R3-02` `IStorageQuotaPolicy`/`StorageReceipt`, bounded-deposit batch settlement with stale-close dispute protection & zero-fee `Domain` peering, and `PaymentError` `0x8300..0x833F` + negative controls). Handed off to the human architect for final sign-off.

### R4-01/persistence-spec — 2026-12-08T21:18Z [Done]

Human architect approved `docs/Specs/HermjollOS/orthogonal-persistence.md` (`status: Accepted`). Sealed `R4-01/persistence-spec`.

### R4-01/payments-spec — 2026-12-08T21:18Z [Done]

Human architect approved `docs/Specs/HermjollOS/micropayments.md` (`status: Accepted`). Sealed `R4-01/payments-spec`.

### R4-01 — 2026-12-08T21:18Z [Done]

Sealed `R4-01` (all 5 sub-tasks `Done:`, all normative specs `Accepted` in `docs/Specs/HermjollOS/`, linked in `docs/Specs/HermjollOS.md`). Unblocked `R4-02` and `R5-01`.

### R4-02/boot — 2026-12-08T21:20Z [Active]

Scaffolded `os/microkernel/Hermjoll.OS.Microkernel`, `os/microkernel/Hermjoll.OS.Microkernel.Tests`, and `benchmarks/os-microkernel/Hermjoll.OS.Microkernel.Benchmarks`, wired into `Hermjoll.slnx`, `tooling/scripts/verify.sh`, and `.github/workflows/ci.yml`. Dispatched `worker-kernel` to implement verified `"HBMF"` `BootManifest` boot, unified 3-layer `OsCap` capability table/membranes/`CapBridge`, `CompartmentManager` + conservative `BudgetSlice` scheduler + Erlang/OTP supervision + `LogStream`/`InspectPort`/`CodeUpgrade`, security-invariant test suite, and `1x -> 8x` Release scaling benchmarks.

### R4-02/boot — 2026-12-08T21:40Z [Verifying]

Implemented `Boot/` (`KernelErrorCodes.cs`, `BootManifest.cs`, `KernelBoot.cs`) with `"HBMF"` codec, PQ trust-anchor `SignedRoot` verification, anti-rollback, `IsaValidator` check, and attenuated Stage-2 service instantiation. Handed off to independent `auditor-kernel`.

### R4-02/cap-table — 2026-12-08T21:40Z [Verifying]

Implemented `Capabilities/` (`CapErrorCodes.cs`, `Caveat.cs`, `CapToken.cs`, `OsCap.cs`, `CapDescriptor.cs`, `CapabilityTable.cs`) with 3-layer `OsCap`, `"HCAP"` PQ delegation chain, conjunctive fail-closed `Caveat`s, transitive `O(1)` `Membrane` + linear `RevokeHandle`, `CapBridge`, and `InspectCap`. Handed off to independent `auditor-kernel`.

### R4-02/isolation — 2026-12-08T21:40Z [Verifying]

Implemented `Isolation/` (`BudgetSlice.cs`, `DiagnosticPorts.cs`, `Supervisor.cs`, `HierarchicalScheduler.cs`, `CompartmentManager.cs`) with conservative `BudgetSlice` carve-outs, 3-priority `O(1)` scheduler, Erlang/OTP supervision, `LogStream`/`InspectPort`/`CodeUpgrade`, and `ChipSimulator` backing. Handed off to independent `auditor-kernel`.

### R4-02/kernel-bench — 2026-12-08T21:40Z [Verifying]

Implemented `27/27` tests (`94.49%` line / `88.57%` branch coverage, `0` warnings/errors) and `4/4` separate-tree `1x -> 8x` Release scaling benchmarks PASS `<= 9.0x` across 2 runs (`cap-table-auth` `8.06x–8.20x`, `token-chain-verify` `8.16x–8.21x`, `compartment-lifecycle` `8.29x–8.78x`, `scheduler-dispatch` `7.70x–8.11x`). Handed off to independent `auditor-kernel`.

### R4-02/boot — 2026-12-08T21:46Z [Active]

Returned from Pass-1 independent security audit (`auditor-kernel`) for Defect 7: `KernelBoot` `actorId = 2` collision with `DeviceDirectoryEdgeActor.FirstPeripheralActorId`, incomplete Stage 1/2 failure cleanup (unsubscribed `DeviceDirectory` & claimed device reset/rollback), unconditional `signedRootObj` hash verification, and duplicate service-name rejection in `BootManifest.TryDecodePayload`.

### R4-02/cap-table — 2026-12-08T21:46Z [Active]

Returned from Pass-1 independent security audit (`auditor-kernel`) for Defects 1, 2, 3, 6, 10: chained ancestor `CaveatEnforcementState` on `Attenuate`, parent-chained `Membrane` & caretaker revocation + partial-insert cleanup, fail-closed `CapToken.Verify` for direct `OsCap.FromToken`, atomic caretaker+`CapBridge` two-phase caveat commit, `CapabilityTable`/`CaveatEnforcementState` thread safety, `Caveat.CreateRaw` validation, and `CapToken.Verify` holder/expiry checks.

### R4-02/isolation — 2026-12-08T21:46Z [Active]

Returned from Pass-1 independent security audit (`auditor-kernel`) for Defects 4, 5, 8, 9, 10: `BudgetSlice` conservation against `Available - LocalUsed` & `EpochStepsRemaining` from `Available.StepsPerEpoch`, non-root `SpawnCompartment` `InitialCaps` POLA ownership/Membrane/Caveat enforcement + `targetCompartmentId` & `LogRingCapacityBytes`/`RestartPolicy` validation, `preferredTileId >= _chipTileCount` guard + scheduler re-routing after `AdjustBudget`, `CodeUpgradePort` `FrozenFault`/`MaxNodeSlots`/`ContentHash` checks + `TriggerFault(0)` guard + `OneForOne` secondary-actor cleanup, and `CompartmentManager`/`LogStream` synchronization & saturating credits.

### R4-02/kernel-bench — 2026-12-08T21:46Z [Active]

Returned to add `AuditRegressionTests.cs` covering all 10 Pass-1 audit defects and re-verify `>= 92%` line / `>= 85%` branch coverage + `4/4` Release `1x -> 8x` scaling benchmarks `<= 9.0x`.

### R4-02/boot — 2026-12-08T21:55Z [Verifying]

Fixed Defect 7 (`KernelBoot` non-colliding actor ID preserving `DisplayEdgeActor`, Stage 1/2 failure cleanup & `Unsubscribe`, unconditional `signedRootObj` hash check, duplicate service-name rejection in `BootManifest.TryDecodePayload`). Returned to `auditor-kernel` for Pass-2 verification.

### R4-02/cap-table — 2026-12-08T21:55Z [Verifying]

Fixed Defects 1, 2, 3, 6, 10 (chained `CaveatSegment` two-phase commit, parent-chained `Membrane` + caretaker revocation + partial-insert cleanup, fail-closed direct `OsCap.FromToken` verification, atomic caretaker+`CapBridge` commit, deterministic ID-ordered `Lock` synchronization, `Caveat.CreateRaw` validation, `CapToken.Verify` holder/expiry checks). Returned to `auditor-kernel` for Pass-2 verification.

### R4-02/isolation — 2026-12-08T21:55Z [Verifying]

Fixed Defects 4, 5, 8, 9, 10 (`BudgetSlice` `UncommittedAvailable` & `Available.StepsPerEpoch` replenishment, non-root `SpawnCompartment` `InitialCapHandles` POLA enforcement + `targetCompartmentId`/`RestartPolicy`/`LogRingCapacityBytes` checks, `preferredTileId` guard & scheduler re-routing after `AdjustBudget`, `CodeUpgradePort` `FrozenFault`/`MaxNodeSlots`/`ContentHash` + `TriggerFault(0)` + `OneForOne` secondary-actor cleanup, `LogStream` lock + saturating credits). Returned to `auditor-kernel` for Pass-2 verification.

### R4-02/kernel-bench — 2026-12-08T21:55Z [Verifying]

Added 10 regression tests in `AuditRegressionTests.cs` (`37/37` tests passing, `94.56%` line / `87.82%` branch coverage, `0` warnings/errors, `4/4` Release `1x -> 8x` scaling benchmarks PASS `<= 9.0x` across 2 consecutive runs). Returned to `auditor-kernel` for Pass-2 verification.

### R4-02/cap-table — 2026-12-08T21:57Z [Verified]

Pass-2 independent security audit (`auditor-kernel`) confirmed PASS (Defects 1, 2, 3, 6, 10 completely resolved, acyclic lock hierarchy verified).

### R4-02/isolation — 2026-12-08T21:57Z [Verified]

Pass-2 independent security audit (`auditor-kernel`) confirmed PASS (Defects 4, 5, 8, 9, 10 completely resolved, zero loopholes).

### R4-02/boot — 2026-12-08T21:57Z [Active]

Returned for final residual Defect 7: defer `ClaimHardwareDevices` until after all Stage-2 `SpawnCompartment` calls succeed + validate `validatedEntryIndices[i] < decodedLbc.Value.Templates.Length` in Stage 1 so Stage-2 boot failures leave zero devices claimed.

### R4-02/kernel-bench — 2026-12-08T21:57Z [Active]

Returned to add Stage-2 rollback regression test to `AuditRegressionTests.cs` (`Defect07`) and re-verify Release build/tests/format.

### R4-02/boot — 2026-12-08T21:58Z [Verifying]

Fixed residual Defect 7 (`KernelBoot.cs` Stage-1 `entryIndex` bounds check + deferred `ClaimHardwareDevices` until after all Stage-2 `SpawnCompartment` calls succeed). Returned to `auditor-kernel` for Pass-3 verification.

### R4-02/kernel-bench — 2026-12-08T21:58Z [Verifying]

Added `Defect07_Stage2_Boot_Failure_Leaves_Devices_Unclaimed_And_Allows_Clean_Subsequent_Boot` (`38/38` tests passing, `94.80%` line / `88.15%` branch coverage, `0` warnings/errors). Returned to `auditor-kernel` for Pass-3 verification.

### R4-02/boot — 2026-12-08T21:59Z [Verified]

Pass-3 independent security audit (`auditor-kernel`) confirmed PASS (Stage-1 `entryIndex` check + deferred `ClaimHardwareDevices` guarantee zero leaked device claims on Stage 1/2 failure).

### R4-02/kernel-bench — 2026-12-08T21:59Z [Verified]

Pass-3 independent security audit (`auditor-kernel`) confirmed PASS (`38/38` tests passing, `94.80%` line / `88.15%` branch coverage, `4/4` Release `1x -> 8x` scaling benchmarks PASS `<= 9.0x`).

### R4-02 — 2026-12-08T21:59Z [Verified]

All 4 `R4-02` sub-tasks verified PASS by independent security & systems auditor (`auditor-kernel`, acyclic lock hierarchy, 0 remaining defects). Running final full-solution format, Release build, test, and scaling gate before sealing `Done:`.

### R4-02 — 2026-12-08T22:01Z [Done]

Sealed `R4-02` (`boot`, `cap-table`, `isolation`, `kernel-bench`) after full-solution format (`0` issues), Release build (`34` projects, `0` warnings/errors), full-solution test (`496/496` passing, `94.80%` line / `88.15%` branch on `Hermjoll.OS.Microkernel`), and `4/4` `1x -> 8x` Release scaling benchmarks PASS `<= 9.0x`. Unblocked `R4-03` and `R4-04` in parallel.

### R4-03/chip-mem-tier — 2026-12-08T23:45Z [Active]

Scaffolded `os/persistence/Hermjoll.OS.Persistence`, `Hermjoll.OS.Persistence.Tests`, and `benchmarks/os-persistence/Hermjoll.OS.Persistence.Benchmarks`, wired into `Hermjoll.slnx`, `verify.sh`, and CI. Dispatched `worker-persist` to implement `T0`–`T3` transparent `RegionImage` paging, `"HCHK"` checkpoints, `"HDLT"` delta recovery, Undo/forks, tests, and `1x -> 8x` benchmarks.

### R4-04/identity-svc — 2026-12-08T23:45Z [Active]

Scaffolded `os/identity-payments/Hermjoll.OS.IdentityPayments`, `Hermjoll.OS.IdentityPayments.Tests`, and `benchmarks/os-identity-payments/Hermjoll.OS.IdentityPayments.Benchmarks`, wired into `Hermjoll.slnx`, `verify.sh`, and CI. Dispatched `worker-idpay` to implement hierarchical `Domain` + transferable `Persona`, 3-tier PQ keys + Argon2id vault gate + Introduction Protocol + Petnames, PQ payment channels + `"HQUO"`/`"HVCH"` vouchers + `IStorageQuotaPolicy` hooks + `ISettlementAdapter`, tests, and `1x -> 8x` benchmarks.

### R4-04/identity-svc — 2026-12-09T00:09Z [Verifying]

Implemented `Identity/` (`IdentityErrorCodes.cs`, `PrincipalId.cs`, `IdentityCertificates.cs`, `LocalVaultGate.cs`, `IdentityService.cs`) with hierarchical `Domain` + dual-signed transferable `Persona`, 3-tier PQ keys (`Ed25519`/`ML-DSA-65`/`Hybrid`), `PersonaKeyResetCert`, `GF(256)` Shamir `M-of-N` + `X25519+ML-KEM-768` recovery, RFC 9106 Argon2id local vault gate, Introduction Protocol, and Zooko-safe `DisplayIdentity`. Handed off to independent `auditor-idpay`.

### R4-04/payment-svc — 2026-12-09T00:09Z [Verifying]

Implemented `Payments/` (`PaymentErrorCodes.cs`, `PaymentProtocolCodec.cs`, `ISettlementAdapter.cs`, `PaymentService.cs`, `MicropaymentStorageQuotaPolicy.cs`) with `"HQUO"`/`"HVCH"` PQ codecs, atomic `BudgetCap` + `ConfirmAboveMicrounits` + `Membrane` revocation, `InMemorySettlementAdapter`/`DomainCreditSettlementAdapter` with stale-close dispute resolution, and `R3-04` `IStorageQuotaPolicy` integration. Handed off to independent `auditor-idpay`.

### R4-04/idpay-bench — 2026-12-09T00:09Z [Verifying]

Implemented `20/20` tests (`97.69%` line / `91.38%` branch coverage, `0` warnings/errors) and `4/4` separate-tree `1x -> 8x` Release scaling benchmarks PASS `<= 9.0x` across 2 runs. Handed off to independent `auditor-idpay`.

### R4-03/chip-mem-tier — 2026-12-09T00:12Z [Verifying]

Implemented `ChipMem/` (`PersistenceErrorCodes.cs`, `RegionImageCodec.cs`, `ChipMemPager.cs`) with `T0 <-> T1` demand paging, `O(1)` dirty-bit tracking & LRU spill, `HotChip` pinning, and `InjectT0SramPressure`. Handed off to independent `auditor-persist`.

### R4-03/disk-net-tier — 2026-12-09T00:12Z [Verifying]

Implemented `DiskNet/` (`Crc32C.cs`, `TieredRegionStore.cs`) bridging `TieredCacheEngine`, `DiskContentStore`, `PinSet`, fork-preserving `SignedRootTable` + `"HSRJ"` journal, `FlipPeerNode`/`ReplicationManager`, `ReadCap` encryption, `QuotaBytes`, and automatic `T2` bit-flip self-healing from `T3`. Handed off to independent `auditor-persist`.

### R4-03/checkpoints — 2026-12-09T00:12Z [Verifying]

Implemented `Checkpoints/` (`CheckpointSnapshot.cs`, `DeltaJournal.cs`, `PersistenceManager.cs`) with 176-byte `"HCHK"` codec, `"HDLT"` CRC-32C delta journal with torn-tail recovery, `O(dirty)` two-phase checkpoints, `CreateWorkspaceBarrier`, non-destructive Undo, fork merge, and deterministic power-loss recovery. Handed off to independent `auditor-persist`.

### R4-03/persist-bench — 2026-12-09T00:12Z [Verifying]

Implemented `22/22` tests (`93.96%` line / `86.26%` branch coverage, `0` warnings/errors) and `4/4` separate-tree `1x -> 8x` Release scaling benchmarks PASS `<= 9.0x` across 2 runs. Handed off to independent `auditor-persist`.

### R4-04/identity-svc — 2026-12-09T00:14Z [Active]

Returned from Pass-1 independent cryptographic audit (`auditor-idpay`) for Defects 1, 2, 4, 5, 7, 8, 9: enforce `record.VaultOwner == owner` on all privileged opcodes + unlock gate on `DeclineIntroduction`/`SetSelfClaimName`, validate `tracking.Grant` authoritatively + `RevocationEpoch` + dual-side auto-intro membranes + active membership check, enforce `PrincipalId` binding & post-rotation device revocation & active device check in `TryGetPrincipalByDeviceNodeId`, retain non-revoked historical `SigningSubkeyCert`s for voucher settlement at `IssuedTicks`, fail-closed `ApplyOwnershipTransfer` rotated key & `TransferAccept` consistency, `LocalVaultGate` TOCTOU & Argon2id bounds, and `HybridKemKeyPair`/`IdentityCertificates` exception/canonical/overflow hardening.

### R4-04/payment-svc — 2026-12-09T00:14Z [Active]

Returned from Pass-1 independent accounting audit (`auditor-idpay`) for Defects 3, 5, 6, 10: escrow unsettled refund in `ch.LockedBalance` during dispute window (`FinalizeChannel` after window) + `DomainCreditSettlementAdapter.DisputeChannel` departmental totals + `<=` replay check + overflow guard, verify vouchers at `IssuedTicks` against historical subkeys, validate unknown `PaymentVoucherFlags`, `expectedQuote.ProviderPrincipalId == channel.Payee`, `voucher.Seq > 0`, `IssuedTicks <= ExpiryTicks`, and `MicropaymentStorageQuotaPolicy` provider/payee binding, plus `QueryLedgerAndBudget` ancestor clamping & `MaxDelegationDepth = 16`.

### R4-04/idpay-bench — 2026-12-09T00:14Z [Active]

Returned to add `AuditRegressionTests.cs` covering all 10 Pass-1 audit defects and re-verify `>= 92%` line / `>= 85%` branch coverage + `4/4` Release `1x -> 8x` scaling benchmarks `<= 9.0x`.

### R4-03/chip-mem-tier — 2026-12-09T00:19Z [Active]

Returned from Pass-1 independent audit (`auditor-persist`) for Defects 1, 7, 9: preserve checkpoint-dirty state across `T0` spills + rollback on failed `spillSink` + no `T1` alias poisoning, fix canceled-waiter `_activeStalledFaults` leak & permanent region deadlock in `HandleRegionFaultAsync`, and widen `T0UsedSlots` arithmetic to `ulong`.

### R4-03/disk-net-tier — 2026-12-09T00:19Z [Active]

Returned from Pass-1 independent audit (`auditor-persist`) for Defects 2, 4: separate integrity verification from `ReadCap` authorization so wrong/missing `ReadCap` never deletes valid `T2` blocks, enforce `CacheOnly`, preserve pin/quota invariants on self-heal + try all `T3` replicas, and validate `SignedRoot` before writing to `T2Store`.

### R4-03/checkpoints — 2026-12-09T00:19Z [Active]

Returned from Pass-1 independent audit (`auditor-persist`) for Defects 3, 4, 5, 6, 8, 9: `DeltaJournal.SeedSequenceFloor` + disk hydration + atomic `ReadAndRecover`, Phase-2 pin-before-`"HSRJ"` & recovery re-pinning, capability-checked `0x0300..0x0306` ABI permissions, signer/namespace binding in `IngestRemoteSignedRoot` & recovery + durable remote fork heads + delta verify before `T0` apply + `ResolveForkMerge` validation, encrypted `InFlightMessages` in `CreateWorkspaceBarrier`, and non-GC retention unpin outside `_gate` + `UInt128` overflow guard.

### R4-03/persist-bench — 2026-12-09T00:19Z [Active]

Returned to redesign `os-persist-incremental-checkpoint` without `O(1)` overhead masking, fix `DiskNetConfidentialityAndSelfHealTests`/`EdgeCasesAndBranchCoverageTests` assertions, add `AuditRegressionTests.cs` for all 9 defects, and re-verify coverage & `4/4` `1x -> 8x` benchmarks `<= 9.0x`.

### R4-04/identity-svc — 2026-12-09T00:22Z [Verifying]

Fixed Pass-1 Defects 1, 2, 4, 5, 7, 8, 9 (vault owner checks on all privileged opcodes, authoritative `tracking.Grant` + `RevocationEpoch` + dual-side auto-intro membranes, `PrincipalId` binding + post-rotation device revocation + active `TryGetPrincipalByDeviceNodeId`, historical non-revoked `SigningSubkeyCert` retention, fail-closed `ApplyOwnershipTransfer` & `TransferAccept`, `LocalVaultGate` TOCTOU & Argon2id bounds, `HybridKemKeyPair`/`IdentityCertificates` exception/canonical/overflow hardening). Returned to `auditor-idpay` for Pass-2 verification.

### R4-04/payment-svc — 2026-12-09T00:22Z [Verifying]

Fixed Pass-1 Defects 3, 5, 6, 10 (escrowed settlement refund in `ch.LockedBalance` + `FinalizeChannel` + `DomainCreditSettlementAdapter` departmental dispute totals, `IssuedTicks` voucher verification against historical subkeys, unknown `PaymentVoucherFlags`/`ProviderPrincipalId`/`Seq`/`ExpiryTicks` & `MicropaymentStorageQuotaPolicy` payee binding, ancestor budget clamping & `MaxDelegationDepth = 16`). Returned to `auditor-idpay` for Pass-2 verification.

### R4-04/idpay-bench — 2026-12-09T00:22Z [Verifying]

Added 9 regression tests in `AuditRegressionTests.cs` (`29/29` tests passing, `97.34%` line / `90.89%` branch coverage, `0` warnings/errors, `4/4` Release `1x -> 8x` scaling benchmarks PASS `<= 9.0x` across 2 runs). Returned to `auditor-idpay` for Pass-2 verification.

### R4-04/identity-svc — 2026-12-09T00:23Z [Verified]

Pass-2 independent cryptographic audit (`auditor-idpay`) confirmed PASS (all identity, local vault, 3-tier cert chain, historical subkey, ownership transfer, and codec defects cleanly resolved; zero remaining defects).

### R4-04/payment-svc — 2026-12-09T00:23Z [Verified]

Pass-2 independent accounting audit (`auditor-idpay`) confirmed PASS (escrowed dispute settlement, `IssuedTicks` verification, unknown flags/payee guards, `MicropaymentStorageQuotaPolicy` binding, ancestor budget clamping & depth cap; acyclic lock graph verified).

### R4-04/idpay-bench — 2026-12-09T00:23Z [Verified]

Pass-2 independent audit (`auditor-idpay`) confirmed PASS (`29/29` tests passing, `97.34%` line / `90.89%` branch coverage, `4/4` Release `1x -> 8x` scaling benchmarks PASS `<= 9.0x`).

### R4-04 — 2026-12-09T00:23Z [Verified]

All 3 `R4-04` sub-tasks verified PASS by independent cryptographic & accounting auditor (`auditor-idpay`, 10 defects resolved with regression tests). Queued for batched Wave 10 full-solution seal with `R4-03`.

### R4-03/chip-mem-tier — 2026-12-09T00:29Z [Verifying]

Fixed Pass-1 Defects 1, 7, 9 (non-destructive spill capture + preserved checkpoint-dirty state until Phase-2 commit + no `T1` alias poisoning, atomic `RegionFaultWaiter.State` handoff preventing canceled-waiter leak/deadlock, `ulong` slot arithmetic). Returned to `auditor-persist` for Pass-2 verification.

### R4-03/disk-net-tier — 2026-12-09T00:29Z [Verifying]

Fixed Pass-1 Defects 2, 4 (separated SHA-256 integrity vs. `ReadCap` authorization so wrong/missing `ReadCap` never deletes intact `T2` blocks, strict `CacheOnly`, multi-replica `T3` fetch, preserved pin/quota state on self-heal, validated `SignedRoot` before `T2Store.Put`). Returned to `auditor-persist` for Pass-2 verification.

### R4-03/checkpoints — 2026-12-09T00:29Z [Verifying]

Fixed Pass-1 Defects 3, 4, 5, 6, 8, 9 (`DeltaJournal.SeedSequenceFloor` + hydration + locked `ReadAndRecover`, Phase-2 pin-before-`"HSRJ"` & recovery re-pinning, revocable/attenuatable `PersistenceCapability` + `DispatchAbiCommandAsync` for `0x0300..0x0306`, signer/namespace binding + durable remote fork heads + delta verify before `T0` apply + `ResolveForkMergeAsync`, encrypted `InFlightMessages`, deferred non-GC retention unpinning outside `_gate` + `UInt128` overflow guard). Returned to `auditor-persist` for Pass-2 verification.

### R4-03/persist-bench — 2026-12-09T00:29Z [Verifying]

Added `AuditRegressionTests.cs` (`30/30` tests passing, `94.11%` line / `85.01%` branch coverage, `0` warnings/errors) and redesigned `os-persist-incremental-checkpoint` (`128 -> 1024`, `8.19x–8.33x` work / `7.86x–7.88x` alloc; `4/4` benchmarks PASS `<= 9.0x` across 2 runs). Returned to `auditor-persist` for Pass-2 verification.

### R4-03/chip-mem-tier — 2026-12-09T00:30Z [Verified]

Pass-2 independent audit (`auditor-persist`) confirmed PASS (non-destructive spill capture + preserved checkpoint-dirty state, cancellation-safe 3-state CAS fault waiter queue, widened `ulong` slot arithmetic).

### R4-03/disk-net-tier — 2026-12-09T00:30Z [Verified]

Pass-2 independent audit (`auditor-persist`) confirmed PASS (SHA-256 integrity vs. `ReadCap` auth separation, strict `CacheOnly`, multi-replica `T3` fetch, pin/quota self-heal preservation, pre-write `SignedRoot` validation).

### R4-03/checkpoints — 2026-12-09T00:30Z [Verified]

Pass-2 independent audit (`auditor-persist`) confirmed PASS (`DeltaJournal` sequence floor & locked `ReadAndRecover`, pin-first Phase-2 commit & recovery re-pin, capability-enforced `0x0300..0x0306` ABI, signer binding + durable remote forks + verified `ResolveForkMergeAsync`, encrypted `InFlightMessages`, deferred-GC retention unpinning).

### R4-03/persist-bench — 2026-12-09T00:30Z [Verified]

Pass-2 independent audit (`auditor-persist`) confirmed PASS (`30/30` tests passing, `94.11%` line / `85.01%` branch coverage, `4/4` Release `1x -> 8x` scaling benchmarks PASS `<= 9.0x` with genuine `size`-proportional scaling).

### R4-03 — 2026-12-09T00:30Z [Verified]

All 4 `R4-03` sub-tasks verified PASS by independent persistence & crash-recovery auditor (`auditor-persist`, 9 defects resolved with regression tests). Running final full-solution seal gate with `R4-04`.

### R4-03 — 2026-12-09T00:34Z [Done]

Sealed `R4-03` (`chip-mem-tier`, `disk-net-tier`, `checkpoints`, `persist-bench`) after full-solution format (`0` issues), Release build (`40` projects, `0` warnings/errors), full-solution test (`556/556` passing, `94.11%` line / `85.01%` branch on `Hermjoll.OS.Persistence`), and `4/4` `1x -> 8x` Release scaling benchmarks PASS `<= 9.0x`.

### R4-04 — 2026-12-09T00:34Z [Done]

Sealed `R4-04` (`identity-svc`, `payment-svc`, `idpay-bench`) after full-solution format (`0` issues), Release build (`40` projects, `0` warnings/errors), full-solution test (`556/556` passing, `97.34%` line / `90.89%` branch on `Hermjoll.OS.IdentityPayments`), and `4/4` `1x -> 8x` Release scaling benchmarks PASS `<= 9.0x`. Together with `R4-03`, unblocked `R4-05`.

### R3-06 — 2026-12-09T17:39Z [Done]

Accepted the Audio DSP edge-tile peripheral specification (`docs/Specs/Hardware/audio-dsp-interface.md`, registered `DeviceKind = 0x0007` in `docs/Specs/Hardware/io-capability-model.md`, and linked in `docs/Specs/Hardware/README.md` and `docs/Specs/Laeradr.md`): canonical planar IEEE 754 `f32` at `48 kHz` default (`44.1 / 48 / 96 kHz` configurable) in `128`-frame quanta (`512 B/channel` = `8 x 64 B` `BufferCap`/`EXT_MEM` bursts) with optional `Pcm16Interleaved`/`Pcm24In32Interleaved` conversion, board `Clock` anchoring, ingress `NaN`/`±Inf`/subnormal sanitization, non-blocking XRun isolation, and attenuated node-scoped capabilities (`AudioDspCap`, `AudioInputCap`, `AudioCaptureCap`, `AudioTapCap`); strictly acyclic `M -> N` routing (`Input / Capture -> MixBus* -> Output`, depth `<= 4`) with linear gain-smoothing ramps, stereo & 3D spatial panner (`SetListenerPose` + `SetSpatialSource` tied to Gallery/AR 6-axis IMU), optional BIBO-validated per-bus biquad EQ/dynamics, mandatory output safety soft-limiter (`-0.5 dBFS` default), and canonical accumulation order for bit-exact `(MergeChoice, IoReply)` replay; capability-gated `AudioTapCap` supporting both zero-copy pre-posted `BufferCap` raw audio frame taps and `56 B` (`<= 64 B` inline fast-path) credit-gated `AudioMeterEvent` telemetry (coalesce-to-peak, RMS, clip/limiter flags, 16-band log spectrum), plus `DeviceDirectory` hot-unplug vs. onboard jack `EndpointConnected`/`EndpointDisconnected` lifecycle and dual-mode `R3-07` simulator backing (`VirtualAudioClockBackend` + optional Avalonia `HostAudioBridgeBackend`). Pure specification milestone (unit tests and `1x -> 8x` scaling benchmarks `n/a (pure specification milestone)`; negative controls defined for `R3-07` & `R4-05`; reviewed and approved by the human architect). Unblocked `R3-07`.

### R3-07 — 2026-12-09T18:42Z [Done]

Implemented the simulated Audio DSP edge-tile peripheral, multi-stream `M -> N` mixer, programmatic UI buffer/metering tap, Avalonia Workbench Audio DSP Inspector, test suite (`laeradr/peripherals/audio/`), and separate-tree `1x -> 8x` scaling benchmarks (`benchmarks/laeradr-audio/`), wired into `Hermjoll.slnx`, `tooling/scripts/verify.sh`, and `.github/workflows/ci.yml`, sealing **Ring `R3` (`7/7` done)** (`30/30` Audio DSP tests + `38/38` peripheral tests / `586/586` total solution tests across `43` projects, `96.23%` line / `89.33%` branch coverage on `Laeradr.Peripherals.Audio`, `0` warnings / `0` errors, `dotnet format` clean; `1x -> 8x` Release scaling: `laeradr-audio-multistream-mix` `7.55x` work / `1.00x` `0 B` alloc, `laeradr-audio-spatial-3d-mix` `7.73x` work / `1.00x` `0 B` alloc, `laeradr-audio-biquad-fx-limiter` `8.03x` work / `1.00x` `0 B` alloc, `laeradr-audio-tap-and-metering` `8.16x` work / `8.00x` alloc — all PASS `<= 9.0x`). Independent 2-pass V-model audit (`auditor-audio`) caught and resolved 10 real defects (removed public `UnderlyingCapability` caretaker confinement bypass + validated `TargetActorId`, aborted queued buffers with `ERR(DeviceReset)` on `ConfigureDsp` quantum resize + defensive copy clamp, isolated per-tap `ScopedMeterSubscription` with `O(1)` revocation & no global overwrite, enforced `TapNode` channel-count match, cleared stale coalescing flags on replacement `Subscribe`, promoted `AudioSpatialPanner` relative vector math to `double` with `float.IsFinite` guards, moved `TapAndMeteringPipelineBenchmark` setup into `Prepare` eliminating setup masking & LOH risk, forwarded `TrySetEndpointConnected` through `HostAudioBridgeBackend` with `Detached`/concurrent-reset guards, honored sub-quantum `ramp_frames` precision, and populated `AudioBufferStatusFlags.Underrun` + delegated `Loopback` endpoints to `_inner`) with dedicated regression tests in `AuditRegressionTests.cs`. Unblocked `R4-05`.

### R4-05 — 2026-12-09T21:10Z [Done]

Implemented the end-to-end headless multi-node HermjollOS integration testbed, full-stack security & fault-recovery suites (`tests/os-integration/Hermjoll.OS.Integration.Tests/`), and separate-tree `1x -> 8x` scaling benchmarks (`benchmarks/os-integration/Hermjoll.OS.Integration.Benchmarks/`), wired into `Hermjoll.slnx`, `tooling/scripts/verify.sh`, and `.github/workflows/ci.yml`, sealing **Ring `R4` (`5/5` done; `5/6` rings complete)** (`25/25` OS integration tests / `611/611` total solution tests across `45` projects, `92.20%` line coverage on `Hermjoll.OS.Integration.Tests`, `0` warnings / `0` errors, `dotnet format` clean; `1x -> 8x` Release scaling across 2 standalone runs: `os-int-compartment-ipc-and-audio` `7.74x–8.01x` work / `8.00x` alloc, `os-int-cluster-persistence-checkpoint` `8.23x–8.38x` work / `7.51x` alloc, `os-int-identity-payment-quota-sync` `7.99x–8.10x` work / `7.97x` alloc, `os-int-membrane-revocation-cascade` `7.34x–7.66x` work / `7.96x` alloc — all `56/56` solution benchmarks PASS `<= 9.0x`). End-to-end integration + independent 2-pass V-model security audit (`auditor-os-int`) surfaced and resolved cross-layer production fixes and 8 Pass-1 audit defects (`BootDeviceGrants.AudioDsp` & `AudioService` non-`Admin` boot caps, FLIP `PushBlock`/`GetBlock` `paymentToken` wire framing capped at `MaxPaymentTokenBytes = 8192`, non-mutating `IStorageQuotaPolicy.PrecheckPush` + per-peer `_inFlightPushBytesByPeer` + atomic commit-time `_quotaCommitGate` `AdmitPush` preventing 32x concurrent TOCTOU quota bypass & premature `FreeWithinDomain` accounting, pre-`BlockReassembler` `frag.TotalBytes` check, bounded TTL `_admittedFetchLeases` for paid SACK RTO retries + send-exception waiter cleanup, `PaymentService.TryGetOrHydrateChannelLocked` enabling true two-node payer/payee voucher/dispute flows, `CurrencyIds.FormatEnergyMicroJoules` decimal SI prefix promotion + signed `long` overload, paid `AuditAndRepairAsync` & `TieredRegionStore.FetchVerifiedFromT3Async`, `PeripheralBus` optional `enableReplayRecording` eliminating benchmark LOH growth, `OsNicFlipUnderlay` partial-init disposal, and `SingleMembraneRevoke` assertion ordering) with 9 dedicated regression tests in `AuditRegressionTests.cs`. Ready next: `R5-01` (which together with `R4-05` unblocks `R5-02`).

### R5-01 — 2026-12-09T23:34Z [Done]

Accepted the complete HermjollOS 3D UX & Gallery specification suite in the Obsidian vault (`docs/Specs/UX/`: `README.md`, `ux-principles.md`, `spatial-workspaces.md`, `interaction-grammar.md`, `live-coding-and-debugging.md`, `capability-and-identity-ux.md`, `rendering-pipeline.md`, linked in `docs/Specs/HermjollOS.md` and synchronized with `docs/Specs/HermjollOS/micropayments.md` and `identity.md`): seven normative UX invariants (strict non-overlapping sparse persistent Gallery slots, zero keyboard focus stealing, `InputLockGuard` during reflow, anti-flat tactile clarity with swappable `ThemeTokenSet`, BeOS-style `IMetadataQueryView` on every list, pervasive orthogonal persistence with no "Save" button, explicit Persona & capability legibility); multi-row (`3`–`4` rows) curved 180° **Gallery** with persistent non-clumping slots & reversible drag snap-back, gradual edge fade + vertical-axis rotation arrows, multi-Gallery switching & cross-machine FLIP networked `SurfaceCap` display + lazy per-compartment migration (dimmed in transit), non-bumping `TransientSheetLayer` companion panes (`Notes`, `Log`, `Code`, `History/Undo`), AR `RealWorldAnchorLayer` strictly behind Gallery, Phone 1-compartment + overview mode, default `System Status` app, and automatic Gallery-to-Audio-DSP 3D spatial binding + Persona-filter muting (`R3-06`/`R3-07`); dual Scrolling Box-Flow & FrameMaker-style Master-Page Frame-Flow layouts with a sane single-parent semantic style system malleable via the zero-reflow Semantic Structure Overlay (tactile button in all modes + desktop `Alt`), browser-tabbed Journal/Hypertext Mesh, unified `Directory` with 7-category `DirectoryKind` ontology, compositor-brokered two-phase typed drag-and-drop (`DragTypeTag` ontology), bloomy attention glow, and full accessibility modes; Smalltalk-style content-addressed Live Coding browser with foldable Verdandi happy-path-left / right-rail handler sidebar separating Viewer Code (`Directory` forks, CoW preview on live data, `Commit`/`Rollback`, capability-gated PRs) from strictly sandboxed Document Code (live interactive diagrams), with live `FreezeForDebug` debugging & time-travel Undo; pre-3D centered Argon2id Vault Unlock gate, Persona Picker visibility/input/audio filter, signed `EnergyCredit` (`μJ`–`GJ`) balances on every Persona display, notional automatic content-viewing rate (`5 s` grace, focused metering, `3 min` unfocused auto-stop & gray-out, creator-above-baseline Notification Drawer approval, system-set reciprocal credit for provable compute/storage), mandatory Capability Attenuation Card, and offline single-use nonce-passphrase Introductions; and pure-software `RGBA8888` compositor (`ADR-001`, zero GPU APIs) + versioned `H3DC` v1 `SubmitCommandList` hook + retained 2D `SurfaceCap` command lists + `HVGF` MSDF typography (v1 `UAX #29`/`#9`/`#14`, Latin diacritics, Arabic shaping; Indic/Korean deferred). Pure specification milestone (unit tests and `1x -> 8x` scaling benchmarks `n/a (pure specification milestone)`; negative controls defined for `R5-02` & `R5-03`; iteratively reviewed and approved by the human architect). Unblocked `R5-02`.

### R5-02 — 2026-12-10T01:46Z [Done]

Implemented the complete HermjollOS 3D spatial Gallery compositor, pure-managed `HVGF` vector/MSDF typography engine, unified multi-modal `InputRouter`, dual semantic `DocumentEngine`, capability/identity/royalty UX controllers, all 7 foundational native shell apps (`os/ux-shell/Hermjoll.OS.UxShell/`, `Hermjoll.OS.UxShell.Tests/`), and separate-tree `1x -> 8x` Release scaling benchmarks (`benchmarks/os-ux-shell/Hermjoll.OS.UxShell.Benchmarks/`), wired into `Hermjoll.slnx`, `tooling/scripts/verify.sh`, and `.github/workflows/ci.yml` (`35/35` UX shell tests / `646/646` total solution tests across `48` projects, `94.09%` line / `86.93%` branch coverage on `Hermjoll.OS.UxShell`, `0` warnings / `0` errors, `dotnet format` clean; `1x -> 8x` Release scaling: `os-ux-scene-cull-and-reflow` `7.29x` work / `7.61x` alloc, `os-ux-compositor-h3dc-raster` `8.15x` work / `1.00x` `0 B` alloc, `os-ux-hvgf-bidi-arabic-layout` `8.03x` work / `1.00x` `0 B` alloc, `os-ux-input-raycast-and-metadata` `8.05x` work / `7.40x` alloc — all `60/60` solution scaling benchmarks PASS `<= 9.0x`). Independent 2-pass V-model security, correctness, and scaling audit (`auditor-ux`) caught and resolved 17 real defects (`CapabilityTable.TransferAttenuatedTo` preserving caveats & parent Membrane revocation across tables with zero source slot leaks, `AdminCapActorIds` exact `TargetActorId` binding + TCB Vault re-auth + path-traversal & post-preview mutation hardening in `HotSwapSystemModule`, zero-allocation `TextLayoutBuffer`/`LayoutSemanticBlocksInto` eliminating 4.56 MB LOH churn in `HvgfTextLayoutEngine`, pre-resolved struct sort comparers + frustum pre-cull before `Sin`/`Cos` + per-revision `InputRouter` cache, Pre-3D Vault Lock `DispatchKey` isolation & `CryptographicOperations.ZeroMemory` surface cache clearing, space/multi-word secret redaction in `SystemLogService`, full 128-bit nonce + `FixedTimeEquals` in `OfflineIntroductionManager`, Liang-Barsky `DrawLine` DoS clipping, RTL combining mark clustering + `Lam+Harakat+Alef` + grapheme-safe `BreakLines`, `"HGAL"`/`"HVGF"`/`"H3DC"` bounds/overlap guards, `GalleryCompositor` `TextScale` cache key + `ComputeDirtyRect` + LOH scratch reuse, Phone-mode hit-test + `AttenuationCard` click trap, `AttentionRoyaltyEngine` double-charge/stale-clock guards, and `SandboxedLiveCodeBlock` `FrozenFault` fail-closed guard; plus L2-cache chunk sizing fix in `ScalingBenchmarkHarnessTests.LinearAllocBenchmark`) with dedicated regression coverage in `AuditRegressionTests.cs`. Unblocked final capstone milestone `R5-03`.

### R5-03 — 2026-12-10T15:28Z [Done]

Implemented the full-stack Hermjoll capstone showcase and cross-ring V-model acceptance suite (`tests/system-acceptance/Hermjoll.SystemAcceptance.Tests/`: `Showcase/FullStackHermjollMachine.cs`, `Showcase/TcbPreviewSandbox.cs`, `Showcase/HermjollShowcaseScenarios.cs`, `Suite/FullStackShowcaseTests.cs`, `Suite/SystemAcceptanceInvariantsTests.cs`) and published the cohesive Obsidian vault architecture guide (`docs/Specs/Architecture-Overview.md`, linked in `docs/The Hermjoll Project.md` and `README.md`), wired into `Hermjoll.slnx` (`49` projects total), sealing **Ring `R5` (`3/3` done)** and the complete **`26/26` Hermjoll Project roadmap (`6/6` rings sealed)** (`11/11` system acceptance tests / **`657/657` total solution tests** across all `17` test assemblies, `41.53%` aggregate live cross-stack line coverage across all 12 production libraries with zero mocks/fakes, `0` warnings / `0` errors, `dotnet format` clean; all **`60/60` Release `1x -> 8x` scaling benchmarks** across `16` benchmark runners PASS `<= 9.0x`). Independent 2-pass V-model capstone audit (`auditor-capstone`) verified zero mocks/fakes across all 12 production libraries, `53/53` resolved wikilinks in `Architecture-Overview.md` (covering all `39/39` other spec files), `4/4` valid Mermaid diagrams, and caught/resolved 7 Pass-1 findings (full-frame `1280x720` yaw-roundtrip + partial `dirty_rect` steady-state `< 64 KiB` allocation & Coverlet-safe `< 2,500 ms` compositor test, preview-to-commit `CodeBundle.Hash` TOCTOU binding before `T2Store` mutation/quiesce/swap in `TcbAbUpgradeController`, pending A/B upgrade overwrite guard with `TickWatchdog` expiry handling, nested virtual-chip Stage-2 `RunSchedulingEpoch` execution & fault detection in `TcbPreviewSandbox`, constructor `try/catch` + null-safe `DisposeCore` in `FullStackHermjollMachine`/`FullStackCluster`, `Architecture-Overview.md` `16` benchmark runner count precision, and `RunRemoteGalleryAndLazyMigrationAsync` XML doc-comment accuracy) with dedicated regression coverage in `SystemAcceptanceInvariantsTests.cs`.

### R6-01 — 2026-12-10T19:53Z [Done]

Implemented Atelier visual polish, antialiased/mipmapped H3DC software rasterization, and the UAX #9 numeric/IP Bidi fix (`os/ux-shell/Hermjoll.OS.UxShell/Renderer/`: `SurfaceCommandList.cs`, `H3dcCommandList.cs`, `GalleryCompositor.cs`, `HvgfTypography.cs`, plus `R6VisualPolishTests.cs`): analytical SDF rounded corners (`SdRoundedBox`, `ApplyRoundedCornerMask`, rounded bevels in `DrawNineSliceTactile`), zero-alloc H3DC `DrawDropShadowQuad (0x06)` & `DrawRoundedRectQuad (0x07)` (suppressed in `HighContrast`), seam-free 28.4 fixed-point triangle bounds `(minCoord + 7) >> 4 .. (maxCoord - 8) >> 4` with CW top-left tie-breaking, `560x374` compartment surface cap with precomputed alpha-weighted 2x/4x box-filtered mipmap chains (`H3dcMipLevel`) and O(1) UV-derivative mip selection (`0 B` hot-frame allocs), polished Atelier header pills & Layer 3 HUD `<` / `>` chevrons and Gallery Switcher pill, and O(n) UAX #9 `W1–W7`/`N1–N2`/`I1–I2` numeric/isolate resolution fixing LTR IP/metric ordering (`127.0.0.1:4318`) while preserving RTL Arabic+digits. Passed 2-pass independent V-model audit (`auditor-r6-visual`) resolving 5 Pass-1 findings (canonical `CompartmentChromeLayout` parity with `InputRouter`, `IsValidTextureLayer` & 64-bit `BuildMipLevel2x`/`CreateWithMipmaps` bounds checks, `NaN`/huge-`shadowRadius`/`long` bbox & sub-pixel double-blend/resize zeroization hardening, O(n) contiguous `N1`/`N2` neutral run resolution, and expanded negative-control tests). Verified **`49/49`** `Hermjoll.OS.UxShell.Tests` / **`681/681`** full-solution tests across all `18` test assemblies (`0` warnings/errors, `dotnet format` clean) and `4/4` UX shell Release `1x -> 8x` scaling benchmarks PASS `<= 9.0x` (`os-ux-compositor-h3dc-raster` `7.90x` work / `0 B` alloc, `os-ux-hvgf-bidi-arabic-layout` `7.97x` work / `0 B` alloc).

### R6-02 — 2026-12-10T19:53Z [Done]

Implemented dynamic Gallery camera zoom, readable focus-centered framing, declarative `(LocalU, LocalV)` interactive 3D compartment controls, and interactive Persona Picker compartment state (`os/ux-shell/Hermjoll.OS.UxShell/`: `Scene/GalleryModels.cs`, `Scene/GallerySceneGraph.cs`, `Input/InputRouter.cs`, `Shell/CoreShellApps.cs`, `Shell/HermjollUxShell.cs`, plus `R6CameraAndInteractionTests.cs`): `GalleryState.CameraFovDeg` (`[42°, 118°]`, default `76°`) with `ZoomBy`/`SetCameraFov`, `"HGAL"` v2 binary snapshot persistence & backwards-compatible v1 decode, full `DeepClone()` anti-aliasing, `CenterOnCompartment` preserving `RememberedSlot` across multi-span & ±180° wrap-around slots, `CompartmentChromeLayout` canonical chrome header geometry + `InputRouter.HitTestCompartmentControl` with strict Content Well allowlist (`Button`/`Tab`/`Toggle`/`TextField`, rejecting privileged `Chrome*` kinds, `"chrome:"` IDs, and non-finite bounds), and deterministic `PersonaPickerApp` (`BuildRows` with formatted `μJ`–`J` balances, `SetActiveCreationPersona`, `TogglePersonaVisibility` muting unpinned spatial audio and clearing hidden focus). Passed 2-pass independent V-model audit (`auditor-r6-camera`) resolving 5 Pass-1 findings (`GalleryCompositor` `15°` half-FOV clamp parity at `42°..50°`, shared `CompartmentChromeLayout` chrome pill parity, Content Well `Chrome*` spoofing allowlist, deterministic default persona + `PrincipalId.Zero` rejection + unregistered owner inclusion + `NaN` half-FOV guard, and expanded negative-control tests). Verified **`49/49`** `Hermjoll.OS.UxShell.Tests` / **`681/681`** full-solution tests (`0` warnings/errors, `dotnet format` clean) and `4/4` UX shell Release `1x -> 8x` scaling benchmarks PASS `<= 9.0x` (`os-ux-scene-cull-and-reflow` `6.83x` work / `7.61x` alloc, `os-ux-input-raycast-and-metadata` `8.11x` work / `7.40x` alloc). Together with `R6-01`, unblocked **`R6-03`**.

### R6-03 — 2026-12-10T20:29Z [Done]

Wired dynamic Avalonia viewport resizing, middle-mouse drag rotation & wheel zoom, interactive in-3D compartment controls, three-tier identity hierarchy, live Persona Picker 3D compartment, and real live `ChipSimulator` execution across `os/desktop/Hermjoll.OS.Host/`, `os/desktop/Hermjoll.Desktop/`, `laeradr/simulator/Laeradr.Simulator/`, `laeradr/peripherals/Laeradr.Peripherals/Display/DisplayEdgeActor.cs`, `os/identity-payments/Hermjoll.OS.IdentityPayments/Identity/IdentityService.cs`, and `os/ux-shell/Hermjoll.OS.UxShell/Scene/GalleryModels.cs`: `HermjollOsHostSession.ResizeViewport` + 40 ms debounced `MainWindow` `SizeChanged` (`Stretch="Fill"`, `<= 1920x1080`, atomic `DisplayEdgeActor.CopyFrontBufferSnapshot`), middle-mouse drag orbit with pointer capture + vertical wheel FOV zoom (`[42°, 118°]`), pixel-matched `CompartmentSurfacePainter.BuildCardSurfaceWithControls` / `BuildPersonaPickerSurface` with in-3D dispatch (`"run-verdandi"`, `"step-chip"`, `"persona:toggle:*"`, `"persona:select:*"`, `"persona:create"`, chrome triggers, Vault Unlock amber button click, and `CenterOnCompartment` on unfocused clicks), three-tier `Machine Domain -> Personal Domain -> User Personas` persistence (with backwards-compatible `MachineDiskState` reload and `IdentityService.RestoreDomain`), interactive `Persona Picker` compartment (`OwningPersonaId = PrincipalId.Zero`), and real `ChipSimulator.LoadContainer(..., preserveCounters: true)` + `HasPendingWork` + `Tick()` stepping so `System Status` reports real live Laeradr chip interaction ops. Passed 2-pass independent V-model audit (`auditor-r6-desktop`) resolving 5 Pass-1 findings (cold-reboot `IdentityService.RestoreDomain`, pre-R6 `GalleryRegistry.SyncNextCompartmentId` collision fix, full `MeshRouter`/`MemoryHierarchy`/`ActorDirectory`/`ActivePairRing` reset in `ChipSimulator.LoadContainer`, atomic `DisplayEdgeActor._frontBufferGate` + `MainWindow` timer/dispose safety, and `_disposed`/`PrincipalId.Zero` guards). Verified **`681/681`** full-solution tests across all `18` test assemblies (`53` projects, `0` warnings/errors, `dotnet format` clean) and `4/4` UX shell Release `1x -> 8x` scaling benchmarks PASS `<= 9.0x` (`0 B` compositor/HVGF allocs). Unblocked **`R6-04`**.

### R6-04 — 2026-12-10T22:11Z [Done]

Completed the Ring `R6` full-stack desktop visual, interaction, identity, live-chip, and `1x -> 8x` scaling verification gate, sealing **Ring `R6` (`4/4` done; `30/38` milestones sealed)** (`os/desktop/Hermjoll.OS.Host.Tests/R6DesktopVerificationGateTests.cs`, `benchmarks/os-ux-shell/Hermjoll.OS.UxShell.Benchmarks/Program.cs`, plus hardened non-finite & float-overflow input guards in `HermjollOsHostSession.cs` and `DesktopViewModel.cs`): zero-mock verification of dynamic viewport resizing (`800x450`, `1440x900`, `1920x1080`, odd rounding, clamping, `1e12` overflow safety, atomic `CopyFrontBufferSnapshot`), middle-drag yaw + vertical Y translation & wheel FOV zoom (`[42°, 118°]`), in-3D `Live Verdandi Code` `"run-verdandi"` (`Result=100` on real `ChipSimulator`) + `"step-chip"` + Pre-3D Vault Unlock button clicks, live framebuffer pixel assertions for curved 3D drop shadows (darkened below backdrop in `LightAtelier`, clean backdrop in `HighContrast`), SDF rounded corners + HUD pill interior, zero 1 px vertical strip seams, LTR UAX #9 IPv4 Bidi rendering, three-tier identity + live `Persona Picker` (`[ON]`/`[OFF]` filtering & audio muting, `+ New Persona`, cold-reboot disk persistence), centered closeable companion sheets (`Notes`/`Log`/`Code`/`History`), live 3D compartment dragging with neighbor snap-back & `Esc` cancel, focused-only Semantic Overlay, and locked-vault/non-finite/disposed negative controls. Passed 2-pass independent V-model audit (`auditor-r6-gate`, 0 remaining defects) resolving non-finite & float-overflow guards in `HandlePointerClick`/`TryBeginCompartmentDrag`/`UpdateCompartmentDrag`/`HandlePointerWheel`/`ZoomGallery`/`OrbitAndPanGallery`/`UpdateImuPose` and `DesktopViewModel.OnViewportResized`, plus live framebuffer curved-shadow & HUD pill interior pixel checks. Verified **`20/20`** `Hermjoll.OS.Host.Tests` / **`693/693`** full-solution tests across all `18` test assemblies (`90.88%` line / `77.66%` branch on `Hermjoll.OS.Host`, `93.93%` line / `82.60%` branch on `DesktopViewModel`, `53` projects, `0` warnings/errors, `dotnet format` clean) and `4/4` upgraded `Hermjoll.OS.UxShell.Benchmarks` PASS `<= 9.0x` across 3 consecutive standalone Release runs (`os-ux-scene-cull-and-reflow` `6.59x–7.20x` work / `7.61x` alloc, `os-ux-compositor-h3dc-raster` `7.52x–8.18x` work / **`0 B`** alloc, `os-ux-hvgf-bidi-arabic-layout` `8.05x–8.07x` work / **`0 B`** alloc, `os-ux-input-raycast-and-metadata` `5.76x–6.11x` work / `2.37x–2.41x` alloc). Unblocked **Ring `R7` -> `R7-01`**.

### R7-01 — 2026-12-11T20:08Z [Done]

Accepted and sealed the Ring `R7` native self-hosted HermjollOS architecture ADR (`docs/Specs/Decisions/native-self-hosted-os.md` — `ADR-002`) and companion boot, scaled-mesh, and thin-wrapper specification (`docs/Specs/HermjollOS/native-boot-and-tcb.md` — `SPEC-OS-NATIVE-BOOT`, indexed in `docs/Specs/HermjollOS/README.md`) following a full technical audit of the sealed `R0`–`R6` codebase and explicit human-architect sign-off on all six architectural decisions: (1) minimal audited raw `.lasm` TCB (`~400–800 LOC`) + 100% pure Verdandi OS services and apps with mechanically verified zero-C#-OS-logic `Hermjoll.NativeDesktop` boundary; (2) `DisplayEdgeActor.SubmitCommandList (0x0106)` executing custom `H3DC` v1 command buffers generated by native Verdandi `os-native/ux-shell` (zero OpenGL/Vulkan/Metal); (3) deterministic replay-logged `CryptoEdgeActor` (`0x0008`), `EntropyEdgeActor` (`0x0005`), and raw 4 KiB block `DiskEdgeActor` (`0x0006`), plus capability-gated `BufferCap` `EXT_MEM`, structured edge-tile `SEND`/`EdgeIoResponse` payload preservation, and direct pushed event injection into tile `MERGE` mailboxes; (4) Verdandi typed systems intrinsics (`BitAnd`, `Shl`, `AddWrap`, `ToU64`, etc.), `a[i]` indexing, literal suffixes, monomorphization, multi-module `LbcLinker`, `verdandi/stdlib/`, and on-chip Verdandi-in-Verdandi `VerdandiMiniCompiler` packaged inside `"HNBI"` PQ-signed boot images; and (5) **`8x8`** (`64` tiles / `64 MiB` SRAM) default desktop profile + optional **`16x16`** (`256` tiles) profile with **deterministic Bulk Synchronous Parallel (BSP) parallel tile execution** across host cores (`>= 60M` ops/s target, `0 B` steady-state alloc, cross-grid `(MergeChoice, IoReply)` replay invariance). Pure specification milestone (unit tests and `1x -> 8x` scaling benchmarks `n/a (pure specification milestone)`; verification & scaling gates defined for `R7-02`–`R7-08`). Unblocked **`R7-02`** and **`R7-03`** in parallel!

### R7-02 — 2026-12-11T21:46Z [Done]

Scaled `Laeradr.Simulator` to `8x8` (`64` tiles / `64 MiB` SRAM) and `16x16` (`256` tiles / `256 MiB` SRAM) meshes with deterministic Bulk Synchronous Parallel (BSP) parallel tile stepping (`laeradr/simulator/Laeradr.Simulator/Scaled/`: `ChipProfile.cs`, `ParallelChipScheduler.cs`, `TileOutbox.cs`, `CodeBundleRegistry.cs`, `Memory/IBufferCapMemoryBackend.cs`), completed `ADR-002` Section 4 ISA ops in `Laeradr.Isa` & `TileEngine.Arithmetic.cs` (`SignExtend`/`ZeroExtend`/`Truncate` with explicit target-signedness encoding, width-exact `AddWrap`/`SubWrap`/`MulWrap` & `BitOp`, cross-arch deterministic `FltOp.ToInt`/`ToUInt` saturation, hardware-tagged `BufferCap`-gated `EXT_MEM`), wired structured edge-tile `SEND`/full `EdgeIoResponse` + pushed event `MERGE` mailbox delivery + multi-bundle `ExternalImport` + automatic demand-restore with relocation, implemented `DiskEdgeActor` (`0x0006`, raw 4 KiB blocks + crash-safe `.hdsk` flush), `EntropyEdgeActor` (`0x0005`), `CryptoEdgeActor` (`0x0008`, `SHA-256`/`ChaCha20-Poly1305`/`Ed25519`/`X25519`/`ML-KEM-768`/`ML-DSA-65`/`Argon2id` over `BouncyCastle`), and `DisplayEdgeActor.SubmitCommandList (0x0106)` (`H3dcEdgeRasterizer.cs`), and added `benchmarks/laeradr-scaled-sim/Laeradr.ScaledSim.Benchmarks`. Passed 2-pass independent V-model audit (`auditor-r7-02`, 0 remaining defects) resolving 14 Pass-1 findings (`BspWorkerPool` per-slot `AssignedGen` work tickets & exception cleanup, removal of untagged `Chunk` `EXT_MEM` forgery bypass, multi-bundle privilege isolation, authoritative `BufferCapTable` permission enforcement, `IReplayableEdgeTileActor` DMA replay sync, thread-safe `ActorDirectory` & per-`EdgeTileId` replay sequences, ISA width/signedness contract parity, `H3dcEdgeRasterizer` ARM64/overflow hardening, bounded `while` demand-restore with slot relocation, `CryptoEdgeActor` locking/bounds/Argon2id cap, `DeliverPushedEvent` backpressure, and CI-safe benchmark floors). Verified **`102/102`** `Laeradr.Simulator.Tests`, **`48/48`** `Laeradr.Peripherals.Tests`, **`85/85`** `Laeradr.Isa.Tests` (**`747/747`** full solution across `19` test assemblies, `57` projects, `0` warnings/errors, `dotnet format` clean) and `4/4` `Laeradr.ScaledSim.Benchmarks` PASS `<= 9.0x` (`laeradr-scaled-bsp-8x8` `4.38x` work / `1.00x` alloc, `113.47 M ops/s`, `0 B` steady-state; `laeradr-scaled-bsp-16x16` `6.14x` work / `1.00x` alloc, **`119.83 M ops/s`**, `0 B` steady-state; `laeradr-scaled-disk-dma` `8.45x` work / `8.00x` alloc; `laeradr-scaled-crypto-h3dc` `7.87x` work / `7.92x` alloc).

### R7-03 — 2026-12-11T21:46Z [Done]

Extended Verdandi frontend, reference interpreter, and compiler (`verdandi/frontend/`, `verdandi/interpreter/`, `verdandi/compiler/`), implemented multi-module compilation & content-addressed `LbcLinker` (`verdandi/compiler/linking/LbcLinker.cs`), authored five native `.vrd` systems standard library modules (`verdandi/stdlib/Verdandi.Stdlib/`: `std_bytes.vrd`, `std_codec.vrd`, `std_collections.vrd`, `std_math.vrd`, `std_io.vrd`, plus `Verdandi.Stdlib.Tests`), and added separate-tree `1x -> 8x` Release benchmarks (`benchmarks/verdandi-stdlib/Verdandi.Stdlib.Benchmarks`): typed numeric literal suffixes (`i8..f64`) & contextual typing, typed systems intrinsics (`BitAnd..Bswap`, `AddWrap..MulSat`, `ToI8..ToF64`, `Sqrt..Max`), array literals (`[a, b, c]`, `[0u8; 64]`), indexing `a[i]` / `a[i] = v`, zero-DUP linear nested field lenses (`a.b.c = v`), 4-byte-LE-prefixed UTF-8 `string` byte ops, compile-time generic/interface monomorphization & existential interface dispatch with deterministic SHA-256 cross-module `TAG` IDs, restricted `extern lasm` confinement (`VRD4020`), `O(M)` `CompileProject` (`ProjectSymbolIndex`) & fail-closed SHA-256-pinned `LbcLinker` with fixed-point template/chunk dedup + DCE + asset chunks, and full `Std.Bytes`/`Std.Codec`/`Std.Collections`/`Std.Math` (including `< 6e-8` trig & exact split `JulianDate` Proleptic Gregorian UTC)/`Std.Io` modules. Passed 2-pass independent V-model audit (`auditor-r7-03`, 0 remaining defects) resolving 13 Pass-1 findings (`Std.Io` command-ID alignment with `Disk`/`Entropy`/`Crypto`, ISA conversion/string-prefix parity, deterministic cross-module `TAG`s + existential interface wrapping, array/lens linearity & borrow-escape guards `VRD4021`/`VRD4022`/`VRD4008`, `LbcLinker` SHA-256 pinning fail-closed fix + unprivileged `_Tcb*` call rejection + private cap constructors, `ProjectSymbolIndex`, `HashTable16.Remove`, and `DifferentialExecutionTests` on `ChipSimulator`), plus coordinator fix canonicalizing short singleton names in `VerdandiLinearizer.cs:2752` caught by `Hermjoll.Differential.Tests`. Verified **`61/61`** Frontend, **`35/35`** Interpreter, **`38/38`** Compiler, **`28/28`** Stdlib, **`32/32`** Differential (**`747/747`** full solution, `0` warnings/errors, `dotnet format` clean) and `3/3` `Verdandi.Stdlib.Benchmarks` PASS `<= 9.0x` (`verdandi-multimodule-compile` `5.12x` work / `7.39x` alloc; `verdandi-lbc-linker-dedup` `7.75x` work / `7.89x` alloc; `verdandi-stdlib-math-codec-interp` `8.72x` work / `8.17x` alloc). Together with `R7-02`, unblocked **`R7-04`**!

### R7-04 — 2026-12-11T23:01Z [Done]

Implemented Tier-0 minimal raw `.lasm` TCB (`os-native/tcb/Hermjoll.Native.Tcb/`: `tcb_core.lasm` with zero ambient `CAP` literals, `TcbControlEdgeActor.cs`, `"HNBI"` / `"HBMF"` `Hybrid Ed25519 + ML-DSA-65` PQ boot image codec `NativeBootImage.cs`, and bare-metal fail-closed `NativeBootRom.cs`), Tier-1 pure native Verdandi `.vrd` capability microkernel (`os-native/microkernel/Hermjoll.Native.Microkernel/`: `kernel_cap_table.vrd`, `kernel_scheduler.vrd`, `kernel_compartment.vrd`, `kernel_supervisor.vrd`, `kernel_boot_service.vrd`, `NativeMicrokernelCatalog.cs`) executing directly on `8x8` BSP parallel `ChipSimulator`, zero-mock on-chip verification suite (`Hermjoll.Native.Kernel.Tests`, `16/16` passing), and separate-tree `1x -> 8x` Release scaling benchmarks (`benchmarks/os-native-kernel/Hermjoll.Native.Kernel.Benchmarks`), plus coordinator hardware primitives (`TileEngine.Arithmetic.cs` hardware `OP_BIT.AND` `CAP_ATTENUATE` preserving `CapTagBit`, authoritative `EdgeIoRequest.CapabilityPermissions` propagation in `IEdgeTileActor.cs`/`TileEngine.cs`/`PeripheralBus.cs`, and `BufferCapTable.TrySealReadOnly`). Passed 3-pass independent V-model security audit (`auditor-r7-04`, **`APPROVED, 0 remaining defects`**) resolving all 19 Pass-1 findings (zero ambient `@tcb_mint_*_cap` literals, real hardware-tagged `CAP_ATTENUATE` & `TcbControlEdgeActor`, subtraction-safe `"HNBI"` overflow/overlap/padding/trailing/UTF-8 hardening, 2-level nested membranes & occupancy sweep, joint 128-bit `tile_mask`/`tile_mask_hi` subset check, `TcbHotSwapState` pending-commit/TOCTOU/clock-regression guards, one-shot `MachineAdminTable` & admin-gated `DeviceBindingTable.ReclaimAndReset`, normalized `steps_per_epoch == 0 -> 1024` & `max_mailbox_msgs` conservation, `SupervisorTable` `bound`/`window_active` & cycle guards, `CompartmentManager` handle validation & double-rollback/Root-freeze guards, authoritative `TrySealReadOnly` Boot ROM buffers, 32-bit generation wrap-around retirement, and zero-error benchmark assertions) plus the Pass-2 `EdgeIoRequest.CapabilityPermissions` forged-chunk privilege-escalation fix. Verified **`16/16`** `Hermjoll.Native.Kernel.Tests` / **`763/763`** full-solution tests across all `20` test assemblies (`61` projects, `0` warnings/errors, `dotnet format` clean, zero `Hermjoll.OS.*`/`Hermjoll.Network.*` references in `os-native/`) and `3/3` `Hermjoll.Native.Kernel.Benchmarks` PASS `<= 9.0x` (`os-native-tcb-hnbi-verify` `8.14x` work / `8.12x` alloc; `os-native-cap-attenuate-revoke` `8.21x` work / `7.14x` alloc; `os-native-compartment-budget-bsp` `5.31x` work / `4.12x` alloc). Unblocked **`R7-05`** and **`R7-06`** in parallel!

### R7-05 — 2026-12-12T00:10Z [Done]

Implemented pure native Verdandi `.vrd` persistence (`os-native/persistence/Hermjoll.Native.Persistence/`: `persist_hjob_store.vrd`, `persist_s3fifo_cache.vrd`, `persist_checkpoint.vrd`, `NativePersistenceCatalog.cs`) and FLIP networking (`os-native/network/Hermjoll.Native.Network/`: `net_flip_codec.vrd`, `net_flip_router.vrd`, `NativeNetworkCatalog.cs`; all 5 `.vrd` modules compiled with `AllowExternLasm: false` and zero `Hermjoll.OS.*`/`Hermjoll.Network.*` references), on-chip integration & cluster suite (`Hermjoll.Native.NetPersist.Tests`, `13/13` passing), and separate-tree `1x -> 8x` Release scaling benchmarks (`benchmarks/os-native-net-persist/Hermjoll.Native.NetPersist.Benchmarks`) running directly on `8x8` BSP `ChipSimulator` against live `DiskEdgeActor`, `NicEdgeActor`/`VirtualSwitchBackend`, `CryptoEdgeActor`, `EntropyEdgeActor`, and `ClockEdgeActor`. Passed 2-pass independent V-model security audit (`auditor-r7-05`, **`APPROVED, 0 remaining defects`**) resolving all 13 Pass-1 findings (separate directional ChaCha20-Poly1305 `tx_key`/`rx_key` with `"FLIP-KDF-V1\0I->R"`/`"R->I"` staging & `2^32` rekey cap, `InitiateHolePunch`/`PromoteDirectPath` authenticated challenge nonce & `IngestHdp2Beacon` established-peer protection, `RestoreSuperblockState` post-reboot `"HDSK"` monotonicity & 3-boot test, `SignedRootTimeline` `min_retained_seq` >16-rev anti-rollback / `ErrForkAlreadyActive` / full 256-bit `Hash256` comparisons, `S3FifoCache.Insert` pinned-Small protection & atomic Ghost promotion, `HjobBlockStore` child-reference delete guard & two-phase `PinRecursiveDag`, `PushBlock` child forwarding + `"HERMJOLL-OBJ-V1\0"` prefix, NAT relay self-loop & frame-type validation, strict `BufferCap.byte_length` bounds checks, and distinct `StatusCausalBuffered` vs `ErrCausalWindowExceeded`). Verified **`13/13`** `Hermjoll.Native.NetPersist.Tests` / **`790/790`** full-solution tests across all `22` test assemblies (`69` projects, `0` warnings/errors, `dotnet format` clean) and `3/3` `Hermjoll.Native.NetPersist.Benchmarks` PASS `<= 9.0x` (`os-native-hjob-disk-commit` `5.57x` work / `4.69x` alloc; `os-native-flip-actorsend-bsp` `6.66x` work / `5.11x` alloc; `os-native-checkpoint-recovery` `8.09x` work / `6.63x` alloc).

### R7-06 — 2026-12-12T00:10Z [Done]

Implemented pure native Verdandi `.vrd` three-tier cryptographic identity & Pre-3D `Argon2id` Vault Gate (`os-native/identity/Hermjoll.Native.Identity/`: unprivileged `id_dma_bridge.lasm` with zero `CAP` literals, `id_hw_bridge.vrd`, `id_hierarchy.vrd`, `id_vault_gate.vrd`, `id_introductions.vrd`, `NativeIdentityCatalog.cs`) and micro-Joule (`μJ`–`GJ`) micropayments (`os-native/payments/Hermjoll.Native.Payments/`: `pay_energy_ledger.vrd`, `pay_royalty_channels.vrd`, `NativePaymentsCatalog.cs`; all 5 policy modules compiled with `AllowExternLasm: false` and zero `Hermjoll.OS.*`/`Hermjoll.Network.*` references), on-chip verification suite (`Hermjoll.Native.IdPay.Tests`, `14/14` passing), and separate-tree `1x -> 8x` Release scaling benchmarks (`benchmarks/os-native-idpay/Hermjoll.Native.IdPay.Benchmarks`) running directly on `8x8` BSP `ChipSimulator` against live `EntropyEdgeActor`, RFC 9106 `Argon2id`, `ChaCha20-Poly1305` (with 52 B `"HVLT"` header AAD), `Ed25519`, `.hdsk` `DiskEdgeActor`, and `ClockEdgeActor`. Passed 2-pass independent V-model cryptographic & security audit (`auditor-r7-06`, **`APPROVED, 0 remaining defects`**) resolving all 16 Pass-1 findings (`PeerTransfer` `u64.MaxValue` overflow guard, `BeginSettlement`/`DisputeSettlement` monotonic cumulative + unknown-flag + expiry + strict deadline boundary + clock-regression guards, `PersonaKeyResetCert` `min_delay_ticks` & epoch binding + cancel path, `OwnershipTransferCert` `from_domain_id` & epoch anti-replay, `M-of-N` guardian recovery policy-enforced delay + bound vote proof + quorum-anchored timelock + transient state cleanup, `VaultGate` status-preserving `DiskFlushBarrierStatus` + unconditional lock/DMA `FillZero` on every failure/idle-timeout path + clock-regression guard, `ViewingMeter` `SetFocus(true)` 3-min clamp + explicit `has_unfocused_since` + fail-closed `OpenViewingMeter`, `EscrowSettle` self-transfer rejection, and introductions atomic reciprocal slot pre-check + DMA scratch `FillZero` + 5-attempt offline brute-force burn). Verified **`14/14`** `Hermjoll.Native.IdPay.Tests` / **`790/790`** full-solution tests across all `22` test assemblies (`69` projects, `0` warnings/errors, `dotnet format` clean) and `3/3` `Hermjoll.Native.IdPay.Benchmarks` PASS `<= 9.0x` (`os-native-identity-domain-intro` `7.96x` work / `7.59x` alloc; `os-native-vault-seal-unseal` `8.00x` work / `6.01x` alloc; `os-native-payments-voucher-bsp` `6.08x` work / `4.44x` alloc). Together with `R7-05`, unblocked **`R7-07`**!

### R7-07 — 2026-12-12T18:22Z [Done]

Implemented pure native Verdandi `.vrd` 3D spatial Gallery UX shell (`os-native/ux-shell/Hermjoll.Native.UxShell/`: unprivileged zero-`CAP` `ux_io_bridge.lasm` payload-returning SEND trampoline, `ux_hw_bridge.vrd`, `ux_scene_graph.vrd` with `5.0 m` cylinder / `16°` pitch / `3:4` portrait `1.222 m × 1.62 m` slots / non-clumping `RememberedSlot` drag snap-back / middle-drag yaw+Y-pan / `[24°..118°]` FOV zoom / `"HGAL"` snapshots, `ux_input_router.vrd` with 4-layer hit-test / Content Well allowlist / `InputLockGuard` / `AttenuationCard` trap / Pre-3D Vault Lock isolation, `ux_hvgf_typography.vrd` with full `"HVGF"` v1 DMA parser / `O(log G)` cmap / RFC 3629 UTF-8 / `UAX #29`/`#9`/`#14` LTR IPv4 & RTL Arabic + `Lam-Alef` + chained mark anchors / Bezier SDF rasterizer, `ux_h3dc_compositor.vrd` emitting canonical `H3DC` v1 directly to `DisplayEdgeActor.SubmitCommandList (0x0106)` + live `JulianDate` Proleptic Gregorian UTC HUD, `NativeUxShellCatalog.cs`) and all 7 native core shell apps + on-chip Verdandi-in-Verdandi `VerdandiMiniCompiler` (`os-native/apps/Hermjoll.Native.Apps/`: `app_verdandi_mini_compiler.vrd` emitting FIPS 180-4 SHA-256-hashed `.lbc` v1 containers + full unprivileged on-chip `.lbc` validator, `app_core_shell.vrd` implementing `VaultLockApp`, `PersonaPickerApp`, `SystemStatusApp` + secret-redacting `SystemLog`, `GuideApp`, `JournalMeshApp`, `ContactsIntroApp`, and `LiveVerdandiCodeApp`, `NativeAppsCatalog.cs`; all 6 policy `.vrd` modules compiled with `AllowExternLasm: false` and zero `Hermjoll.OS.*`/`Hermjoll.Network.*` references), on-chip zero-mock suite (`Hermjoll.Native.Ux.Tests`, `19/19` passing on `8x8` BSP `ChipSimulator` against live `DisplayEdgeActor`, `ClockEdgeActor`, and real `407 KiB` `NotoSans-Hermjoll.hvgf`), and separate-tree `1x -> 8x` Release scaling benchmarks (`benchmarks/os-native-ux/Hermjoll.Native.Ux.Benchmarks`). Passed 3-pass independent V-model security, soundness, and scaling audit (`auditor-r7-07`, **`APPROVED, 0 remaining defects`**) resolving 13 Pass-1 findings (fail-closed `ValidateLbcUnprivileged` bounds/arity/SHA-256/wire/seam/duplicate-active-pair checks, eager `or` OOB + `u64` padded-name guards, unprivileged payload-returning `ux_io_bridge.lasm` + `ClockReadJulianNow` preserving real RTC `DayFractionNs` & co-latched ticks, `u64` lexer integer overflow guard, `IsFiniteF64`/`F64ToF32Bits` NaN+overflow saturation/`WrapDeg180` finite guard, full `"HVGF"` cmap/glyph/contour/shaping bounds, `AttenuationCard` keyboard trap, `VaultLocked` camera & mid-drag snap-back isolation + `"HGAL"` validation, bounded case-insensitive delimiter-aware `RedactMessageBytes`, `PersonaPickerApp` zero-ID & focus/sheet hide cleanup, `BidiAL` Arabic Presentation Forms + base-glyph mark anchors + RFC 3629 UTF-8, and `ContactsIntroApp` pre-drag peer check + 16-entry burned-nonce ring + 5-failure brute-force burn + `GuideApp`/`LiveVerdandiCodeApp` guards), 2 Pass-2 eager-`and` findings (`SetPersonaFilter` `-1` index & `RasterizeHvgfGlyphSdf` `(-1i32).ToU64()` overflow) plus 4 proactive eager-`and` guards in `app_verdandi_mini_compiler.vrd`, and the `AuditRegressionTests.cs` glyph-0 byte-offset fix. Verified **`19/19`** `Hermjoll.Native.Ux.Tests` / **`809/809`** full-solution tests across all `23` test assemblies (`73` projects, `0` warnings/errors, `dotnet format` clean) and `3/3` `Hermjoll.Native.Ux.Benchmarks` PASS `<= 9.0x` (`os-native-ux-scene-input-bsp` `7.04x` work / `6.96x` alloc; `os-native-ux-hvgf-h3dc-present` `1.74x` work / `2.52x` alloc; `os-native-ux-mini-compiler` `8.10x` work / `7.64x` alloc). Unblocked final roadmap milestone **`R7-08`**!

### R7-08 — 2026-12-12T21:18Z [Done]

Packaged the complete self-hosted HermjollOS into a PQ-signed (`Hybrid Ed25519 + ML-DSA-65`) `"HNBI"` v1 boot image (`os-native/boot-image/`: `Hermjoll.Native.BootImage` + `Hermjoll.Native.BootImage.Builder` CLI, pure native `os_runtime.vrd` compiled with `AllowExternLasm: false` + thin zero-`CAP` `os_hw_bridge.vrd` integrating all 25 native `.vrd` OS modules, `tcb_core.lasm`, `id_dma_bridge.lasm`, `ux_io_bridge.lasm`, and embedded SHA-256-verified `NotoSans-Hermjoll.hvgf` & `NotoSansMono-Hermjoll.hvgf`), built the minimal hardware-only Avalonia desktop wrapper (`os/desktop/Hermjoll.NativeDesktop/`: `NativeMachineHost`, `NativeReplayCodec` `"HRPL"` binary replay format with `--record-replay`/`--replay`, `NativeDesktopOptions` implementing `SPEC-OS-NATIVE-BOOT` §3.2 CLI, pure framebuffer-only `MainWindow` with zero C# OS UI chrome and zero references to `Hermjoll.OS.*`/`Hermjoll.Network.*`/`Verdandi.*`), and delivered the 6-gate zero-mock full-stack on-chip acceptance suite (`tests/native-os-acceptance/Hermjoll.NativeOsAcceptance.Tests/`), sealing **Ring `R7` (`8/8`) and the complete `38/38` Hermjoll Project roadmap (`8/8` rings, `136/136` sub-nodes)**. Passed 3-pass independent V-model security, soundness, DMA-ordering, and mechanical zero-C#-OS-logic audit (`auditor-r7-08`, **`APPROVED, 0 remaining defects`**) resolving all 17 Pass-1 findings (Ed25519-authenticated FLIP handshakes with self-certifying `SHA-256(pub) == remote_node` binding, full 256-bit anti-replay window `replay_w0..w3` + `causal_buf_mask` persistence across ticks, isolated ephemeral sandbox `ChipSimulator` + `Imports.IsEmpty` for user `.lbc` execution, strict interaction-net causal DMA barriers & checked disk writes, `PktSessionData`/`HJOB` length & header validation, `TrigSetLiveCodeSrc`/`TrigRunLiveCode` vault-lock gating + unconditional 256 B RAM/`VaultDma` passphrase wipe, interactive blank-disk first-boot passphrase enrollment removing any hardcoded secret + checked `SealVaultToDisk`, real `"HRPL"` `--record-replay`/`--replay` cross-seed determinism, constructor/startup disposal & thread-safe bounded NIC RX queue, `MainWindow` finite/overflow/dispose guards, strict `.trust` length/padding validation, full 32-byte Noto asset ID + 64-bit bounds, ephemeral X25519/FLIP scratch zeroization, aux-payload queue sync, Builder/disambiguator/superblock hardening, and expanded negative controls) plus all 4 Pass-2 findings (`wp` -> `ram.FillZero` `SWI` barrier, `"HRPL"` pre-allocation OOM DoS bounds checks + crafted 48 B bomb tests, zero remaining discarded `let _ =` secret wipes / `LockVault` calls, and `MainWindow.Dispose` `finally` + subtraction-safe `aux_off`). Verified **`6/6`** `Hermjoll.NativeOsAcceptance.Tests` / **`815/815`** full-solution tests across all **`24`** test assemblies (**`77`** projects in `Hermjoll.slnx`, `0` warnings / `0` errors, `dotnet format` clean), bit-identical CLI `--record-replay` -> `--replay` across `18,766,841` interactions on `64` tiles, and full-stack `1x -> 8x` Release `ScalingBenchmarkRunner` gate PASS `<= 9.0x`.

### R8-01 — 2026-12-18T16:04Z [Done]

Accepted and sealed the Ring `R8` Pre-3D Multi-Persona Login, Lock Screen & FLIP Mesh Enrollment UX specification (`docs/Specs/UX/login-and-lock-screen.md` — `SPEC-UX-LOGIN-LOCK-SCREEN`), synchronized `docs/Specs/UX/capability-and-identity-ux.md` and `docs/Specs/UX/README.md`, and archived the architect-approved Flow B mockup (`docs/Specs/UX/assets/login-flow-b-mockup.jpg`) following visual review of 3 Refined Atelier UX flows (Flows A, B, and C, iterated to include live Local + FLIP Mesh Persona Search): (1) **Flow B** Split Two-Pane Atelier Card (`LOCAL` + `NETWORK (FLIP MESH)` search & roster left rail + pinned `+ New Persona`, paired with context-sensitive `Unlock Vault` / `Unlock & Enroll Device` / `Create New Persona` right pane); (2) **always enroll** remote Personas fetched from the mesh (zero temporary/guest sessions), fetching the encrypted `SyncedVault` blob over PQ-FLIP and unsealing locally with Argon2id passphrase (device approval deferred); (3) **independent Argon2id + ChaCha20-Poly1305 vault per Persona** with dedicated per-slot `.hdsk` storage (`"HPRS"` roster + isolated `"HVLT"`/`"HGAL"` regions); and (4) **zero default user** on fresh boot, first created/enrolled Persona receives `MachineAdminCapSet`, and local Persona Petnames + owning Domains shown by default while locked (zero balances or workspace content disclosed). Pure specification milestone (unit tests and `1x -> 8x` scaling benchmarks `n/a (pure specification milestone)`; negative controls defined for `R8-02`). Unblocked **`R8-02`**!

### R8-02 — 2026-12-18T18:25Z [Done]

Implemented `SPEC-UX-LOGIN-LOCK-SCREEN` (`R8-01`) 100% natively in Verdandi running on the `8x8` BSP `ChipSimulator` with zero C# OS logic changes (`os/desktop/Hermjoll.NativeDesktop/` completely untouched), sealing **Ring `R8` (`2/2`) and all `40/40` milestones (`9/9` rings)**: (1) **Zero-default-user multi-Persona vaults** (`os-native/identity/Hermjoll.Native.Identity/Sources/id_vault_gate.vrd`, `os-native/boot-image/Hermjoll.Native.BootImage/Sources/os_runtime.vrd`): blank `.hdsk` boots locked with `0` disk writes until a Persona is created or enrolled; dual-slot crash-safe `"HDSK"` superblocks (Blocks `0..1`) + dual-slot CRC-32-verified `"HPRS"` non-secret Local Persona Roster (Blocks `2..3`, up to `8` slots with strict per-entry/duplicate-ID/slot-0-admin validation and fail-closed `roster_corrupt` lock) + independent Argon2id + ChaCha20-Poly1305 `"HVLT"` (`LBA = 16 + k*4`) and `"HGAL"` (`LBA = 17 + k*4`) slots per Persona; exclusive `MachineAdminCapSet` on the first created or enrolled Persona (`slot 0`); `VaultGate.UnsealVaultFromBuffer` with Argon2id DoS bounds & 52 B header AAD; and unconditional zeroization of passphrases, DMA buffers, active key slots, FLIP session keys (`RamFlipPeersOff`), and Live Verdandi Code on `Super+L` and error paths; (2) **Flow B Split Two-Pane Atelier Login/Lock Screen** (`os-native/ux-shell/Hermjoll.Native.UxShell/Sources/ux_input_router.vrd`, `ux_h3dc_compositor.vrd`): unified `FlowBLayout` geometry & hit-testing with `LOCAL` + live `NETWORK (FLIP MESH)` search rail, pinned `+ New Persona`, local Petnames & owning Domains visible while locked (zero balances/workspace disclosed), context-sensitive `Unlock Vault` / `Unlock & Enroll Device` / `Create New Persona` right pane, zero temporary/guest sessions, and zero deferred device-approval links; and (3) **Live PQ-FLIP mesh discovery & permanent enrollment + 8-gate acceptance suite** (`tests/native-os-acceptance/Hermjoll.NativeOsAcceptance.Tests/NativeOsAcceptanceTests.cs`): Ed25519-signed 180 B `"HPM1"` discovery manifests (`HPQ1`/`HPA1`, binding `domain_id` and `accent`) + gated encrypted `"HVLT"` fetch (`HVF1`/`HVR1`) -> SHA-256 verification -> fail-closed Argon2id unseal -> permanent local enrollment surviving offline cold reboot. Passed 2-pass independent V-model security audit (`auditor-r8-02`, **`APPROVED, 0 remaining defects`**) resolving all 12 Pass-1 findings (split eager-`or` `HVR1` `40 + blob_len` overflow guard, interaction-net `SWI` DMA barriers across `SubmitUnlockLocalPersona`/`SubmitEnrollRemotePersona`/`Super+L`, dual-slot `"HPRS"` + per-entry validation + fail-closed `roster_corrupt` boot, 180 B signed `"HPM1"` + gated `HPA1`/`HVR1`, full `Super+L` cross-Persona FLIP/LiveCode wipe, `'&'`/`'('` printable ASCII keycode guard, `UnlockVaultFromDisk` Argon2id DoS caps + local unseal pubkey binding, `CreateNew` active key-slot reload & lockout reset, error rollback + duplicate-local/length checks, Search `< 2` remote cleanup, blank-machine arrow navigation + L2 broadcast guard, and full Gate 8 negative-control regressions). Verified **`8/8`** `Hermjoll.NativeOsAcceptance.Tests` / **`14/14`** `Hermjoll.Native.IdPay.Tests` / **`19/19`** `Hermjoll.Native.Ux.Tests` / **`818/818`** full-solution tests across all `24` test assemblies (`0` warnings / `0` errors, `dotnet format --verify-no-changes` clean), **`3/3`** `Hermjoll.Native.Ux.Benchmarks` Release `1x -> 8x` scaling PASS `<= 9.0x` (`os-native-ux-scene-input-bsp` `7.12x` work / `6.92x` alloc; `os-native-ux-hvgf-h3dc-present` `2.96x` work / `4.08x` alloc; `os-native-ux-mini-compiler` `8.21x` work / `7.64x` alloc), and freshly rebuilt local `./hermjoll-os.hnbi` + `./hermjoll-os.trust`.

### R8-03 — 2026-12-18T20:04Z [Done]

Accepted and sealed the Ring `R8` UX & hardware-defaults specification refinements (`docs/Specs/UX/ux-principles.md`, `docs/Specs/UX/login-and-lock-screen.md`, `docs/Specs/Decisions/native-self-hosted-os.md`, `docs/Specs/HermjollOS/native-boot-and-tcb.md`): expanded normative UX Invariant **`U3`** (*Input-Lock During Layout Reflow & Pending Operations*) so any non-instantaneous/async/cryptographic control immediately disables & dims its button and associated inputs and renders an in-progress frame before work runs; added mixed-case typography preservation, 2-phase `U3` busy-disabled submit states, and an integrated `Lock / Login` button inside the unlocked Gallery's `Primary Gallery` HUD pill; promoted `16x16` (`HighScale`, `256` tiles) as the default desktop Laeradr profile and doubled the initial desktop window/viewport size to `1920x1080`; and specified full mixed-case `KeySymbol` HID forwarding plus zero-config localhost UDP auto-discovery (`4318..4325`, unique per-instance 64-bit MAC, `127.0.0.1:4318..4325` + `--peer` L2 broadcast fanout, zero C# OS logic). Pure specification milestone (unit tests and `1x -> 8x` scaling benchmarks `n/a (pure specification milestone)`; negative controls defined for `R8-04`–`R8-06`). Unblocked **`R8-04`** and **`R8-05`** in parallel!

### R8-04 — 2026-12-18T22:16Z [Done]

Updated `Hermjoll.NativeDesktop` hardware defaults, mixed-case HID forwarding, and `UdpEncapBackend` multi-instance UDP LAN auto-discovery (`os/desktop/Hermjoll.NativeDesktop/`: `NativeDesktopOptions.cs`, `NativeMachineHost.cs`, `MainWindow.axaml`, `MainWindow.axaml.cs`, `Program.cs`; `laeradr/peripherals/Laeradr.Peripherals/Nic/UdpEncapBackend.cs`): promoted `ChipProfileKind.HighScale` (`16x16`) as default mesh profile and doubled initial viewport/window size to `1920x1080` (with dynamic window title & `WorkingArea` logical-DIP clamping); upgraded `MainWindow.MapKey` to forward full mixed-case/punctuation `e.KeySymbol` with non-colliding hardware keycodes and explicit `codepoint = 0` for navigation/control/shortcut keys; implemented zero-config localhost UDP auto-discovery (`EnableAutoUdpDiscovery` scanning `4318..4325`, repeatable `--peer <host:port>`, dual-mode IPv6/IPv4 socket binding for cross-machine/IPv6 peers, `IsSelfEndPoint` loopback filtering, entropy-mixed unique per-instance 64-bit `EffectiveNicHwAddr`, bounded `MaxLearnedPeers = 1024` & self-MAC guard, per-target `TrySendDatagram` resilience, and Windows `SIO_UDP_CONNRESET` mitigation) while keeping `Hermjoll.NativeDesktop` 100% hardware-only (zero C# OS logic). Passed 2-pass independent V-model audit (`auditor-r8-04`, **`APPROVED, 0 remaining defects`**) resolving all 10 Pass-1 findings (`0` warnings/errors, `dotnet format` clean, `49/49` `Laeradr.Peripherals.Tests`).

### R8-05 — 2026-12-18T22:16Z [Done]

Implemented native Verdandi lowercase typography, `U3` 2-phase busy-disabled submit controls, integrated `Primary Gallery` HUD `Lock` button, and autonomous FLIP peer discovery + live `Contacts` (`os-native/ux-shell/Hermjoll.Native.UxShell/Sources/`: `ux_hvgf_typography.vrd`, `ux_input_router.vrd`, `ux_h3dc_compositor.vrd`; `os-native/boot-image/Hermjoll.Native.BootImage/Sources/os_runtime.vrd`): added 26 verified lowercase `'a'..'z'` 5×7 glyph bitmaps (`MicroGlyphBitsLowerAM`/`NZ`) and removed both uppercase display folds (`MicroGlyphBits64` & `EmitMicroChar`) while preserving case-insensitive Search; added shared `ComputeGalleryHudPillLayout` & `HudVaultLockButton` rendering a tactile `Lock` button inside the unlocked Gallery's `Primary Gallery` HUD pill wired to factored `LockSessionAndWipeVolatile` (full volatile wipe + `InputLockGuard` parity); implemented 2-phase native `U3` busy-disabled submit (`QueueActiveLoginSubmit` on Tick `N` rendering dimmed disabled inputs & `"Unlocking..."`/`"Enrolling..."`/`"Creating Vault..."` button while suppressing HID -> `ExecutePendingSubmitOp` on Tick `N+1` under strict `SWI` barriers); added deterministic autonomous periodic `HDP2` peer discovery beacons while unlocked (with 256-bit `IsNodeIdLess` + Lock+Re-Unlock & dropped-packet PQ-FLIP recovery) and live `Contacts` peer rendering from `RamFlipPeersOff`, plus dynamic `Laeradr 16x16` / `8x8` hardware badge via `DescTileCount`. Passed 2-pass independent V-model audit (`auditor-r8-05`, **`APPROVED, 0 remaining defects`**) resolving all 5 Pass-1 findings (`0` warnings/errors, `19/19` `Hermjoll.Native.Ux.Tests`, signed `./hermjoll-os.hnbi` rebuilt with `AllowExternLasm: false`). Together with `R8-04`, unblocked **`R8-06`**!

### R8-06 — 2026-12-18T22:47Z [Done]

Completed the Ring `R8` live multi-instance UDP mesh, UX polish, defaults, and `1x -> 8x` scaling verification gate (`tests/native-os-acceptance/Hermjoll.NativeOsAcceptance.Tests/NativeOsAcceptanceTests.cs`, plus coordinator 1-line `os_runtime.vrd:5364` `nic_cap` CAP-comparison bug caught by live `R8-06` execution), sealing **Ring `R8` (`6/6`) and all `44/44` milestones across Rings `R0`–`R8`**: updated acceptance submit helpers & Gates 3–4 for 2-phase `U3` busy-submit verification and autonomous `HDP2` drain without weakening any existing assertion; added **Gate 9** verifying `HighScale` (`16x16`, `256` tiles) and `1920x1080` defaults, `--peer` validation & wildcard rejection, non-vacuous mixed-case glyph framebuffer distinction (`"Alice"` != `"ALICE"`) with case-insensitive Search, `U3` busy-disabled visual delta + stale click/keystroke suppression for both `CreateNew` (`3u`) and `UnlockLocal` (`1u`), and Primary Gallery HUD pill left-half non-lock negative control + `Lock` button full volatile wipe; and added **Gate 10** exercising two independent `NativeMachineHost` instances over **real host loopback `UdpEncapBackend`** (`EnableAutoUdpDiscovery: true`, `UdpPort: 0`, zero `VirtualSwitchBackend`) verifying distinct ports in `4318..4325`, distinct MACs, lowercase Flow B mesh Search (`"alicemesh"` -> `"AliceMesh"`), purely autonomous `HDP2` -> PQ-FLIP `StateEstablished` (`Contacts`) with mutual non-zero session-ID agreement, and higher-`NodeId` Gallery `Lock` + Re-Unlock recovery yielding fresh mutual session IDs. Passed 2-pass independent V-model audit (`auditor-r8-06`, **`APPROVED, 0 remaining defects`**) resolving Coverlet CI-safe polling bounds + diagnostics, mutual session-ID & `CompareNodeId != 0` assertions, and the Gate 9 HUD pill label negative control. Verified **`10/10`** `Hermjoll.NativeOsAcceptance.Tests` / **`820/820`** full-solution tests across all `24` test assemblies (`0` warnings/errors, `dotnet format --verify-no-changes` clean, Gate 1 zero-C#-OS-logic intact), **`3/3`** `Hermjoll.Native.Ux.Benchmarks` Release `1x -> 8x` scaling PASS `<= 9.0x` (`os-native-ux-scene-input-bsp` `7.45x` work / `6.97x` alloc; `os-native-ux-hvgf-h3dc-present` `3.22x` work / `4.37x` alloc; `os-native-ux-mini-compiler` `8.31x` work / `7.64x` alloc), and freshly rebuilt `./hermjoll-os.hnbi` + `./hermjoll-os.trust`.

### R8-07 — 2026-12-20T00:16Z [Done]

Upgraded native HermjollOS typography across the Flow B Lock Screen, HUD, and 3D Gallery compartments from nearest-neighbor `5×7` micro-bitmaps to true proportional **Noto Sans** + **Noto Sans Mono** `32×32` `"HSDF"` v1 SDF atlases with bilinear scale-adaptive SDF display silicon, sealing **Ring `R8` (`7/7`) and all `45/45` milestones across Rings `R0`–`R8`**: (1) **Display Silicon (`laeradr/peripherals/Laeradr.Peripherals/Display/H3dcEdgeRasterizer.cs`):** upgraded `DrawSdfGlyph` to half-texel-aligned bilinear SDF interpolation with scale-adaptive `halfSmooth = Math.Clamp(0.0625f * texelsPerPx, 0.025f, 0.22f)` clamped against `MathF.Min(threshold, 1f - threshold)`, deterministic across x86-64/ARM64 with `0 B` heap allocs across flat 2D and curved 3D surfaces, plus unit & `NaN`/`±Infinity` fail-closed tests (`50/50` `Laeradr.Peripherals.Tests`); (2) **Pre-Baked `"HSDF"` v1 Atlases (`os-native/boot-image/Hermjoll.Native.BootImage/`: `HsdfAtlasBaker.cs`, `NativeOsBootImageBuilder.cs`):** self-contained offline HVGF-to-HSDF baker (zero `Hermjoll.OS.UxShell` dependency, original `.hvgf` assets untouched) evaluating exact non-zero winding + Euclidean SDF for `96` glyphs (ASCII `32..126` + `U+2022` bullet) at `32×32` (`px_range = 6.0f`, `99,872 B` deterministic binary) and embedding all `4` SHA-256-verified immutable assets (`NotoSans-Hermjoll.hvgf`, `NotoSansMono-Hermjoll.hvgf`, `NotoSans-SdfAtlas.hsdf`, `NotoSansMono-SdfAtlas.hsdf`) into PQ-signed `"HNBI"`; (3) **Native Verdandi Proportional Typography (`ux_hvgf_typography.vrd`, `ux_h3dc_compositor.vrd`, `os_runtime.vrd` — all `AllowExternLasm: false`):** added fail-closed `ParseHsdfAtlas`, cold-boot atlas discovery cached at `os_ram[608..623]` with O(1) header validation in `LoadValidatedHsdfHeader`, half-split `cmd_buf` staging (`262 KiB` cmds / `261 KiB` payload) + DMA-tail deduplication (`slots 0..95` Sans, `128..223` Mono), `1/256 px` fixed-point proportional pen accumulation & baseline alignment, Noto Sans Mono for UTC clocks/hex IDs/metrics/Live Verdandi Code, dynamic proportional centering for buttons/pills/tabs/avatar monogram, and backward-compatible micro-fallback when no atlas is bound; and (4) **Acceptance & Audit (`Hermjoll.Native.Ux.Tests`, `Hermjoll.NativeOsAcceptance.Tests`):** added Gate 11 proving `"iiiiii"` (`20 px`) vs `"WWWWWW"` (`84 px`) proportional Noto Sans span and `41` distinct bilinear AA levels on-chip plus `HsdfAtlasBaker` malformed-HVGF & cache-isolation negative controls. Passed 2-pass independent V-model audit (`auditor-r8-07`, **`APPROVED, 0 remaining defects`**) resolving all 5 Pass-1 findings (`HsdfAtlasBaker` HVGF contour/negative-advance/orphan-command validation & clamp-before-cast determinism, `LoadValidatedHsdfHeader` O(1) header checks, subtraction-safe DMA ASCII bounds in `MeasureHsdfDmaAsciiFp`/`EmitDmaAscii`, bounded `BakedCache` & single-read `LoadFontAssets`, and expanded negative-control tests). Verified `dotnet format --verify-no-changes` (`exit 0`), full Release build (`0` warnings/errors), **`824/824`** tests across all `24` test assemblies (Gate 1 zero-C#-OS-logic intact), `3/3` `Hermjoll.Native.Ux.Benchmarks` (`7.26x`/`6.97x`, `3.74x`/`5.25x`, `8.10x`/`7.64x`) & `4/4` `Laeradr.ScaledSim.Benchmarks` (`7.08x`, `5.48x`, `8.68x`, `7.86x`, `115.96 M ops/s`, `0 B` steady-state alloc) PASS `<= 9.0x`, visually verified `1920×1080` renders, and freshly rebuilt `./hermjoll-os.hnbi` + `./hermjoll-os.trust`.

### R8-08 — 2026-12-20T01:45Z [Done]

Accepted and sealed the Initial Gallery default layout, High-Density Drafting Atelier visual specification, 4 core compartments, and universal private Annotations specification (`docs/Specs/UX/initial-gallery-compartments.md` — `SPEC-UX-INITIAL-GALLERY`), archived the architect-approved Option C mockup (`docs/Specs/UX/assets/initial-gallery-option-c-mockup.jpg`), synchronized `docs/Specs/UX/README.md`, `spatial-workspaces.md`, and `ux-principles.md`, and decomposed implementation into `R8-09`–`R8-12`: (1) **Option C High-Density Drafting Atelier** (`~11–12 px` Noto Sans body + `~10 px` tabular Noto Sans Mono metrics/timestamps, ultra-slim headers & tab sub-bars); (2) **`row_span: 1..2` 3-column default layout** spawning exactly **4 compartments** (`System` half-height top-left, `Directory` half-height bottom-left, `Documentation` full-height center focused, `Contacts` full-height right), with `Live Verdandi Code`, `Clipboard`, and user `Meshes` spawnable from `Directory`; (3) **4-tab `Directory`** (`Personas | Domains | Meshes | Tools`) with scope filter, `+ New Domain` (root/sub-domain + `AutoIntroPolicy`), `+ New Mesh` (owning Persona + visibility), and fail-closed drag semantics (`Directory -> System` Argon2id `U3` unlock/enroll, `Directory -> Contacts` mutual-vouch + Notification Drawer **`Offline Passphrase`** fallback, `Directory -> Empty Grid` pre-filtered `Contacts` with **`Unintroduced`** view); and (4) **universal private-by-default `Annotations`** (left-gutter `○`/amber `●` on `Documentation`/Mesh paragraphs, right-edge `Note` column on `Directory`/`Contacts`/Messages, opening as beside-docked Layer-2 `Annotation · Private` sheet with `Pin`/`Share Cap` without bumping neighbors). Pure specification milestone (unit tests and `1x -> 8x` scaling benchmarks `n/a (pure specification milestone)`; negative controls & verification criteria defined for `R8-09`–`R8-12`). Unblocked **`R8-09`**!

### R8-09 — 2026-12-20T03:14Z [Done]

Implemented native `row_span: 1..2` 3-column initial Gallery geometry, typed drag-and-drop routing, Option C High-Density Drafting Atelier typography/chrome, Layer-2 beside-docked `Annotation · Private` sheets, and per-compartment non-focus-stealing `Notification Drawer`s across `os-native/ux-shell/` (all `AllowExternLasm: false`) and `laeradr/peripherals/Laeradr.Peripherals/Display/H3dcEdgeRasterizer.cs` (zero changes to `Hermjoll.NativeDesktop`): (1) **Variable `row_span` Grid & `"HGAL"` v2 (`ux_scene_graph.vrd`):** added exact half-row (`0.76 m`, `244 px`) and full-row (`1.62 m`, `520 px`) cylinder projection alignment (`top(col,0,1) == top(col,0,2)` and `bottom(col,1,1) == bottom(col,0,2)`), `SeedInitialAtelierGallery` (`System (-1,0,1)`, `Directory (-1,1,1)`, `Documentation (0,0,2)` focused, `Contacts (+1,0,2)`), eager-safe `SlotsOverlap` / `PlaceCompartmentWithSpan` with `[-100000, 100000]` col bounds, multi-neighbor `PreviewDrag` displacement with atomic rollback on `ErrSlotOverlap()` and exact snap-back, backward-compatible `"HGAL"` v2 persistence of `row_span`, non-focus-stealing `OpenNotificationDrawer`/`DismissNotificationDrawer` (`U2`), and `OpenAnnotationSheet`/`PinAnnotationSheetToSlot` (`U1`); (2) **Typed DnD & Hit-Testing (`ux_input_router.vrd`):** implemented `SPEC-UX-INITIAL-GALLERY` §4.2 `DragTypeTag` matrix (`Persona -> System` with `requires_u3_lock`, `Persona -> Contacts` mutual-vouch/Notification Drawer, `Persona -> Empty Slot` pre-filtered `Unintroduced` `Contacts`, `Mesh/Tool/DocLink -> Empty Slot`, `Mesh/CapCard -> Contacts` mandatory unspoofable `AttenuationCard`), viewport-bounded `ScreenPointToEmptySlot`, exact surface-UV `HitTestNotificationDrawerButton`/`DispatchNotificationDrawerClick` (`U2`), Z-occlusion-aware `HitTestAnnotationSheetButton`, and full `vault_locked`/`input_lock_active`/`drag_active`/`attenuation_card_active` guards; (3) **Option C High-Density Atelier Compositor & Display Silicon (`ux_h3dc_compositor.vrd`, `H3dcEdgeRasterizer.cs`):** tuned `HsdfEmPxFromGh` (`18 px` H1, `13 px` headers, `12 px` body, `11 px` tabs/pills, `10 px` mono), added `DrawSlimCompartmentHeader`, `DrawAnnotationGlyph` (`○` / amber `#B87333` `●` + count), `DrawLayer2AnnotationSheet`, `DrawCompartmentNotificationDrawer` (all 3 action kinds), wide-viewport UTC + Julian Date HUD pill, Option C skeleton renderers, and backward-compatible `EndCurvedSurface` `arg3` half-height mm support (`380 mm` vs `810 mm`). Passed 2-pass independent V-model audit (`auditor-r8-09`, **`APPROVED, 0 remaining defects`**) resolving all 4 Pass-1 findings (`PreviewDrag` atomic rollback + `col` bounds, `U3`/`drag_active`/`attenuation_card_active`/`vault_locked` guards, Notification Drawer/Annotation Sheet visual/hit-test parity & Z-occlusion, and `ScreenPointToEmptySlot` viewport bounds) with dedicated on-chip regression tests (`24/24` `Hermjoll.Native.Ux.Tests`). Verified `dotnet format --verify-no-changes` (`exit 0`), full Release build (`0` warnings/errors), **`828/828`** tests across all `24` assemblies (`50/50` Peripherals, `12/12` Acceptance Gate 1–11 intact), `3/3` `Hermjoll.Native.Ux.Benchmarks` (`7.43x`/`7.36x`, `3.79x`/`5.31x`, `8.19x`/`7.64x`) & `4/4` `Laeradr.ScaledSim.Benchmarks` (`6.89x`, `5.45x`, `8.87x`, `7.74x`, `107.33 M ops/s`, `0 B` steady-state alloc) PASS `<= 9.0x`, visually verified `1920×1080` live render, and freshly rebuilt `./hermjoll-os.hnbi` + `./hermjoll-os.trust`. Unblocked **`R8-10`**!

### R8-10 — 2026-12-20T05:00Z [Done]

Implemented native half-height **`System`** and 4-tab **`Directory`** compartments and switched newly unlocked Galleries to the canonical 4-compartment Option C High-Density Drafting Atelier default layout (`SPEC-UX-INITIAL-GALLERY` §3, §4.1, §4.2) with zero C# OS logic changes (`Hermjoll.NativeDesktop` untouched, `AllowExternLasm: false` preserved across all `.vrd` modules): (1) **Interactive `System` Compartment (`apps/system_directory`, `ux_input_router.vrd`, `ux_h3dc_compositor.vrd`, `os_runtime.vrd`):** 3 clickable tabs (`Personas | Network | Machine`), multi-Persona Gallery set (up to `8` active Personas with tabular signed `±uJ..±GJ` `EnergyCredit` balances, `Admin` badge, `[ON]`/`[OFF]` visibility/input/audio filter toggles, default creation Persona selector, partial/full `Lock` with per-slot + full 1024 B `vault_dma` `OffsetActiveKeySlot` zeroization & primary handoff), fail-closed 2-phase `U3` busy-disabled Argon2id + ChaCha20-Poly1305 drag-from-Directory Persona unlock/enroll (`QueueSystemAddPersonaSubmit`/`ExecuteSystemAddPersonaSubmit` with duplicate local-roster rejection, post-disk-commit key copy, and unconditional passphrase wipe), live `Network` PQ-FLIP/UDP/NIC/outbox/ForkConflict view, `Machine` `16×16`/ops/cache/Audio DSP/`DeviceDirectory`/`Admin` view + 1-click redacted **`Open System Log`** sheet; (2) **Interactive 4-Tab `Directory` Compartment:** `Personas | Domains | Meshes | Tools` tabs, `All`/`Local`/`Domains`/`Mesh` scope filter, live search & multi-column asc/desc sort (`BuildDirectoryViewRows`), `+ New Domain` (root/sub-domain with overlong rejection + `AutoIntroPolicy`), `+ New Mesh` (owning Persona + visibility), `Tools` spawn (`Live Verdandi Code`, `Multi-Item Clipboard`, etc.) with zero-overlap slot allocation, typed DnD onto `System`/`Contacts`/empty Gallery slots, right-edge `Note` annotation glyphs (`○`/amber `●`) with disjoint remote-Persona `RamAnnotCountsOff` slots `8..11` / `anchor_id + 50`, and `HitTestCompartmentChrome` header micro-pill parity; (3) **Option C Runtime Integration & Memory Hygiene (`os_runtime.vrd`):** switched new Galleries to `sg.SeedInitialAtelierGallery` (`"HGAL"` v2 persisted across cold reboot), allocated disjoint `os_ram[16384..24575]` (`8192 B`) fully zeroized on `OsColdBoot` and `LockSessionAndWipeVolatile`, and added Notification Drawer click-through pre-routing (`U2`). Passed 2-pass independent V-model security audit (`auditor-r8-10`, **`APPROVED, 0 remaining defects`**) resolving all 7 Pass-1 findings (`SysActionSyncPrimaryKey` + full 1024 B `vault_dma` wipe/sync on primary partial-Lock, `RamSysUnlockPassOff` 256 B wipe on System tab switch, `RemoteMatchesAnyLocalPersona` + post-disk-commit key copy + stale remote fetch wipe, Notification Drawer click-through guard, eager-`and` DMA/checked-math fixes, remote `RamAnnotCountsOff`/`anchor_id` isolation, and `DirFormErrNameTooLong` + `HitTestCompartmentChrome`) with dedicated on-chip regression tests (`25/25` `Hermjoll.Native.Ux.Tests`, `13/13` `Hermjoll.NativeOsAcceptance.Tests` including Gate 12). Verified `dotnet format --verify-no-changes` (`exit 0`), full Release build (`0` warnings/errors), **`830/830`** tests across all `24` assemblies, `3/3` `Hermjoll.Native.Ux.Benchmarks` PASS `<= 9.0x` (`7.67x`/`7.36x`, `3.82x`/`5.25x`, `8.29x`/`7.64x`), visually verified `1920×1080` live `16×16` chip render, and freshly rebuilt `./hermjoll-os.hnbi` + `./hermjoll-os.trust`. Unblocked **`R8-11`**!
