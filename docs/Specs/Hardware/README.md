---
id: SPEC-HARDWARE-INDEX
title: Hermjoll Hardware Device Interface Specifications
status: Accepted
date: 2026-12-07
dag_item: R3-01
tags:
  - spec
  - hardware
  - index
---

# Hermjoll Hardware Device Interface Specifications

Related: [[Specs/Laeradr]] · [[Specs/Laeradr/observability-and-io|Laeradr Edge-Tile I/O]] · [[Specs/Decisions/bootstrapping-stack|ADR-001]] · [[The Hermjoll Project]] · [[plan_dag]]

> **Status: Accepted (`R3-01` — Sealed `Done:`)** — All normative edge-tile hardware contracts shared across the cross-platform C# 15 / Avalonia simulator workbench (`R3-03`), future FPGA RTL, and custom ASIC/mainboard hardware have been approved by the human architect and sealed.

## Specification Documents

1. [[Specs/Hardware/io-capability-model|Edge-Tile I/O Capability Binding, Bulk Transfer & Effect Model]] (`R3-01 / io-cap-model` — `Accepted`)
   - `DeviceDirectory` (`actorId = 0`) + `Clock` (`actorId = 1`), single-claim boot provisioning & credit-based hot-plug/unplug lifecycle (`DeviceAttached` / `DeviceDetached` / `ManifestResyncRequired` with monotonic IDs and automatic detach revocation), hardware-tagged `CAP` permissions & generation revocation, zero-copy linear `BufferCap`/`EXT_MEM` DMA handoff, credit-based `Subscribe` event push + `Later[T]`, standardized `HardwareError` codes, and Verdandi `Linear` handles with `does Error[HardwareError]`.
2. [[Specs/Hardware/display-interface|Custom Display & Framebuffer Edge-Tile Interface]] (`R3-01 / display-spec` — `Accepted`)
   - Mandatory `RGBA8888` sRGB (64-byte-aligned stride) + optional `RGBA16F` HDR, `VSync` / `Mailbox` `BufferCap` presentation with `dirty_rect` and credit-gated `VSync` / `ModeChanged` events, plus reserved feature-flagged `SubmitCommandList` hook for `R5-01` (zero OpenGL/Vulkan/Metal).
3. [[Specs/Hardware/input-and-sensors|Keyboard, Pointer & 6-Axis IMU Event Streams]] (`R3-01 / input-spec` — `Accepted`)
   - Per-unit hot-pluggable logical devices (`Keyboard`, `Pointer`, `Imu`), USB HID Usage IDs + modifiers + optional UTF-8 codepoint, switchable Absolute/Relative pointer with coalesced motion and lossless discrete buttons/keys, and AR-ready unified 6-axis `Imu` with axis-presence flags (`IMU_HAS_LINEAR_ACCEL`, `IMU_HAS_ANGULAR_VEL`, reserved magnetometer), co-latched SI `f32` `(ax, ay, az)` m/s² + `(gx, gy, gz)` rad/s (`0..1000 Hz`, coalesce-to-latest + `SampleNow`).
4. [[Specs/Hardware/network-interface|Protocol-Agnostic Network Interface (NIC) Contract]] (`R3-01 / nic-spec` — `Accepted`)
   - Protocol-agnostic 64-bit-addressed L2-style frames (`1500..9000 B` MTU, FLIP `0x88F0` tag), linear `BufferCap` TX handoff + pre-posted `BufferCap` RX pool + `<= 64 B` inline fast path, and dual-mode simulator backing (local virtual switch + host UDP/IP encapsulation).
5. [[Specs/Hardware/audio-dsp-interface|Audio DSP Edge-Tile Peripheral Interface (Multi-Stream Mixing & UI Tap)]] (`R3-06` — `Accepted`)
   - `DeviceKind = 0x0007`, canonical planar IEEE 754 `f32` (`48 kHz` / `128`-frame quantum, optional `PCM16`/`PCM24`), acyclic `M -> N` routing matrix with ramped gain/pan/3D spatial panner + optional BIBO-validated per-bus EQ/dynamics + mandatory output safety soft-limiter, capability-gated `AudioTapCap` (`BufferCap` raw taps + `56 B` inline metering/16-band spectrum events), and dual-mode headless Virtual Clock + optional Avalonia host audio bridge (`R3-07`).

## Architectural Through-Line

- **Uniform actor-messaging hardware:** Peripherals are edge-tile actors—never MMIO register banks or interrupt tables.
- **Zero-coherence bulk I/O:** Linearity replaces cache coherence; moving a `BufferCap` transfers exclusive memory ownership between compute tiles and edge tiles.
- **Exact replay & fault injection:** Every peripheral integrates with `(MergeChoice, IoReply)` deterministic replay and `IFaultInjector` (`R2-04`) so multi-node hardware/network suites (`R3-05`, `R4-05`) are 100% reproducible.
