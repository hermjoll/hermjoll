---
id: SPEC-UX-RENDERING-PIPELINE
title: 3D Scene Graph, Retained 2D Surface Command Lists, HVGF Typography, and Pure-Software Rendering Pipeline
status: Accepted
date: 2026-12-09
dag_item: R5-01
tags:
  - spec
  - ux
  - rendering
  - typography
  - hvgf
  - scene-graph
---

# 3D Scene Graph, Retained 2D Surface Command Lists, HVGF Typography, and Pure-Software Rendering Pipeline

Related: [[Specs/UX/README|UX Spec Index]] · [[Specs/UX/ux-principles|UX Principles]] · [[Specs/UX/spatial-workspaces|Spatial Workspaces & Gallery]] · [[Specs/UX/interaction-grammar|Interaction Grammar]] · [[Specs/Hardware/display-interface|Display Interface]] · [[Specs/Decisions/bootstrapping-stack|ADR-001]] · [[Specs/Network/content-addressing|Content Addressing]] · [[plan_dag]]

## Goals & Non-Goals

- **100% custom Hermjoll rendering (zero OpenGL / Vulkan / Metal / Direct3D):** Per [[Specs/Decisions/bootstrapping-stack|ADR-001]] and [[Specs/Hardware/display-interface|Display Interface]] (`R3-01`), the entire 3D Gallery compositor, 2D widget renderer, and text rasterizer executes as pure deterministic managed C# (`R5-02`) / Verdandi (`R5-03+`), outputting directly into `DisplayEdgeActor`'s 64-byte-aligned `RGBA8888` `BufferCap` (with `dirty_rect` partial updates) while defining versioned **`SubmitCommandList` Schema v1** (`cmd_schema_version = 1`) for future FPGA/ASIC hardware acceleration.
- **Capability-isolated compartment rendering:** Compartments submit bounded retained 2D draw command lists (`SurfaceCap`)—or optional raw `BufferCap` pixel surfaces for custom 3D/media/AudioTapCap visualizers—and the trusted Gallery Compositor projects and rasterizes them onto the curved 180° cylinder. Compartments never read other compartments' pixels, coordinates, or compositor chrome.
- **Zero-cruft Unicode typography (`HVGF` + MSDF / analytical rasterizer):** Eliminates the TrueType bytecode hinting VM attack surface completely via content-addressed **`HVGF`** (Hermjoll Vector Glyph Format) Merkle objects with v1 support for **Unicode Grapheme Clusters (`UAX #29`)**, **Bidirectional Algorithm (`UAX #9`)**, **Line Breaking (`UAX #14`)**, **Latin diacritics**, and **Arabic contextual shaping**.
- **Predictable `O(n log n)` or better frame scaling:** Frustum culling, per-surface dirty tracking, glyph atlas caching, and bounded draw budgets guarantee `<= 9.0x` work and allocation scaling from `1x -> 8x` scene complexity in `R5-02` Release benchmarks.
- **Non-goals (deferred):** Complex Indic, Korean Hangul Jamo composition, Tibetan/Thai dictionary line-breaking, and variable-font interpolation axes (deferred past v1); PBR raytracing or third-party shader languages.

## Normative Specification

### 1. Retained 3D Scene Graph Architecture

The Gallery Compositor owns a strictly typed, retained 3D scene graph whose hierarchy enforces the four Z-depth layers from [[Specs/UX/spatial-workspaces|Spatial Workspaces]]:

```
WorldRoot
 ├── RealWorldAnchorLayer (Layer 0, AR only; strictly behind Gallery)
 │    └── WorldAnchorNode[] (world_pose_mat4, billboard_mode, SurfaceCap)
 ├── GalleryCylinderLayer (Layer 1; radius R, yaw psi_gallery, row_count 3..4, sparse slots)
 │    └── CompartmentFrameNode[]
 │         ├── CompositorChrome (header, Persona badge, tabs, companion triggers, attention glow)
 │         ├── ContentSurface (SurfaceCap retained 2D cmd list OR optional raw BufferCap)
 │         └── NotificationDrawerSurface (sliding clip within frame bounds)
 ├── TransientSheetLayer (Layer 2; overlays allowed to occlude Layer 1 without bumping slots)
 │    ├── DockedNotesSheetNode[] (beside-parent slide-out Notes panes)
 │    ├── ModalSheetNode[] (Log, Code, History/Undo, ForkMerge, SystemLog)
 │    ├── GuideOverlayNode? (TransientOverlayCap coach-marks; strictly below Attenuation Card & suppressed during VaultUnlock)
 │    ├── CapabilityAttenuationCardNode? (strictly top of Layer 2; non-spoofable)
 │    └── ActiveDragGhostNode?
 └── ViewportHudLayer (Layer 3; screen-space overlay)
      ├── EdgeAttentionBloom (left/right viewport edge glow)
      ├── GalleryRotationArrows (left/right tactile arrows + Gallery switcher)
      ├── StructureOverlayPass (zero-reflow semantic boxes read from layout side-table)
      └── VirtualKeyboardNode? (when visible)
```

- **Curved cylindrical tessellation:** Each `CompartmentFrameNode` on Layer 1 maps its local 2D surface `(0..w, 0..h)` onto a gently curved vertical quad strip (`N_seg = clamp(ceil(angular_span_deg / 6°), 2, 12)` vertical strips) conforming to cylinder radius $R$. This preserves crisp planar-like readability at center while rendering natural 180° curvature with minimal triangle count (`<= 24` triangles per compartment).
- **Frustum culling & edge fade:** Before rasterization, nodes outside the camera frustum are culled in `O(1)` per node; nodes in the edge-fade band (`|theta - psi_gallery| in [75°, 90°]`) receive a smooth cubic alpha attenuation factor (`1.0 -> 0.0`) composited cleanly into the framebuffer.
- **Dirty-rectangle (`dirty_rect`) tracking:** The compositor computes the tight union bounding box of nodes whose scene transform, surface revision, chrome state, or attention-glow animation changed since the previous presented frame, passing `(dirty_x, dirty_y, dirty_w, dirty_h)` to `DisplayEdgeActor.PresentBuffer` (`R3-01` `FEATURE_DIRTY_RECT`).

### 2. Compartment Surface Protocol (`SurfaceCap` 2D Command Lists + Raw `BufferCap`)

Compartments render through one of two capability-scoped paths—both strictly bounded by the compositor's `DisplayRegion` caveat (`R4-01 / cap-model`):

#### 2.1 Primary Path: Retained 2D Draw Command List (`SurfaceCap`)

A compartment builds a compact, deterministic little-endian binary command buffer (`SurfaceCommandList`, capped at `max_commands_per_surface`, default `8,192` commands / `256 KiB`) and commits it atomically (`SubmitSurfaceCommands(surface_cap, revision, cmd_bytes)`). The compositor validates bounds/nesting and caches the rasterized surface texture until `revision` changes:

| Opcode (`u16`) | Command | Parameters | Purpose |
|---|---|---|---|
| `0x0001` | `ClipPush` | `(x, y, w, h: f32)` | Pushes axis-aligned clip rect intersected with current clip (max nesting depth `16`; enables transient internal menus/tooltips). |
| `0x0002` | `ClipPop` | *(none)* | Pops clip stack (mismatched push/pop fails validation with `ERR(ContractViolation)`). |
| `0x0003` | `FillRect` | `(x, y, w, h, radius: f32, rgba: u32)` | Crisp solid rounded/sharp rectangle fill. |
| `0x0004` | `NineSliceTactile` | `(x, y, w, h: f32, style_token: u16, state_flags: u16 [Normal/Hover/Pressed/Disabled/Focused])` | Renders theme-consistent anti-flat tactile surfaces (buttons, tabs, recessed wells, frames) from the active `ThemeTokenSet`, ensuring automatic High-Contrast adaptation! |
| `0x0005` | `StrokeLine` | `(x1, y1, x2, y2, thickness: f32, rgba: u32)` | Hairline & thread connectors (Netscape-3 threaded Journal lines, dividers). |
| `0x0006` | `DrawPolyline` | `(point_count: u16, thickness: f32, rgba: u32, pts[point_count]: 2×f32)` | Waveforms, audio scopes, sparklines, and smooth curves. |
| `0x0007` | `BlitImage` | `(dst_x, dst_y, dst_w, dst_h: f32, image_hash: ContentHash32, src_rect, tint_rgba: u32)` | Draws a content-addressed `RGBA8888` image/icon block (`R3-02`). |
| `0x0008` | `DrawGlyphRun` | `(font_hash: ContentHash32, origin_x, origin_y, size_px: f32, rgba: u32, flags: u16, glyph_count: u16, glyphs[(glyph_id: u32, dx: f32, dy: f32)])` | Draws pre-shaped `HVGF` glyph run using MSDF / analytical coverage atlas; scales cleanly with global accessibility text scale! |
| `0x0009` | `StructureOverlayBox` | `(x, y, w, h: f32, node_kind: u16, depth: u8, label_utf8[<=32])` | Declares a semantic document bounding box in the layout side-table. Ignored during normal draw; painted **only** when `StructureOverlay` is active, guaranteeing mathematically **0 px** text reflow! |
| `0x000A` | `SetAttentionHint` | `(urgency: u8 [0=None, 1=Ambient, 2=ActionRequired], glow_rgba_override: u32)` | Requests compositor border + viewport-edge bloomy attention glow (never steals focus). |

