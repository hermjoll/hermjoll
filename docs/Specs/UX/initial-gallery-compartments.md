---
id: SPEC-UX-INITIAL-GALLERY
title: Default Initial Gallery Layout, Core Compartments, Typography Density & Universal Annotations
status: Accepted
date: 2026-12-19
dag_item: R8-08
tags:
  - spec
  - ux
  - gallery
  - system
  - directory
  - documentation
  - contacts
  - annotations
  - hermjoll-os
---

# Default Initial Gallery Layout, Core Compartments, Typography Density & Universal Annotations

Related: [[Specs/UX/README|UX Spec Index]] · [[Specs/UX/ux-principles|UX Principles]] · [[Specs/UX/spatial-workspaces|Spatial Workspaces & Gallery]] · [[Specs/UX/interaction-grammar|Interaction Grammar]] · [[Specs/UX/capability-and-identity-ux|Capability & Identity UX]] · [[Specs/UX/rendering-pipeline|Rendering Pipeline & HVGF]] · [[Specs/UX/login-and-lock-screen|Login & Lock Screen]] · [[Specs/HermjollOS/identity|Cryptographic Identity]] · [[Specs/HermjollOS/orthogonal-persistence|Orthogonal Persistence]] · [[plan_dag]]

> **Status: Accepted (`R8-08` — Sealed `Done:`)** — Approved by the human architect on `2026-12-19` (superseding the earlier 6-compartment R7 prototype initial layout). Governs **`R8-09`–`R8-12`, `R8-14`–`R8-15`** (native Verdandi High-Density Drafting Atelier default Gallery, `row_span: 1..2` grid, `System`, `Directory`, `Documentation`, `Contacts`, and universal private-by-default `Annotations`).

---

## 1. Approved Architectural Decisions (Signed Off 2026-12-19)

| # | Decision Topic | Approved Choice |
|---:|---|---|
| **1** | **Visual Direction & Typography Density** | **Option C — High-Density Drafting Atelier**: crisp compact proportional **Noto Sans** (`~11–12 px` body / `~10–11 px` chrome & table cells) paired with tabular **Noto Sans Mono** (`~10 px`) for metrics, timestamps, balances, and IDs; ultra-slim single-line headers, compact tab sub-bars, crisp `1 px` hairlines, warm stone chrome (`#E5E1D8`) vs. pure bright-ivory wells (`#FDFCF9`), slate-blue focus (`#2B6CB0`), and terracotta-amber annotation markers (`#B87333`). |
| **2** | **Directory Tabs** | **4 tabs: `Personas \| Domains \| Meshes \| Tools`** (replacing ambiguous `"Documents"` so hypertext meshes and live runnable tools/utilities are first-class and unmistakable, while preserving the full `DirectoryKind` ontology). |
| **3** | **Paragraph Annotation Indicators** | **Left gutter** beside each paragraph in `Documentation` and Hypertext Mesh documents: quiet hollow circle (`○`) when empty, warm terracotta-amber filled marker (`●` with count) when annotated; plus a right-edge `Note` column on `Directory` rows and `Contacts` / message rows. |
| **4** | **Introduction Protocol & Unintroduced Fallbacks** | Dragging an unintroduced Persona from `Directory` into `Contacts` automatically probes existing online contacts over encrypted PQ-FLIP (`"HIMQ"`/`"HIMR"`) with strictly single-target `persona_id` privacy (only existing contacts respond yes/no for that exact ID; zero social-graph disclosure to strangers). If a mutual contact responds, the non-focus-stealing Notification Drawer displays `"Mutual: <Voucher> -> <Target>"` and offers **`[Request Vouch]`** (alongside **`[Offline]`** and **`[Dismiss]`**), driving the full 3-party consent protocol (`IntroductionRequest` `"HIRQ"` -> explicit **`[Vouch]`** on the mutual contact signing an Ed25519 `"HIVH"` vouch -> explicit **`[Accept]`** on the target signing an Ed25519 `"HIAC"` accept -> reciprocal Contacts added on both peers). If no mutual contact exists, the drawer explains the rejection **with an `Offline Passphrase` button** ([[Specs/UX/capability-and-identity-ux|Capability & Identity UX]] §5.1). Dragging an unintroduced Persona onto an empty Gallery slot opens a pre-filtered `Contacts` compartment in an **`Unintroduced` state** (auto-probing for a mutual voucher or offering `Offline Passphrase`), never bypassing the Introduction Protocol. |
| **5** | **Default Initial Compartment Set** | Every newly created Gallery spawns **4 focused compartments** (`System`, `Directory`, `Documentation`, `Contacts`) arranged across 3 curved columns. Other compartments (`Live Verdandi Code`, `Multi-Item Clipboard`, user `Hypertext Meshes`, `Journal` channels) live in **`Directory`** (`Meshes` / `Tools`) ready to spawn/drag, while every compartment keeps its `Code` companion sheet in chrome. |

