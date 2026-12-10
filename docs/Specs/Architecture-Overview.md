---
id: GUIDE-ARCHITECTURE-OVERVIEW
title: Hermjoll System Architecture Overview
status: Accepted
date: 2026-12-10
dag_item: R5-03
tags:
  - guide
  - architecture
  - overview
  - hermjoll
---

# Hermjoll System Architecture Overview

Related: [[The Hermjoll Project]] · [[Specs/README|Specification Conventions & Index]] · [[Specs/Decisions/bootstrapping-stack|ADR-001: Bootstrapping Stack]] · [[Specs/Verdandi|Verdandi]] · [[Specs/Laeradr|Laeradr]] · [[Specs/Hardware/README|Hardware]] · [[Specs/Network/README|Networking]] · [[Specs/HermjollOS|HermjollOS]] · [[Specs/UX/README|3D Spatial UX]] · [[plan_dag|Live Plan DAG]]

> **Capstone Reference (`R5-03`):** This guide ties together every accepted specification, implementation layer, V-model verification harness, scaling guarantee, and hardware-progression stage across all six architectural rings (`R0`–`R5`, 26 milestones) of the **Hermjoll Project**.

---

## 1. End-to-End Six-Ring System Architecture

Hermjoll is a vertically integrated, clean-slate computing system built around five unifying invariants:

1. **Linearity & interaction nets from language to silicon:** [[Specs/Verdandi|Verdandi]] enforces linear memory safety and compiles directly into partitioned interaction nets executed across tiled [[Specs/Laeradr|Laeradr]] processors with automatic parallelism and bit-identical `1x1` vs `4x4` confluence.
2. **Uniform capability security (zero ambient authority):** Hardware edge-tile peripherals (`R3-01`/`R3-06`), microkernel compartments (`R4-01`/`R4-02`), content-addressed encrypted objects (`ReadCap`), network tokens (`CapToken`), machine administration (`MachineAdminCapSet`), and 3D UX drag-and-drop all share one unified, monotonically attenuatable, `O(1)`-revocable `OsCap` discipline.
3. **No traditional file system — transparent orthogonal persistence:** Every compartment's state persists seamlessly across `T0` Chip SRAM <-> `T1` Host RAM <-> `T2` Local Disk <-> `T3` FLIP Peer Network using immutable content-addressed Merkle DAGs (`"HCHK"` checkpoints + `"HDLT"` deterministic replay deltas + `"HGAL"` Gallery geometry) with pervasive non-destructive Undo and automatic self-healing.
4. **Post-quantum cryptographic identity & `EnergyCredit` micropayments:** Hierarchical `Domain`s and transferable `Persona`s sit behind a pre-3D local Argon2id Vault Gate, enforce capability-gated Introductions, and meter storage/bandwidth/compute/attention in SI-formatted `EnergyCredit` (`1 microunit = 1 μJ`, `μJ`–`GJ`) with exact integer conservation.
5. **Pure-managed 3D Spatial Gallery & live malleable code:** [[Specs/UX/README|HermjollOS UX]] renders a curved 180° multi-row non-overlapping Gallery directly into an `RGBA8888` `DisplayEdgeActor` framebuffer (zero OpenGL/Vulkan/Metal or native font engines), embeds custom `HVGF` vector/MSDF typography (Latin diacritics + Arabic RTL shaping) with zero-reflow Structure Overlay, binds 3D slots directly to the `AudioDspEdgeActor`, and makes every viewer, document widget, system module, and TCB safely inspectable and hot-swappable.

