---
id: SPEC-HARDWARE-INPUT-SENSORS
title: Keyboard, Pointer, and 6-Axis IMU Edge-Tile Interface
status: Accepted
date: 2026-12-06
dag_item: R3-01
tags:
  - spec
  - hardware
  - input
  - sensors
---

# Keyboard, Pointer, and 6-Axis IMU Edge-Tile Interface

Related: [[Specs/Hardware/README|Hardware Spec Index]] · [[Specs/Hardware/io-capability-model|I/O Capability Model]] · [[Specs/Decisions/bootstrapping-stack|ADR-001]] · [[Specs/Laeradr/observability-and-io|Laeradr Edge-Tile I/O]] · [[plan_dag]]

## Goals & Non-Goals

- **Per-device hot-plug & capability isolation:** Each physical or virtual input/sensor unit (a Keyboard, a Mouse/Pointer, or a 6-Axis IMU rigid-body motion sensor) registers as its own hot-pluggable logical device in `DeviceDirectory` (`DeviceKind = 0x0003`, distinguished by `InputSubKind`), so USB/virtual plug-and-unplug and per-device capability delegation work uniformly with [[Specs/Hardware/io-capability-model|I/O Capability Model]].
- **Lossless discrete actions, bounded continuous motion:** Discrete state transitions (key press/release, pointer button press/release) are never coalesced; high-rate continuous streams (pointer motion deltas, scroll deltas, 6-axis IMU samples) coalesce cleanly when credits reach zero so interactive latency stays crisp without overflowing tile mailboxes.
- **AR-ready, hardware-accurate & workbench-friendly:** Keyboard events carry hardware-standard **USB HID Usage IDs** (physical scancodes) plus modifier bitmask and an optional host-translated UTF-8 scalar for ergonomic text input in the Avalonia simulator (`R3-03`); pointer supports both **Absolute** (window/tablet) and **Relative** (3D camera capture) modes; 6-axis IMUs deliver **co-latched** linear acceleration $(a_x, a_y, a_z)$ in $\text{m/s}^2$ and angular velocity $(\omega_x, \omega_y, \omega_z)$ in $\text{rad/s}$ on a single shared `clock_ticks` timestamp for AR/XR sensor fusion.
- **Non-goals (deferred):** Multi-window / 3D spatial focus routing, chord grammars, accessibility remapping, and OS keyboard layout tables live in `R4-01` / `R5-01` (`docs/Specs/UX/interaction-grammar.md`). Hardware delivers raw, timestamped, ordered device events to the OS input router actor.

## Design Decisions & Rationale