---

## 2. Visual Direction (Option C Reference Mockup)

![Option C: High-Density Drafting Atelier Default Gallery](assets/initial-gallery-option-c-mockup.jpg)

*Note: Aesthetic reference within HermjollOS's `ThemeTokenSet`. Exact spacing, padding, and color tokens remain themeable across `LightAtelier`, `DarkDrafting`, and `HighContrast` without altering normative layout, security, or interaction invariants.*

---

## 3. Grid Geometry, Row Spans & Initial 3-Column Layout

To support exact half-height and full-height stacking without clumping or rounding drift on the sparse curved Gallery cylinder ([[Specs/UX/spatial-workspaces|Spatial Workspaces]] §1–§2):

- **Vertical band geometry:** The default visible Desktop viewport frames **2 vertical rows** (`row = 0` top half, `row = 1` bottom half) within a 4-row scrollable cylinder (`rows 0..3`):
  - **Half-height compartment:** `row_span = 1` (occupies 1 row in its column).
  - **Full-height compartment:** `row_span = 2` (occupies 2 contiguous rows in its column, matching the combined height of two stacked `row_span = 1` compartments plus their inter-row gap).
- **Default 3-column initial layout (newly created Gallery):**

| Column | Slot Coordinate `(col, row, row_span)` | Compartment | Height | Initial Focus |
|---|---|---|---|---|
| **Left (`col = -1`)** | `(-1, 0, 1)` | **`System`** | Half-height | Unfocused |
| **Left (`col = -1`)** | `(-1, 1, 1)` | **`Directory`** | Half-height | Unfocused |
| **Center (`col = 0`)** | `(0, 0, 2)` | **`Documentation`** | Full-height | **Focused** (slate-blue border) |
| **Right (`col = +1`)** | `(+1, 0, 2)` | **`Contacts`** | Full-height | Unfocused |

- **Sparse persistence & non-overlap (`U1`):** All 4 compartments persist their exact `(col, row, row_span)` slots in `"HGAL"` snapshots. Dragging any compartment follows `U1`/`U3` (stationary neighbors unless impinged, immediate snap-back if drag moves off, `InputLockGuard` during reflow).
- **Top Layer-3 HUD bar:** Top-left monospace UTC / Julian Date pill (`YYYY-MM-DD HH:MM:SS UTC · JD ...`, clickable to cycle calendar projection without focus steal); top-center `Primary Gallery ▾ | Lock` pill; subtle `<` and `>` edge rotation chevrons.

### 3.1 High-Density Drafting Atelier Typography Scale (Native `HSDF` Noto Sans & Mono)

Leveraging `R8-07`'s pre-baked `32×32` `"HSDF"` bilinear SDF atlases (`NotoSans` + `NotoSansMono`):

| Role | Font Family | Target Rendered Size (`1920×1080`) | Notes |
|---|---|---|---|
| **Document H1 / Overview Title** | Noto Sans | `18–20 px` | Clean editorial hierarchy inside `Documentation` / `Meshes` |
| **Compartment Header Title** | Noto Sans | `13 px` | Single slim header row with right-aligned `Notes · Log · Code · Hist` micro-pills |
| **Body Prose & Table Primary** | Noto Sans | `11–12 px` | Comfortable reading density in `Documentation`, `Directory`, `Contacts`, `System` |
| **Tabs, Column Headers & Chrome Pills** | Noto Sans | `10–11 px` | Crisp `1 px` borders and subtle bottom/pill active indicators |
| **Metrics, Balances, Timestamps & Code** | Noto Sans Mono | `10–11 px` | Tabular alignment for `+420 mJ`, `17:48`, `16x16 · 116M ops/s`, and Live Verdandi Code |

---

## 4. Core Default Compartments