#### 2.2 Secondary Path: Direct `BufferCap` Pixel Surface (Optional)

Compartments requiring arbitrary custom pixel output (video playback, custom 3D model viewers, live `AudioTapCap` spectrograms) may request a `PixelSurfaceCap` backed by a 64-byte-aligned `RGBA8888` `BufferCap`. The compositor composites that `BufferCap` strictly inside the compartment's clipped Content Well, still surrounded by unspoofable Compositor Chrome.

#### 2.3 Networked Display over FLIP (`R3-02`)

Both surface paths work transparently across machines when attaching to a remote Gallery ([[Specs/UX/spatial-workspaces|Spatial Workspaces]] §5.1):

- **Retained `SurfaceCap` over FLIP:** Remote compartments transmit only compact binary `SurfaceCommandList` revision diffs over authenticated FLIP `ActorSend` messages; `HVGF` font hashes and `BlitImage` `ContentHash32` references resolve directly from the viewing machine's local `T0`–`T3` cache, keeping bandwidth minimal while the local compositor renders 3D projection, smooth animations, and AR head tracking at full native refresh rate.
- **Remote `PixelSurfaceCap`:** Over a network session, pixel-surface compartments transmit bandwidth-throttled dirty-tile deltas (or trigger lazy local compartment migration unless `@pin`-anchored to remote hardware).
- **In-transit migration state:** While a compartment is migrating between machines, the compositor holds its last committed `SurfaceCommandList` / texture revision, applies a subtle **dimming tint + transit badge** in Compositor Chrome, and resumes live updates seamlessly once the migrated actor attaches locally.

### 3. Display `SubmitCommandList` Schema v1 (`R3-01` Hardware Acceleration Hook)

To fulfill the reserved `0x0106 SubmitCommandList` hook in [[Specs/Hardware/display-interface|Display Interface]] (`FEATURE_COMMAND_LIST`, `cmd_schema_version = 1`):

- **Binary container header (`32 B`, little-endian):** `magic = "H3DC"` (`u32`), `schema_version = 1` (`u32`), `target_width` (`u32`), `target_height` (`u32`), `clear_rgba` (`u32`), `cmd_count` (`u32`), `dirty_rect` (`u16 × 4`).
- **Low-level 3D rasterizer primitives (`H3DC` v1):**
  - `0x01` `SetViewportScissor(x, y, w, h)`
  - `0x02` `ClearColorDepth(rgba, depth_f32)`
  - `0x03` `DrawTexturedTriangles(vertex_offset, vertex_count, index_offset, index_count, texture_buffer_id, blend_mode, alpha_mul_f32)` — perspective-correct `u, v`, bilinear texture sampling, z-buffer test, straight-alpha over compositing
  - `0x04` `DrawMsdfGlyphQuads(quad_offset, quad_count, atlas_buffer_id, px_range_f32, rgba)` — median-of-three MSDF signed distance evaluation (`smoothstep` anti-aliasing for razor-sharp 3D-angled text!)
  - `0x05` `DrawBloomGlowQuad(rect, corner_radius, glow_radius, glow_rgba)` — fast separable/analytical rounded-rect signed-distance soft bloom glow for compartment borders and viewport edges
