# Hermjoll Project Implementation Plan DAG

Tentative three-level development plan for the Hermjoll computing system
(Verdandi language, Laeradr tiled interaction-net processor, simulated hardware
and content-addressed networking, HermjollOS capability microkernel, and 3D
spatial UX), organized into strictly nested architectural rings (`R0`–`R5`).

Design decisions are intentionally deferred into explicit specification and ADR
tasks whose outputs live in the Obsidian vault under `docs/Specs/` so humans
can read and navigate the evolving architecture directly.

Current wave: Wave 7 (`R3-01` & `R3-02` Sealed; `R3-03`, `R3-04` & `R4-01` Ready in Parallel)

## Status

### Wave 7 — Ring `R3` Specifications Sealed (`13/24` Done); `R3-03`, `R3-04` & `R4-01` Ready in Parallel

- **Sealed in Wave 6 (`R3` Specifications Complete):**
  - `R3-01` (`Done`): Accepted edge-tile hardware interface specifications in `docs/Specs/Hardware/` (`io-capability-model`, `display-interface`, `input-and-sensors` [6-axis IMU], `network-interface`).
  - `R3-02` (`Done`): Accepted FLIP-inspired networking & content-addressed caching specifications in `docs/Specs/Network/` (`content-addressing`, `ip-protocol`, `caching-semantics`).
- **Ready to start in parallel (Wave 7):**
  - `R3-03` — Build cross-platform Avalonia simulator workbench and simulated peripherals (`laeradr/peripherals/`, `benchmarks/laeradr-peripherals/`).
  - `R3-04` — Build prototype FLIP/IP networking and content-addressed caching engine (`network/cache-engine/`, `benchmarks/network-cache/`).
  - `R4-01` — Design HermjollOS capability microkernel, transparent caching hierarchy, identity, and micropayments (`docs/Specs/HermjollOS/`).
- **Rings sealed (`3/6`, `13/24` Done):** `R0` (`3/3`), `R1` (`3/3`), `R2` (`5/5`); `R3` (`2/5`).

## Rings

