---
id: SPEC-UX-INDEX
title: HermjollOS 3D Spatial UX & Gallery Specifications
status: Accepted
date: 2026-12-09
dag_item: R5-01
tags:
  - spec
  - ux
  - index
  - hermjoll-os
---

# HermjollOS 3D Spatial UX & Gallery Specifications

Related: [[Specs/HermjollOS|HermjollOS MOC]] · [[Specs/HermjollOS/README|HermjollOS Core Architecture]] · [[Specs/Hardware/display-interface|Display Interface]] · [[Specs/Hardware/input-and-sensors|Input & Sensors]] · [[Specs/Hardware/audio-dsp-interface|Audio DSP Interface]] · [[Specs/Decisions/bootstrapping-stack|ADR-001]] · [[plan_dag]]

> **Status: Accepted (`R5-01` — Sealed `Done:`)** — Complete normative UX, 3D Gallery spatial workspace, multi-modal interaction grammar, live coding & debugging, capability/identity/micropayment UX, and pure-software rendering + `HVGF` typography specifications approved by the human architect and sealed. Visual mockups explored prior to `R5-01` serve strictly as aesthetic inspiration; visual themes remain decoupled from normative behavior.

## Specification Documents

1. [[Specs/UX/ux-principles|UX Philosophy, Information Architecture & Mental Model]] (`R5-01 / ux-principles` — `Accepted`)
   - Seven normative UX invariants (strict non-overlapping primary slots, zero keyboard focus stealing, `InputLockGuard` during layout reflow, anti-flat tactile clarity, BeOS-style universal metadata query on every list, pervasive orthogonal persistence with no "Save" button, explicit Persona & capability legibility), orthogonal `Gallery`/`Domain`/`Persona`/`Compartment` axes (including cross-machine remote Gallery attachment), universal companion tools (`Notes`, `Log`, `Code`, `History/Undo`), core system objects (`System Status` + machine-wide `System Log`, `Guide` tutorial holding exclusive `TransientOverlayCap`, `Persona Picker`, browser-tabbed `Journal`/`Channels`/Hypertext Mesh, `Contacts`, `Multi-Item Clipboard`, unified `Directory` with standardized `DirectoryKind` ontology), and swappable `ThemeTokenSet` architecture.
2. [[Specs/UX/spatial-workspaces|3D Spatial Workspaces, Curved Gallery Geometry, Audio Binding & Persistence UX]] (`R5-01 / spatial-model` — `Accepted`)
   - Multi-row (`3`–`4` rows) curved 180° **Gallery** with multiple switchable Galleries and instant multi-machine remote Gallery attachment + lazy per-compartment migration (dimmed in transit), slot-based neighbor slide-aside reflow, gradual left/right edge fade + large vertical-axis rotation arrows, 4-layer Z hierarchy (`RealWorldAnchorLayer` behind Gallery -> `GalleryCylinderLayer` -> `TransientSheetLayer` modal `Log`/`Code`/`History` sheets -> `ViewportHudLayer`), multi-device projections (Desktop, AR pass-through via 6-axis `Imu`, Phone 1-compartment + overview), default `System Status` app, offline `ForkConflict` merge UX, and automatic Gallery-to-Audio-DSP 3D spatialization + Persona-filter muting (`R3-06`/`R3-07`).
3. [[Specs/UX/interaction-grammar|Multi-Modal 3D Interaction Grammar, Zero-Reflow Structure Overlay, Typed Drag-and-Drop & Accessibility]] (`R5-01 / input-interaction` — `Accepted`)
   - Unified `InputRouter` ray-intersection across mouse/keyboard, touch, and AR finger/eye raycast, `InputLockGuard` state machine, physical + virtual curved keyboard (voice deferred), dual semantic document layout (scrolling box-flow + FrameMaker-style master-page frame-flow) with a sane single-inheritance style system malleable via the zero-reflow Semantic Structure Overlay (tactile button in all modes + desktop `Alt`), tabbed Journal/Mesh navigation, **compositor-brokered two-phase typed drag-and-drop** ("maximum intertwingularity") with rich semantic `DragTypeTag` matrix (capabilities, personas, physical addresses, geo-coords, phone numbers, calendar/time ranges, style tokens, code patches, query filters, media, audio streams, payments), bloomy compartment & viewport-edge attention glow, and full accessibility modes.
