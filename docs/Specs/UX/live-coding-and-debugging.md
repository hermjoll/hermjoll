---
id: SPEC-UX-LIVE-CODING
title: Live Coding Browser, Forking, Upstream Pull Requests, Embedded Document Code, and Live Debugging
status: Accepted
date: 2026-12-09
dag_item: R5-01
tags:
  - spec
  - ux
  - live-coding
  - debugging
  - verdandi
  - smalltalk
---

# Live Coding Browser, Forking, Upstream Pull Requests, Embedded Document Code, and Live Debugging

Related: [[Specs/UX/README|UX Spec Index]] · [[Specs/UX/ux-principles|UX Principles]] · [[Specs/UX/interaction-grammar|Interaction Grammar]] · [[Specs/UX/capability-and-identity-ux|Capability & Identity UX]] · [[Specs/Verdandi/syntax|Verdandi Content-Addressed AST]] · [[Specs/HermjollOS/microkernel-abi|Microkernel CodeUpgradePort & FreezeForDebug]] · [[Specs/HermjollOS/orthogonal-persistence|Orthogonal Persistence]] · [[plan_dag]]

## Goals & Non-Goals

- **Every object is alive, inspectable, and safely modifiable:** Combines **Smalltalk's** live object browser and debugger, **Unison's** content-addressed AST store (`R1-01`), and **HyperCard / Observable's** live active documents—while enforcing HermjollOS's strict capability confinement (`R4-01`) and non-destructive orthogonal persistence (`R4-03`).
- **Clear separation between Viewer Code and Document Code:** Users can inspect, edit, and debug both the **viewing compartment's code** (e.g., customizing how your Journal or Audio Visualizer works) and **live code embedded inside a document** (e.g., tweakable simulations, interactive charts, animated diagrams) without blurring their capability boundaries.
- **Frictionless local experimentation -> capability-gated upstream collaboration:** Default code comes from content-addressed `CodeBundle`s in the **`Directory`**; anyone can fork locally, test safely against a copy-on-write snapshot of their own data, commit or roll back in 1 click, and propose changes upstream as a threaded **Pull Request** when permitted to contact the upstream maintainer.
- **Non-goals (deferred):** Legacy Git text-file merge workflows (replaced natively by content-addressed Verdandi AST diffs and `SignedRoot` lineage); remote multi-user simultaneous cursor editing (deferred past v1).

## Normative Specification

### 1. Two Distinct Live Code Scopes

Opening the **`Code`** transient modal sheet (Layer 2) on any compartment presents an explicit top-level scope switch separating two strictly isolated code domains:

| Scope Tab | What It Edits | Backing Capability Boundary | Typical Examples |
|---|---|---|---|
| **Viewer Code** (`Compartment`) | The Verdandi `CodeBundle` implementing the viewing compartment itself (originally sourced from the **`Directory`**). | Runs with the compartment's own attenuated `OsCap` table; upgraded atomically via `CodeUpgradePort` (`R4-02`). | Adding a custom sort column to `Journal`, tweaking keyboard shortcuts, customizing an Audio DSP visualizer layout. |
| **Document Code** (`Document`) | Live, dynamic Verdandi actors/expressions embedded as semantic nodes (`LiveCodeBlock`) inside the currently open document or Journal entry. | Runs in a **strictly sandboxed child actor/sub-compartment** holding **zero ambient capabilities** (only explicit pure inputs, local draw `SurfaceCap` sub-region, optional parameter sliders, and any capability explicitly granted by the user via the Attenuation Card!). | Tweakable math/physics diagrams, animated illustrations, live data charts, reactive tables, interactive musical/DSP patches embedded in an article. |

- **Security invariant (Document-to-Viewer isolation):** Opening a remote Journal entry containing live Document Code can **never** read the viewer's `Contacts`, `Persona` keys, `BudgetCap`, or private `Notes`, nor escape its bounded compute `BudgetSlice` (`R4-02`)—untrusted remote documents execute with strict compute-step/memory limits and zero external capabilities unless the reader explicitly grants one.

### 2. Smalltalk-Style Package & Struct Browser

