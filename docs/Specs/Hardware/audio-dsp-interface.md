---
id: SPEC-HARDWARE-AUDIO-DSP
title: Audio DSP Edge-Tile Peripheral Interface (Multi-Stream Mixing & UI Tap)
status: Accepted
date: 2026-12-09
dag_item: R3-06
tags:
  - spec
  - hardware
  - audio
  - dsp
  - mixer
---

# Audio DSP Edge-Tile Peripheral Interface (Multi-Stream Mixing & UI Tap)

Related: [[Specs/Hardware/README|Hardware Spec Index]] · [[Specs/Hardware/io-capability-model|I/O Capability Model]] · [[Specs/Hardware/input-and-sensors|Input & Sensors (6-Axis IMU)]] · [[Specs/HermjollOS/capability-model|HermjollOS Capability Model]] · [[Specs/Decisions/bootstrapping-stack|ADR-001]] · [[plan_dag]]

## Goals & Non-Goals

- **Capability-confined multi-stream audio mixing:** Every Hermjoll audio subsystem—whether running on the cross-platform C# 15 / Avalonia simulator (`R3-07`), FPGA RTL, or custom ASIC/mainboard—exposes an **Audio DSP Edge-Tile Actor** (`DeviceKind = 0x0007`) communicating strictly over Laeradr's universal capability messaging (`CAP` + `SEND` + `MERGE` + `Later[T]`) and linear `BufferCap` / `EXT_MEM` ownership handoff. No compartment can silently eavesdrop on microphones or other compartments' audio, nor starve or poison the shared hardware mix.
- **Deterministic real-time `M -> N` mixing & 3D spatialization:** Supports arbitrary acyclic routing from multiple software playback streams and hardware capture inputs through submix buses to multiple output buses, with click-free ramped gain/mute, stereo/3D spatial panning tied to HermjollOS's 3D Gallery camera and AR 6-axis IMU pose, optional per-bus parametric EQ/dynamics, and a mandatory output safety soft-limiter—all bit-exact under `(MergeChoice, IoReply)` deterministic replay.
- **First-class programmatic UI & compartment audio inspection:** Exposes capability-gated **`AudioTapCap`** read-only bus taps providing both zero-copy raw audio frame delivery (`BufferCap` ring handoff for visualizers, scopes, recorders, and DAWs) and `<= 64 B` inline metering/spectrum telemetry (peak, RMS, clip flags, 16-band log spectrum) over credit-gated `Subscribe` streams without ever stalling real-time playback.
- **Dual-mode simulator backing (`R3-07`):** Mirrors the NIC's dual-mode architecture with a 100% headless, deterministic Virtual Clock backend (default for CI, unit/integration tests, and cross-grid replay) plus an optional live host audio bridge and waveform/meter/mixer inspector in the Avalonia workbench.
- **Non-goals (deferred):** High-level HermjollOS audio policy (compartment focus ducking, Persona-filtered mute rules, UX volume/mixer widgets, and spatial placement of Gallery compartment sound sources) belongs to `R5-01` / `R5-02` (`docs/Specs/UX/`); compressed audio codecs (Opus, FLAC, AAC) run as pure Verdandi/Laeradr compute actors rather than fixed edge-tile silicon.

## Design Decisions & Rationale

| Topic | Decision | Rationale |
|---|---|---|
| **Sample format & DSP quantum** (`dsp-cap-stream`) | Canonical **planar (non-interleaved) IEEE 754 `f32`** (`[-1.0, +1.0]` nominal, float headroom preserved) at **`48 kHz`** default (`44.1 / 48 / 96 kHz` configurable), fixed power-of-two **`128`-frame quantum** (`2.667 ms` @ 48 kHz; configurable `64..1024`), with optional hardware `PCM16` / `PCM24` conversion at DAC/ADC boundaries. | `128` `f32` samples per channel = exactly `512 B` (`8 × 64 B` `BufferCap`/`EXT_MEM` bursts with zero padding); planar layout simplifies SIMD/FPGA per-channel filtering and mixing while preserving headroom until final limiting. |
| **Mixing & spatialization scope** (`dsp-mixer-graph`) | **Acyclic `M -> N` routing matrix** (`Input -> MixBus* -> Output`, depth `<= 4`) with linear gain-smoothing ramps, stereo/3D spatial panner (azimuth/elevation/distance attenuation + ITD/ILD/HRTF-ready hook driven by Gallery/AR listener pose), optional per-bus BIBO-validated biquad EQ + dynamics, and mandatory output safety soft-limiter. | Covers desktop, multi-compartment 3D Gallery, and AR spatial audio natively in deterministic `O(V + E)` per quantum without unbounded general-purpose DSP graph scheduling hazards or ear-blasting clipping. |
| **Programmatic UI/compartment tap** (`dsp-ui-tap`) | Capability-gated **`AudioTapCap`** per bus/stream offering **both** pre-posted linear `BufferCap` raw audio frame taps (mirroring NIC RX pool) **and** `<= 64 B` inline metering/16-band spectrum events over credit-gated `Subscribe`. | Gives rich visualizers/recorders zero-copy raw PCM access while letting lightweight UI meters/attention indicators consume minimal bandwidth with zero real-time back-pressure risk. |
| **Simulator backend** (`R3-07`) | **Dual-mode `IAudioHostBackend`:** deterministic headless **Virtual Clock** backend (default for tests, CI, and replay) + optional **Host Audio I/O Bridge** & live waveform/meter/mixer inspector in the Avalonia workbench. | Preserves 100% deterministic headless CI and cross-grid replay while allowing developers to hear and record live audio interactively on Linux, macOS, and Windows. |

