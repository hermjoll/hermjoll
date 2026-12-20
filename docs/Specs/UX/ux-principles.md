---
id: SPEC-UX-PRINCIPLES
title: HermjollOS UX Philosophy, Information Architecture, and Mental Model
status: Accepted
date: 2026-12-09
dag_item: R5-01
tags:
  - spec
  - ux
  - principles
  - hermjoll-os
---

# HermjollOS UX Philosophy, Information Architecture, and Mental Model

Related: [[Specs/UX/README|UX Spec Index]] · [[Specs/UX/spatial-workspaces|Spatial Workspaces & Gallery]] · [[Specs/UX/interaction-grammar|Interaction Grammar]] · [[Specs/UX/capability-and-identity-ux|Capability & Identity UX]] · [[Specs/UX/rendering-pipeline|Rendering Pipeline & HVGF]] · [[Specs/HermjollOS/README|HermjollOS Core Architecture]] · [[plan_dag]]

## Goals & Non-Goals

- **Object-centric global single-system image:** Users work with live, persistent **compartment objects** (inspired by the OS/2 Workplace Shell, Smalltalk, and Unison) rather than silos of disconnected "files" and monolithic "apps". Local and remote objects share one uniform interaction model, partitioned cleanly by organizational and personal capabilities ([[Specs/HermjollOS/capability-model|Capability Model]], [[Specs/Network/content-addressing|Content Addressing]]).
- **Calm, predictable, human-respecting interaction:** Eliminate focus stealing, click-hijacking during layout reflow, flat ambiguous UI affordances, manual "Save" rituals, and opaque permission prompts.
- **Universal introspection & maximum intertwingularity:** Every compartment exposes live `Log`, `Code`, `History/Undo`, and `Notes` companions; every list supports BeOS-style metadata search/sort/filter; and objects/capabilities flow fluidly across compartments via typed drag-and-drop and a searchable multi-item clipboard.
- **Separation of normative behavior from visual styling:** Visual mockups explored prior to `R5-01` (such as *Refined Minimal Atelier*, archived at [atelier-gallery-mockup.jpg](assets/atelier-gallery-mockup.jpg)) serve strictly as **aesthetic inspiration** for the default theme token set—colors, border weights, typography choices, and visual polish are expected to evolve without breaking any behavioral, spatial, accessibility, or security contract in this specification.
- **Non-goals (deferred):** Legacy HTML/CSS/JS web browser engines (replaced natively by the Hermjoll **Hypertext Mesh** of single-item Journals), voice dictation (deferred past v1), and complex Indic/Korean text shaping (deferred past v1 in [[Specs/UX/rendering-pipeline|Rendering Pipeline]]).

## Core UX Invariants

These seven principles are **normative** across desktop monitors, phones/tablets, and AR pass-through displays:

| # | Invariant | Normative Requirement |
|---|---|---|
| **U1** | **No Arbitrary Compartment Overlap & Stable Spatial Memory** | Primary compartment viewers in a **Gallery** occupy strictly non-overlapping sparse grid slots and **never auto-clump or move once placed** unless directly displaced by a drop/resize. Transient internal menus/tooltips and transient companion sheets (`Log`, `Code`, `History/Undo`, and beside-docked `Notes`) are the only permitted overlays (occluding neighbors cleanly without bumping them). |
| **U2** | **Zero Keyboard Focus Stealing** | No background compartment creation, incoming message, micropayment approval, fork conflict, or hardware hot-plug event may EVER transfer keyboard focus away from the compartment where the user is currently typing. Alerts surface via per-compartment sliding **Notification Drawers** and soft **attention glows**. |
| **U3** | **Input-Lock During Layout Reflow & Pending Operations** | Whenever Gallery geometry is animating or shifting compartments (`LayoutTransitionState = Moving`), pointer click/tap dispatch is suppressed globally (`InputLockGuard`) until slots settle—eliminating accidental clicks on moving buttons. Equally, whenever a user triggers a non-instantaneous, cryptographic, or asynchronous operation (e.g., Argon2id `"Unlock Vault"`, `"Create Persona & Unlock"`, `"Unlock & Enroll Device"`, network fetch, or disk commit), the triggering control and all associated input fields MUST immediately enter a visually dimmed `Disabled / Busy` state (rejecting pointer clicks and keyboard input) and present an in-progress frame *before* executing the work, remaining disabled until the operation settles or fails cleanly. |
| **U4** | **Anti-Flat Tactile Clarity** | Interactive controls (buttons, tabs, toggles, rotation arrows, drag handles) MUST maintain unmistakable visual delineation from passive content surfaces (via subtle physical elevation, bevels/borders, surface-tone contrast, and crisp press/hover states) across all themes. |
| **U5** | **Universal Metadata Query on Every List** | Any object displaying a collection (Journal channels, Directory, Multi-Item Clipboard, Contacts, Audio/Media library, Gallery index) MUST bind to the uniform **Metadata View** supporting live full-text search, multi-column sorting, and typed facet filters (`domain`, `persona`, `kind`, `tags`, `timestamp`, custom attributes). |
| **U6** | **No "Save" Button (Pervasive Orthogonal Persistence)** | All compartment state persists transparently across `T0`–`T3` ([[Specs/HermjollOS/orthogonal-persistence|Orthogonal Persistence]]). Users never invoke "Save" or manage file paths; every compartment instead exposes non-destructive **Undo** and a **History** modal sheet. |
| **U7** | **Explicit Identity & Capability Legibility** | Every compartment visibly identifies its owning `Persona`; every `Persona` display includes its signed `EnergyCredit` (`μJ`–`GJ`) balance; and every cross-compartment capability transfer passes through explicit attenuation confirmation. |