Inside both scopes, the **`Code`** modal sheet embeds a multi-column **Smalltalk-style Structural Browser** backed directly by Verdandi's content-addressed AST store (`R1-01`):

```
┌──────────────────┬────────────────────────┬────────────────────────┐
│ Package / Module │ Type / Actor / Struct  │ Function / Method /    │
│ (Directory ref)  │ (Interfaces, Unions)   │ Effect Handler / Test  │
├──────────────────┴───────────────────┬────┴────────────────────────┤
│  Live Verdandi Editor (Happy Path)   │ Right-Rail Handler Sidebar  │
│  WYSIWYG + Structure Overlay + Types │ \ Error[...] ▸ (foldable!)  │
├──────────────────────────────────────┴─────────────────────────────┤
│  [ Preview on CoW Data ]  [ Commit ]  [ Rollback ]  [ Propose PR ] │
└────────────────────────────────────────────────────────────────────┘
```

- **Verdandi Happy-Path-Left + Foldable Right-Rail Effect/Error Sidebar ([[Specs/Verdandi/effects-and-concurrency|Verdandi Effects]]):**
  - The editor splits cleanly into a primary **Happy-Path column** on the left and a synchronized **Right-Rail Handler Sidebar** anchored to each expression/statement that attaches `\` right-rail handlers, `handle ... on ...` clauses, or `errdefer` cleanup blocks.
  - **Foldable handler sections (zero vertical gaps in the happy path):** Every handler section in the right rail is **individually foldable** (and toggleable globally via *Fold All / Unfold All Handlers*). Collapsed handlers render as compact single-line pills (e.g., `\ Error[HardwareError] ▸`) aligned right beside their originating line so the **happy path reads continuously from top to bottom with zero vertical whitespace gaps**. Expanding a handler displays/edits its full Verdandi body inside the right rail (and during `FreezeForDebug`, any handler triggered by an active abortive effect auto-unfolds and highlights!).
- **Hash-addressed navigation & refactoring:** Because Verdandi definitions are content-addressed by canonical AST hash (`R1-01`), renaming a struct/function updates human-readable display names across the browser without breaking existing callers or serialized references.
- **Metadata query integration:** Every browser column binds to `IMetadataQueryView` (instant search by symbol, effect signature `does E`, type, test status, or hash prefix).
- **Drag-and-drop intertwingularity:** Dragging any function, struct, or diff out of the browser emits a `hermjoll/code-patch` or `hermjoll/ast-ref` drag token (e.g., drop a widget directly into a Document to embed a live diagram, or drop a patch onto a `Persona` in `Contacts` to propose a PR).

### 3. Directory Provenance, Local Forking & Copy-on-Write Preview

1. **Directory Provenance:** Every compartment tracks the immutable `CodeBundle` `ContentHash` and upstream publisher `Persona` / `DirectoryEntry` from which it was instantiated.
2. **Instant Local Fork:** Making the first edit to any Directory-sourced compartment (or clicking **`Fork Locally`**) creates a lightweight personal branch (`ForkedCodeRef(base_hash, local_head_hash)`) owned by the user's active `Persona`—leaving the upstream bundle untouched.
3. **Preview Sandbox Against Your Own Live Data (`R4-03` CoW):**
   - Clicking **`Preview`** compiles the edited Verdandi AST (`.lbc`, validated by `IsaValidator`) and boots a **Preview Revision** bound to a **copy-on-write snapshot of the compartment's real live data** (`"HCHK"` snapshot, zero risk of corrupting or double-spending real state; external side-effecting capabilities such as `PaymentCap` or outbound `ContactCap` are automatically wrapped in dry-run/read-only stubs during Preview unless explicitly allowed!).
   - Users see their customized viewer or animated document diagram running immediately on realistic personal data.
4. **Explicit `Commit` & 1-Click `Rollback`:**
   - **`Commit`** atomically promotes the compiled `.lbc` bundle to the live compartment via `CodeUpgradePort` (`R4-02`), preserving the prior revision in the rollback slot and recording a `"HCHK"` persistence checkpoint.
   - **`Rollback`** reverts the live compartment to its previous revision in 1 click (and surfaces automatically in the compartment's Notification Drawer if the upgraded revision faults or hits `FreezeForDebug`).

### 4. Capability-Gated Upstream "Pull Requests"

HermjollOS replaces centralized Git forge accounts with **native capability-gated Change Proposals ("Pull Requests")** built directly on the Introduction Protocol and threaded Journals:

1. **Permission check (`ContactCap` / `CommentCap`):** The **`Propose Upstream (PR)`** button checks whether the user's Persona holds a valid communication/contribution capability to the upstream maintainer's `Persona` or the upstream `Directory` Channel (either automatically via organizational `AutoIntroPolicy`, or via a previously completed Introduction, or by triggering an `IntroductionRequest`!).
2. **Structured PR Payload:** Submitting a PR creates a threaded Journal entry (addressed to the upstream maintainer/Channel) carrying:
   - The immutable `base_hash -> proposed_hash` content-addressed Verdandi AST diff (`hermjoll/code-patch`),
   - Verification summary (type-check, linearity-check, and local test pass/fail results), and
   - Author's rationale.
3. **Maintainer Review & Merge:** The upstream maintainer sees the PR in their Netscape-3 threaded Journal viewer, can click **`Preview in Sandbox`** to test the contributor's diff safely against their own test data/compartment, exchange threaded review annotations, and click **`Merge & Publish to Directory`** to publish the new `CodeBundle` revision!

### 5. Unified Live Debugging & Time-Travel Undo

Debugging works identically for **both Viewer Code and Document Code**, unifying `R4-02` diagnostic ports, `R2-04` deterministic replay, and `R4-03` orthogonal persistence:

1. **Non-Destructive `FreezeForDebug` & Breakpoints:**
   - Users can set actor/function/effect breakpoints directly in the `Code` browser (or click **`Debug`** when a compartment or embedded diagram faults and pauses in `FreezeForDebug`).
   - While frozen, the debugger inspects live actor state, linear handles, capability descriptors (`InspectPort`), message queues (`LogStream`), and `StructureOverlay` bindings without terminating the compartment.
2. **Step Forward, Hot-Patch, or Undo / Step Backward:**
   - **Step / Resume:** Advances execution deterministically under `(MergeChoice, IoReply)` replay (`R2-04`).
   - **Edit & Continue (Preview):** Patch a buggy function in-place inside the debugger and re-run from the checkpoint.
   - **Time-Travel Undo:** Because every state mutation is backed by orthogonal persistence (`"HCHK"` + `"HDLT"`), clicking **`Undo`** inside the debugger (or scrubbing the `History` sheet) cleanly restores the pre-fault state—both for Viewer state and Document state!

## Invariants & Verification Criteria

1. **Zero ambient escalation for embedded Document Code:** A `LiveCodeBlock` embedded inside a document MUST execute in a sandboxed child actor with empty initial capability table (only explicit pure inputs, bounded `BudgetSlice`, and clipped `SurfaceCap` sub-region); attempting to access parent viewer `OsCap`s MUST fail with `ERR(PermissionDenied)` / `ERR(InvalidHandle)`.
2. **CoW Preview non-corruption:** Mutating state or triggering a runtime trap inside a `Preview` revision MUST leave the live compartment's committed `"HCHK"` persistence root and external capabilities 100% untouched.
3. **Upstream PR permission gate:** Attempting to send a Pull Request to an unintroduced external upstream publisher without a `ContactCap` / `CommentCap` MUST route through the Introduction Protocol rather than delivering unsolicited messages.
4. **Negative controls (for `R5-02` & `R5-03`):**
   - Embedding an infinite-loop or memory-exhausting Verdandi snippet inside a Document MUST exhaust only the document actor's bounded `BudgetSlice` and pause cleanly in `FreezeForDebug` with a Notification Drawer diagnostic—never freezing the viewer compartment or the Gallery compositor.
   - Committing a faulty Viewer Code upgrade that traps immediately MUST trigger `FreezeForDebug` and offer 1-click `Rollback` restoring the prior working revision with zero data loss.

## Open Questions

*(All live-coding, Smalltalk browser, foldable Verdandi right-rail handler sidebar, Directory-fork-PR, Viewer-vs-Document code separation, and live debugging with Undo decisions were reviewed and accepted by the human architect on 2026-12-09.)*