## Normative Specification

### 1. Device Identity & Feature Flags (`DeviceKind = 0x0007`)

Each physical audio DSP controller, removable audio interface (USB/Bluetooth), or simulated Audio DSP registers in `DeviceDirectory` (`actorId = 0`, [[Specs/Hardware/io-capability-model|I/O Capability Model]]) with `device_kind = 0x0007` (`AudioDsp`).

#### `DeviceDescriptor.flags` (Bitmask)

| Bit | Flag | Meaning |
|---|---|---|
| `0` (`0x0001`) | `AUDIO_SUPPORTS_CAPTURE` | DSP exposes at least one hardware or virtual capture input endpoint (microphone, line-in, loopback). |
| `1` (`0x0002`) | `AUDIO_SUPPORTS_SPATIAL_3D` | DSP implements `SpatialMode.Spatial3D` (3D source coordinates, listener pose, distance attenuation, ITD/ILD/HRTF hook). |
| `2` (`0x0004`) | `AUDIO_SUPPORTS_BUS_FX` | DSP implements optional per-bus parametric biquad EQ (up to 4 sections) and dynamics compressor/limiter (`SetBusFx`). |
| `3` (`0x0008`) | `AUDIO_SUPPORTS_PCM_CONVERSION` | DSP supports hardware/edge-tile conversion for `Pcm16Interleaved` and `Pcm24In32Interleaved` buffers in addition to canonical `Float32Planar`. |
| `4` (`0x0010`) | `AUDIO_SUPPORTS_INLINE_SPECTRUM` | Inline `AudioMeterEvent` messages populate the 16-band log-frequency spectrum array (`spectrum_bands_u8[16]`). |
| `5` (`0x0020`) | `AUDIO_SUPPORTS_HOTPLUG_ENDPOINTS` | Fixed onboard DSP controller emits `EndpointConnected` / `EndpointDisconnected` jack events while remaining `Claimed` in `DeviceDirectory`. |
| `6` (`0x0040`) | `AUDIO_VIRTUAL_BACKEND` | Informational flag indicating simulator virtual clock / host bridge backing (software MUST NOT alter protocol logic based on this bit). |

---

### 2. Sample Formats, Buffer Layout & DSP Clock Contract (`dsp-cap-stream`)

#### 2.1 Sample Formats (`SampleFormat : u16`)

| Code | Name | Layout & Encoding | Mandatory? |
|---|---|---|---|
| `0x0001` | `Float32Planar` | **Non-interleaved (planar)** little-endian IEEE 754 `f32`. Nominal full scale `[-1.0, +1.0]`; float headroom preserved internally. Channel `c` starts at byte offset `c * channel_stride_bytes`. | **Yes (v1 canonical)** |
| `0x0002` | `Pcm16Interleaved` | Interleaved signed little-endian `i16` (`-32768 .. +32767`, mapped linearly to `[-1.0, +1.0)`). | Optional (`AUDIO_SUPPORTS_PCM_CONVERSION`) |
| `0x0003` | `Pcm24In32Interleaved` | Interleaved signed little-endian `i32` carrying 24-bit PCM left-justified in bits `8..31` (bits `0..7` zeroed; standard I2S/AES 24-in-32 DMA layout). | Optional (`AUDIO_SUPPORTS_PCM_CONVERSION`) |

#### 2.2 Alignment, Stride & Ingress Sanitization Rules

1. **64-byte alignment (`BufferCap` / `EXT_MEM`):** Every audio `BufferCap` MUST be **64-byte aligned**.
2. **Planar stride (`Float32Planar`):** For a buffer holding `frame_count` frames across `channel_count` channels (`1 .. 8`):
   $$\text{channel\_stride\_bytes} = \lceil (\text{frame\_count} \times 4) / 64 \rceil \times 64$$
   $$\text{required\_bytes} = \text{channel\_stride\_bytes} \times \text{channel\_count}$$
   - For the default `128`-frame quantum, `128 × 4 = 512 B` (`8 × 64 B` bursts) with **zero inter-channel padding**.
3. **Interleaved stride (`Pcm16Interleaved` / `Pcm24In32Interleaved`):**
   $$\text{required\_bytes} = \lceil (\text{frame\_count} \times \text{channel\_count} \times \text{bytes\_per\_sample}) / 64 \rceil \times 64$$
4. **Bounds enforcement:** Submitting or posting a `BufferCap` with `byte_length < required_bytes`, invalid `frame_count != active_quantum_frames` (unless a multi-quantum exact multiple `k * active_quantum_frames` with `1 <= k <= 8` is permitted by the node), or unsupported `SampleFormat` MUST fail immediately with `ERR(HardwareError.BufferFault)` (or `ERR(InvalidArgument)` for format/channel mismatch) and return ownership cleanly.
5. **Ingress `NaN` / `Infinity` & subnormal sanitization (security & fault-isolation invariant):**
   - At DSP ingress for every software playback buffer, any non-finite sample (`NaN`, `+Inf`, `-Inf`) MUST be replaced with `0.0f` and increment the monotonic `sanitized_samples` counter; subnormal floats (`|x| < 1.175494e-38f`) are flushed to `0.0f`.
   - A buggy or malicious compartment can **never** inject `NaN` poison or denormal CPU stalls into shared mix or output buses.