```mermaid
flowchart TD
    R5["Ring R5: HermjollOS 3D Spatial UX Shell (GallerySceneGraph, GalleryCompositor, H3DC, HVGF, InputRouter, Typed Drag-and-Drop, 7 Core Apps, Live Coding)"]
    R4ID["Ring R4: Identity & Micropayments (Domain/Persona, Argon2id Vault Gate, Introductions, EnergyCredit Payment Channels, DisputeChannel)"]
    R4PER["Ring R4: Orthogonal Persistence (PersistenceManager, ChipMemPager, TieredRegionStore, HCHK/HDLT, Self-Healing & Undo)"]
    R4MK["Ring R4: Capability Microkernel (Verified PQ KernelBoot, CompartmentManager, CapabilityTable, BudgetSlice Scheduler)"]
    R3NET["Ring R3: FLIP Networking & Content Caching (ContentHash Merkle DAG, PQ X25519+ML-KEM-768 FLIP, S3-FIFO Cache, PinSet)"]
    R3HW["Ring R3: Edge-Tile Hardware Peripherals (DeviceDirectory, Clock, Display RGBA8888, Keyboard, Pointer, 6-Axis IMU, Audio DSP 0x0007, Dual-Mode NIC)"]
    R2["Ring R2: Laeradr Tiled Interaction-Net Processor (ISA Binary .lbc Codec & Validator, Verdandi-to-Laeradr Compiler, 1x1..4x4 ChipSimulator, Deterministic Replay)"]
    R1["Ring R1: Verdandi Programming Language (Wirthian Syntax, Dependent Generics, Linearity Checker, Algebraic Effects, Reference Interpreter)"]
    R0["Ring R0: Foundation & Engineering Discipline (ADR-001 C# 15 / .NET 11 + Avalonia, Obsidian Vault, CI & 1x->8x Scaling Harness)"]

    R5 --> R4ID
    R5 --> R4PER
    R5 --> R4MK
    R5 --> R3HW
    R4ID --> R4MK
    R4PER --> R4MK
    R4PER --> R3NET
    R4MK --> R3HW
    R4MK --> R2
    R3NET --> R3HW
    R3HW --> R2
    R2 --> R1
    R1 --> R0
```

---

## 2. Ring-by-Ring Specification & Module Map (`R0`–`R5`)

### Ring `R0` — Foundation, Bootstrapping Stack & Vault Governance (`R0-01`..`R0-03`)

- **Specifications:**
  - [[Specs/Decisions/bootstrapping-stack|ADR-001: Bootstrapping Implementation Stack]] — Adopts C# 15 on .NET 11 (`net11.0`, `LangVersion=15`) with Avalonia UI strictly for presenting a pure managed `RGBA8888` framebuffer workbench (zero host GPU APIs), headless core libraries, dual-mode virtual-switch + UDP/IP networking, early self-hosting, and the software-to-ASIC hardware roadmap.
  - [[Specs/README|Specification Conventions & Index]] — Obsidian vault layout, YAML frontmatter schema, status lifecycle (`Stub -> Draft -> Proposed -> Accepted -> Superseded`), and ADR/Spec templates.
- **Production & Tooling:** `global.json`, `Directory.Build.props` (`Nullable=enable`, `TreatWarningsAsErrors=true`, `AnalysisLevel=latest-all`, `EnforceCodeStyleInBuild=true`), `Directory.Packages.props`, `.editorconfig`, `Hermjoll.slnx`, `.github/workflows/`, and `benchmarks/harness/` (`1x -> 8x` scaling benchmark framework).

### Ring `R1` — Verdandi Language & Reference Interpreter (`R1-01`..`R1-03`)