| Topic | Decision | Rationale |
|---|---|---|
| **Device granularity** | Separate hot-pluggable logical devices per physical/virtual unit (`DeviceKind = 0x0003` `InputAndSensors`, with `InputSubKind` in `DeviceDescriptor.flags`: `Keyboard`, `Pointer`, `Imu`). | Integrates seamlessly with `DeviceDirectory` Approach 1 hot-plug/unplug, supports multiple keyboards/mice/AR rigid bodies (headset + controllers), and allows handing one specific device capability to a compartment or test harness. |
| **Keyboard encoding** | **USB HID Usage ID (`u16`, Usage Page `0x07`)** physical scancode + **`modifiers: u16`** bitmask + **optional `utf8_codepoint: u32`** (`0` when non-printable or raw-hardware-only) + `action` (`Down`/`Up`/`Repeat`). | Physical HID scancodes work identically on FPGA/ASIC USB keyboards and Avalonia desktop hosts (`R3-03`), while optional host-translated Unicode codepoints let early HermjollOS shells type text before full OS keymap tables exist. |
| **Pointer modes & coalescing** | Switchable **`Absolute`** (normalized `0..65535` or pixel-mapped viewport coords) and **`Relative`** (raw signed `dx, dy` counts for 3D camera look) via `SetPointerMode` (`Write`), plus 2-axis scroll and up to 16 buttons. **Motion/scroll deltas coalesce under zero credits; button transitions never coalesce** (drop-with-counter only if hardware queue overflows). | Serves both windowed desktop usability in Avalonia and captured 3D spatial navigation in HermjollOS (`R5-01`), while preventing stuck-button bugs or runaway motion queues. |
| **Unified 6-Axis IMU (AR-ready)** | Single **`Imu`** (`InputSubKind = 0x03`) with axis-presence flags (`IMU_HAS_LINEAR_ACCEL`, `IMU_HAS_ANGULAR_VEL`, reserved `IMU_HAS_MAGNETOMETER`). Delivers co-latched right-handed SI `f32` `(ax, ay, az)` in $\text{m/s}^2$ + `(gx, gy, gz)` in $\text{rad/s}$ at one shared `clock_ticks`, configurable **`0..1000 Hz`** (`0 = off`, default `60 Hz` in simulator), zero-credit **coalesce-to-latest**, plus on-demand **`SampleNow`** (`Later[ImuSample]`). | Matches real single-die 6-axis MEMS IMUs (BMI270 / ICM-42688 / LSM6DSO), eliminates cross-device timestamp skew and rigid-body pairing ambiguity for AR sensor fusion (VIO/EKF), halves mailbox/credit traffic at high AR rates, and still accommodates 3-axis-only sensors via feature flags. |

## Normative Specification

### 1. Device Identity & Sub-Kinds (`DeviceKind = 0x0003`)

Every Keyboard, Pointer, or 6-Axis IMU registers in `DeviceDirectory` with `device_kind = 0x0003` (`InputAndSensors`).

#### `DeviceDescriptor.flags` Layout

- **Bits `0..7` (`InputSubKind : u8`):**
  - `0x01` = `Keyboard`
  - `0x02` = `Pointer` (mouse / trackpad / stylus)
  - `0x03` = `Imu` (6-axis linear + rotational IMU, or 3-axis subset per feature flags)
- **Bits `8..15` (Sub-Kind Feature Flags):**
  - *Keyboard:* bit `8` = `KBD_PROVIDES_UTF8` (host/simulator populates `utf8_codepoint`), bit `9` = `KBD_HAS_LEDS` (Caps/Num/Scroll Lock LED control).
  - *Pointer:* bit `8` = `PTR_SUPPORTS_ABSOLUTE`, bit `9` = `PTR_SUPPORTS_RELATIVE`, bit `10` = `PTR_HAS_HSCROLL`.
  - *Imu:* bit `8` = `IMU_HAS_LINEAR_ACCEL` (3-axis proper acceleration `(ax, ay, az)`), bit `9` = `IMU_HAS_ANGULAR_VEL` (3-axis gyroscope `(gx, gy, gz)`), bit `10` = `IMU_HAS_MAGNETOMETER` *(reserved for future 9-DoF compass)*, bit `11` = `IMU_SUPPORTS_STREAM` (periodic streaming), bit `12` = `IMU_SUPPORTS_RANGE_CONFIG` (configurable accel `±g` / gyro `±dps` full-scale ranges).

### 2. Common Event Header & Timing / Latency Contract

Every pushed event on any `InputAndSensors` device starts with a **fixed 24-byte little-endian `InputEventHeader`**:

| Offset | Size | Field | Description |
|---|---|---|---|
| `0` | `8` | `event_seq : u64` | Strictly monotonic per-device sequence number (`1, 2, ...`). |
| `8` | `8` | `clock_ticks : u64` | Monotonic board `Clock` timestamp captured when hardware latched the event. |
| `16` | `2` | `event_kind : u16` | Device-specific event tag (Sections 3–5). |
| `18` | `2` | `flags : u16` | Bit `0`: `COALESCED` (aggregated from multiple raw hardware samples); Bit `1`: `DROPPED_PRECEDING` (`dropped_count > 0`). |
| `20` | `4` | `dropped_count : u32` | Number of discrete events dropped since the previous delivered event due to `credits == 0` and full hardware ring buffer (always `0` under normal credit replenishment). |