#### 2.3 Sample Rates, Quantum Cadence & Real-Time Clock Anchoring

- **Supported sample rates (`sample_rate_hz : u32`):** `48_000` (default mandatory), plus `44_100` and `96_000` (configurable via `Admin` `ConfigureDsp`).
- **DSP quantum (`quantum_frames : u16`):** Power of two in `{64, 128, 256, 512, 1024}`; default **`128` frames** (`2.667 ms` at `48 kHz`).
- **Board clock anchoring:** Every processed quantum increments `quantum_seq: u64` and `sample_frame_index: u64` (`+= quantum_frames`) and latches `clock_ticks: u64` from Laeradr's board `Clock` (`actorId = 1`).
- **Bounded linear `BufferCap` streaming & XRun isolation:**
  - **Playback (`SubmitInputBuffer`):** Software moves a filled linear `BufferCap` into an `InputStream`'s bounded FIFO queue (depth configurable `2 .. 16`, default `4` quanta = `10.67 ms` latency at `128 / 48 kHz`). Submitting when full fails with `ERR(QueueFull)` returning the `BufferCap` cleanly. Once consumed during a quantum, the DSP returns ownership via `Later[AudioBufferResult]`.
  - **Capture (`PostCaptureBuffer`) & Tap (`PostTapBuffer`):** Mirrors `R3-01`'s NIC RX pool. Software pre-posts empty linear `BufferCap`s (queue depth `2 .. 16`). As each quantum completes, the DSP writes samples into the oldest posted buffer and returns it via `Later[AudioBufferResult]`.
  - **Non-blocking XRun contract:**
    - *Playback underrun:* If an active `InputStream` has no queued buffer at quantum start, the DSP smoothly ramps the last sample to `0.0f` (over up to `16` samples, or renders silence if already silent), increments `underrun_count`, sets `XRunFlag.Underrun`, and continues mixing all other streams uninterrupted.
    - *Capture / Tap overrun:* If a `CaptureStream` or `TapNode` has no pre-posted `BufferCap`, the DSP drops that quantum for that consumer, increments `overrun_count` and per-node `dropped_quanta`, and reports `dropped_quanta` in the next `AudioBufferResult` / `XRunTelemetry` event. A stalled UI tap can **never** glitch live audio playback.

#### 2.4 Capability Scopes & Least Privilege

Per [[Specs/Hardware/io-capability-model|I/O Capability Model]] and [[Specs/HermjollOS/capability-model|HermjollOS Capability Model]], HermjollOS's trusted Audio Service claims the root `AudioDspCap` (`Admin`) from `DeviceDirectory` and issues strictly attenuated node-scoped capabilities (backed by caretaker actors or hardware-validated node generations) to compartments:

| Logical Handle | Underlying Scope & Perms | Permitted Operations | Explicitly Forbidden |
|---|---|---|---|
| `AudioDspCap` | Root device (`All` / `Admin`) | Global `ConfigureDsp`, `CreateNode` / `DestroyNode`, `SetRoute` / `RemoveRoute`, `SetBusFx`, `SetListenerPose`, endpoint routing. | Only held by HermjollOS Audio Service (never handed directly to apps). |
| `AudioInputCap` | Single `InputStream` (`Send \| Write`) | `AllocAudioBuffer`, `FreeAudioBuffer`, `SubmitInputBuffer` (own `node_id`), optional self-gain / `SetSpatialSource` (if not attenuated away). | Cannot read any capture/tap stream, alter other compartments' streams, or change global DSP settings. |
| `AudioCaptureCap` | Single `CaptureStream` (`Send \| Write \| Receive`) | `AllocAudioBuffer`, `FreeAudioBuffer`, `PostCaptureBuffer` (own `node_id`), `ConfigureMetering` (own `node_id`). | Requires explicit user/Persona consent grant; cannot capture other inputs or alter output routes. |
| `AudioTapCap` | Single `TapNode` (`Send \| Write \| Receive` for raw buffers, or `Send \| Receive` for metering-only) | `AllocAudioBuffer`, `FreeAudioBuffer`, `PostTapBuffer` (if raw-buffer right granted), `ConfigureMetering` & `Subscribe(Metering)` on own `tap_id`. | Strictly read-only; cannot inject audio into any bus or tap buses outside its bound `node_id`. Revocable in `O(1)` via `DestroyNode` or caretaker revocation. |

---

### 3. Multi-Stream `M -> N` Mixing Graph, 3D Spatialization & Bus FX (`dsp-mixer-graph`)

#### 3.1 Graph Topology & Acyclicity Invariant

The DSP executes a bounded, strictly acyclic directed graph every quantum in deterministic topological order:

```
  [Software InputStreams (0..M-1)]  ──┐
                                      ├──► [MixBuses (0..B-1)] ──► [OutputBuses (0..N-1)] ──► [DAC / Host / Loopback]
  [Hardware CaptureStreams (0..C-1)] ─┘           │                        │
                                                  ▼                        ▼
                                          [TapNodes (Pre/Post)]    [TapNodes (Pre/Post/PostLimiter)]
```