4. [[Specs/UX/live-coding-and-debugging|Live Coding Browser, Forking, Upstream Pull Requests, Embedded Document Code & Live Debugging]] (`R5-01 / input-interaction` — `Accepted`)
   - Smalltalk-style Package/Struct/Method browser backed by Verdandi's content-addressed AST store with foldable Verdandi right-rail handler sidebar, strict separation across **Viewer Code** (`Directory`-sourced, forkable with CoW preview against your own data, explicit `Commit`/`Rollback`, capability-gated upstream Pull Requests), sandboxed **Document Code** (live tweakable/animated diagrams), and **System & TCB Code** (`SystemCodeAdminCap`/`TcbUpgradeCap`, hot-swappable system modules with CoW preview + 15s watchdog auto-rollback, and nested virtual-chip `TcbPreviewSandbox` + A/B warm-quiesce TCB upgrades), plus unified `FreezeForDebug` live debugging with Undo.
5. [[Specs/UX/capability-and-identity-ux|Human-Legible Capability, Identity, Persona Filter & Micropayment UX]] (`R5-01 / cap-ux` — `Accepted`)
   - Pre-3D centered blank-space Argon2id **Vault Unlock** card, **Persona Picker** as live visibility/input/audio filter + explicit owning-Persona prompt on new compartment creation, signed **`EnergyCredit` (`μJ`–`GJ`)** balances on every Persona display (not compartment chrome), notional automatic content-viewing rate (`5 s` grace, focused metering, `3 min` unfocused auto-stop/gray-out, creator-above-baseline Notification Drawer approval, reciprocal compute/storage credit), unspoofable **Capability Attenuation Card** (`CapDescriptor` + revocable `Membrane`), online & offline nonce-passphrase Introductions, `OwnershipTransferCert`/`PersonaKeyResetCert`, scoped `Directory`, first-boot delegatable **`MachineAdminCapSet`**, local **`System Log`** (`SystemLogReadCap`), and exclusive **`TransientOverlayCap`** for `Guide`.
6. [[Specs/UX/rendering-pipeline|3D Scene Graph, Retained 2D Surface Command Lists, HVGF Typography & Pure-Software Rendering Pipeline]] (`R5-01 / render-spec` — `Accepted`)
   - Zero host GPU APIs (`ADR-001`), retained 3D scene graph with curved cylindrical quad tessellation + `dirty_rect` partial redraws, capability-scoped retained 2D `SurfaceCap` command lists + optional raw `BufferCap` pixel surfaces, versioned `H3DC` v1 schema for `Display.SubmitCommandList` FPGA acceleration, and content-addressed **`HVGF`** vector/MSDF typography (zero TrueType bytecode VM) with v1 `UAX #29` grapheme clusters, `UAX #9` Bidi, `UAX #14` line breaking, Latin diacritics, and Arabic contextual shaping (Indic/Korean deferred).
7. [[Specs/UX/login-and-lock-screen|Pre-3D Multi-Persona Login, Lock Screen & FLIP Mesh Enrollment UX]] (`R8-01` — `Accepted`)
   - Flow B Split Two-Pane Atelier Login/Lock screen (`LOCAL` roster + live `NETWORK (FLIP MESH)` Persona search + pinned `+ New Persona` on the left; `Unlock Vault` / `Unlock & Enroll Device` / `Create New Persona` on the right), zero default user on fresh boot, independent Argon2id + ChaCha20-Poly1305 vault per Persona, always-enroll remote `SyncedVault` fetch + passphrase unseal, and first-Persona `MachineAdminCapSet` assignment.
8. [[Specs/UX/initial-gallery-compartments|Default Initial Gallery Layout, Core Compartments, Typography Density & Universal Annotations]] (`R8-08` — `Accepted`)
   - High-Density Drafting Atelier (Option C) 3-column default Gallery (`System` half-height top-left, `Directory` half-height bottom-left with 4 tabs `Personas | Domains | Meshes | Tools`, `Documentation` full-height center with left-gutter paragraph annotations & `TransientOverlayCap` Guided Tour, and `Contacts` full-height right with searchable `#tags`, threaded message tree, multi-Persona composer, and `Offline Passphrase` / `Unintroduced` introduction fallbacks), plus universal private-by-default beside-docked `Annotations`.

## Visual Inspiration (Non-Normative)

The *Refined Minimal Atelier* Gallery mockup below illustrates the intended calm, tactile visual direction (portrait compartment proportions, generous inter-window spacing, subtle elevation, clear separation between controls and content, persona tint accents, and curved Gallery framing). It is strictly aesthetic inspiration for the default theme token set rather than a normative layout constraint:

![Refined Minimal Atelier Gallery Mockup (Non-Normative Visual Inspiration)](assets/atelier-gallery-mockup.jpg)
