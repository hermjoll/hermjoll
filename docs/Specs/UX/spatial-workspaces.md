---
id: SPEC-UX-SPATIAL-WORKSPACES
title: 3D Spatial Workspaces, Curved Gallery Geometry, Audio Binding, and Persistence UX
status: Accepted
date: 2026-12-09
dag_item: R5-01
tags:
  - spec
  - ux
  - spatial
  - gallery
  - audio
---

# 3D Spatial Workspaces, Curved Gallery Geometry, Audio Binding, and Persistence UX

Related: [[Specs/UX/README|UX Spec Index]] · [[Specs/UX/ux-principles|UX Principles]] · [[Specs/UX/interaction-grammar|Interaction Grammar]] · [[Specs/UX/capability-and-identity-ux|Capability & Identity UX]] · [[Specs/UX/rendering-pipeline|Rendering Pipeline & HVGF]] · [[Specs/Hardware/input-and-sensors|6-Axis IMU]] · [[Specs/Hardware/audio-dsp-interface|Audio DSP Interface]] · [[Specs/HermjollOS/orthogonal-persistence|Orthogonal Persistence]] · [[plan_dag]]

## Goals & Non-Goals

- **Consistent spatial memory across devices:** Whether viewed through an AR pass-through headset, a desktop monitor, or a handheld phone, the user's primary workspace is a **curved 180° multi-row Gallery** pinned upright to local gravity and a consistent starting azimuth—turning spatial location into effortless muscle memory.
- **Multiple switchable Galleries, orthogonal to identity:** Users can create, name, and switch between **multiple Galleries** on the same machine (e.g., *Morning Reading*, *Architecture*, *Household Admin*), each independently persisted as an orthogonal persistence root (`R4-03`).
- **Seamless Audio DSP spatial coupling:** Directly binds each compartment's 3D Gallery slot to `AudioDspEdgeActor` (`R3-06` / `R3-07`) so sounds originate naturally from the compartments producing them and rotate smoothly with camera/head orientation.
- **Non-goals (deferred):** Full 6-DoF architectural room modeling or arbitrary free-floating 3D CAD window clouds (AR world-tracked anchors handle real-world tags cleanly in a separate background layer behind the structured Gallery).

## Normative Specification

### 1. The `Gallery` Coordinate System & Multi-Row Curved Geometry

A **Gallery** is modeled as a right-handed 3D cylindrical surface centered at the user's reference origin `(0, 0, 0)` (in meters; default cylinder radius $R = 1.8\text{ m}$, configurable per device profile):

- **Coordinate axes:** `+Y` points upright (aligned to local gravity vector from `ImuEdgeActor` in AR, or screen-up on desktop/phone); `-Z` is the Gallery's canonical forward center ($\theta = 0^\circ$); `+X` is right ($\theta > 0^\circ$).
- **Visible arc & horizontal rotation:**
  - The active viewport frames a contiguous **180° half-cylinder** spanning $\theta \in [-90^\circ, +90^\circ]$ relative to the current Gallery yaw offset $\psi_{\text{gallery}}$.
  - Compartments extending beyond the visible 180° span remain arranged along the extended cylindrical ring and are reached by **rotating the Gallery around the vertical (`+Y`) axis** (updating $\psi_{\text{gallery}}$).
  - **Gradual edge fade & rotation controls:** Compartments approaching the left and right visibility boundaries (e.g., $|\theta - \psi_{\text{gallery}}| \in [75^\circ, 90^\circ]$) **fade out smoothly in opacity** rather than hard-clipping, flanked by **large, unmistakable tactile arrow controls** on both left and right edges to rotate the Gallery smoothly (supplemented by horizontal scroll/swipe, mouse-edge drag, and keyboard shortcuts).