- **Bit-exact software & future FPGA parity:** In `R5-02`, the pure managed software rasterizer executes `H3DC` v1 directly into `DisplayEdgeActor`'s `RGBA8888` `BufferCap` (calling `PresentBuffer`). On future FPGA/ASIC displays advertising `FEATURE_COMMAND_LIST` with `cmd_schema_version >= 1`, the exact same `H3DC` buffer can be handed straight to `Display.SubmitCommandList` without changing a single line of compositor scene-graph code!

### 4. Typography: `HVGF` (Hermjoll Vector Glyph Format) & v1 Unicode Pipeline

Per `R5-01` decisions, Hermjoll rejects legacy TrueType bytecode hinting VMs (`fpgm`/`prep`/`glyf` instructions) completely:

#### 4.1 `HVGF` Immutable Content-Addressed Font Container (`"HVGF"`)

An offline / import font compiler converts open-source typefaces (e.g., Inter, IBM Plex, Noto Sans / Noto Naskh Arabic) into an immutable content-addressed Merkle block (`R3-02`) containing **strictly**:

1. **Header (`40 B`):** `magic = "HVGF"`, `version = 1`, `units_per_em: u16`, `ascender: i16`, `descender: i16`, `line_gap: i16`, `glyph_count: u32`, `cmap_entries: u32`, `shaping_rules_count: u32`, `msdf_atlas_width/height/px_range` (optional pre-baked MSDF atlas).
2. **Codepoint Map (`cmap`):** Sorted `(codepoint: u32 -> glyph_id: u32)` binary-search table (`O(log G)` lookup, zero legacy platform encoding tables).
3. **Pure Vector Contours:** Per-glyph advance width, side bearings, bounding box, and pure quadratic/cubic Bezier contour segments (`MoveTo`, `LineTo`, `QuadTo`, `CubicTo`, `Close`)—**zero executable bytecode**!
4. **Minimal Declarative Shaping Tables (v1 Scope):**
   - **Diacritic / Mark Attachment Anchors** (base anchor + mark anchor `(dx, dy)` for combining Latin diacritics and Arabic harakat).
   - **Arabic Joining & Contextual Forms Table** (`Isolated`, `Initial`, `Medial`, `Final` glyph substitutions + mandatory `Lam-Alef` ligatures).
5. **Pre-baked or On-Demand MSDF Atlas:** Multi-channel Signed Distance Field (`RGB8` `32×32` or `48×48` per glyph tile in a bounded LRU atlas cache) + analytical coverage fallback for ultra-large display sizes, delivering crisp, subpixel-smooth text even on rotated 3D cylindrical quads!

#### 4.2 Normative v1 Unicode Text Layout Pipeline

Every text run in HermjollOS executes a deterministic, pure-function 5-stage pipeline:

1. **Grapheme Cluster Segmentation (`UAX #29`):** Guarantees cursor movement, selection, and backspace operate strictly on user-perceived extended grapheme clusters (combining Latin accents, Arabic marks, emoji sequences never split mid-cluster).
2. **Bidirectional Reordering (`UAX #9`):** Full Unicode Bidi algorithm (`L`, `R`, `AL`, `EN`, `AN`, `NSM`, paired brackets, explicit isolates `LRI`/`RLI`/`FSI`/`PDI`) supporting seamless mixed Left-to-Right (Latin) and Right-to-Left (Arabic) paragraphs and UI chrome.
3. **v1 Script Shaping:**
   - **Latin & Diacritics:** Canonical mark attachment (`NFC`/combining mark anchor positioning) and basic kerning pairs.
   - **Arabic Contextual Shaping:** Unicode Arabic joining classes (`R`, `D`, `C`, `U`, `T`) selecting `Isolated` / `Initial` / `Medial` / `Final` forms + `Lam-Alef` ligatures + mark positioning.
   - *Explicitly deferred to v2:* Indic Brahmic reordering/conjuncts, Korean Hangul Jamo composition, and dictionary-based Southeast Asian line breaking (these render via graceful tofu/fallback glyph metrics in v1 without crashing).