- **Specifications (`R1-01`):**
  - [[Specs/Verdandi|Verdandi MOC]] & [[Specs/Verdandi/README|Verdandi Spec Index]]
  - [[Specs/Verdandi/syntax|Syntax, Grammar, Namespaces & Code Store]] — Wirthian `end`-delimited blocks, mandatory named arguments with single-identifier punning, no hidden mixed infix precedence, lazy ranges (`0..n`, `0..=n`), and content-addressed AST storage.
  - [[Specs/Verdandi/type-system|Type System, Dependent Generics & Constraints]] — Dependent value generics, union/intersection types, singleton tags, and interface-based polymorphism.
  - [[Specs/Verdandi/linearity-and-memory|Linearity, Borrowing, Mutability & Regions]] — Single-use linear ownership, explicit `copy`/`drop`, lexical borrowing, and zero-GC region safety.
  - [[Specs/Verdandi/effects-and-concurrency|Algebraic Effects, 2D Handler Syntax & Concurrency]] — Checked `does E` effect rows, right-rail `\` handlers (`handle ... on ...`, `errdefer`), and structured `Later[T]` actor concurrency.
- **Implementation:** `verdandi/frontend/` (`Verdandi.Frontend`), `verdandi/interpreter/` (`Verdandi.Interpreter`, `Verdandi.Interpreter.Cli`), and `examples/verdandi/`.

### Ring `R2` — Laeradr ISA, Compiler, Chip Simulator & Differential Verification (`R2-01`..`R2-05`)

- **Specifications (`R2-01`):**
  - [[Specs/Laeradr|Laeradr MOC]] & [[Specs/Laeradr/README|Laeradr Spec Index]]
  - [[Specs/Laeradr/interaction-net-model|Interaction-Net Calculus, Port Model & Native Payloads]]
  - [[Specs/Laeradr/action-nodes-and-rules|Action-Node Catalog, Reduction Rules & Universal Actor Messaging]]
  - [[Specs/Laeradr/isa-encoding|Binary ISA Encoding (.lbc), Net Templates & Container Format]]
  - [[Specs/Laeradr/tile-and-interconnect|Tile Pipeline, Local Memory, Spilling & Interconnect Scheduler]]
  - [[Specs/Laeradr/observability-and-io|Deterministic Replay, Profiling & Edge-Tile I/O Boundary]]
- **Implementation & Verification:** `laeradr/isa/` (`Laeradr.Isa` codec, `LASM` assembler/disassembler, `IsaValidator`), `verdandi/compiler/` (`Verdandi.Compiler` linearization, region seam partitioning, `.lbc` codegen), `laeradr/simulator/` (`Laeradr.Simulator` flat value-type tile arenas, spilling, multi-tile work stealing, `(MergeChoice, IoReply)` deterministic replay), and `tests/differential/` (`Hermjoll.Differential.Tests` verifying `Verdandi.Interpreter` == `1x1` == `2x2` == `4x4` `ChipSimulator`).

### Ring `R3` — Hardware Edge-Tile Peripherals, FLIP Networking & Content Caching (`R3-01`..`R3-07`)

- **Hardware Specifications (`R3-01`, `R3-06`):**
  - [[Specs/Hardware/README|Hardware Device Interfaces Index]]
  - [[Specs/Hardware/io-capability-model|Edge-Tile I/O Capability Binding, Bulk Transfer & Effect Model]] — `DeviceDirectory` (`actorId = 0`), `Clock` (`actorId = 1`), single-claim hot-plug lifecycle, generation revocation, and 64-byte-aligned linear DMA `BufferCap` ownership handoff.
  - [[Specs/Hardware/display-interface|Custom Display & Framebuffer Edge-Tile Interface]] — `RGBA8888` sRGB / `RGBA16F` HDR, `VSync`/`Mailbox` `BufferCap` presentation, `dirty_rect` partial redraws, and reserved `SubmitCommandList` (`H3DC`) hook.
  - [[Specs/Hardware/input-and-sensors|Keyboard, Pointer & 6-Axis IMU Event Streams]] — USB HID Usage IDs, coalesced pointer motion, lossless buttons/keys, and AR-ready 6-axis IMU.
  - [[Specs/Hardware/network-interface|Protocol-Agnostic Network Interface (NIC) Contract]] — 64-bit-addressed L2 frames (`1500..9000 B` MTU, FLIP `0x88F0`), TX/RX `BufferCap` pools, and dual-mode `VirtualSwitchBackend` + real UDP/IP sockets.
  - [[Specs/Hardware/audio-dsp-interface|Audio DSP Edge-Tile Peripheral Interface]] (`DeviceKind = 0x0007`) — Planar `f32` (`48 kHz` / `128`-frame quantum), `M -> N` routing matrix with 3D spatial panner, safety limiter, and capability-gated `AudioTapCap` raw + metering/spectrum streams.
- **Networking & Caching Specifications (`R3-02`):**
  - [[Specs/Network/README|FLIP Networking & Content-Addressed Caching Index]]
  - [[Specs/Network/content-addressing|Content-Addressing Hash Scheme, Chunking & Immutable Object Graph]] — Domain-separated SHA-256 `ContentHash`, FastCDC chunking (`<= 64 KiB`), 6-kind Merkle DAG, ciphertext-addressed `ReadCap` encryption, and PQ-agile `SignedRoot`.
  - [[Specs/Network/ip-protocol|FLIP-Inspired Transport, Peer Discovery, Framing & Security]] — Migratory `FlipAddr`, hybrid PQ `X25519 + ML-KEM-768` + `ChaCha20-Poly1305` 1-RTT Noise handshake, LAN `LOCATE`/`HEREIS` + WAN XOR-DHT, `SACK` block transfers, and causal `ActorSend`.
  - [[Specs/Network/caching-semantics|Multi-Tier Cache Coherence, Eviction, Pinning & Replication]] — `O(1)` S3-FIFO eviction across `T0`–`T3`, durable `PinSet` + mark-and-sweep GC, causal `SignedRoot` fork preservation, and `IStorageQuotaPolicy`.
- **Implementation:** `laeradr/peripherals/` (`Laeradr.Peripherals`, `Laeradr.Workbench` Avalonia desktop workbench), `laeradr/peripherals/audio/` (`Laeradr.Peripherals.Audio`), `network/cache-engine/` (`Hermjoll.Network.CacheEngine`), and `tests/hardware-network/`.

### Ring `R4` — HermjollOS Microkernel, Orthogonal Persistence, Identity & Micropayments (`R4-01`..`R4-05`)

- **Specifications (`R4-01`):**
  - [[Specs/HermjollOS|HermjollOS MOC]] & [[Specs/HermjollOS/README|HermjollOS Core Architecture Index]]
  - [[Specs/HermjollOS/capability-model|Object-Capability Model, Attenuation, Delegation & Revocation]] — Unified 3-layer `OsCap` (`HardwareCap`, `ReadCap`, PQ `CapToken`), composable `Caveat` chains, transitive `Membrane` `RevokeHandle`, and truthful `CapDescriptor` introspection.
  - [[Specs/HermjollOS/microkernel-abi|Microkernel Boot Sequence, Scheduling & Compartment Isolation ABI]] — Verified PQ `BootManifest`, 6 least-privilege Stage-2 user-space OS services, hierarchical `BudgetSlice` fair scheduling, Erlang/OTP `RestartPolicy` supervision (`OneForOne`, `Escalate`, `FreezeForDebug`, `TerminateSilent`), diagnostic ports (`LogStream`, `InspectPort`, `CodeUpgrade`), `MachineAdminCapSet`, and A/B TCB upgrade safety.
  - [[Specs/HermjollOS/orthogonal-persistence|Transparent Caching & Orthogonal Persistence]] — Per-compartment CoW `"HCHK"` checkpoints, `ChipMemPager` `T0`–`T3` demand paging, atomic two-phase `"HSRJ"` + `"HDLT"` crash recovery, automatic `T2` bit-flip self-healing from `T3` peers, and non-destructive Undo & `ForkConflict` resolution.
  - [[Specs/HermjollOS/identity|Cryptographic Identity, Key Management & Trust Delegation]] — Hierarchical `Domain` + transferable `Persona`, 3-tier PQ keys, `M-of-N` Shamir recovery, Argon2id Local Vault Gate, capability-enforced Introduction Protocol, and Zooko-safe Petnames.
  - [[Specs/HermjollOS/micropayments|Micropayment Protocol, Resource Metering & Settlement]] — Currency-agnostic PQ payment channels, monotonic `"HVCH"` vouchers, `"HQUO"` signed quotes, `BudgetCap` enforcement, `DisputeChannel` fraud proofs, `ISettlementAdapter`, and zero-fee `Domain` peering.
- **Implementation & Integration:** `os/microkernel/`, `os/persistence/`, `os/identity-payments/`, and `tests/os-integration/` (`Hermjoll.OS.Integration.Tests`).

### Ring `R5` — HermjollOS 3D Spatial UX Shell & Full-Stack System Acceptance (`R5-01`..`R5-03`)

- **Specifications (`R5-01`):**
  - [[Specs/UX/README|HermjollOS 3D Spatial UX & Gallery Index]]
  - [[Specs/UX/ux-principles|UX Philosophy, Information Architecture & Mental Model]]
  - [[Specs/UX/spatial-workspaces|3D Spatial Workspaces, Curved Gallery Geometry, Audio Binding & Persistence UX]]
  - [[Specs/UX/interaction-grammar|Multi-Modal 3D Interaction Grammar, Zero-Reflow Structure Overlay, Typed Drag-and-Drop & Accessibility]]
  - [[Specs/UX/live-coding-and-debugging|Live Coding Browser, Forking, Upstream Pull Requests, Embedded Document Code & Live Debugging]]
  - [[Specs/UX/capability-and-identity-ux|Human-Legible Capability, Identity, Persona Filter & Micropayment UX]]
  - [[Specs/UX/rendering-pipeline|3D Scene Graph, Retained 2D Surface Command Lists, HVGF Typography & Pure-Software Rendering Pipeline]]
- **Implementation & Capstone Acceptance:** `os/ux-shell/Hermjoll.OS.UxShell/` (100% pure managed C# 15) and `tests/system-acceptance/Hermjoll.SystemAcceptance.Tests/` (full-stack `FullStackHermjollMachine`, `TcbPreviewSandbox` + `TcbAbUpgradeController`, scripted `HermjollShowcaseScenarios`, and V-model acceptance suite).

---

## 3. Dataflow: Orthogonal Persistence & Multi-Machine FLIP Sync

Every compartment's live state, Gallery geometry (`"HGAL"`), and compiled Verdandi `CodeBundle`s flow seamlessly across four content-addressed tiers with zero application-level "Save" buttons:

```mermaid
flowchart LR
    T0["T0: Laeradr Tile SRAM (Active Interaction Net Regions)"]
    T1["T1: Host RAM S3-FIFO Cache (ChipMemPager & Decrypted Working Set)"]
    T2["T2: Local Durable Disk (DiskContentStore, HCHK, HSRJ, HDLT, HGAL)"]
    T3["T3: Remote FLIP Peers (VirtualSwitchBackend / UDP IP, PQ Noise AEAD, Paid StorageQuota)"]

    T0 <-->|"Demand Fault / CoW Spill"| T1
    T1 <-->|"Atomic 2-Phase HCHK + HDLT Commit"| T2
    T2 <-->|"RF=k Replication / T2 Bit-Flip Self-Heal / Lazy Migration"| T3