- **Multi-row vertical layout (`3`–`4` rows):**
  - The cylinder surface is partitioned vertically into **`row_count` horizontal bands** (default **`3` rows**; configurable `3` or `4` rows depending on display height/AR FOV and user density preference).
  - Each row consists of contiguous **angular slots** (`SlotCoord(row: u8, col_index: i32, angular_span_deg: f32, row_span: u8)`). A compartment may span `1` or more adjacent columns (and optionally `1..2` vertical rows for tall editors/journals) without ever intersecting another compartment's slot footprint.

### 2. Sparse, Persistent Slot Placement & Non-Overlapping Reflow

1. **Sparse, non-clumping grid (spatial memory first):** The Gallery cylinder is a **sparse grid of slots**—compartments **NEVER auto-pack or clump together**. A user may place a compartment in *any* grid slot `(row, col_index)` leaving intentional empty space between compartments, and **every compartment remembers its exact placed slot persistently**.
2. **Minimal displacement & snap-back during drag:** While dragging compartment `A`, other compartments remain completely stationary unless `A`'s dragged footprint actually impinges on them. If dragging `A` temporarily displaces compartment `B`, and the user continues moving `A` to a destination slot that no longer impinges on `B`, **`B` immediately snaps back to its exact remembered slot**. Only compartments genuinely overlapped by `A`'s final committed drop slot (or resize) shift smoothly aside to preserve strict pairwise non-overlap (`Area(slot_i ∩ slot_j) == 0` for all `i != j`).
3. **Mandatory `InputLockGuard` during reflow:** For the entire duration of any animated slot transition (`ReflowDurationMs`, default `180 ms`; `40 ms` safety guard under Reduced Motion), pointer click/tap activation is suppressed globally per [[Specs/UX/ux-principles|UX Principles]] Invariant U3.
4. **Default 4-compartment initial Gallery (`SPEC-UX-INITIAL-GALLERY`):** Every newly created Gallery spawns 4 focused compartments across 3 columns on a 2-visible-row (`row_span = 1` half-height, `row_span = 2` full-height) cylindrical band: half-height **`System`** (`Personas | Network | Machine`, unifying `Persona Picker` and `System Status` + 1-click **`System Log`**) stacked above half-height **`Directory`** (`Personas | Domains | Meshes | Tools`) on the left, full-height **`Documentation`** (tabbed Hypertext Mesh holding exclusive `TransientOverlayCap`) in the center, and full-height **`Contacts`** (searchable `#tags` + threaded message tree) on the right (see [[Specs/UX/initial-gallery-compartments|Initial Gallery Compartments]]). Other compartments (`Live Verdandi Code`, `Multi-Item Clipboard`, user `Meshes`, `Journal`) spawn directly from `Directory`.

### 3. Companion Panes & Transient Layer Hierarchy

To preserve strict non-overlap among primary compartments while keeping deep inspection effortless, the Gallery defines **four strictly ordered Z-depth layers** (from farthest to nearest):