## Information Architecture & Mental Model

### 1. Orthogonal Axes: `Gallery`, `Domain`, `Persona`, and `Compartment`

HermjollOS keeps four concepts strictly orthogonal so users never confuse *where something is arranged* with *who owns or can access it*:

- **`Domain`** ([[Specs/HermjollOS/identity|Identity Spec]]): Hierarchical organizational boundary (e.g., Personal Space, Household, Company / Division) owning Personas and governing scoping/auto-introduction policies.
- **`Persona`**: Cryptographic identity owned by exactly one `Domain` (transferable via `OwnershipTransferCert`) and optionally associated with multiple `Domain`s. Every compartment runs under one owning `Persona`.
- **`Compartment`** ([[Specs/HermjollOS/microkernel-abi|Microkernel ABI]]): Isolated live actor group with its own capability table, orthogonal persistence root, and optional UI surface.
- **`Gallery`** ([[Specs/UX/spatial-workspaces|Spatial Workspaces]]): A named, spatially arranged collection of live compartment viewers pinned onto a curved 180° multi-row display surface. A single Gallery may freely mix compartments belonging to different `Persona`s and `Domain`s; users may create and switch among **multiple Galleries** on the same machine, and when logging in to a new machine may immediately attach to **any existing live Gallery currently in use on another machine** (via networked retained `SurfaceCap` display over FLIP with lazy, as-needed compartment migration).

### 2. Universal Compartment Anatomy

Every compartment viewer presented by the Gallery Compositor wraps the compartment's capability-scoped content surface (`SurfaceCap`) in lightweight, themeable **Compositor Chrome** providing uniform system affordances (compartments cannot spoof or suppress this chrome):

1. **Header Strip:** Object title, owning **`Persona` indicator** (Petname + accent cue), optional tab strip (for tabbed viewers such as Journal / Hypertext Mesh), and restrained tactile triggers for companion tools: **`Notes`**, **`Log`**, **`Code`**, **`History`**, and **`Share Cap`**.
2. **Content Well:** The isolated compartment surface (`SurfaceCap` 2D command list or optional `BufferCap` pixel surface), cleanly separated visually from control chrome.
3. **Sliding Notification Drawer:** A dedicated per-compartment bottom or side drawer that slides open within the compartment's footprint for asynchronous alerts (incoming introductions, `ConfirmAboveMicrounits` micropayment approvals, `ForkConflict` notifications, build/runtime errors, capability requests). Strictly never steals keyboard focus.
4. **Attention Glow Border:** When an unfocused or off-axis compartment requires user attention, the compositor renders a soft **bloomy glow** around its frame border (and along the nearest viewport edge if rotated off-screen).

### 3. Universal Companion Tools

Every live object in HermjollOS supports four built-in inspection and collaboration companions wired directly to sealed `R4` kernel/persistence primitives:

| Companion | Spatial Presentation | Backing `R4` Primitive | Purpose |
|---|---|---|---|
| **`Notes`** | **Slide-out companion docked beside** the parent compartment on `TransientSheetLayer` (occludes an occupied neighbor rather than bumping it, with optional *Pin to Slot*; or attaches to a real-world AR anchor). | `CommentCap` / private-by-default annotation object (`R4-01 / identity`) | Annotate any system object or real-world AR item side-by-side without disrupting neighbors; private until explicitly shared via capability. |
| **`Log`** | **Transient modal sheet** popping up over parent (permitted to overlap neighbors). | `LogStream` (`R4-02` diagnostic port) | Inspect structured runtime logs, errors, and capability denials in real time with metadata search/filter. |
| **`Code`** | **Transient modal sheet** popping up over parent (permitted to overlap neighbors). | `CodeUpgradePort` + `FreezeForDebug` (`R4-02`) | Smalltalk/Unison-style live Verdandi source editor with **Preview** execution, version history/merge, explicit **Commit**, and 1-click **Rollback**. |
| **`History / Undo`** | **Transient modal sheet** popping up over parent (permitted to overlap neighbors). | `"HCHK"` checkpoints & non-destructive Undo (`R4-03`) | Browse content-addressed revision timeline, preview prior states, revert non-destructively, or resolve offline `ForkConflict` merges. |

### 4. Built-In Core System Objects

A newly provisioned HermjollOS machine ships with foundational native objects built from the same compartment/capability primitives available to user apps. Every newly created Gallery defaults to **4 core compartments** (`System`, `Directory`, `Documentation`, `Contacts`) per [[Specs/UX/initial-gallery-compartments|Initial Gallery Compartments]], with additional tools (`Live Verdandi Code`, `Multi-Item Clipboard`, user `Hypertext Meshes`, `Journal` channels) immediately spawnable from `Directory`:

1. **`System` (`Personas | Network | Machine`, default top-left half-height in every new Gallery):** Unifies `Persona Picker` (active Gallery Personas with signed `EnergyCredit` balances, visibility/input/audio filters, and drag-to-unlock Persona addition) with `System Status` (FLIP/network peers, `T0`–`T3` cache health, `Laeradr` chip telemetry, Audio DSP, `DeviceDirectory` hot-plug) and 1-click access to the machine-wide **`System Log`** pane (`SystemLogReadCap`, secrets strictly redacted).
2. **`Documentation` (`Guide` — System Documentation & Interactive Tutorial, default center full-height):** Live tabbed Hypertext Mesh manual and interactive walkthrough compartment, and the **sole** compartment holding the attenuated **`TransientOverlayCap`** allowing it to draw non-focus-stealing coach-marks, callouts, and highlight rings on `TransientSheetLayer` (strictly subordinate to `VaultUnlock` and `CapabilityAttenuationCard`).
3. **`Persona Picker` (integrated into `System -> Personas`):** Displays the user's active `Persona`s (each with its signed `EnergyCredit` balance) and acts as a live **visibility, input, and audio filter** across the active Gallery ([[Specs/UX/capability-and-identity-ux|Capability & Identity UX]]).
4. **`Journal` / `Channels` / Hypertext Mesh Viewer:**
   - Netscape Navigator 3–inspired threaded communication viewer (top pane: indented thread tree with sortable metadata columns `Subject`, `Persona`, `Date`, `Annotations`, `Unread`; bottom pane: WYSIWYG entry + visible annotations).
   - **Channels** publish to `World`, a `Domain`/Sub-Domain, or explicit `Persona[]` groups. Audience members read automatically; their annotations remain private/invisible to others unless granted a `CommentCap`.
   - **"Email"** is not a separate protocol—it is simply a private Channel entry where inviting recipient `Persona`s grants reciprocal `CommentCap`s.
   - **Hypertext Mesh (no Web):** A `Domain` publishes a content-addressed graph of single-item Journals linked via explicit capabilities (`Linkable` / `DELEGATABLE`). Viewers expose **browser-style tabs**, opening linked objects **in-place**, as a **new tab**, or in a **new compartment**.
5. **`Contacts`:** Zooko-safe `PetnameBook` (`R4-04`) showing trusted `Persona` cards (with `EnergyCredit` balances and verified `Domain` memberships), Introduction request/vouch management, and drop targets for sending messages/capabilities directly.
6. **`Multi-Item Clipboard`:** Persistent, orthogonally stored, metadata-searchable history of copied values, documents, and capability references (`CapDescriptor`), supporting both paste and direct drag-and-drop.
7. **`Directory` (Unified Object Catalog & Standardized Ontology):** Searchable, metadata-filterable catalog of **all publishable Hermjoll objects**—not just apps, but also public and Domain Journals, corporate Hypertext Meshes, media streams, fonts/datasets, headless services, and communities—scoped from `Personal` -> `Domain` (and sub-domains) -> `Global`. Every `DirectoryEntry` carries a hierarchical, extensible **`DirectoryKind`** URI beneath seven standardized top-level ontology categories (plus `scope`, `publisher_persona` with balance, `owning_domain`, `tags[]`, `content_hash`, `required_caps_summary`, and optional `EnergyCredit` rate hint):

