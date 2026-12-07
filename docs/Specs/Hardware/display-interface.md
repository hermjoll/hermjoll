---
id: SPEC-HARDWARE-DISPLAY
title: Custom Display & Framebuffer Edge-Tile Interface
status: Accepted
date: 2026-12-06
dag_item: R3-01
tags:
  - spec
  - hardware
  - display
  - framebuffer
---

# Custom Display & Framebuffer Edge-Tile Interface

Related: [[Specs/Hardware/README|Hardware Spec Index]] · [[Specs/Hardware/io-capability-model|I/O Capability Model]] · [[Specs/Decisions/bootstrapping-stack|ADR-001]] · [[Specs/Laeradr/observability-and-io|Laeradr Edge-Tile I/O]] · [[plan_dag]]

## Goals & Non-Goals

- **Zero host GPU API lock-in:** Per [[Specs/Decisions/bootstrapping-stack|ADR-001]], Hermjoll's 3D rendering is custom to Hermjoll — no OpenGL, Vulkan, Direct3D, or Metal interfaces exist anywhere in the display contract. Every display edge tile accepts raw managed pixel framebuffers (`BufferCap`) and outputs directly to an Avalonia `WriteableBitmap` viewport (`R3-03`) or a physical scanout engine on FPGA/ASIC.
- **Tear-free & low-latency presentation via linear ownership:** Double- and triple-buffering arise naturally from moving linear `BufferCap` handles into `Present` and receiving them back via `Later[BufferCap]` when scanout completes (or immediately when superseded in `Mailbox` mode) — eliminating tearing and CPU/display races without locks or cache coherence.
- **Future-ready without premature lock-in:** Reserves a feature-flagged `SubmitCommandList` extension hook and optional `RGBA16F` linear HDR pixel format so Hermjoll's custom 3D rasterizer (`R5-01`) can accelerate identically on host C# or FPGA silicon without breaking v1 display drivers.
- **Non-goals (deferred):** 3D scene graphs, typography, spatial workspace compositing, and custom rasterizer command opcodes belong to `R5-01` (`docs/Specs/UX/`); multi-compartment surface attenuation belongs to `R4-01`.

## Design Decisions & Rationale