| Layer Order (Back -> Front) | Layer Name | Contents | Overlap Rules |
|---|---|---|---|
| **Layer 0** *(AR only)* | **`RealWorldAnchorLayer`** | Real-world tracked virtual labels and `Notes` panes pinned to physical objects/coordinates via AR tracking (`R3-01` 6-axis `Imu` + world pose). | Strictly **behind** the Gallery cylinder; never occludes active Gallery compartments. |
| **Layer 1** | **`GalleryCylinderLayer`** | Primary compartment viewers and per-compartment sliding **Notification Drawers**. | **Strictly non-overlapping** sparse slots on the cylinder. Compartments never clump together and never shift unless directly displaced by a drop/resize. |
| **Layer 2** | **`TransientSheetLayer`** | Transient companion sheets: beside-docked **`Notes`** panes (sliding out adjacent to their parent so the parent remains unobstructed), modal **`Log`**, **`Code`**, **`History/Undo`** sheets, in-compartment dropdown menus/tooltips, active drag-and-drop preview ghosts, arbitrary tutorial overlays placed via **`TransientOverlayCap`** (held exclusively by **`Guide`**), and the **Capability Attenuation Card**. | Companion sheets **occlude neighboring compartments without bumping or moving them** out of their remembered slots. `Log`/`Code`/`History` pop up over their parent (and may overlap neighbors); `Notes` slides out *beside* its parent (preferring an empty adjacent side if available, or cleanly occluding an occupied neighbor, with an optional *"Pin to Slot"* action to convert it into a permanent Layer 1 compartment). `TransientOverlayCap` coach-marks/callouts are strictly subordinate to `VaultUnlock` and `CapabilityAttenuationCard` (which always render above or suppress tutorial overlays) and never steal focus or intercept private input. Dismissed cleanly via `Esc`, close button, or clicking outside (with unsaved-preview confirmation only for uncommitted `Code` edits). |
| **Layer 3** | **`ViewportHudLayer`** | Viewport-edge **attention bloom glows**, left/right **Gallery rotation arrows**, Gallery switcher pill, active **Semantic Structure Overlay** pass, and **virtual curved keyboard** (when active). | Always legible above Gallery content; never steals focus from active text entry unless explicitly tapped. |

### 4. Multi-Device Projections (Desktop, AR, Phone/Small Screen)

All devices operate on the **exact same persisted `GalleryState`** and scene graph—only the camera projection and viewport controller adapt:

| Device Profile | Camera & Projection | Navigation & Density |
|---|---|---|
| **Desktop / Monitor** | Perspective camera positioned at cylinder center looking onto the 180° arc (configurable horizontal FOV, default `90°–120°`, smoothly showing 2–4 columns across 3–4 rows). | Click left/right rotation arrows, trackpad/mouse horizontal pan, or keyboard spatial navigation (`Super+Left/Right/Up/Down`). |
| **AR Pass-Through Display** | Binocular/head-tracked camera driven continuously by `ImuEdgeActor` (`R3-01`, up to `1000 Hz`, gravity-aligned upright + consistent starting azimuth). `RealWorldAnchorLayer` renders behind the Gallery. | Natural head turn scans across the 180° arc; finger-pointing / eye-line raycast pointer + left/right rotation arrows for extended slots; paired physical keyboard or virtual curved keyboard. |
| **Phone / Small Screen** | **Single-compartment focus projection** framing **1 active compartment** legibly across the viewport (`1` column × `1` row active view). | Horizontal swipe steps smoothly between slots along the Gallery; pinch-out or overview button opens a **Zoomed-Out Gallery Overview** grid/arc picker to jump directly to any compartment or switch Galleries. |

### 5. Multiple Galleries & Orthogonal Persistence UX

