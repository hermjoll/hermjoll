---
id: SPEC-UX-INTERACTION-GRAMMAR
title: Multi-Modal 3D Interaction Grammar, Zero-Reflow Structure Overlay, Typed Drag-and-Drop, and Accessibility
status: Accepted
date: 2026-12-09
dag_item: R5-01
tags:
  - spec
  - ux
  - interaction
  - accessibility
  - drag-and-drop
---

# Multi-Modal 3D Interaction Grammar, Zero-Reflow Structure Overlay, Typed Drag-and-Drop, and Accessibility

Related: [[Specs/UX/README|UX Spec Index]] · [[Specs/UX/ux-principles|UX Principles]] · [[Specs/UX/spatial-workspaces|Spatial Workspaces & Gallery]] · [[Specs/UX/capability-and-identity-ux|Capability & Identity UX]] · [[Specs/UX/rendering-pipeline|Rendering Pipeline & HVGF]] · [[Specs/Hardware/input-and-sensors|Input & Sensors]] · [[plan_dag]]

## Goals & Non-Goals

- **One unified spatial hit-testing & command grammar:** Physical mouse/keyboard, touchscreen gestures, and AR finger/eye raycast pointers all resolve through one deterministic ray-intersection pipeline (`InputRouter`) into identical semantic UI actions.
- **Zero-reflow WYSIWYG composition with on-demand structure inspection:** Document and code editors present clean WYSIWYG by default, while toggling the **Semantic Structure Overlay** paints bounding boxes and semantic tags strictly over already-computed glyph geometry with **mathematically guaranteed `0 px` text movement**.
- **Maximum intertwingularity with capability safety:** Direct cross-compartment **typed drag-and-drop** and the searchable **Multi-Item Clipboard** let users compose arbitrary workflows (e.g., dragging an article's capability card onto a Persona in `Contacts` to send a message) through a **compositor-brokered two-phase drag protocol** that prevents hover-based capability theft.
- **First-class accessibility & keyboard-first navigation:** Full spatial navigation, scalable typography, high-contrast palettes, and reduced motion (preserving `InputLockGuard` safety) are built into the core input router rather than bolted on later.
- **Non-goals (deferred):** Voice dictation and speech recognition (deferred past v1); custom game-controller remapping layers.

## Normative Specification

### 1. Unified Multi-Modal Input Routing (`InputRouter`)

All raw input events arrive from `R3-01` / `R3-03` edge-tile actors (`KeyboardEdgeActor`, `PointerEdgeActor`, `ImuEdgeActor`) and pass through the compositor's trusted **`InputRouter`**:

1. **Pointer Ray Construction:**
   - *Desktop / Touch:* Screen-space `(x, y)` unprojects through the active Gallery camera into a 3D world ray $r(t) = O + t \cdot D$.
   - *AR Pass-Through:* Finger-pointing vector (preferred) or eye-gaze ray combines with `ImuEdgeActor` head pose into the same 3D world ray $r(t)$.
2. **Strict Layer-Priority Hit-Testing:** `InputRouter` intersects $r(t)$ against active geometry in strict front-to-back order:
   1. `ViewportHudLayer` (Layer 3 — virtual keyboard, rotation arrows, Gallery switcher, Structure toggle)
   2. `TransientSheetLayer` (Layer 2 — Attenuation Card, drag ghost cancel, active `Log`/`Code`/`History` modal sheets)
   3. `GalleryCylinderLayer` (Layer 1 — visible compartments whose owning `Persona` is **enabled** in the Persona Picker; faded/filtered-out Persona compartments are **strictly non-interactive** and skipped!)
   4. `RealWorldAnchorLayer` (Layer 0 — AR world-tracked labels/Notes when unobstructed)
3. **Local Surface Coordinate Mapping:** A hit on a compartment or modal sheet maps the 3D intersection onto local 2D surface coordinates `(u, v)` in pixels and dispatches **only** to that compartment's capability-scoped input sink—never leaking coordinates or pointer traces to unrelated compartments.

### 2. Focus Management & `InputLockGuard` State Machine

- **Explicit focus transfer only:** Keyboard focus (`FocusedTarget`) changes **only** on an explicit user action: pointer click/tap on an enabled compartment/sheet, deliberate keyboard spatial focus command, or closing the currently focused modal sheet (which restores focus to its parent compartment).
- **Zero focus stealing:** Background compartment creation, Notification Drawer slide-open, `ConfirmAboveMicrounits` prompts, `ForkConflict` alerts, and hardware hot-plug events NEVER modify `FocusedTarget`.
- **`InputLockGuard` states:**
  - `Idle`: Normal pointer hover, press, drag, and click dispatch.
  - `Moving` (entered whenever any Gallery slot starts animating, rotating via arrow jump, or reflowing from a compartment drag/resize): **All pointer press/click/tap dispatches are suppressed** (keyboard typing into the already-focused text field continues undisturbed!).
  - `SettleGuard`: Upon geometry reaching its final coordinates, `InputLockGuard` holds pointer-click suppression for a brief configurable settle window (`40 ms` minimum, preserved even under Reduced Motion) before returning to `Idle`.

### 3. Text Input Model

- **Supported v1 text input methods:**
  1. **Physical keyboard** (`KeyboardEdgeActor` USB HID Usage IDs + modifiers + UTF-8 codepoints, on desktop, paired mobile, or paired AR).
  2. **Virtual curved keyboard** rendered in `ViewportHudLayer` (Layer 3) for AR raycast/pinch typing, touchscreens, and accessibility pointer-only operation, emitting the exact same logical text/key events into `FocusedTarget`.
- **Voice dictation:** Explicitly deferred past v1 (reserved as a future Audio DSP capture + Verdandi transcription actor emitting keyboard/text input capabilities).

### 4. WYSIWYG Composition, Dual Semantic Layout Modes & Zero-Reflow Structure Overlay

Every structured document, Journal entry, and interactive publication operates over one typed semantic tree (`Heading(level)`, `Paragraph`, `List(ordered)`, `Quote`, `CodeBlock(lang)`, `LiveCodeBlock(actor_ref)`, `CapLink(descriptor)`, `AnnotationAnchor`, `Figure`, `InlineEmphasis`) supporting **two first-class layout modes**:

1. **Scrolling Box-Flow Mode (Web-Style Continuity):** Continuous vertical/horizontal box-based flow suited to Journal threads, long-form articles, notes, and fluid multi-device reading across Desktop, AR, and Phone.
2. **Master-Page Frame-Flow Mode (FrameMaker-Style Paginated Publishing):** Named **Master Pages** defining reusable page templates with linked **Content Frames** (multi-column spreads, marginalia frames, running headers/footers, anchored figure boxes) through which the semantic content stream flows automatically as the reader turns pages.

#### 4.1 Sane Declarative Style System (Anti-CSS)

Both layout modes share one clean, deterministic **Semantic Style System** explicitly designed to avoid CSS's global selector-specificity wars, `!important` overrides, and fragile cascade interactions:

- **Named Style Catalogs with Single-Parent Inheritance:** Every semantic node binds directly to a typed style (`ParagraphStyle`, `CharacterStyle`, `FrameStyle`, `MasterPageStyle`, `TableStyle`) using explicit single-parent inheritance (e.g., `Body -> BlockQuote -> Epigraph`) plus inspectable local overrides—zero implicit selector precedence guessing.
- **Orthogonal Layout Primitives:** Composable `Stack(vertical|horizontal)`, `Grid`, `FlowFrame(next_frame_id)`, and `PinnedMargin` rules with explicit spacing/alignment tokens.
- **Direct Malleability via the Structure Overlay:** In addition to inspecting bounding boxes and semantic tags, activating the **Semantic Structure Overlay** allows users to directly select any semantic box, linked page frame, or style pill to reassign its named style, adjust frame links, or inspect its exact single-parent style inheritance chain in-place.

#### 4.2 Zero-Reflow Structure Overlay Trigger & Guarantee

- **Trigger (unified across all devices):**
  - **All modes (Desktop, AR, Phone):** Dedicated tactile **"Structure"** toggle button in the editor/composition toolbar (and HUD).
  - **Desktop shortcut:** Holding **`Alt`** momentarily enables the overlay while held and releases it cleanly on key-up (toggling the button latches it on/off).
- **Zero-Reflow Mathematical Guarantee:**
  - During normal layout (in both Scrolling Box-Flow and Master-Page Frame-Flow modes), the typography and box engine (`HVGF`, [[Specs/UX/rendering-pipeline|Rendering Pipeline]]) records exact screen-space bounding boxes `(rect, node_kind, style_name, frame_link_id, link_target_summary)` for every semantic node and frame as a side-table alongside its glyph runs.
  - When **Structure Overlay** is active, the compositor paints translucent bounding outlines, hairline nesting/frame-flow connectors, and compact floating corner tag pills in an overlay pass **strictly on top of the unchanged glyph buffer**.
  - **Invariant:** Toggling Structure Overlay on or off MUST NOT re-run line breaking or shift any glyph position by even `1` sub-pixel (`delta_x == 0 && delta_y == 0` for every glyph); layout updates only if the user explicitly edits a style or frame link while inspecting.

### 5. Journal / Hypertext Mesh Tabbed Navigation & Live Code Safety Flow

1. **Tabbed Journal / Hypertext Mesh Navigation:**
   - Every Journal / Hypertext Mesh viewer displays a tactile **browser-style tab strip** in its header.
   - Activating a `CapLink` inside an entry supports three explicit targets:
     - **Primary click / tap:** Open linked object **in-place** in the current tab (recording Back/Forward navigation history within the tab).
     - **Middle-click / `Ctrl+Click` / context action *"Open in New Tab"*:** Open in a **new tab** inside the same compartment without disturbing the current tab.
     - **`Shift+Click` / context action *"Open in New Compartment"* / drag link to a Gallery slot:** Instantiate a **new compartment viewer** in an adjacent Gallery slot (triggering `InputLockGuard` during slot slide-aside).
2. **Live `Code` Browser, Forking, Document Code & Debugging (see [[Specs/UX/live-coding-and-debugging|Live Coding & Debugging Spec]]):**
   - Opening **`Code`** pops up a transient modal sheet with a Smalltalk-style Package/Struct/Method browser separating **Viewer Code** (compartment code sourced from `Directory`, forkable locally with CoW Preview, explicit **`Commit`** / **`Rollback`**, and capability-gated upstream **Pull Requests**) from sandboxed **Document Code** (live tweakable/animated diagrams embedded inside documents), with unified `FreezeForDebug` live debugging and orthogonal-persistence Undo across both scopes.

### 6. Compositor-Brokered Two-Phase Typed Drag-and-Drop ("Maximum Intertwingularity")

Direct spatial drag-and-drop works seamlessly across non-overlapping compartments alongside the searchable **Multi-Item Clipboard**, while upholding strict capability confinement:

#### 6.1 Two-Phase Security Protocol

1. **Phase 1 — Hover (`DragOffer` metadata only):**
   - When the user drags an item or capability card out of source compartment `S`, `S` hands the compositor a `DragPayload(type_tag, preview_label, icon_hint, opaque_payload_or_cap_ref)`.
   - As the pointer traverses intermediate compartments `T_1, T_2, ...`, the compositor sends each hovered compartment **ONLY** `(type_tag: DragTypeTag, preview_metadata)`—**never** the capability token or private data!
   - Target `T` replies with `DropProbeResult(accepted: bool, action_label: string)` (e.g., *"Send Message with Attached Link"*, *"Add to Notes"*, *"Route Audio Stream"*) so the compositor highlights valid drop zones and renders the action label beside the drag ghost.
2. **Phase 2 — Drop (`DropAccept` + Attenuation Confirmation):**
   - Only when the user explicitly releases on an accepting target `T` does the compositor complete the transfer:
     - For **plain value drops** (`hermjoll/text`, `hermjoll/query-filter`), the value is delivered directly to `T`.
     - For **any capability drop** (`hermjoll/cap-ref`, `hermjoll/object-ref`, `hermjoll/audio-stream`, etc.), the compositor first presents the **Capability Attenuation Card** ([[Specs/UX/capability-and-identity-ux|Capability & Identity UX]]) so the user confirms/narrows permissions and `Membrane` revocability before the attenuated `OsCap` is minted into `T`'s capability table!
     - Dragging an item onto empty Gallery space or a slot seam opens a new viewer compartment (or prompts owning Persona if instantiating a fresh object).

#### 6.2 Standard Typed Drop-Semantics Matrix (`DragTypeTag`)

HermjollOS defines an extensible core ontology of typed drag tokens (`DragTypeTag`) so everyday entities, structured data, code, media, and capabilities compose naturally across any compartments:

| Dragged Item (`DragTypeTag`) | Drop Target | Default Semantic Action |
|---|---|---|
| `hermjoll/cap-ref` (Article / Object link) | `Persona` card in **`Contacts`** | Opens a private Journal ("Email") draft addressed to that `Persona` with the attenuated capability pre-attached (after Attenuation Card confirmation). |
| `hermjoll/cap-ref` | **`Journal` entry / `Notes` / `Clipboard` / Gallery slot** | Inserts `CapLink` (requires `Linkable`), attaches cross-reference note, saves to searchable clipboard, or opens a live viewer in that Gallery slot. |
| `hermjoll/persona-card` | **`Journal` Channel / Compartment header** | Invites `Persona` to Channel (`CommentCap` via Attenuation Card) or prompts to share/delegate an attenuated capability for that compartment. |
| `hermjoll/physical-address` | **`Map` / AR World Anchor / `Contacts` / `Calendar` Event** | Navigates/pins location on map or AR layer, adds/updates a Persona's postal address in `Contacts`, or sets an event's venue. |
| `hermjoll/geo-coord` | **`Map` / `RealWorldAnchorLayer` (AR) / `Contacts` Persona** | Pins an AR spatial note at that world coordinate, centers map, or sends a *"Meet here"* location link. |
| `hermjoll/phone-number` | **Telephony Bridge / `Contacts` / `Journal` or `Notes`** | Initiates a voice/SMS call via an external bridge service, saves to a Persona card, or inserts a clickable dialable link. |
| `hermjoll/calendar-event` / `hermjoll/time-range` | **`Calendar` / `Contacts` Persona / Metadata Filter bar** | Schedules the event, sends an invitation to that Persona, or filters any list to items created/modified within that time range. |
| `hermjoll/text` / `hermjoll/doc-fragment` | **Document / `Notes` / `Journal` / Metadata Search bar** | Inserts structured semantic subtree (preserving styles & embedded live code) at the drop caret, or populates a list's live search query. |
| `hermjoll/style-token` | **Document / Structure Overlay box / Master Page** | Applies the named `ParagraphStyle`, `CharacterStyle`, or `FrameStyle` directly to the dropped semantic target. |
| `hermjoll/code-patch` / `hermjoll/ast-ref` | **`Code` Browser / `Contacts` Persona / Document editor** | Imports or merges Verdandi code, opens an upstream **Pull Request** addressed to that Persona, or embeds a live interactive `LiveCodeBlock` widget into the document. |
| `hermjoll/query-filter` | **Metadata bar / Gallery slot seam** | Applies the saved BeOS-style metadata filter predicate to that list, or spawns a live Dynamic Query compartment in that Gallery slot. |
| `hermjoll/image` / `hermjoll/media-clip` | **Document / `Journal` / Audio Mixer / Gallery slot** | Embeds content-addressed media inline, loads an audio track into a DAW/player, or opens a dedicated media viewer. |
| `hermjoll/audio-stream` | **`System Status` / Audio Visualizer / DAW** | Requests a read-only `AudioTapCap` (via Attenuation Card) to inspect, visualize, record, or route that audio stream. |
| `hermjoll/payment-quote` / `hermjoll/budget-cap` | **`Contacts` Persona / Compartment header** | Initiates an `EnergyCredit` (`μJ`) payment/tip (via Attenuation Card) or funds a compartment's compute/storage quota. |

### 7. Attention Glow & Accessibility Modes

1. **Attention & Off-Axis Glow:**
   - When any compartment opens its Notification Drawer or signals attention without holding focus, the compositor illuminates a soft **bloomy glow** around that compartment's border.
   - If the compartment lies outside the currently visible 180° viewport (`|theta - psi_gallery| > visible_half_fov`), the compositor paints a matching directional **bloomy glow along the nearest left or right viewport edge** (next to that side's rotation arrow) so the user immediately knows which way to rotate without ever losing keyboard focus.
2. **Normative Accessibility Modes (persisted per user profile):**
   - **Full Keyboard Spatial Navigation:** `Super+Left/Right/Up/Down` moves focus across Gallery slots (auto-rotating the Gallery smoothly as needed); `Super+Shift+Left/Right/Up/Down` moves the focused compartment across slots; `Super+G` opens Gallery switcher; `Super+P` focuses Persona Picker; `Super+L/K/H/N` toggles `Log`/`Code`/`History`/`Notes`; `Esc` dismisses modal sheets or active drag.
   - **Scalable Typography:** Continuous global text scale factor `0.75x .. 2.50x` (`HVGF` vector/MSDF glyphs stay razor-sharp at every scale without bitmap blur).
   - **High-Contrast Mode:** Switches `ThemeTokenSet` to high-contrast borders, strengthened tactile bevel edges, and WCAG AAA text contrast (`>= 7:1`).
   - **Reduced Motion:** Replaces animated slot slides and smooth yaw rotation with crisp instant snaps, **while strictly preserving** `InputLockGuard`'s `40 ms` post-change click-suppression guard so users still never mis-click moving controls.

## Invariants & Verification Criteria

1. **Hover zero-leakage invariant:** Hovering a capability drag over compartment `X` and dropping on compartment `Y` (or cancelling via `Esc`) MUST grant **zero** capabilities or opaque tokens to `X`.
2. **Zero-reflow overlay invariant:** Computing laid-out glyph bounding boxes with `StructureOverlay = false` vs. `StructureOverlay = true` MUST yield bit-identical `(x, y)` coordinates for every single glyph run.
3. **Filtered-Persona non-interactivity:** Any pointer hit or keyboard shortcut targeting a compartment whose owning `Persona` is toggled off MUST be ignored (`InputRouter` delivers `0` events to it).
4. **Negative controls (for `R5-02`):**
   - Releasing a capability drag onto a target without confirming the Attenuation Card (cancelling it) MUST transfer `0` capabilities to the target.
   - Attempting to drag a non-`Linkable` (non-`Attenuate`) capability into a public Journal MUST be rejected with a clear user-visible reason before emitting any `DragOffer` or `CapLink`.
   - Clicking a compartment button within `InputLockGuard` (`Moving` or `SettleGuard`) MUST produce zero click events.

## Open Questions

*(All `R5-01 / input-interaction` architectural decisions — dual scrolling/FrameMaker semantic layouts with single-parent styles malleable via tactile Structure toggle + desktop `Alt`, physical + virtual curved keyboard with voice deferred, tabbed Journal/Mesh links, compositor-brokered two-phase typed drag-and-drop with rich `DragTypeTag` ontology and Attenuation Card confirmation, bloomy attention glow, and full accessibility modes — were reviewed and accepted by the human architect on 2026-12-09.)*