### 4.1 `System` (Left Top, `row_span = 1`)

Unifies the prior `Persona Picker` and `System Status` compartments into one clean 3-tab operational compartment (`Personas | Network | Machine`), with slim chrome (`Log | Code | Hist`) and a compact monospace status footer (`16x16 · <ops/s> · FLIP: <N> peers · T0-T3 synced`):

1. **`Personas` tab (default active):**
   - Lists every **active Gallery Persona** with its accent dot, Petname, owning Domain, signed **`EnergyCredit` balance (`μJ`–`GJ`, Invariant `U7`)**, `Admin` badge (if holding `MachineAdminCapSet`), **visibility/input/audio filter switch (`[ON]` / `[OFF]`)**, default-creation selector (clicking a row sets the default owning Persona for newly spawned objects), and a subtle **`Lock`** action to remove/unload a Persona from the Gallery (zeroizing its volatile session keys if unused in other Galleries).
   - **Drag-to-Add Persona from `Directory`:** Dragging a Persona card from `Directory -> Personas` into `System -> Personas` opens a fail-closed **Argon2id Vault Unlock / Enroll prompt** (either in the compartment's sliding drawer or centered modal card, enforcing `U3` busy-disabled input during Argon2id/AEAD execution). Only upon successful cryptographic unseal is the Persona added to the Gallery's active set (and permanently enrolled locally if remote, per [[Specs/UX/login-and-lock-screen|SPEC-UX-LOGIN-LOCK-SCREEN]]).
2. **`Network` tab:**
   - Displays local UDP/IP binding (`127.0.0.1:<port>`), unique 64-bit NIC hardware address, NAT/relay status, connected PQ-FLIP peer count (`X25519 + ML-KEM-768`), autonomous `HDP2` beacon/sync health, offline outbox queue depth, and any active `ForkConflict` alerts.
3. **`Machine` tab:**
   - Displays Laeradr mesh profile (`16x16` / `8x8` / `4x4`), live chip interaction ops/sec, `T0`–`T3` orthogonal cache & `.hdsk` persistence usage, Audio DSP mixer status, `DeviceDirectory` hot-plug peripherals, a 1-click **`Open System Log`** trigger (`SystemLogReadCap`), and a `Machine Admin` settings trigger when an active Persona holds `MachineAdminCapSet`.

### 4.2 `Directory` (Left Bottom, `row_span = 1`)

Uniform `IMetadataQueryView` object catalog (`U5`) with slim chrome, a compact **4-tab bar** (`Personas | Domains | Meshes | Tools`), a scope filter (`Local · Domains · Mesh`), live search input, sortable column headers, a right-edge **`Note`** annotation column (`○` / amber `● <count>`), and tab-appropriate creation actions:

| Tab | Contents (`DirectoryKind`) | Columns | Context Action |
|---|---|---|---|
| **`Personas`** | Discoverable local & FLIP-mesh Personas (`hermjoll/community/...`) | `Persona ▾`, `Domain`, `Scope`, `Note` | *(Read-only discovery; drag to `System`, `Contacts`, or empty Gallery slot)* |
| **`Domains`** | Owned, joined, and public Domains (`hermjoll/community/...`) | `Domain ▾`, `Policy`, `Members`, `Note` | **`+ New Domain`** — prompts for name, root vs. sub-domain parent (if administered), owning Persona, and initial `AutoIntroPolicy` (`Private` / `Mutual Vouch` / `Auto-Intro`). |
| **`Meshes`** | Hypertext Meshes, Journals & Channels (`hermjoll/mesh/...`, `hermjoll/journal/...`) | `Title ▾`, `Kind`, `Owner`, `Note` | **`+ New Mesh`** — creates a new single-item/multi-page Hypertext Mesh owned by the active creation Persona with explicit visibility (`Private`, `Domain`, `Public`), immediately draggable into the Gallery. |
| **`Tools`** | Live Verdandi utilities, `Live Verdandi Code`, `Multi-Item Clipboard`, media/assets & services (`hermjoll/utility/...`, `media`, `asset`, `service`) | `Tool ▾`, `Kind`, `Scope`, `Note` | Drag any tool onto an empty Gallery slot (or double-click) to spawn a live compartment (prompting/showing owning Persona per `U7`). |

#### Normative Drag-and-Drop Semantics from `Directory`

| Dragged Item | Drop Target | Normative Result |
|---|---|---|
| **Persona** | `System -> Personas` | Opens fail-closed Argon2id Vault Unlock / Enroll prompt (`U3` busy-disabled) to add that Persona to the Gallery's active set. |
| **Persona** | `Contacts` | Runs the Introduction Protocol (§4.4): succeeds automatically via mutual contact or shared-Domain `AutoIntroPolicy`, or opens `Contacts`' Notification Drawer with rejection reason + **`Offline Passphrase`** fallback. |
| **Persona** | Empty Gallery Grid Slot | Spawns a new **`Contacts`** compartment pre-filtered to that Persona. If **already introduced**, shows their contact card & message tree immediately; if **unintroduced**, renders the **`Unintroduced` view** (mutual-vouch option if available + `Offline Passphrase`, zero messaging allowed until introduced). |
| **Mesh / Tool** | Empty Gallery Grid Slot | Spawns a live viewer/tool compartment at that remembered slot owned by the active creation Persona (prompting if ambiguous). |
| **Mesh / Document / Cap Card** | Contact row in `Contacts` | Opens the mandatory unspoofable **Capability Attenuation Card** before sending a capability-scoped message to that contact. |

### 4.3 `Documentation` (Center, `row_span = 2`, Initially Focused)

A live **Hypertext Mesh** compartment (replacing `Guide`) holding the exclusive **`TransientOverlayCap`**:

- **Browser-style tab strip:** Starts on **`Overview ×`** with `+` for new tabs. Clicking any internal link **opens in a new tab by default**; secondary gestures support **in-place navigation** (Shift+Click / context action) and **spawning a new compartment** (dragging a link onto an empty Gallery slot).
- **Overview base page:** Crisp editorial introduction with two structured index cards (matching Option C):
  1. **`Technical Reference`:** Links to Verdandi Linear Language, Laeradr `16×16` Tiled CPU, Capability Microkernel, PQ-FLIP & `HJOB` Cache, and Orthogonal Persistence.
  2. **`Default Compartments`:** Links to `System` (`Personas`, `Network`, `Machine`), `Directory` & Drag-Drop Semantics, `Contacts` & Introduction Protocol, and Private/Shared Annotations, plus a subtle **`Start Guided Tour`** button invoking non-focus-stealing `TransientOverlayCap` coach-marks pointing at `System`, `Directory`, and `Contacts`.
- **Left-gutter per-paragraph annotations:** Every paragraph (in `Overview` and every linked mesh page) displays a quiet left-gutter marker (`○` empty, amber `●` with count when annotated) that opens/focuses its private annotation sheet (§5).

### 4.4 `Contacts` (Right, `row_span = 2`)

Clean 50/50 vertical split uniting Zooko-safe `PetnameBook` contact management with Netscape-style threaded messaging:

1. **Top half — Sortable, Searchable Contact Table (`IMetadataQueryView`) with Multi-Select Filter Checkboxes (`R8-14`):**
   - Live search bar filtering across Petname, Domain, and `#tags` (`Search contacts or #tags...`).
   - Left-edge **multi-select filter checkbox column**:
     - **Header-level tri-state checkbox ("Select All / None"):** Renders checked (`[x]`) when all currently visible (search-matching) contacts are selected, indeterminate (`[-]`) when a proper subset is selected, and unchecked (`[ ]`) when zero visible contacts are selected. Clicking it selects **all** currently visible contacts when none or some are checked, and deselects **all** currently visible contacts (allowing zero contacts selected) when all are checked.
     - **Per-row checkbox:** Each contact row displays a tactile checkbox that toggles that contact's inclusion in the `0..N` filter set. On initial unlock, **all contacts start checked** so messages are immediately visible; newly introduced contacts also default to checked. Clicking the contact row outside its checkbox/tags/`Note` controls selects the active compose recipient independently of checkbox filtering.
   - Sortable metadata columns: **`Contact ▾`**, **`Domain`**, **`Tags`** (user-defined `#tag` pills with inline `+ tag` add/remove affordance), and **`Note`** (`○` / amber `● <count>`).
   - Displays each contact's `EnergyCredit` balance in hover/detail or compact column per `U7`.
   - The live message tree filter is the intersection of **currently visible (search + Persona-filter matching) contacts** AND **checked contacts** (0 checked contacts renders an explicit empty-filter state in the message tree).
2. **Bottom half — Threaded Message Tree, Inline Content Viewer & Slide-Up Modal Composer (`R8-15`):**
   - Displays an indented Netscape-style **message tree** containing all messages to or from the **currently visible AND checked set of contacts** (and filtered by active `System -> Personas` visibility toggles).
   - **Unified disclosure chevron (`▸` / `▾`) for content & replies:** Every message row (both root messages and child replies) displays a disclosure chevron, an auto-derived one-line **subject preview** (derived automatically from the first few words of the message body — no separate subject field), sender/recipient Persona attribution, tabular monospace timestamp (`HH:MM`), and a right-aligned quiet **`Note`** annotation marker (`○` / amber `●`) for private per-message notes.
   - Clicking a message's **`▸`/`▾` chevron** toggles its full **wrapped multi-line message body** inline directly beneath that row (and, on root messages, simultaneously toggles visibility of its indented child replies). **Multiple messages MAY be expanded simultaneously**, each keeping independent open/closed state.
   - **Compact resting compose bar -> Slide-up modal compose overlay:** At rest, a compact bottom bar displays **`From: [Persona ▾]`** + a single-line compose trigger input + tactile **`Send`** button. Clicking inside the compose input **slides up a larger modal compose overlay** anchored cleanly over the bottom of `Contacts` (displaying `From: [Persona ▾]`, target recipient `To: <Contact>`, a multi-line wrapped text editor supporting full message bodies, and `Send` / `Cancel` (`Esc`) actions, blocking click bleed-through to the tree beneath and honoring `U3` during slide transition). Sending derives the tree subject preview from the first few words, stores the full body, dispatches over PQ-FLIP when connected, and collapses the overlay cleanly.
   - Dropping a Document/Mesh/Capability card onto a contact row highlights the target and opens the **Capability Attenuation Card** before sending.
3. **Introduction Verification & Non-Focus-Stealing Notification Drawer:**
   - Dropping a `Directory` Persona onto `Contacts` checks: (a) already a contact, (b) shared-Domain `AutoIntroPolicy`, or (c) common mutual contact capable of vouching an introduction (`R4-04` Introduction Protocol).
   - If **no valid introduction path exists**, the system **refuses to add the contact** and slides open `Contacts`' bottom **Notification Drawer** (amber hairline, zero focus steal) stating *"Cannot add `<Name>`: no common Persona found for introduction."* with **`[Offline Passphrase]`** (entering a single-use out-of-band nonce passphrase per `SPEC-UX-CAPABILITY-IDENTITY` §5.1) and **`[Dismiss]`** buttons.
4. **Pre-Filtered `Contacts` & `Unintroduced` View:**
   - When a user drags a Persona from `Directory` onto an empty Gallery grid slot, a dedicated `Contacts` compartment spawns pre-filtered to that single Persona.
   - If that Persona is **not yet introduced**, the compartment renders a clear **`Unintroduced`** state (zero message input enabled) presenting either *"Request Introduction via `<MutualContact>`"* (if a common contact exists) or *"Complete Offline Introduction Passphrase"*, transitioning seamlessly into the live filtered `Contacts` view once the introduction completes.

---

## 5. Universal Private-by-Default `Annotations`

Every annotatable entity exposes a consistent, calm, unmistakable annotation affordance:

| Target Surface | Indicator Placement | Empty State | Annotated State |
|---|---|---|---|
| **Directory object row** (`Persona`, `Domain`, `Mesh`, `Tool`) | Right-edge `Note` column | Quiet hollow circle `○` | Warm amber filled circle `●` (with count if `> 1`) |
| **Hypertext Mesh / `Documentation` paragraph** | **Left gutter** beside paragraph | Quiet hollow circle `○` | Warm amber filled circle `●` (with count if `> 1`) |
| **Contact row & Message tree row** (`Contacts`) | Right-edge `Note` column | Quiet hollow circle `○` | Warm amber filled circle `●` (with count if `> 1`) |

### Normative Annotation Behavior

1. **Spatial presentation (`U1`):** Activating any annotation indicator opens a **beside-docked transient `Annotation` sheet on `TransientSheetLayer` (Layer 2)** anchored visually to the target item (occluding an adjacent compartment cleanly without shifting or bumping it out of its remembered slot). A **`Pin`** button promotes the sheet into a permanent Layer-1 Gallery compartment if desired; **`×`** or `Esc` dismisses it cleanly.
2. **Anchor context & private-by-default badge:** The sheet header clearly displays **`Annotation · Private (<OwningPersona>)`** plus the exact anchor target (e.g., `On: Overview §2`, `On: Alice (alice.personal)`, or `On: Re: Initial Gallery layout`), guaranteeing users know their notes are strictly local/private (`CommentCap` unshared) and invisible to document authors or message peers.
3. **Explicit capability sharing:** Clicking **`Share Cap`** on an annotation opens the unspoofable **Capability Attenuation Card** to grant read or comment access to a chosen contact/Persona.
4. **Orthogonal persistence & multi-Persona isolation (`U6`):** Annotations persist automatically in the owning Persona's isolated orthogonal persistence root (encrypted at rest under that Persona's independent vault key, zeroized on Lock, and never leaked across Personas).

