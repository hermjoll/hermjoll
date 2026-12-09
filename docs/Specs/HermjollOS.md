---
id: MOC-HERMJOLLOS
title: HermjollOS Microkernel & Spatial UX
status: Accepted
date: 2026-12-01
dag_item: R0-02
tags:
  - moc
  - hermjoll-os
---

# HermjollOS Microkernel & Spatial UX

Related: [[The Hermjoll Project]] · [[Specs/README|Spec Conventions]] · [[Specs/Laeradr]] · [[Specs/Verdandi]] · [[plan_dag]]

**HermjollOS** is Hermjoll's capability-based microkernel operating system and 3D spatial user interface.

## Stated Design Goals (from [[The Hermjoll Project]])

- Capability security
- Networking protocol on IP
- Transparent orthogonal persistence — no traditional file system, just automatic caching across `network -> disk -> memory -> chip` over content-addressed network-transparent storage
- Identity management
- Micropayments
- Workspaces in 3D space

## Specifications (`R3-02`, `R4-01`, `R5-01`)

Normative networking, caching, capability, microkernel, persistence, identity, micropayment, and 3D UX & Gallery specifications are accepted (`R3-02`, `R4-01`, `R5-01`) in [[plan_dag]]:

- [[Specs/Network/README|FLIP-Inspired Networking & Content-Addressed Caching]] — Content addressing, FLIP/UDP transport & PQ security, and multi-tier cache semantics (`R3-02` — `Accepted`)
- [[Specs/HermjollOS/README|HermjollOS Core Architecture Index]] (`R4-01` — `Accepted`):
  - [[Specs/HermjollOS/capability-model|Object-Capability Model]] — Unified 3-layer `OsCap`, attenuation, delegation, and 3-tier revocation (`R4-01 / cap-model` — `Accepted`)
  - [[Specs/HermjollOS/microkernel-abi|Microkernel ABI]] — Verified `BootManifest`, hierarchical `BudgetSlice` scheduling, compartment isolation, and Erlang/OTP supervision (`R4-01 / kernel-abi` — `Accepted`)
  - [[Specs/HermjollOS/orthogonal-persistence|Transparent Caching & Orthogonal Persistence]] — Unified `T0`–`T3` `RegionImage` paging, copy-on-write checkpoints, and power-loss recovery (`R4-01 / persistence-spec` — `Accepted`)
  - [[Specs/HermjollOS/identity|Cryptographic Identity]] — Hierarchical `Domain` + transferable `Persona`, 3-tier PQ keys, local Argon2id vault gate, Introduction Protocol, and Petnames (`R4-01 / identity-spec` — `Accepted`)
  - [[Specs/HermjollOS/micropayments|Micropayments]] — Currency-agnostic PQ payment channels, `BudgetCap` metering, and pluggable `ISettlementAdapter` (`R4-01 / payments-spec` — `Accepted`)
- [[Specs/UX/README|HermjollOS 3D Spatial UX & Gallery Index]] (`R5-01` — `Accepted`):
  - [[Specs/UX/ux-principles|UX Philosophy & Information Architecture]] — Non-overlapping Gallery invariants, zero focus stealing, universal companion tools (`Log`/`Code`/`History`/`Notes`), BeOS-style metadata query, and core system apps (`R5-01 / ux-principles` — `Accepted`)
  - [[Specs/UX/spatial-workspaces|3D Spatial Workspaces & Gallery Geometry]] — Curved 180° multi-row Gallery, multi-Gallery switching, 4-layer Z hierarchy, AR/Phone projections, and automatic Audio DSP 3D spatial binding (`R5-01 / spatial-model` — `Accepted`)
  - [[Specs/UX/interaction-grammar|Multi-Modal 3D Interaction Grammar]] — Unified raycast `InputRouter`, `InputLockGuard`, dual scrolling/FrameMaker semantic styles + zero-reflow Structure Overlay, tabbed Journal/Mesh, rich two-phase typed drag-and-drop, and accessibility (`R5-01 / input-interaction` — `Accepted`)
  - [[Specs/UX/live-coding-and-debugging|Live Coding, Forking, PRs & Debugging]] — Smalltalk-style content-addressed browser separating Viewer Code (`Directory` forks, CoW preview, capability-gated PRs) from sandboxed Document Code (live interactive diagrams), with live `FreezeForDebug` debugging & Undo (`R5-01` — `Accepted`)
  - [[Specs/UX/capability-and-identity-ux|Capability, Identity & Micropayment UX]] — Pre-3D Vault Unlock gate, Persona visibility/input/audio filter, omnipresent `EnergyCredit` (`μJ`–`GJ`) balances, Attenuation Card, and Notification Drawer approvals (`R5-01 / cap-ux` — `Accepted`)
  - [[Specs/UX/rendering-pipeline|3D Scene Graph, SurfaceCap & HVGF Typography]] — Pure-software `RGBA8888` compositor + `H3DC` v1 `SubmitCommandList` hook, retained 2D `SurfaceCap` command lists, and `HVGF` MSDF typography with v1 Bidi & Arabic shaping (`R5-01 / render-spec` — `Accepted`)

## Implementation & Verification Roadmap

- `R3-04` & `R3-05` — Prototype IP networking & content-addressed caching engine integrated with simulated NIC
- `R4-02` — Capability microkernel and isolated execution runtime
- `R4-03` & `R4-04` — Transparent multi-tier persistence manager and identity/micropayment services
- `R4-05` — Headless multi-node integration, security invariant, and fault-recovery suite
- `R5-02` & `R5-03` — 3D spatial workspace compositor/shell and full-stack system acceptance showcase