```

---

## 4. Lifecycle: Boot, Vault Unlock, Live Coding & Nested Virtual-Chip TCB Upgrade

The following sequence captures the end-to-end trust chain verified in `R5-03` (`FullStackShowcaseTests`):

```mermaid
sequenceDiagram
    participant Chip as Laeradr Chip + PeripheralBus
    participant Boot as KernelBoot (Slot A PQ Manifest)
    participant Vault as IdentityService (Argon2id Vault)
    participant Shell as HermjollUxShell (Gallery + Compositor)
    participant Sandbox as TcbPreviewSandbox (Nested 2x2 Chip)

    Chip->>Boot: Discover devices via DeviceDirectory (0) & Clock (1)
    Boot->>Chip: Verify Hybrid Ed25519+ML-DSA-65 BootManifest & spawn 6 Stage-2 services
    Shell->>Vault: Check VaultLockState (Locked on first boot)
    Shell->>Chip: Render pre-3D VaultUnlockCard ONLY (zero Gallery/Guide pixels)
    Vault->>Shell: UnlockDeviceVault (Argon2id passphrase verified)
    Shell->>Chip: Render 4-layer 3D Curved Gallery (RGBA8888 + Spatial3D Audio)
    Shell->>Sandbox: RunNestedVirtualChipPreview (TcbUpgradeCap 7003 + CoW T2 snapshot)
    Sandbox->>Shell: Boot candidate TCB in nested chip -> blit PixelSurfaceCap into Host Gallery
    Shell->>Vault: Re-authenticate Vault for A/B warm-quiesce commit (Slot A -> Slot B)
    Shell->>Boot: Checkpoint HCHK + switch Slot B + arm 15s hardware watchdog (auto-rollback on fault/timeout)