---

## 6. Invariants & Verification Criteria (for `R8-09`–`R8-12`, `R8-14`–`R8-17`)

1. **Exact 4-compartment initial layout & `row_span: 1..2` non-overlap:** A fresh unlocked Gallery spawns exactly `System (-1,0,1)`, `Directory (-1,1,1)`, `Documentation (0,0,2)` (focused), and `Contacts (+1,0,2)` with pairwise zero overlap (`Area(slot_i ∩ slot_j) == 0`), surviving `"HGAL"` checkpoint & cold-reboot persistence.
2. **Fail-closed Persona addition (`System -> Personas`):** Dragging a Persona from `Directory` into `System -> Personas` with a wrong passphrase MUST fail without adding the Persona or leaking vault key material, and MUST enforce `U3` busy-disabled input during Argon2id verification.
3. **Introduction Protocol enforcement (`Contacts` & Empty-Grid Drop):**
   - Dragging an unintroduced Persona with zero mutual contacts into `Contacts` MUST NOT add them, MUST open the Notification Drawer with the `Offline Passphrase` fallback, and MUST NOT steal keyboard focus from another focused compartment (`U2`).
   - Dragging an unintroduced Persona onto an empty Gallery slot MUST spawn a pre-filtered `Contacts` compartment in the `Unintroduced` state with message sending disabled until a valid mutual or offline introduction succeeds.