1. **Multi-Gallery registry:** Each user profile maintains a persisted `GalleryRegistry` (stored under the user's orthogonal persistence root, `R4-03`) listing named Galleries (`gallery_id`, `name`, `row_count`, `yaw_offset_deg`, `slots[]`, `world_anchors[]`, `active_persona_filter_mask`).
2. **Instant switching & zero-save persistence:** Switching Galleries checkpoints the outgoing Gallery's lightweight layout delta (`"HDLT"`) and binds the incoming Gallery's live compartment slots with zero "Save" prompt. Every slot move, tab open, note edit, or filter toggle is automatically persisted and undoable.
3. **History / Undo & Offline `ForkConflict` UX:**
   - Opening a compartment's **`History`** modal sheet queries `PersistenceManager` (`R4-03`) for its content-addressed `"HCHK"` checkpoint lineage, letting the user inspect timestamps, preview diffs, and perform non-destructive **Undo / Revert** (appending a new head rather than destroying history).
   - When offline divergence triggers `ERR(ForkConflict)` upon network reconnect (`R4-01 / orthogonal-persistence` §6), the affected compartment's **Notification Drawer** slides open (with an attention glow, zero focus stealing) offering a one-click **"Review & Merge Fork"** action that opens a side-by-side structural merge sheet wired to `PersistenceManager.ResolveForkMergeAsync`.

#### 5.1 Multi-Machine Gallery Attachment, Networked Display & Lazy Migration

Because a Gallery is a content-addressed persistent object (`SignedRoot`) and compartments render via compact retained 2D `SurfaceCommandList`s (`SurfaceCap`, [[Specs/UX/rendering-pipeline|Rendering Pipeline]]), logging into a new machine **B** does **not** require waiting for a bulk migration of every compartment from machine **A**:

1. **Instant Remote Gallery Attachment:** After unlocking the local vault on machine **B**, the user may select any existing Gallery currently open on another of their machines (e.g., machine **A**). Machine **B** fetches `GalleryState` (`SignedRoot`), binds remote `SurfaceCap` and `InputSink` bridges over FLIP (`R3-02` `ActorSend`), and renders the full 3D Gallery locally at machine **B**'s native frame rate, device profile (Desktop / AR IMU / Phone), and independent camera yaw—using locally cached `HVGF` fonts and `R3-02` `BlitImage` blocks.
2. **Simultaneous Multi-Machine Viewing:** Multiple authorized machines may view the same live Gallery concurrently with independent viewport projections, while capability-scoped input events serialize deterministically at each compartment's actor mailbox.
3. **Lazy, Policy-Driven Compartment Migration (Per-Compartment Dimming in Transit):**
   - Heavy, off-axis, or hardware/workstation-pinned (`@pin`) compartments may remain executing on machine **A** indefinitely while streaming lightweight `SurfaceCommandList` revisions to machine **B**.
   - When a compartment migrates to machine **B**—triggered automatically by sustained local interaction, impending sleep/disconnect on machine **A**, or an explicit user action (**`Bring Local`** on one compartment or **`Bring Gallery Local`** for offline/travel preparation)—HermjollOS performs an incremental `"HCHK"` / `"HDLT"` handoff and resumes the compartment on machine **B** with lazy `T0`–`T3` `RegionImage` demand paging.
   - During the brief migration handoff, **only the migrating compartment(s)** render subtly **dimmed with a transit indicator** and queue/pause their own input cleanly—never blocking or locking unrelated compartments in the Gallery.
   - Remote raw pixel `BufferCap` surfaces (`PixelSurfaceCap`) either throttle delta tiles over FLIP to fit link bandwidth or automatically prefer local migration unless hardware-pinned to machine **A**.

### 6. Automatic Gallery-to-Audio-DSP Spatial Binding (`R3-06` / `R3-07`)

HermjollOS's Gallery Compositor and Audio Service collaborate directly with `AudioDspEdgeActor` (`DeviceKind = 0x0007`, [[Specs/Hardware/audio-dsp-interface|Audio DSP Interface]]):

1. **Listener pose synchronization:** Every frame (or `ImuEdgeActor` orientation tick in AR), the compositor computes the user's `(pos, forward, up)` listener frame (incorporating current Gallery yaw $\psi_{\text{gallery}}$ and head orientation) and submits `AudioDsp.SetListenerPose` (`0x040A`).
2. **Automatic per-compartment 3D source positioning:** Whenever a compartment holds an `AudioInputCap` (playback stream), its slot center $(\theta_i, y_i)$ on the cylinder maps directly to 3D meters:
   $$P_i = \bigl(R \sin(\theta_i - \psi_{\text{gallery}}),\; y_i,\; -R \cos(\theta_i - \psi_{\text{gallery}})\bigr)$$
   The Audio Service updates `AudioDsp.SetSpatialSource` (`0x0409`) whenever the compartment moves or the Gallery rotates, so voices, music, or notifications naturally localize to their compartment's spatial position (compartments may explicitly request stereo bypass for music mastering/DAW use when granted permission).
3. **Persona-filter audio coupling:** Toggling a `Persona` **off** in the Persona Picker not only fades out and disables input on that Persona's compartments, it also smoothly ramps their Audio DSP routes to **muted** (`SetRoute(..., muted: 1, ramp_frames: 64)`) unless the user explicitly **pins** a compartment's audio (e.g., background music player).
4. **Off-axis attention audio cue:** When an off-screen compartment triggers an attention glow at the left or right viewport edge, an optional subtle spatialized audio chime (configurable/mutable in Accessibility & System Status) plays at that compartment's azimuth to reinforce directional awareness without stealing focus.

### 7. Canonical Julian Date Timekeeping & Calendar Display

All HermjollOS wall-clock timestamps use **Julian Date** (`julian_day_number: i64` + `day_fraction_ns: u64` since noon UTC) sourced from the capability-gated board `Clock` edge actor (`actorId = 1`, [[Specs/Laeradr/observability-and-io|Laeradr Observability & I/O]]):

- **Pluggable UX calendar projections (`CalendarDisplayKind`):** Underlying timestamps remain strictly Julian Date UTC, while the UX projects them into the user's preferred calendar — starting with **Proleptic Gregorian UTC** (`YYYY-MM-DD HH:MM:SS UTC`), **Decimal Julian Date** (`JD 246xxxx.xxxxx`), and combined display, with extensible slots for additional calendars (e.g., Julian, Hebrew, Hijri, ISO Week) and optional local timezone display offsets.
- **Always-legible UTC readout:** Both the default **`System Status`** compartment and a compact top-left Layer 3 **UTC Clock HUD pill** display the current UTC time; clicking the HUD pill cycles the active calendar projection without stealing keyboard focus.

## Invariants & Verification Criteria

1. **Zero slot overlap & spatial-stability invariant:** For every committed `GalleryState`, no two `Layer 1` slots intersect (`Area(slot_i ∩ slot_j) == 0`), compartments retain their exact sparse `(row, col_index)` positions without auto-packing, any neighbor transiently displaced during a drag snaps back to its exact original slot if the final drop does not impinge on it, and opening a `Notes` companion pane never mutates any neighbor's slot coordinates.
2. **Layer Z-order invariant:** `RealWorldAnchorLayer` (Layer 0) always renders strictly behind `GalleryCylinderLayer` (Layer 1), which renders strictly behind `TransientSheetLayer` (Layer 2) and `ViewportHudLayer` (Layer 3).
3. **Deterministic spatial audio mapping:** Rotating the Gallery by $+90^\circ$ shifts a compartment previously at $\theta = 0^\circ$ (`z = -R, x = 0`) smoothly to the listener's left (`x = -R, z = 0`) in `AudioDsp.SetSpatialSource`.
4. **Negative controls (for `R5-02`):**
   - Dispatching a pointer click while `LayoutTransitionState == Moving` MUST be swallowed by `InputLockGuard` (zero button activations).
   - Placing a compartment at an occupied slot MUST slide neighbors cleanly aside rather than overlapping; attempting to force overlapping coordinates directly via scene API MUST be rejected.
   - Toggling a Persona off while its compartment is playing audio (unpinned) MUST mute that compartment's Audio DSP route within `<= 2` quanta while leaving other Personas' audio unaffected.

## Open Questions

*(All `R5-01 / spatial-model` architectural decisions — `Gallery` terminology, multi-Gallery switching & remote multi-machine attachment with lazy migration, 3–4 row curved 180° sparse persistent non-clumping slots with reversible drag snap-back, edge fade + rotation arrows, non-bumping `TransientSheetLayer` `Notes`/`Log`/`Code`/`History` panes, AR `RealWorldAnchorLayer` behind Gallery, Phone 1-compartment + overview mode, default `System Status` app, and automatic Gallery-to-Audio-DSP spatial binding + Persona-filter mute — were reviewed and accepted by the human architect on 2026-12-09.)*