#### Focus & Capture Boundary

- Hardware edge tiles have **no concept of OS windows or 3D focus**. Each claimed input device pushes exclusively to its subscribed `sink_cap` (owned by HermjollOS's input router actor in `R4-01`/`R5-02`).
- In the Avalonia simulator (`R3-03`), when the host workbench window loses OS focus, the virtual Keyboard/Pointer devices MUST emit synthetic `KeyUp` / `ButtonUp` release events for any currently pressed keys/buttons and pause forwarding host events until focus returns—preventing stuck keys or leaked host keystrokes.
- **Latency contract:** Hardware/simulator MUST push available events immediately when `credits > 0` without artificial batching delays (target `< 1` simulation dispatch step / `< 1 ms` host dispatch on Avalonia).

### 3. Keyboard Protocol (`InputSubKind = 0x01`)

#### Commands

| Command (`u64`) | Required Perms | Arguments / Payload | Reply (`Later[T]`) |
|---|---|---|---|
| `0x0200` `GetKeyboardInfo` | `Send \| Read` | `Argument = 0` | `(feature_flags: u32, key_queue_capacity: u16, led_state: u8, reserved: u8)` |
| `0x0201` `SetLeds` | `Send \| Write` | `Argument = led_mask` (bit `0` = Num, bit `1` = Caps, bit `2` = Scroll) | `Later[None]` (no-op if `!KBD_HAS_LEDS`). |
| `0x0010..0x0012` `Subscribe` / `GrantCredits` / `Unsubscribe` | `Send \| Receive` | Standard Section 5 (`stream_mask`: bit `0` = `KeyEvents`). | Pushes `KeyEvent` messages. |

#### `KeyEvent` Payload (follows 24-byte `InputEventHeader`, `event_kind = 0x0101`)

| Offset | Size | Field | Description |
|---|---|---|---|
| `24` | `2` | `hid_usage : u16` | USB HID Usage Page `0x07` physical key code (e.g., `0x04` = `A`, `0x28` = `Enter`, `0x29` = `Escape`). |
| `26` | `1` | `action : u8` | `0 = Up`, `1 = Down`, `2 = Repeat`. |
| `27` | `1` | `reserved : u8` | Must be `0`. |
| `28` | `2` | `modifiers : u16` | Bit `0` = LShift, `1` = RShift, `2` = LCtrl, `3` = RCtrl, `4` = LAlt, `5` = RAlt, `6` = LMeta, `7` = RMeta, `8` = CapsLock, `9` = NumLock. |
| `30` | `2` | `reserved2 : u16` | Must be `0`. |
| `32` | `4` | `utf8_codepoint : u32` | Optional Unicode scalar value (`U+0000..U+10FFFF`) when `action != Up` and `KBD_PROVIDES_UTF8` is set; `0` otherwise. |

- **Zero-credit policy (Keyboard):** Hardware buffers up to `key_queue_capacity` (minimum `64`) discrete `KeyEvent`s while `credits == 0`. **Key events are NEVER coalesced.** If the internal buffer fills while `credits == 0`, hardware drops the newest `Repeat` events first, then drops excess events and increments `dropped_count` on the next delivered event.

### 4. Mouse / Pointer Protocol (`InputSubKind = 0x02`)

#### Commands

| Command (`u64`) | Required Perms | Arguments / Payload | Reply (`Later[T]`) |
|---|---|---|---|
| `0x0210` `GetPointerInfo` | `Send \| Read` | `Argument = 0` | `(feature_flags: u32, active_mode: u8, button_count: u8, queue_capacity: u16, abs_max_x: u32, abs_max_y: u32)`. |
| `0x0211` `SetPointerMode` | `Send \| Write` | `Argument = mode` (`0 = Absolute`, `1 = Relative`). | `Later[u8]` (confirmed mode). Fails with `ERR(InvalidArgument)` if requested mode is unsupported by feature flags. In Avalonia (`R3-03`), `Relative` engages pointer capture (with host escape chord such as `Ctrl+Alt+G` to release capture cleanly back to the desktop). |
| `0x0010..0x0012` `Subscribe` / `GrantCredits` / `Unsubscribe` | `Send \| Receive` | Standard Section 5 (`stream_mask`: bit `0` = `Motion`, bit `1` = `Buttons`, bit `2` = `Scroll`). | Pushes `PointerEvent` messages. |

#### Pointer Events (following 24-byte `InputEventHeader`)

| `event_kind` | Name | Payload Fields (bytes `24..47`) | Zero-Credit Policy |
|---|---|---|---|
| `0x0201` | `PointerMotionAbs` | `(x: u32, y: u32, buttons_mask: u32, coalesced_count: u32)` where `(x, y)` are in `[0..abs_max_x] x [0..abs_max_y]` (`0..65535` normalized by default). | **Coalesce-to-latest:** Replaces pending absolute coordinates with newest `(x, y)` and increments `coalesced_count`. |
| `0x0202` | `PointerMotionRel` | `(dx: i32, dy: i32, buttons_mask: u32, coalesced_count: u32)` (signed raw hardware counts). | **Coalesce-by-sum:** Saturating-adds `(dx, dy)` into the pending relative delta and increments `coalesced_count`. |
| `0x0203` | `PointerButton` | `(button_id: u16 [`0=Left, 1=Right, 2=Middle, 3..15=Aux`], action: u8 [`0=Up, 1=Down`], reserved: u8, buttons_mask: u32, x_or_dx: i32, y_or_dy: i32)`. | **Never coalesced:** Buffered up to `queue_capacity` (minimum `64`); if full while `credits == 0`, drops with `dropped_count`. |
| `0x0204` | `PointerScroll` | `(wheel_x_milli: i32, wheel_y_milli: i32, coalesced_count: u32, reserved: u32)` (milli-detents; `+1000` = 1 standard notch up/right). | **Coalesce-by-sum:** Saturating-adds `(wheel_x_milli, wheel_y_milli)` and increments `coalesced_count`. |

- **Ordering barrier:** Whenever a `PointerButton` event arrives while a coalesced motion event is pending, the pending motion is sealed ahead of the button event so clicks always land at the exact cursor position where the button was pressed.

### 5. 6-Axis IMU Protocol (`InputSubKind = 0x03`)

#### Coordinate Frame & Units

- Right-handed rigid-body coordinate frame: **`+X`** = right across display/headset, **`+Y`** = up toward top of display/headset, **`+Z`** = out of display toward the user.
- **Linear proper acceleration (`IMU_HAS_LINEAR_ACCEL`):** IEEE 754 `f32` `(ax, ay, az)` in **$\text{m/s}^2$**. A stationary device lying flat face-up reads approximately `(0.0, 0.0, +9.80665)`; standing upright facing the user reads `(0.0, +9.80665, 0.0)`.
- **Angular velocity (`IMU_HAS_ANGULAR_VEL`):** IEEE 754 `f32` `(gx, gy, gz)` in **$\text{rad/s}$**, following the **right-hand rule** around `+X` (pitch), `+Y` (yaw), and `+Z` (roll). A stationary device reads `(0.0, 0.0, 0.0)`.
- **3-axis subset compatibility:** On a 3-axis-only linear accelerometer (`IMU_HAS_LINEAR_ACCEL` set, `IMU_HAS_ANGULAR_VEL` clear), `(gx, gy, gz)` MUST be `0.0`; on a 3-axis-only gyroscope (`IMU_HAS_ANGULAR_VEL` set, `IMU_HAS_LINEAR_ACCEL` clear), `(ax, ay, az)` MUST be `0.0`.
- **Co-latching guarantee:** When both `IMU_HAS_LINEAR_ACCEL` and `IMU_HAS_ANGULAR_VEL` are set, hardware/simulator latches all 6 axes atomically against the single `clock_ticks` timestamp in `InputEventHeader` so AR sensor fusion (VIO / EKF / attitude integration) observes zero inter-axis clock skew.

#### Commands

| Command (`u64`) | Required Perms | Arguments / Payload | Reply (`Later[T]`) |
|---|---|---|---|
| `0x0220` `GetImuInfo` | `Send \| Read` | `Argument = 0` | `(feature_flags: u32, current_rate_hz: u16, max_rate_hz: u16 [up to 1000 Hz hardware / 200 Hz sim default], accel_range_g: u16 [default 8], gyro_range_dps: u16 [default 1000], reserved: u16)`. |
| `0x0221` `ConfigureImu` | `Send \| Write` | `Payload = (sample_rate_hz: u16 [0=off, 1..max_rate_hz], accel_range_g: u16 [0=keep, 2/4/8/16], gyro_range_dps: u16 [0=keep, 250/500/1000/2000], reserved: u16)` | `Later[ImuConfig]` (confirmed `(sample_rate_hz, accel_range_g, gyro_range_dps)`). Fails with `ERR(InvalidArgument)` if `sample_rate_hz > max_rate_hz` or unsupported range. |
| `0x0222` `SampleNow` | `Send \| Read` | `Argument = 0` | `Later[ImuSample]` (immediate co-latched 6-axis reading without enabling continuous streaming). |
| `0x0010..0x0012` `Subscribe` / `GrantCredits` / `Unsubscribe` | `Send \| Receive` | Standard Section 5 (`stream_mask`: bit `0` = `ImuSamples`). | Pushes `ImuSampleEvent` at `current_rate_hz` (default `60 Hz` in simulator when enabled; `0 Hz` disabled until configured or subscribed). |

#### `ImuSampleEvent` Payload (follows 24-byte `InputEventHeader`, `event_kind = 0x0301`)

| Offset | Size | Field | Description |
|---|---|---|---|
| `24` | `4` | `ax : f32` | Linear X-axis acceleration in $\text{m/s}^2$ (`0.0` if `!IMU_HAS_LINEAR_ACCEL`; finite IEEE 754 `f32`). |
| `28` | `4` | `ay : f32` | Linear Y-axis acceleration in $\text{m/s}^2$. |
| `32` | `4` | `az : f32` | Linear Z-axis acceleration in $\text{m/s}^2$. |
| `36` | `4` | `gx : f32` | Angular velocity around `+X` (pitch rate) in $\text{rad/s}$ (`0.0` if `!IMU_HAS_ANGULAR_VEL`; finite IEEE 754 `f32`). |
| `40` | `4` | `gy : f32` | Angular velocity around `+Y` (yaw rate) in $\text{rad/s}$. |
| `44` | `4` | `gz : f32` | Angular velocity around `+Z` (roll rate) in $\text{rad/s}$. |
| `48` | `4` | `valid_axes_mask : u32` | Bit `0` = linear accel valid, Bit `1` = angular velocity valid (mirrors feature flags for self-describing replay records). |
| `52` | `4` | `coalesced_samples : u32` | Number of intermediate samples superseded while `credits == 0`. |

- **Zero-credit policy (IMU):** **Coalesce-to-latest** — overwrites the single pending sample slot with the newest co-latched `(ax, ay, az, gx, gy, gz, clock_ticks)` and increments `coalesced_samples`. *(AR tracking consumers keep an adequate credit window—e.g., `16..64` credits—so `coalesced_samples == 0` during active gyroscope integration.)*

### 6. Simulator (`R3-03`), Deterministic Replay & Fault Injection

- **Avalonia Workbench (`R3-03`):**
  - Captures host keyboard/pointer events from the viewport and translates them to `KeyEvent` / `PointerEvent` with monotonic `Clock` timestamps (plus virtual focus-loss release guards).
  - Provides interactive **6-Axis Virtual IMU controls** (orientation pitch/roll/yaw sliders computing realistic gravity projections `(ax, ay, az)` in $\text{m/s}^2$, angular-velocity spin/turn sliders `(gx, gy, gz)` in $\text{rad/s}$, orientation presets like Flat/Portrait/Landscape, and shake/impulse trigger buttons).
  - Allows hot-plugging and unplugging virtual Keyboard, Pointer, and 6-Axis IMU devices (including multiple IMUs for headset + hand controllers) live through `DeviceDirectory` to test Approach 1 recovery paths.
- **Deterministic replay:** Every pushed input/IMU event and `SampleNow` reply is recorded as `(IoReply, MergeChoice)`, reproducing exact user sessions and 6-DoF motion trajectories bit-for-bit across any tile grid.
- **Fault injection:** `IFaultInjector` supports delayed event delivery, injected `ERR(DeviceDisconnected)` unplugs, and simulated tile power-loss.

### 7. Verdandi v1 Surface Binding Sketch

```verdandi
module Hermjoll.Hardware.Input

linear struct KeyboardCap end
linear struct PointerCap end
linear struct ImuCap end

struct ImuSample
    clock_ticks : u64
    ax : f32
    ay : f32
    az : f32
    gx : f32
    gy : f32
    gz : f32
    valid_axes_mask : u32
end
```

## Invariants & Verification Criteria

1. **Strict per-device sequence & timestamp monotonicity:** Within a single device, `event_seq` strictly increases by `1` per delivered event and `clock_ticks` is monotonically non-decreasing.
2. **Discrete action preservation:** `KeyEvent` and `PointerButton` are never coalesced; any loss due to exhausted credits + full hardware queue is reported via `dropped_count > 0`.
3. **Motion-before-button ordering:** Pending pointer motion is always flushed before a subsequent `PointerButton` event so clicks observe accurate coordinates.
4. **Finite co-latched SI IMU samples:** All `(ax, ay, az, gx, gy, gz)` values are finite `f32` (`!IsNaN && !IsInfinity`) in $\text{m/s}^2$ and $\text{rad/s}$, disabled axes report `0.0` with matching `valid_axes_mask`, and `sample_rate_hz == 0` emits zero unsolicited events.
5. **Negative controls (for `R3-03` & `R3-05`):**
   - Setting `sample_rate_hz > max_rate_hz`, invalid `accel_range_g`, or invalid `gyro_range_dps` MUST fail with `ERR(InvalidArgument)`.
   - Calling `SetPointerMode(Relative)` on an Absolute-only pointer MUST fail with `ERR(InvalidArgument)`.
   - Sending 20 relative mouse motions with `credits == 0` followed by `GrantCredits(1)` MUST deliver exactly 1 coalesced `PointerMotionRel` with the exact summed `(dx, dy)` and `coalesced_count == 19` (with `COALESCED` flag set).
   - Hot-unplugging a Keyboard or IMU while subscribed MUST bump its generation, cancel its subscription, and push `DeviceDetached` via `DeviceDirectory`.

## Open Questions

*(All `R3-01 / input-spec` architectural decisions — per-unit hot-pluggable logical devices under `DeviceKind = 0x0003`, USB HID Usage IDs + modifiers + optional UTF-8 codepoint, switchable Absolute/Relative pointer modes with coalesced motion and non-coalesced buttons/keys, and AR-ready unified 6-axis `Imu` with axis-presence flags, co-latched SI `f32` `(ax, ay, az)` m/s² + `(gx, gy, gz)` rad/s at `0..1000 Hz`, coalesce-to-latest, and `SampleNow` — were reviewed and accepted by the human architect on 2026-12-07.)*