4. **Annotation privacy & indicator state:** Creating a private annotation on a Directory card, Documentation paragraph, or Contacts message MUST flip that target's indicator from empty (`○`) to populated (amber `●`), persist across cold reboot under the owning Persona's vault, remain invisible when switching to a different Persona, and never bump neighboring compartments when opened on Layer 2.
5. **High-density typography & scaling gate:** All 4 default compartments render with zero `H3dcWriter.has_error`, zero text clipping at `1920×1080` and `1280×720`, zero C# OS logic in `Hermjoll.NativeDesktop` (Gate 1), and `1x -> 8x` scaling `<= 9.0x`.
6. **Multi-select contact filtering (`R8-14`):** Contacts start all checked on unlock; toggling individual row checkboxes or the tri-state header Select All/None checkbox dynamically filters the message tree down to `0..N` contacts without altering the active compose recipient or leaking across Personas, and respects active search scoping.
7. **Unified inline message content viewer & slide-up modal composer (`R8-15`):** Re-using the `▸`/`▾` disclosure chevron MUST expand/collapse each message's wrapped full body inline (with multiple messages open simultaneously and root chevrons governing child replies), subjects MUST be auto-derived from the first few words of the body without a separate subject field, and clicking the compose input MUST slide up a modal multi-line compose overlay that blocks click bleed-through and zeroizes drafts on Lock/Cancel.
8. **3-party mutual-Persona introductions over PQ-FLIP (`R8-17`):** Auto-probing (`"HIMQ"`) MUST query only existing online contacts with a single target `persona_id` and MUST NOT leak contact membership to unintroduced strangers; mutual introductions MUST enforce explicit **`[Vouch]`** (Ed25519-signed `"HIVH"` verified against `SHA-256(pub) == introducer_pid` and existing contact membership) and explicit **`[Accept]`** (Ed25519-signed `"HIAC"` verified against `SHA-256(pub) == target_pid` and monotonic `req_nonce`) before reciprocally adding Contacts on either peer; and all volatile mutual-intro state MUST be zeroized on Lock/partial-Lock.