| Top-Level Category | Canonical URI Prefix | Examples |
|---|---|---|
| **Utility & Tool** | `hermjoll/utility/...` | Interactive compartments & instruments (editors, calculators, DAWs, visualizers, dev tools; signed `.lbc` `CodeBundle`). |
| **Journal & Channel** | `hermjoll/journal/...` | Public, Domain, or group Journals, threaded discussion channels, newsletters, and curated annotation feeds. |
| **Hypertext Mesh** | `hermjoll/mesh/...` | Multi-object knowledge graphs, documentation vaults, corporate intranets, and public reference meshes (graphs of linked single-item Journals). |
| **Media & Stream** | `hermjoll/media/...` | Audio/music libraries, live Audio DSP streams/broadcasts, visual galleries, and interactive canvases. |
| **Asset & Data** | `hermjoll/asset/...` | `HVGF` typeface bundles, structured datasets, schemas, and reusable document/compartment templates. |
| **Service & Host** | `hermjoll/service/...` | Autonomous headless compartments (storage pinners, compute hosts, relays, protocol bridges) publishing `"HQUO"` `EnergyCredit` rate cards. |
| **Domain & Community** | `hermjoll/community/...` | Public `Domain` hubs, `AutoIntroPolicy` organizational groups, and discoverable `Persona` directories. |

Domains may extend any category with deeper sub-types (e.g., `hermjoll/mesh/corporate/engineering`, `hermjoll/utility/audio/synth`) while preserving universal top-level filtering and sorting through `IMetadataQueryView`.

### 5. Theme Token Architecture (Inspirational Visual Direction)

Visual appearance is decoupled from layout and interaction semantics via a versioned **`ThemeTokenSet`** owned by the compositor:

- **Default inspiration (*Refined Minimal Atelier*):** Light warm-stone control chrome contrasting cleanly against crisp bright-ivory reading wells and dark-slate code surfaces, wafer-thin `1–2 px` frame borders, and slim low-profile `1 px`-beveled tactile buttons. Exact palette values, radii, shadows, and proportions remain freely tunable as the system matures.
- **Built-in theme variants:** Light Atelier (daylight/desktop/video-AR pass-through), Dark Drafting (dark rooms / optical additive AR waveguides), and High-Contrast Accessibility (WCAG AAA contrast ratios, thickened focus outlines).

## Invariants & Verification Criteria

1. **Chrome non-spoofability:** Compartments render strictly inside their compositor-clipped content well and cannot draw over or alter the Persona indicator, Notification Drawer, or Attenuation Card.
2. **Focus-steal prohibition (for `R5-02` & `R5-03`):** Spawning a new compartment, firing a Notification Drawer alert, or receiving a remote message while typing into compartment `A` MUST deliver 100% of subsequent keystrokes to compartment `A`.
3. **Metadata view uniformity:** All built-in list-bearing objects (`Journal`, `Directory`, `Multi-Item Clipboard`, `Contacts`, `System Status` device list) implement the shared `IMetadataQueryView` contract (search, multi-column sort, facet filter).
4. **Negative controls (for `R5-02` & `R8-03`+):**
   - Attempting to inject a compartment draw command outside its assigned `SurfaceCap` bounds MUST be clipped/rejected by the compositor without affecting chrome or adjacent slots.
   - Attempting to transfer keyboard focus from a background compartment's notification event MUST fail (focus remains pinned to active compartment; only drawer + attention glow update).
   - Attempting to click a submit button a second time or type into associated input fields while a pending operation (`U3` `Disabled / Busy`) or layout reflow (`LayoutTransitionState = Moving`) is active MUST be rejected without mutating input buffers or double-dispatching the action.

## Open Questions

*(All `R5-01 / ux-principles` architectural decisions — anti-flat tactile clarity with inspirational Refinement Minimal Atelier theming, zero focus stealing, universal `Log`/`Code`/`History`/`Notes` companions, BeOS-style metadata query, browser-tabbed Journal/Hypertext Mesh, remote Gallery attachment, and unified `Directory` with standardized `DirectoryKind` ontology — were reviewed and accepted by the human architect on 2026-12-09.)*