| Ring | Title |
|---|---|
| R0 | Foundation, Stack Decision & Vault Structure |
| R1 | Verdandi Language & Reference Interpreter |
| R2 | Laeradr ISA, Compiler & Chip Simulator |
| R3 | Hardware Interfaces, Networking & Content Caching |
| R4 | HermjollOS Capability Microkernel & Persistence |
| R5 | HermjollOS 3D UX & Full-Stack System |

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
| 4 | R3-04 | Build prototype IP networking and content-addressed caching engine | L | yes | R2-02, R3-02 | `network/cache-engine/`, `benchmarks/network-cache/` |
| 4 | R4-01 | Design HermjollOS capability microkernel, transparent caching hierarchy, identity, and micropayments | L | yes | R3-01, R3-02 | `docs/Specs/HermjollOS/` |
| 5 | R2-05 | Done: Differential verification: Verdandi interpreter vs compiled ISA programs on chip simulator | M | yes | R2-03, R2-04 | `tests/differential/`, `benchmarks/end-to-end-sim/` |
| 5 | R3-03 | Build cross-platform Avalonia simulator workbench and simulated peripherals (display, input, accelerometers, dual-mode NIC) | M | no | R2-04, R3-01 | `laeradr/peripherals/`, `benchmarks/laeradr-peripherals/` |
| 5 | R5-01 | Design HermjollOS UX, 3D spatial workspace model, and interaction semantics | L | yes | R4-01 | `docs/Specs/UX/` |
| 6 | R3-05 | Integrate simulated NIC with content-addressed network caching and hardware I/O suite | M | no | R2-05, R3-03, R3-04 | `tests/hardware-network/`, `benchmarks/hardware-network/` |
| 7 | R4-02 | Build HermjollOS capability microkernel and isolated execution runtime | L | yes | R3-05, R4-01 | `os/microkernel/`, `benchmarks/os-microkernel/` |
| 8 | R4-03 | Build transparent caching and orthogonal persistence manager (network->disk->memory->chip) | L | yes | R4-02 | `os/persistence/`, `benchmarks/os-persistence/` |
| 8 | R4-04 | Build identity management and micropayment capability services | M | yes | R4-02 | `os/identity-payments/`, `benchmarks/os-identity-payments/` |
| 9 | R4-05 | End-to-end headless HermjollOS integration, security invariant, and fault-recovery suite | M | yes | R4-03, R4-04 | `tests/os-integration/`, `benchmarks/os-integration/` |
| 10 | R5-02 | Build HermjollOS 3D spatial workspace compositor, input router, and interactive shell | L | yes | R4-05, R5-01 | `os/ux-shell/`, `benchmarks/os-ux-shell/` |
| 11 | R5-03 | Full-stack Hermjoll system showcase, acceptance suite, and Obsidian architecture guide | M | no | R5-02 | `tests/system-acceptance/`, `docs/Specs/Architecture-Overview.md` |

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
| R3-03 | display-dev | Implement simulated framebuffer display peripheral and Avalonia WriteableBitmap viewport | none | `laeradr/peripherals/display/` |
| R3-03 | input-dev | Implement simulated keyboard, mouse, and virtual accelerometer controls and drivers | none | `laeradr/peripherals/input/` |
| R3-03 | nic-dev | Implement dual-mode IP NIC peripheral (local virtual multi-instance switch + real System.Net.Sockets IP) | none | `laeradr/peripherals/nic/` |
| R3-03 | periph-bus | Wire peripherals and Avalonia workbench into Laeradr simulator I/O tiles with tests and 1x->8x benchmarks | display-dev, input-dev, nic-dev | `laeradr/peripherals/bus/`, `benchmarks/laeradr-peripherals/` |
| R3-04 | content-store | Implement content-addressed chunk store and Merkle graph verification | none | `network/cache-engine/store/` |
| R3-04 | transport | Implement IP transport framing, peer sessions, and authenticated fetch/push | content-store | `network/cache-engine/transport/` |
| R3-04 | cache-mgr | Implement tiered eviction, prefetch, and network-transparent lookup engine | transport | `network/cache-engine/cache/` |
| R3-04 | net-bench | Verify network partition/corruption tests and 1x->8x scaling benchmarks | cache-mgr | `benchmarks/network-cache/` |
| R3-05 | virtual-net | Build deterministic multi-node virtual IP testbed over simulated NICs | none | `tests/hardware-network/virtual-net/` |
| R3-05 | io-e2e | Verify end-to-end display/input/NIC and content-addressed fetch on chip simulator | virtual-net | `tests/hardware-network/e2e/`, `benchmarks/hardware-network/` |
| R4-01 | cap-model | Decide object-capability representation, attenuation, delegation, and revocation | none | `docs/Specs/HermjollOS/capability-model.md` |
| R4-01 | kernel-abi | Decide microkernel boot sequence, scheduling, and actor/process isolation ABI | cap-model | `docs/Specs/HermjollOS/microkernel-abi.md` |
| R4-01 | persistence-spec | Decide transparent caching and orthogonal persistence across network->disk->memory->chip | kernel-abi | `docs/Specs/HermjollOS/orthogonal-persistence.md` |
| R4-01 | identity-spec | Decide cryptographic identity, key management, and trust delegation model | cap-model | `docs/Specs/HermjollOS/identity.md` |
| R4-01 | payments-spec | Decide micropayment protocol, resource metering, and settlement architecture | identity-spec | `docs/Specs/HermjollOS/micropayments.md` |
| R4-02 | boot | Implement microkernel bootstrap, initial capability root, and device binding | none | `os/microkernel/boot/` |
| R4-02 | cap-table | Implement linear/attenuated capability table and authorization verifier | boot | `os/microkernel/capabilities/` |
| R4-02 | isolation | Implement isolated actor/domain lifecycle, IPC, and resource quotas | cap-table | `os/microkernel/isolation/` |
| R4-02 | kernel-bench | Verify microkernel security invariants and 1x->8x scaling benchmarks | isolation | `benchmarks/os-microkernel/` |
| R4-03 | chip-mem-tier | Implement chip-SRAM <-> host-memory transparent region paging and pinning | none | `os/persistence/chip-mem/` |
| R4-03 | disk-net-tier | Implement memory <-> local-disk <-> IP-network content-addressed cache promotion/eviction | chip-mem-tier | `os/persistence/disk-net/` |
| R4-03 | checkpoints | Implement atomic orthogonal persistence snapshots and crash-consistent recovery | disk-net-tier | `os/persistence/checkpoints/` |
| R4-03 | persist-bench | Verify power-loss replay invariants and 1x->8x scaling benchmarks | checkpoints | `benchmarks/os-persistence/` |
| R4-04 | identity-svc | Implement cryptographic identity store, signing capabilities, and delegation | none | `os/identity-payments/identity/` |
| R4-04 | payment-svc | Implement micropayment ledger, metering hooks, and peer settlement service | identity-svc | `os/identity-payments/payments/` |
| R4-04 | idpay-bench | Verify cryptographic/accounting invariants and 1x->8x scaling benchmarks | payment-svc | `benchmarks/os-identity-payments/` |
| R4-05 | multi-node-os | Boot multi-node HermjollOS cluster on simulated chips over virtual IP | none | `tests/os-integration/cluster/` |
| R4-05 | security-audit | Run capability confinement, persistence recovery, and micropayment fault suites | multi-node-os | `tests/os-integration/security/`, `benchmarks/os-integration/` |
| R5-01 | ux-principles | Decide HermjollOS UX philosophy, information architecture, and mental model | none | `docs/Specs/UX/ux-principles.md` |
| R5-01 | spatial-model | Decide 3D workspace geometry, navigation, object placement, and persistence UX | ux-principles | `docs/Specs/UX/spatial-workspaces.md` |
| R5-01 | input-interaction | Decide keyboard/mouse 3D interaction grammar, focus, and accessibility | spatial-model | `docs/Specs/UX/interaction-grammar.md` |
| R5-01 | cap-ux | Decide human-legible UX for capabilities, identity, sharing, and micropayments | spatial-model | `docs/Specs/UX/capability-and-identity-ux.md` |
| R5-01 | render-spec | Decide 3D scene-graph, typography, and rendering pipeline contract | input-interaction, cap-ux | `docs/Specs/UX/rendering-pipeline.md` |
| R5-02 | scene-graph | Implement 3D spatial workspace scene graph and persistent layout state | none | `os/ux-shell/scene/` |
| R5-02 | renderer | Implement 3D compositor and text/UI renderer targeting simulated display | scene-graph | `os/ux-shell/renderer/` |
| R5-02 | input-router | Implement spatial hit-testing, focus, and keyboard/mouse command routing | scene-graph | `os/ux-shell/input/` |
| R5-02 | shell-apps | Implement core workspace shell, capability/identity inspector, and demo apps | renderer, input-router | `os/ux-shell/shell/` |
| R5-02 | ux-bench | Verify compositor frame/input tests and 1x->8x scene scaling benchmarks | shell-apps | `benchmarks/os-ux-shell/` |
| R5-03 | showcase | Build end-to-end interactive demo running Verdandi apps in 3D HermjollOS | none | `tests/system-acceptance/showcase/` |
| R5-03 | acceptance | Run full-stack V-model acceptance and performance validation suite | showcase | `tests/system-acceptance/suite/` |
| R5-03 | vault-guide | Publish cohesive Obsidian architecture guide linking all specs and decisions | acceptance | `docs/Specs/Architecture-Overview.md` |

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