| Topic | Decision | Rationale |
|---|---|---|
| **Pixel formats** | **Canonical `RGBA8888` (sRGB, 4 bytes/pixel, 64-byte-aligned row stride)** mandatory in v1; optional feature-flagged **`RGBA16F` (linear HDR, 8 bytes/pixel)** for future displays. | Matches Avalonia `WriteableBitmap` (`Rgba8888`) with zero swizzle overhead and aligns every scanline cleanly to Laeradr's 64-byte `CHUNK` / `EXT_MEM` burst boundary while leaving a clean HDR path. |
| **Mode setting & dynamic resize** | Queryable mode list (`GetCapabilities` / `ListModes`) + `SetMode` (`Admin`) + asynchronous **`ModeChanged` / `MonitorConnected` / `MonitorDisconnected`** events on the display's `Subscribe` stream. Default simulator mode: `1280x720 @ 60 Hz` (`RGBA8888`). | Supports fixed physical monitor modes on FPGA/ASIC *and* dynamic desktop window resizing in the cross-platform Avalonia workbench (`R3-03`) cleanly under one event contract. |
| **Presentation & timing** | Two explicit presentation modes: **`VSync`** (tear-free, completes `Later[BufferCap]` on VBlank) and **`Mailbox`** (latest-frame-wins, immediately returns superseded pending buffer's `BufferCap`), plus optional **`dirty_rect`** partial-update hint and credit-gated **`VSync` event stream** carrying `frame_seq` and board `Clock` timestamp. | Gives smooth 60+ Hz interactive 3D rendering (`Mailbox`) and strict tear-free / power-efficient pacing (`VSync`), while partial `dirty_rect` lets Avalonia (`R3-03`) avoid copying unchanged regions. |
| **Custom 3D rasterizer hook** | Mandatory raw `BufferCap` scanout (`PresentBuffer`) + **reserved feature-flagged `SubmitCommandList` command** (`FEATURE_COMMAND_LIST`, `cmd_schema_version`) whose opcode schema is owned by `R5-01`. | Honors `ADR-001`'s performance mitigation (running the exact same custom Hermjoll rasterizer in Laeradr or accelerated host C#/FPGA) without prematurely freezing `R5-01`'s 3D primitives during Ring `R3`. |

## Normative Specification

### 1. Device Identity & Feature Flags (`DeviceKind = 0x0002`)

Each physical display output or simulated Avalonia viewport registers in `DeviceDirectory` (`actorId = 0`) with `device_kind = 0x0002` (`Display`).

#### `DeviceDescriptor.flags` (Bitmask)

| Bit | Flag | Meaning |
|---|---|---|
| `0` (`0x0001`) | `FEATURE_DIRTY_RECT` | Display honors `dirty_rect` sub-region updates in `PresentBuffer` (always safe to pass; ignored if unset). |
| `1` (`0x0002`) | `FEATURE_MAILBOX` | Display supports `PresentMode.Mailbox` latest-frame-wins presentation. |
| `2` (`0x0004`) | `FEATURE_HDR_RGBA16F` | Display supports `PixelFormat.Rgba16F` (linear 16-bit float per channel). |
| `3` (`0x0008`) | `FEATURE_COMMAND_LIST` | Display implements the versioned custom Hermjoll rasterizer command-list extension (`SubmitCommandList`, schema defined in `R5-01`). |
| `4` (`0x0010`) | `FEATURE_DYNAMIC_RESIZE` | Display can emit `ModeChanged` when its backing surface resizes (e.g., Avalonia workbench window resize). |
| `5` (`0x0020`) | `FEATURE_HOTPLUG_CONNECTOR` | Fixed display controller that emits `MonitorConnected` / `MonitorDisconnected` link events while remaining attached in `DeviceDirectory`. |

### 2. Pixel Formats & Framebuffer Memory Layout

| `PixelFormat : u16` | Name | Bytes / Pixel | Channel Order (Byte 0..N-1) | Color Space | Mandatory? |
|---|---|---|---|---|---|
| `0x0001` | `Rgba8888Srgb` | `4` | `R8, G8, B8, A8` (straight alpha; `A = 255` opaque scanout) | sRGB | **Yes (v1)** |
| `0x0002` | `Rgba16FLinear` | `8` | IEEE 754 `f16` `R, G, B, A` (little-endian) | Linear HDR | Optional (`FEATURE_HDR_RGBA16F`) |

#### Alignment & Stride Rules

- Every framebuffer `BufferCap` MUST be **64-byte aligned** (per [[Specs/Hardware/io-capability-model|I/O Capability Model]] Section 4).
- Row stride `stride_bytes` MUST be a **multiple of 64 bytes** and satisfy `stride_bytes >= width * bytes_per_pixel`:
  $$\text{stride\_bytes} = \lceil (\text{width} \times \text{bpp}) / 64 \rceil \times 64$$
- Total buffer size MUST satisfy `buffer.byte_length >= stride_bytes * height`.
- Submitting an under-sized or unaligned `BufferCap` fails immediately with `ERR(HardwareError.BufferFault)` and returns ownership cleanly (no partial scanout).
- Origin `(0, 0)` is **top-left**, rows increase downward (`y` in `0..height-1`), columns increase rightward (`x` in `0..width-1`).

### 3. Display Command Protocol

All commands use fixed-width little-endian payloads over `CAP` + `SEND` + `Later[T]`, inheriting standard permissions from [[Specs/Hardware/io-capability-model|I/O Capability Model]].

| Command (`u64`) | Required Perms | Request Arguments / Payload | Reply (`Later[T]`) |
|---|---|---|---|
| `0x0100` `GetDisplayInfo` | `Send \| Read` | `Argument = 0` | `DisplayInfo`: `(active_mode: DisplayMode, feature_flags: u32, cmd_schema_version: u32, max_in_flight_presents: u16, connected: u8, reserved: u8, dpi_scale_milli: u32)`. |
| `0x0101` `ListModes` | `Send \| Read` | `Argument = 0` | Fixed-width array of `DisplayMode`: `(mode_id: u32, width: u32, height: u32, stride_bytes: u32, refresh_mhz: u32, pixel_format: u16, flags: u16)`. |
| `0x0102` `SetMode` | `Send \| Admin` | `Payload = SetModeRequest(width: u32, height: u32, refresh_mhz: u32, pixel_format: u16, reserved: u16)` | `Later[DisplayMode]` (confirmed active mode with computed 64-byte-aligned `stride_bytes`). Fails with `ERR(InvalidArgument)` if unsupported. |
| `0x0103` `AllocFramebuffer` | `Send \| Write` | `Payload = AllocFbRequest(width: u32, height: u32, pixel_format: u16, reserved: u16)` | `Later[BufferCap]` sized to `stride_bytes * height` (64-byte aligned, zero-initialized). Fails with `ERR(OutOfDeviceMemory)` if device budget exceeded. |
| `0x0104` `FreeFramebuffer` | `Send \| Write` | Moves `BufferCap` | `Later[None]`. Bumps buffer generation and releases backing memory. |
| `0x0105` `PresentBuffer` | `Send \| Write` | Moves `BufferCap` + `PresentMeta(width: u32, height: u32, stride_bytes: u32, pixel_format: u16, present_mode: u8, has_dirty_rect: u8, dirty_x: u32, dirty_y: u32, dirty_w: u32, dirty_h: u32)` | `Later[PresentResult]` carrying the **returned `BufferCap`** (now safe to reuse) + `(presented_frame_seq: u64, present_clock_ticks: u64, status: u16 [`0=Displayed`, `1=Superseded`])`. |
| `0x0106` `SubmitCommandList` *(optional)* | `Send \| Write` | Moves `cmd_buf: BufferCap`, `target_fb: BufferCap` + `(cmd_byte_length: u32, cmd_schema_version: u32, present_flags: u32)` | Reserved for `R5-01` custom Hermjoll rasterizer. MUST fail with `ERR(ContractViolation)` when `FEATURE_COMMAND_LIST` is not set or `cmd_schema_version` mismatches. |
| `0x0010` `Subscribe` | `Send \| Receive` | Standard Section 5 credit subscription (`stream_mask`: bit `0` = `VSync`, bit `1` = `ModeAndLink`). | Pushes `DisplayEvent` messages subject to credit balance. |
| `0x0011` `GrantCredits` | `Send \| Receive` | Standard Section 5 credit replenishment. | `Later[u32]` (new credit balance). |
| `0x0012` `Unsubscribe` | `Send \| Receive` | Standard Section 5 unsubscribe. | `Later[None]`. |

### 4. Presentation Modes, Double/Triple Buffering & Timing Contract

| `PresentMode : u8` | Semantics | Buffer Return Timing |
|---|---|---|
| `0` `VSync` *(mandatory)* | Queues `BufferCap` for the next vertical blanking interval (FIFO depth up to `max_in_flight_presents`, minimum `2`). Returns `ERR(QueueFull)` if queue is full. | The **previously active scanout buffer** (or this buffer once replaced on the subsequent VBlank, depending on swap-chain slot) is returned via `Later[PresentResult]` only after hardware scanout no longer reads it — guaranteeing zero tearing. |
| `1` `Mailbox` *(if `FEATURE_MAILBOX`)* | Places `BufferCap` in the single pending next-VBlank slot. If another unpresented `BufferCap` was already waiting in that slot, the older pending buffer is **immediately returned** with `status = Superseded` and never scanned out. | Bounds latency to 1 frame without stalling a fast producer or tearing the currently scanning front buffer. |

#### Dirty-Rect Semantics

- When `has_dirty_rect == 1`, `(dirty_x, dirty_y, dirty_w, dirty_h)` MUST satisfy `dirty_x + dirty_w <= width` and `dirty_y + dirty_h <= height` (otherwise `ERR(InvalidArgument)`).
- Hardware/simulator may blit only the dirty sub-rectangle to the live viewport, **provided** the previous front buffer content outside the dirty rect is preserved (or it may conservatively scan out the full buffer).

### 5. Asynchronous Display Event Stream (`Subscribe`)

| Event Tag (`u16`) | Stream Bit | Payload | Zero-Credit Policy |
|---|---|---|---|
| `0x0001` `VSync` | Bit `0` | `(frame_seq: u64, clock_ticks: u64, coalesced_vblanks: u32, reserved: u32)` | **Coalesce:** Accumulates missed VBlanks into `coalesced_vblanks` and delivers the latest `(frame_seq, clock_ticks)` once credits are granted. |
| `0x0002` `ModeChanged` | Bit `1` | `(new_mode: DisplayMode, dpi_scale_milli: u32)` | **Coalesce-to-latest** (never dropped; latest mode always delivered when credits return). |
| `0x0003` `MonitorConnected` | Bit `1` | `(preferred_mode: DisplayMode, dpi_scale_milli: u32)` | **Coalesce-to-latest** link state. |
| `0x0004` `MonitorDisconnected` | Bit `1` | `(clock_ticks: u64)` | **Coalesce-to-latest** link state; in-flight `PresentBuffer` calls fail with `ERR(DeviceDisconnected)` returning `BufferCap` cleanly if still local or reclaiming on detach. |

### 6. Simulator (`R3-03`) & Replay / Fault-Injection Behavior

- **Avalonia Workbench (`R3-03`):** Presents the active front `BufferCap` directly into an Avalonia `WriteableBitmap` (`PixelFormat.Rgba8888`, `AlphaFormat.Unpremul`), honoring `dirty_rect` blits when available. Headless simulator runs (`R3-05`, CI) use an in-memory RGBA framebuffer with deterministic virtual VSync ticks derived from simulation steps or `ClockEdgeActor` — zero UI dependency in the headless core.
- **Deterministic replay (`(MergeChoice, IoReply)`):** Every `PresentBuffer` completion (`frame_seq`, `clock_ticks`, `status`) and every `VSync` / `ModeChanged` event is logged as an `IoReply` + `MergeChoice`. Replaying reproduces identical frame sequences and final framebuffer SHA-256 hashes across `1x1` and `4x4` tile grids.
- **Fault injection (`IFaultInjector`):** Supports deterministic VSync jitter (`GetIoDelaySteps`), simulated monitor disconnect (`ShouldFailIo` -> `ERR(DeviceDisconnected)`), and display tile power-loss (`IsTilePoweredOff`).

### 7. Verdandi v1 Surface Binding Sketch

```verdandi
module Hermjoll.Hardware.Display

linear struct DisplayCap
    -- Wraps hardware-tagged CAP for DeviceKind.Display (0x0002)
end

struct PresentResult
    buffer : BufferCap
    frame_seq : u64
    clock_ticks : u64
    superseded : bool
end

-- Double-buffered frame loop sketch:
--   let pending = display.PresentBuffer(buf = back_buf, mode = PresentMode.VSync)
--   -- Compute tiles render into front_buf / next_buf while scanout runs!
--   let res = pending.Await()   -- returns linear BufferCap safely after VBlank
```

## Invariants & Verification Criteria

1. **Zero tearing & exclusive buffer ownership:** While a `BufferCap` is held by the Display edge tile (queued or actively scanning out), no compute tile holds a valid handle to it; ownership returns via `Later[PresentResult]` strictly after scanout finishes (or on `Mailbox` supersession).
2. **64-byte row-stride & bounds enforcement:** `stride_bytes % 64 == 0`, `stride_bytes >= width * bpp`, and `buffer.byte_length >= stride_bytes * height` are enforced on every `PresentBuffer`.
3. **Deterministic headless parity:** Rendering a test pattern into `BufferCap` and calling `PresentBuffer` produces a bit-identical RGBA framebuffer SHA-256 hash in headless mode and Avalonia mode, and across `1x1` vs. `4x4` tile grids.
4. **Negative controls (for `R3-03` & `R3-05`):**
   - Presenting a `BufferCap` smaller than `stride_bytes * height` or with non-64-byte stride MUST fail with `ERR(BufferFault)`.
   - Passing a `dirty_rect` extending past `(width, height)` MUST fail with `ERR(InvalidArgument)`.
   - Calling `SubmitCommandList` on a v1 display without `FEATURE_COMMAND_LIST` MUST fail with `ERR(ContractViolation)`.
   - Calling `SetMode` with a `Write`-only (non-`Admin`) `CAP` MUST fail with `ERR(PermissionDenied)`.
   - Letting 5 VBlanks elapse with `0` credits MUST push 0 messages, then push 1 `VSync` event with `coalesced_vblanks == 4` upon `GrantCredits(1)`.

## Open Questions

*(All `R3-01 / display-spec` architectural decisions — mandatory `RGBA8888` sRGB + optional `RGBA16F` HDR, dynamic mode/resize events, `VSync` & `Mailbox` presentation with `dirty_rect` and `VSync` credit-based stream, and reserved feature-flagged `SubmitCommandList` hook for `R5-01` — were reviewed and accepted by the human architect on 2026-12-07.)*