4. **Line Breaking (`UAX #14`):** Deterministic greedy/balanced line wrapping respecting hard breaks, soft hyphens, and non-breaking spaces.
5. **Glyph Run + Structure Side-Table Emission:** Emits both `DrawGlyphRun` commands and exact semantic `StructureOverlayBox` bounds in a single pass—ensuring `StructureOverlay` toggle requires zero re-layout.

### 5. Determinism, Performance & Scaling Discipline (`R5-02`)

- **Bit-identical cross-grid rendering:** All scene math (`float` deterministic transforms), `H3DC` triangle rasterization (top-left fill rule, fixed-point 28.4 subpixel edge functions), MSDF evaluation, and `HVGF` shaping produce bit-identical `RGBA8888` framebuffer SHA-256 hashes across headless tests, Avalonia `WriteableBitmap` viewport, and `1x1` vs. `4x4` simulated chip grids.
- **Zero per-frame LOH allocations:** Compositor vertex/index scratch buffers, z-buffer tiles, and `H3DC` command buffers use pooled/reusable slabs (`<= 64 KiB` or pre-allocated fixed viewport buffers in `Prepare`) so `R5-02` `1x -> 8x` Release scaling benchmarks stay strictly `<= 9.0x` for work and allocations.
- **Target interactive budgets (`R5-02`):** `1280×720` `RGBA8888` full-Gallery software composite in `<= 16 ms` (`>= 60 Hz`) for typical 6–12 compartment Galleries, with `dirty_rect` partial redraws completing in `< 3 ms`.

## Invariants & Verification Criteria

1. **Zero host GPU API dependency:** `os/ux-shell/` (`R5-02`) has zero references to OpenGL, Vulkan, Metal, Direct3D, or native OS font engines (no FreeType/DirectWrite/CoreText in the core renderer).
2. **Strict command-list confinement & validation:** Malformed `SurfaceCommandList` payloads (unbalanced `ClipPush`/`ClipPop`, out-of-range opcodes, excessive command counts, `NaN` coordinates) fail cleanly with `ERR(ContractViolation)` / `ERR(InvalidArgument)` without affecting other compartments or crashing the compositor.
3. **Zero-reflow structure overlay parity:** Rendering a document with `StructureOverlay = false` vs. `StructureOverlay = true` preserves identical glyph `(x, y)` origins across every `DrawGlyphRun` (verified programmatically in `R5-02`).
4. **v1 Bidi & Arabic shaping conformance:** Rendering mixed Latin + combining diacritics (`e` + U+0301) and Arabic words (including `Lam-Alef` ligature and RTL-in-LTR embedding) produces exact expected visual glyph order, cluster boundaries, and non-empty MSDF pixels.
5. **Negative controls (for `R5-02`):**
   - Submitting a `SurfaceCommandList` with an unclosed `ClipPush` or `NaN` vertex/rect coordinates MUST be rejected with `ERR(ContractViolation)` / `ERR(InvalidArgument)` leaving the previous valid frame intact.
   - Attempting to draw outside a compartment's `SurfaceCap` bounds MUST be hard-clipped to `[0..w, 0..h]` (zero pixels altered in Compositor Chrome or neighboring compartments).
   - Passing a corrupted or truncated `HVGF` font header (bad magic, invalid contour index, out-of-bounds `cmap`) MUST fail safely with `ERR(InvalidArgument)` without crashing or reading out of bounds.

## Open Questions

*(All `R5-01 / render-spec` architectural decisions — retained 2D `SurfaceCap` command lists + optional raw `BufferCap` surface + networked FLIP display projected by the trusted compositor onto the 180° Gallery cylinder, pure managed `RGBA8888` rasterizer + versioned `H3DC` v1 `SubmitCommandList` hardware hook, and `HVGF` + MSDF/analytical typography with v1 `UAX #29`/`UAX #9`/`UAX #14`, Latin diacritics, and Arabic shaping while deferring Indic/Korean — were reviewed and accepted by the human architect on 2026-12-09.)*