- **Node Kinds (`AudioNodeKind : u8`):**
  - `1` `InputStream` — software playback source fed by `SubmitInputBuffer` (default limit: `64` streams).
  - `2` `CaptureStream` — hardware ADC / virtual mic / loopback source (default limit: `16` streams). Can be both captured via `PostCaptureBuffer` and routed into mix/output buses for low-latency hardware monitoring.
  - `3` `MixBus` — intermediate submix bus (e.g., `SpatialGallery`, `Media`, `Comms`, `SystemUI`; default limit: `16` buses). May route to another `MixBus` or `OutputBus` up to maximum chain depth **`4`**.
  - `4` `OutputBus` — terminal mix bus bound to a physical DAC, host bridge output, or virtual sink (default limit: `16` buses). Always terminates with the mandatory safety soft-limiter.
  - `5` `TapNode` — read-only observer attached to any `InputStream`, `CaptureStream`, `MixBus`, or `OutputBus` at a chosen `TapPoint` (`0 = PreFader`, `1 = PostFader`, `2 = PostLimiter`).
- **Acyclicity & depth enforcement:** `SetRoute(src_node, dst_node, ...)` validates that `dst_node` is a `MixBus` or `OutputBus`, that adding `(src_node -> dst_node)` introduces **no cycle**, and that maximum path length remains `<= 4`. Any violation fails atomically with `ERR(HardwareError.InvalidArgument)` leaving the active routing graph unchanged.
- **Per-quantum complexity:** Evaluating `V` active nodes and `E` active routes takes strictly `O((V + E) · quantum_frames)` time with **zero dynamic allocations** during the real-time quantum tick.

#### 3.2 Route Parameters, Smooth Ramping & Stereo/3D Spatial Panning

Each directed route `(route_id: u32, src_node: u32, dst_node: u32)` holds:

| Field | Type | Range / Semantics |
|---|---|---|
| `gain_linear` | `f32` | `[0.0, 4.0]` (`-inf` to `+12.04 dB`; default `1.0`). Non-finite or out-of-range values fail with `ERR(InvalidArgument)`. |
| `muted` | `u8` | `0 = active`, `1 = muted` (smoothly ramps effective gain to `0.0f`). |
| `ramp_frames` | `u16` | Linear interpolation duration (`0 .. 4096` frames; default `64` frames = `1.33 ms` @ 48 kHz) applied on gain, mute, pan, or `RemoveRoute` transitions to eliminate zipper noise and clicks. |
| `spatial_mode` | `u8` | `0 = Direct` (channel-mapped mix with constant-power stereo `pan` in `[-1.0, +1.0]`), `1 = Spatial3D` (requires `AUDIO_SUPPORTS_SPATIAL_3D`). |
| `pan` | `f32` | `[-1.0, +1.0]` (`-1.0` full left, `0.0` center, `+1.0` full right; constant-power `cos/sin` pan law when mixing mono -> stereo or balancing stereo). |

#### 3.3 3D Spatial Panner (`SpatialMode = 1`)

Designed to pair directly with HermjollOS's 3D Gallery workspaces (`R5-01`) and AR 6-axis `Imu` head tracking ([[Specs/Hardware/input-and-sensors|Input & Sensors]]):

1. **Global Listener Pose (`SetListenerPose`):** Position `P_L = (x, y, z)` in meters, unit forward vector `F_L`, and unit up vector `U_L` (default: origin `(0, 0, 0)`, forward `(0, 0, -1)`, up `(0, 1, 0)`). Non-finite or degenerate vectors fail with `ERR(InvalidArgument)`.
2. **Per-Source Spatial Parameters (`SetSpatialSource`):** Source position `P_S = (x, y, z)` in meters, `ref_distance` (`> 0`, default `1.0 m`), `max_distance` (`>= ref_distance`, default `50.0 m`), `rolloff_factor` (`>= 0`, default `1.0`), `distance_model` (`0 = None`, `1 = InverseClamped` [default], `2 = LinearClamped`), and `hrtf_profile_id: u16` (`0 = BuiltinItdIldHeadShadow`, `1..65535` reserved for future custom HRTF FIR tables).
3. **Deterministic spatial evaluation:**
   - Computes listener-local vector `d = P_S - P_L`, distance `r = clamp(|d|, ref_distance, max_distance)`, and distance attenuation (for `InverseClamped`):
     $$g_{\text{dist}} = \frac{\text{ref\_distance}}{\text{ref\_distance} + \text{rolloff\_factor} \cdot (r - \text{ref\_distance})}$$
   - Projects `d` onto listener right (`R_L = normalize(F_L × U_L)`), forward (`F_L`), and up (`U_L`) axes to obtain azimuth $\theta$ and elevation $\phi$.
   - Applies smooth interaural level difference (ILD), gentle contralateral high-frequency head-shadow 1-pole low-pass filter, and bounded fractional interaural time delay (ITD up to `±0.65 ms`, deterministic per-route delay line) into the destination stereo bus.

#### 3.4 Per-Bus Biquad EQ, Dynamics & Mandatory Master Safety Limiter

1. **Optional Per-Bus FX Strip (`SetBusFx`, requires `AUDIO_SUPPORTS_BUS_FX`):**
   - Up to **`4` cascaded Direct Form II Transposed biquad sections** (`y[n] = b0·x[n] + s1; s1 = b1·x[n] - a1·y[n] + s2; s2 = b2·x[n] - a2·y[n]`).
   - Every enabled biquad section MUST pass **BIBO pole-stability validation** (`finite(b0..a2) && |a2| < 0.999999f && |a1| < 1.0f + a2`) at `SetBusFx` time; unstable filters fail with `ERR(InvalidArgument)` so no bus can self-oscillate to infinity.
   - Optional feed-forward RMS/peak bus compressor (`threshold_db`, `ratio >= 1.0`, `attack_ms`, `release_ms`, `makeup_db`).