```

---

## 5. V-Model Verification, Coverage & `1x -> 8x` Scaling Discipline

Every production module across `R0`–`R5` is sealed under the `make-no-mistakes` V-model methodology:

- **Zero-warning strict build:** `TreatWarningsAsErrors=true`, `AnalysisLevel=latest-all`, `EnforceCodeStyleInBuild=true`, and automated `dotnet format --verify-no-changes` enforced in GitHub Actions CI.
- **Independent auditor gates:** Every code milestone undergoes an independent V-model verification pass (`Verifying [auditor]:`) inspecting specification compliance, edge-case coverage, security negative controls, and algorithmic scaling before sealing `Done:`.
- **Separate-tree `1x -> 8x` Release scaling suite (`60` benchmarks across `16` benchmark runners: `1` harness runner + `15` subsystem suites):** Every performance-critical subsystem (Verdandi frontend, reference interpreter, compiler, Laeradr ISA codec/validator, chip simulator, end-to-end differential execution, peripherals, audio DSP, FLIP cache engine, hardware-network cluster, microkernel, orthogonal persistence, identity/micropayments, OS integration, and 3D UX shell compositor + HVGF typography) maintains isolated `Release`-mode `1x -> 8x` scaling benchmarks enforcing a hard **`<= 9.0x` work and allocation ratio ceiling** (`O(n log n)` or better) and zero-allocation hot rendering/simulation paths.
- **Capstone full-stack acceptance (`tests/system-acceptance/Hermjoll.SystemAcceptance.Tests`):** Exercises all 12 production libraries together with zero mocks/fakes across single-node, multi-node (`VirtualSwitchBackend`), `1x1` vs `4x4` chip grids, power-loss cold restart, `T2` bit-flip self-healing, offline `ForkConflict` merge + Undo, nested virtual-chip `TcbPreviewSandbox` + A/B watchdog rollback, security negative controls, and `1280x720` `RGBA8888` interactive software-compositor budgets.

---

## 6. Hardware Progression & Self-Hosting Roadmap

Per [[Specs/Decisions/bootstrapping-stack|ADR-001]], Hermjoll's clean boundary between the **Verdandi/Laeradr ISA (`.lbc`)**, **Edge-Tile Actor Protocols (`R3-01`/`R3-06`)**, and **Host Workbench (`R3-03`)** enables incremental progression from pure software to custom silicon without changing upper-layer software:

```mermaid
flowchart LR
    S1["Stage 1 (Complete R0-R5): Cross-Platform C# 15 / .NET 11 + Avalonia Simulator Workbench (1x1..4x4 Tiles, Virtual Peripherals, VirtualSwitch + Real IP)"]
    S2["Stage 2: Self-Hosted Verdandi Toolchain & HermjollOS Components (Compiled via Verdandi.Compiler to Verified .lbc)"]
    S3["Stage 3: Synthesizable FPGA RTL (Laeradr Tiles, Interconnect & H3DC Display/Audio Edge Tiles Verified Against R2-05 Corpus)"]
    S4["Stage 4: Custom Laeradr ASIC & Custom Mainboard (Physical Display, HID Input, 6-Axis IMU, Audio DSP & Native L2/IP NIC)"]

    S1 --> S2
    S2 --> S3
    S3 --> S4
```

| Stage | Target Platform | Verification Anchor |
|---|---|---|
| **Stage 1 (Sealed)** | Linux / macOS / Windows C# 15 / .NET 11 + Avalonia Workbench | Full `R0`–`R5` unit, differential, multi-node OS integration, full-stack acceptance, and `60` `1x -> 8x` scaling benchmarks |
| **Stage 2** | Self-hosted Verdandi compiler, OS services, and UX shell running natively as `.lbc` compartments | Bit-identical differential parity (`R2-05`) and `R5-03` acceptance scenarios |
| **Stage 3** | Synthesizable FPGA RTL for Laeradr tile mesh + edge-tile peripherals (`Display`, `H3DC`, `AudioDsp`, `NIC`) | Same `.lbc` container format (`R2-02`) and `(MergeChoice, IoReply)` deterministic replay traces (`R2-04`) |
| **Stage 4** | Custom Laeradr ASIC silicon & custom Hermjoll mainboard with physical peripherals | Hardware-in-the-loop conformance against `docs/Specs/Hardware/` and `docs/Specs/Network/` |