2. **Mandatory Output Bus Safety Soft-Limiter:**
   - Every `OutputBus` runs an always-present safety limiter (configurable ceiling `limiter_ceiling_linear` in `(0.0, 1.0]`, default `0.944f` ≈ `-0.5 dBFS`) with smooth `tanh` soft-knee saturation above `0.85 * ceiling` followed by hard clamp `[-ceiling, +ceiling]`, incrementing `limiter_engagements` whenever gain reduction activates.
   - Guarantees that simultaneous loud compartments never produce harsh wrap-around distortion or unsafe output spikes.

#### 3.5 Bit-Exact Determinism & `(MergeChoice, IoReply)` Replay

To preserve `R2-01` / `R2-04` / `R3-01` cross-grid reproducibility:

- **Canonical accumulation order:** Every `MixBus` and `OutputBus` accumulates incoming routes in strictly ascending `(src_node_id, route_id)` order using IEEE 754 `f32` arithmetic with subnormals flushed to zero at bus ingress/egress and deterministic non-FMA evaluation (`a * b` rounded to `f32` before `+ c`, or identical managed C# `float` math across all `R3-07` targets).
- **Replay recording:** Every control reply, `AudioBufferResult` completion (including external capture PCM bytes from live microphones/ADCs), and pushed `AudioEvent` (`QuantumTick`, `AudioMeterEvent`, `EndpointEvent`, `XRunTelemetry`) is recorded in `(MergeChoice, IoReply)`. Replaying on `1x1` and `4x4` tile grids produces **bit-identical SHA-256 hashes** on all mixed output buffers and tapped buffers without touching host audio hardware.
- **Fault injection (`IFaultInjector`):** Honors `GetIoDelaySteps` (deterministic buffer/event delivery jitter), `ShouldFailIo` (injecting `ERR(DeviceDisconnected)`, `ERR(BufferFault)`, or `ERR(QueueFull)`), and `IsTilePoweredOff` (triggering immediate fail-closed hot-unplug detach and `Later[BufferCap]` abort).

---

### 4. Programmatic UI Tap, Inline Metering, Command Protocol & Hot-Plug (`dsp-ui-tap`)

#### 4.1 Audio DSP Command Protocol (`0x0400 .. 0x04FF`)

All commands use fixed-width little-endian payloads over `CAP` + `SEND` + `Later[T]`, inheriting standard permissions and error codes (`0x8100..0x81FF`) from [[Specs/Hardware/io-capability-model|I/O Capability Model]].

| Command (`u64`) | Required Perms | Request Arguments / Payload | Reply (`Later[T]`) |
|---|---|---|---|
| `0x0400` `GetDspInfo` | `Send \| Read` | `Argument = 0` | `DspInfo`: `(sample_rate_hz: u32, quantum_frames: u16, max_inputs: u16, max_captures: u16, max_mix_buses: u16, max_outputs: u16, max_taps: u16, max_routes: u16, max_queue_depth: u16, supported_formats_mask: u16, feature_flags: u32, limiter_ceiling_milli: u16, reserved: u16)`. |
| `0x0401` `ListEndpoints` | `Send \| Read` | `Argument = 0` | Fixed-width array of `AudioEndpointDescriptor`: `(endpoint_id: u32, direction: u8 [0=Output, 1=Input, 2=Loopback], connected: u8, channel_count: u8, default_format: u8, supported_rates_mask: u32, native_latency_frames: u32, flags: u32, name_utf8[32])`. |
| `0x0402` `ConfigureDsp` | `Send \| Admin` | `Payload = (sample_rate_hz: u32 [0=keep], quantum_frames: u16 [0=keep], limiter_ceiling_milli: u16 [0=keep, 100..1000])` | `Later[DspConfig]` (confirmed active settings). Fails with `ERR(InvalidArgument)` if unsupported rate, non-power-of-two/out-of-range quantum, or invalid ceiling. |
| `0x0403` `AllocAudioBuffer` | `Send \| Write` | `Payload = (frame_count: u32, channel_count: u16, sample_format: u16)` | `Later[BufferCap]` (64-byte aligned, zero-initialized, sized to Section 2.2 `required_bytes`). Fails with `ERR(OutOfDeviceMemory)` if device budget exceeded or `ERR(InvalidArgument)` if invalid params. |
| `0x0404` `FreeAudioBuffer` | `Send \| Write` | Moves `BufferCap` | `Later[None]`. Bumps buffer generation and releases backing memory. |
| `0x0405` `CreateNode` | `Send \| Admin` | `Payload = (node_kind: u8, channel_count: u8 [1..8], sample_format: u16, endpoint_or_target_id: u32, tap_point: u8, queue_depth: u8, flags: u16)` | `Later[AudioNodeInfo]` returning `(node_id: u32, generation: u32, effective_queue_depth: u16, reserved: u16)`. For `TapNode`, `endpoint_or_target_id` identifies the observed `node_id`. |
| `0x0406` `DestroyNode` | `Send \| Admin` | `Argument = node_id` | `Later[None]`. Removes all incident routes, aborts any queued `BufferCap` promises for that node with `ERR(Revoked)` (reclaiming tracking cleanly), and bumps node generation. |
| `0x0407` `SetRoute` | `Send \| Admin` | `Payload = (src_node: u32, dst_node: u32, gain_linear: f32, pan: f32, ramp_frames: u16, spatial_mode: u8, muted: u8)` | `Later[RouteInfo]` (`route_id: u32`, `generation: u32`). Idempotently updates existing `(src_node, dst_node)` route or creates a new one. Rejects cycles, depth `> 4`, invalid node kinds, or non-finite gain/pan with `ERR(InvalidArgument)`. |
| `0x0408` `RemoveRoute` | `Send \| Admin` | `Payload = (src_node: u32, dst_node: u32, ramp_frames: u16, reserved: u16)` | `Later[None]`. Ramps route gain smoothly to `0.0f` over `ramp_frames` then detaches route. |
| `0x0409` `SetSpatialSource` | `Send \| Write` | `Payload = (src_node: u32, dst_node: u32, x: f32, y: f32, z: f32, ref_distance: f32, max_distance: f32, rolloff: f32, distance_model: u8, reserved: u8, hrtf_profile_id: u16)` | `Later[None]`. Fails with `ERR(ContractViolation)` if `AUDIO_SUPPORTS_SPATIAL_3D` is unset or `ERR(InvalidArgument)` for invalid distances/NaNs. |
| `0x040A` `SetListenerPose` | `Send \| Write` | `Payload = (pos_x..z: 3×f32, fwd_x..z: 3×f32, up_x..z: 3×f32)` | `Later[None]`. Updates global 3D spatial listener pose atomically at next quantum boundary. |
| `0x040B` `SetBusFx` | `Send \| Admin` | `Payload = (node_id: u32, biquad_count: u8 [0..4], comp_enabled: u8, reserved: u16, biquads[biquad_count]: 5×f32, comp_params)` | `Later[None]`. Validates BIBO pole stability on all biquads (`ERR(InvalidArgument)` on unstable/non-finite coefficients). Fails with `ERR(ContractViolation)` if `AUDIO_SUPPORTS_BUS_FX` is unset. |
| `0x040C` `SubmitInputBuffer` | `Send \| Write` | Moves `BufferCap` + `(node_id: u32, frame_count: u32, channel_count: u16, sample_format: u16, flags: u32)` | `Later[AudioBufferResult]` carrying returned `BufferCap` + `(node_id: u32, quantum_seq: u64, clock_ticks: u64, frames_transferred: u32, dropped_quanta: u32, status_flags: u16, reserved: u16)`. |
| `0x040D` `PostCaptureBuffer` | `Send \| Write` | Moves empty `BufferCap` + `(node_id: u32, frame_count: u32, channel_count: u16, sample_format: u16, flags: u32)` | `Later[AudioBufferResult]` carrying filled `BufferCap` once capture quantum completes. |
| `0x040E` `PostTapBuffer` | `Send \| Write` | Moves empty `BufferCap` + `(tap_node_id: u32, frame_count: u32, channel_count: u16, sample_format: u16, flags: u32)` | `Later[AudioBufferResult]` carrying tapped `BufferCap` (read-only snapshot of observed bus at its `TapPoint`). |
| `0x040F` `ConfigureMetering` | `Send \| Receive` | `Payload = (node_id: u32, interval_quanta: u16 [0=off, 1..256], include_spectrum: u8, reserved: u8)` | `Later[None]`. Enables or disables lightweight inline `AudioMeterEvent` push for `node_id` on `Subscribe` stream bit `1`. |
| `0x0410` `GetDspStats` | `Send \| Read` | `Argument = 0` | `DspStats`: `(quanta_processed: u64, samples_processed: u64, underrun_count: u64, overrun_count: u64, sanitized_samples: u64, limiter_engagements: u64, active_nodes: u32, active_routes: u32)`. |
| `0x0010` `Subscribe` | `Send \| Receive` | Standard Section 5 subscription (`stream_mask`: bit `0` = `QuantumTick`, bit `1` = `Metering`, bit `2` = `EndpointEvents`, bit `3` = `XRunTelemetry`). | `Later[SubscriptionId]`. Pushes `AudioEvent` records subject to strict credit balance. |
| `0x0011` `GrantCredits` | `Send \| Receive` | Standard Section 5 credit replenishment. | `Later[u32]` (new credit balance). |
| `0x0012` `Unsubscribe` | `Send \| Receive` | Standard Section 5 unsubscribe. | `Later[None]`. |

#### 4.2 Asynchronous Audio Event Stream (`Subscribe`) & Inline Metering Payload

| Event Tag (`u16`) | Stream Bit | Size | Payload & Zero-Credit Policy |
|---|---|---|---|
| `0x0001` `QuantumTick` | Bit `0` | `32 B` | `(quantum_seq: u64, sample_frame_index: u64, clock_ticks: u64, coalesced_quanta: u32, active_routes: u32)`. **Policy: Coalesce** (accumulates missed ticks into `coalesced_quanta`). |
| `0x0002` `AudioMeterEvent` | Bit `1` | **`56 B`** (`<= 64 B` inline fast path) | See exact wire layout below. **Policy: Coalesce-to-peak** (retains maximum peak values and OR'd clip flags across coalesced quanta, updates latest RMS and spectrum bands, increments `coalesced_quanta`). |
| `0x0003` `EndpointConnected` | Bit `2` | `64 B` | `(clock_ticks: u64, endpoint: AudioEndpointDescriptor)`. **Policy: Coalesce-to-latest** per `endpoint_id` (never dropped). |
| `0x0004` `EndpointDisconnected` | Bit `2` | `24 B` | `(clock_ticks: u64, endpoint_id: u32, reason: u16, reserved: u16, active_streams_affected: u32, pad: u32)`. **Policy: Coalesce-to-latest** per `endpoint_id`. |
| `0x0005` `XRunTelemetry` | Bit `3` | `32 B` | `(quantum_seq: u64, clock_ticks: u64, node_id: u32, xrun_kind: u16 [1=Underrun, 2=Overrun, 3=SanitizedNaN], reserved: u16, accumulated_count: u64)`. **Policy: Coalesce** (sums `accumulated_count` per `(node_id, xrun_kind)`). |

##### Exact `AudioMeterEvent` Wire Layout (`56` bytes, little-endian)

| Offset | Size | Field | Semantics |
|---|---|---|---|
| `0` | `8` | `quantum_seq : u64` | Latest DSP quantum sequence number covered by this event. |
| `8` | `8` | `clock_ticks : u64` | Board `Clock` timestamp of `quantum_seq`. |
| `16` | `4` | `node_id : u32` | Observed `InputStream`, `CaptureStream`, `MixBus`, `OutputBus`, or `TapNode` ID. |
| `20` | `4` | `coalesced_quanta : u32` | Number of extra metering intervals merged while credits were `0`. |
| `24` | `2` | `peak_l_tenths_milli : u16` | Peak linear amplitude on Left (or max across odd channels), scaled by `10_000` (`10_000 = 0 dBFS`, up to `65_535 ≈ +16.3 dBFS`). |
| `26` | `2` | `peak_r_tenths_milli : u16` | Peak linear amplitude on Right (or max across even channels; equals Left for mono), scaled by `10_000`. |
| `28` | `2` | `rms_l_tenths_milli : u16` | RMS linear amplitude on Left over the latest interval, scaled by `10_000`. |
| `30` | `2` | `rms_r_tenths_milli : u16` | RMS linear amplitude on Right over the latest interval, scaled by `10_000`. |
| `32` | `2` | `clip_and_flags : u16` | Bit `0`: Peak L `>= 0 dBFS`; Bit `1`: Peak R `>= 0 dBFS`; Bit `2`: Safety limiter engaged; Bit `3`: `spectrum_bands_u8` valid; Bit `4`: Bus muted. |
| `34` | `2` | `channel_count : u16` | Channel count of the observed node (`1..8`). |
| `36` | `16` | `spectrum_bands_u8[16]` | 16 log-spaced frequency bands (`31.5 Hz .. 16 kHz`), `0` (`<= -96 dBFS`) to `255` (`0 dBFS`, `0.375 dB/step`), zeroed if bit `3` of `clip_and_flags` is `0`. |
| `52` | `4` | `reserved : u32` | Must be `0` in v1. |

#### 4.3 Hot-Plug & Endpoint Disconnect Lifecycle

Consistent with [[Specs/Hardware/io-capability-model|I/O Capability Model]] Section 3.1:

1. **Removable audio interfaces (USB/Bluetooth/virtual DSPs):** Attach and detach through `DeviceDirectory` (`actorId = 0`) with fresh monotonic `device_id`s. On detach, hardware immediately bumps the DSP's generation, aborts all in-flight `Later[AudioBufferResult]` promises across all input/capture/tap nodes with `ERR(HardwareError.DeviceDisconnected)`, cancels subscriptions, and emits `DeviceDetached`.
2. **Fixed onboard DSP controllers with pluggable jacks (`AUDIO_SUPPORTS_HOTPLUG_ENDPOINTS`):** Remain `Claimed` in `DeviceDirectory` and emit `EndpointConnected` / `EndpointDisconnected` on Stream Bit `2`. While an output endpoint is disconnected, its bound `OutputBus` continues advancing its quantum clock silently (never deadlocking compartments) until HermjollOS Audio Service re-routes streams to another output endpoint (e.g., headphone unplug -> re-route to onboard speakers or pause policy).

---

### 5. Dual-Mode Simulator & Workbench Contract (`R3-07`)

To uphold `ADR-001` (zero external driver dependencies in headless tests/CI while providing rich interactive inspection in the Avalonia workbench):

1. **`VirtualAudioClockBackend` (default, 100% headless):**
   - Advances DSP quanta deterministically from simulation steps or `ClockEdgeActor` (`actorId = 1`).
   - Provides deterministic synthetic capture generators (sine wave, multi-tone chirp, silence, deterministic PRNG noise, or pre-loaded PCM buffer) and virtual output-to-input loopback capture for end-to-end verification.
   - Supports optional WAV export of any `OutputBus` or `TapNode` for human debugging without affecting determinism.
2. **`HostAudioBridgeBackend` (optional Avalonia Workbench live audio bridge):**
   - Feature-toggled **off** by default in headless/CI runs and toggleable interactively in `Laeradr.Workbench` to stream an `OutputBus` to host speakers and/or feed a host microphone into a `CaptureStream` across Linux, macOS, and Windows.
   - Uses a lock-free ring buffer between the deterministic simulator thread and host OS audio callback so host audio jitter never non-deterministically alters recorded `(MergeChoice, IoReply)` logs.
   - Paired with a pure-managed Avalonia **Audio DSP Inspector** showing live waveform oscilloscopes (fed via an `AudioTapCap`), 16-band spectrum meters (fed via `AudioMeterEvent`), active `M -> N` routing matrix, and virtual endpoint plug/unplug toggles.

---

### 6. Verdandi v1 Surface Binding Sketch

```verdandi
module Hermjoll.Hardware.Audio

type SampleFormat =
    | Float32Planar
    | Pcm16Interleaved
    | Pcm24In32Interleaved

type TapPoint =
    | PreFader
    | PostFader
    | PostLimiter

linear struct AudioDspCap
    -- Root Admin handle bound to DeviceKind.AudioDsp (0x0007)
end

linear struct AudioInputCap
    -- Attenuated Write handle scoped to one InputStream node_id
end

linear struct AudioTapCap
    -- Attenuated Read-only inspection handle scoped to one TapNode
end

struct AudioBufferResult
    buffer : BufferCap
    quantum_seq : u64
    clock_ticks : u64
    frames_transferred : u32
    dropped_quanta : u32
    xrun_flags : u16
end

-- Illustrative compartment playback & UI visualizer tap sketch:
--   let pending = input_cap.SubmitInputBuffer(buf = pcm_buf, frames = 128)
--   let returned = pending.Await()        -- linear BufferCap returned after consumption
--
--   let tap_pending = tap_cap.PostTapBuffer(buf = scope_buf, frames = 128)
--   let scope = tap_pending.Await()       -- filled read-only UI waveform buffer
```

---

## Invariants & Verification Criteria

1. **Zero-copy exclusive ownership & alignment:** Every `BufferCap` submitted via `SubmitInputBuffer`, `PostCaptureBuffer`, or `PostTapBuffer` is 64-byte aligned, sized `>= required_bytes`, and exclusively owned by the DSP edge tile until returned via `Later[AudioBufferResult]`.
2. **Acyclic `O((V + E) · quantum_frames)` mixing with zero real-time heap allocations:** Mixing scales linearly (`<= 9.0x` work and allocations across `1x -> 8x` streams/routes/quanta in `R3-07` Release benchmarks) with zero per-quantum allocations on the hot mixing loop.
3. **Compartment audio isolation & safety:** Ingress `NaN`/`±Inf` samples are sanitized to `0.0f` before mixing; output buses always pass through the safety soft-limiter; attenuated `AudioInputCap` / `AudioTapCap` handles enforce strict per-node least privilege.
4. **Non-blocking XRun & UI tap isolation:** Stalling a playback stream or failing to replenish tap `BufferCap`s / metering credits never stalls other active buses or the quantum clock, and always reports exact `underrun_count`, `overrun_count`, `dropped_quanta`, and coalesced peak/clip flags.
5. **Cross-grid deterministic replay:** Recording `(MergeChoice, IoReply)` across multi-stream mixing, 3D spatial pose updates, biquad FX, and UI tap capture on a `1x1` chip and replaying on a `4x4` chip produces bit-identical SHA-256 hashes on all mixed output and tapped buffers.
6. **Negative controls (for `R3-07` & `R4-05` verification):**
   - Attempting `SetRoute` that creates a cycle (`MixA -> MixB -> MixA`) or exceeds depth `4` MUST fail with `ERR(InvalidArgument)` without mutating active routes.
   - Attempting `SetBusFx` with unstable biquad poles (`|a2| >= 1.0` or `|a1| >= 1.0 + a2`) or `NaN` coefficients MUST fail with `ERR(InvalidArgument)`.
   - Submitting an undersized or non-64-byte-aligned `BufferCap` MUST fail with `ERR(BufferFault)` and return buffer ownership cleanly.
   - Injecting `NaN` / `+Infinity` samples on `InputStream 0` while `InputStream 1` plays a `440 Hz` sine wave MUST increment `sanitized_samples` and preserve a completely clean, finite `440 Hz` sine wave on the shared `OutputBus`.
   - Calling `ConfigureDsp`, `CreateNode`, `SetRoute`, or `SetBusFx` with a `Write`-only (non-`Admin`) `CAP` MUST fail with `ERR(PermissionDenied)`.
   - Letting 10 metering intervals elapse with `0` credits (including a `0 dBFS` clip on interval 3) MUST push `0` events while credits are `0`, then push `1` `AudioMeterEvent` carrying `coalesced_quanta == 9` and the preserved peak + `clip_and_flags` bit upon `GrantCredits(1)`.
   - Hot-unplugging the Audio DSP while playback, capture, and tap `BufferCap`s are in flight MUST immediately bump generation, abort every in-flight `Later[AudioBufferResult]` with `ERR(DeviceDisconnected)`, and cancel all subscriptions with zero leaked slots.

## Open Questions

*(All `R3-06` architectural decisions — planar IEEE 754 `f32` @ `48 kHz` / `128`-frame quantum with optional `PCM16`/`PCM24` conversion, acyclic `M -> N` routing matrix with ramped gain/pan/3D spatial panner + optional BIBO-validated per-bus EQ/dynamics + mandatory output safety soft-limiter, capability-gated `AudioTapCap` supporting both `BufferCap` raw frame taps and `56 B` inline metering/16-band spectrum events, and dual-mode headless Virtual Clock + optional Avalonia host audio bridge — were reviewed and accepted by the human architect on 2026-12-09.)*
