---
id: ADR-002
title: Native Self-Hosted HermjollOS Architecture, TCB Boundary, and Compiler/ISA Extensions
status: Accepted
date: 2026-12-11
dag_item: R7-01
tags:
  - adr
  - self-hosting
  - tcb
  - verdandi
  - laeradr
  - hermjoll-os
---

# ADR-002: Native Self-Hosted HermjollOS Architecture, TCB Boundary, and Compiler/ISA Extensions

Related: [[Specs/Decisions/bootstrapping-stack|ADR-001: Bootstrapping Stack]] · [[Specs/HermjollOS/native-boot-and-tcb|Native Boot, Scaled Mesh & Thin Wrapper Spec]] · [[Specs/HermjollOS/microkernel-abi|Microkernel ABI]] · [[Specs/Laeradr/isa-encoding|Laeradr ISA]] · [[Specs/Laeradr/tile-and-interconnect|Tile Architecture]] · [[Specs/Verdandi/syntax|Verdandi Syntax]] · [[Specs/Hardware/display-interface|Display Interface]] · [[plan_dag]]

> **Status: Accepted (`R7-01` — Sealed `Done:`; Decision 4 amended in `R8-03`)** — Reviewed and approved by the human architect on `2026-12-11` (with `16x16` default desktop mesh promoted in `R8-03` on `2026-12-18`). Governs Ring `R7` (`R7-02` through `R7-08`) and Ring `R8` native desktop defaults, including BSP deterministic parallel tile execution in `ChipSimulator`, `H3DC` display edge-tile rasterization, `CryptoEdgeActor`, Verdandi typed systems intrinsics, `16x16` default / `8x8` & `4x4` optional mesh scaling, and the native Verdandi-in-Verdandi `VerdandiMiniCompiler`.

---

## 1. Context

Rings `R0`–`R6` delivered the complete cross-platform C# 15 / .NET 11 bootstrapping implementation of the Hermjoll stack: Verdandi frontend/interpreter/compiler (`R1`–`R2`), Laeradr ISA codec & `4x4` `ChipSimulator` (`R2`), simulated hardware peripherals & Avalonia workbench (`R3`), capability microkernel, FLIP/HJOB caching, `T0`–`T3` orthogonal persistence, three-tier cryptographic identity & micro-Joule payments (`R4`), and the 3D spatial Gallery UX shell & desktop launcher (`R5`–`R6`).

However, as audited in `R7-01`, the Ring `R6` desktop host (`Hermjoll.OS.Host` / `Hermjoll.Desktop`) still executes the OS kernel, persistence, FLIP networking, identity/payments, 3D Gallery compositor, and shell apps **in C# on the host runtime**, using `ChipSimulator` only to execute isolated demo `.lbc` computations. Furthermore, `Hermjoll.Desktop` renders host-side Avalonia toolbar/drawer chrome that bypasses simulated HID hardware.

**Ring `R7` goal:** Transition to a **genuinely self-hosted HermjollOS** where **100% of the operating system** — TCB, capability microkernel, HJOB/FLIP networking, orthogonal persistence, three-tier identity/Argon2id Vault Gate, micro-Joule micropayments, 3D Gallery scene graph, HVGF Noto typography layout, input routing, and all core shell apps — compiles to Laeradr `.lbc` bytecode and **executes directly on the scaled `ChipSimulator`**, leaving **only simulated Laeradr silicon, simulated hardware edge tiles, and a thin Avalonia framebuffer/HID/audio/socket/disk wrapper** in C#.

---

## 2. Audit of Concrete Gaps in the Sealed `R0`–`R6` Codebase

Direct inspection of `verdandi/`, `laeradr/`, and `os/` identified five foundational gaps that `R7-02` and `R7-03` must close before the native OS (`R7-04`–`R7-08`) can compile and run on-chip:

1. **Verdandi Systems Language Gaps (`verdandi/frontend/`, `verdandi/compiler/`):**
   - No bitwise/shift/rotate or wrapping/saturating arithmetic syntax (despite `OpBit` and `IntOp.*Wrap/*Sat` already existing in Laeradr ISA).
   - No numeric width/sign/float conversions (`i32 <-> u32 <-> u64 <-> u8 <-> f32 <-> f64`) and all integer literals default to `i32` with strict same-type binary op checks.
   - `Array[N, T]` has no literals, indexing (`a[i]` / `a[i] = v`), or `ChunkOp`/`ExtMemOp` lowering; `string` has no byte inspection, slicing, or concatenation.
   - No monomorphization pass for generic structs/functions or multi-impl interface dispatch (`TryFindUniqueMethodTemplate` currently succeeds only when a single struct implements a method name).
   - No multi-module `.lbc` compilation or linking (`IsaCodeGenerator.Emit` emits `Imports: []`, and `TileEngine.ExpandRefNode` currently rejects `RefTarget.ExternalImport` with `ContractViolation`).
   - No restricted intrinsic / `extern lasm` bridge for raw `CAP` handles, `BufferCap` DMA, or edge-tile `SEND`s.
2. **Laeradr ISA & Edge-Tile Bridge Gaps (`laeradr/isa/`, `laeradr/simulator/`, `laeradr/peripherals/`):**
   - `EXT_MEM` (`MemoryHierarchy`) currently backs `Load`/`Store` with an unguarded `Dictionary<ulong, ulong>` completely disconnected from `PeripheralBus.Buffers` (`BufferCapTable`).
   - `TileEngine.ExecuteSend` cannot pass `(CommandOrTag, Argument, PayloadBytes/BufferCap)` simultaneously to `IEdgeTileActor`, and `HandleIncomingSendMsg` **drops `EdgeIoResponse.PayloadBytes`** (returning only `ScalarResult`).
   - `PeripheralBus.DeliverPushedEvent` queues HID/NIC/Audio/Display events into a C# `SinkMailbox` instead of injecting `SEND_MSG` into `ChipSimulator.Router` / tile `MERGE` mailboxes.
   - Missing hardware edge tiles: **`DiskEdgeActor`** (`DeviceKind.LocalStorage = 0x0006`, already reserved), **`EntropyEdgeActor`** (`DeviceKind.Entropy = 0x0005`, already reserved), and (pending Decision 2 below) **`CryptoEdgeActor`** (`DeviceKind.CryptoEngine = 0x0008`).
   - `DisplayEdgeActor.HandleSubmitCommandList(0x0106)` currently returns `ContractViolation` instead of executing `H3DC` v1 command buffers.
3. **Simulator Scaling & Multi-Residency Gaps (`laeradr/simulator/`):**
   - `ChipSimulator.Step()` runs a single-threaded 1-interaction/tile/cycle loop (~12–16M interactions/s total on `4x4`) with heap-allocated `InterconnectMessage` classes.
   - `ChipSimulator.LoadContainer` resets the entire chip to a single container rather than supporting multi-bundle residency (`RegisterCodeBundle`) for dynamically spawned compartments.
   - Spilled regions have no automatic demand-restore on `PROXY` interaction.

---

## 3. Architectural Decisions (Accepted)

### 3.1 Minimal TCB Split: Raw `.lasm` IR vs. Pure Verdandi

We adopt a **strict minimal-TCB split** keeping raw Laeradr assembly (`.lasm`) to the smallest auditable core (`~400–800 LOC`) that requires privileged ISA capabilities (`AllowPrivilegedCapConstruction = true`) or bare-metal tile/DMA glue, while writing **every policy-bearing OS subsystem in memory-safe, linear-typed Verdandi**:

| Layer | Implementation Language | Location | Privileges & Scope |
|---|---|---|---|
| **Tier 0: Bare-Metal TCB Bootstrap** | **Raw `.lasm` IR** (`~400–800 LOC`, formally audited) | `os-native/tcb/` | Boot ROM entry (`@tcb_boot`), holding the sole hardware `DeviceDirectory (0)` & `Clock (1)` `CAP`s; `"HBMF"` `BootManifest` loading & fail-closed verification trigger; raw `CAP` minting/attenuation/revocation trampolines; `EXT_MEM`/`BufferCap` DMA wrappers; edge-tile `SEND` marshaling; `BudgetSlice` preemption trap & `TcbPreviewSandbox` / A-B TCB hot-swap hook. |
| **Tier 1: Capability Microkernel** | **Pure Verdandi** | `os-native/microkernel/` | `CompartmentManager`, capability table & revocable `Membrane`s, hierarchical `BudgetSlice` conservation & fair scheduler, Erlang/OTP `Supervisor` trees, `DeviceDirectory` driver binding, `LogStream` / `InspectPort` / `CodeUpgrade` ports, `MachineAdminCapSet`. |
| **Tier 2: Network & Persistence** | **Pure Verdandi** | `os-native/network/`, `os-native/persistence/` | `HJOB` content-addressed Merkle store, `SignedRoot` & `DeltaJournal`, `S3-FIFO` cache, `T0`–`T3` orthogonal persistence (`HGAL` snapshots, power-loss recovery, offline `ForkConflict` merge), native `FLIP` peer router (1-RTT PQ handshake orchestration, peer discovery, `ActorSend`, `PushBlock`, NAT relay) directly over `NicEdgeActor` and `DiskEdgeActor`. |
| **Tier 3: Identity & Micropayments** | **Pure Verdandi** | `os-native/identity/`, `os-native/payments/` | Three-tier `Machine -> Domain -> Persona` identity hierarchy, `Argon2id` + `ChaCha20-Poly1305` sealed `vault.hvl` state machine (Pre-3D Vault Gate), offline/online introductions, `OwnershipTransferCert`, micro-Joule (`μJ`–`GJ`) notional viewing metering, creator quotes, reciprocal compute/storage credits. |
| **Tier 4: 3D UX Shell & Core Apps** | **Pure Verdandi** | `os-native/ux-shell/`, `os-native/apps/` | 3D curved Gallery scene graph (`5.0 m` radius, `3:4` portrait slots, drag-and-drop with neighbor snap-back, middle-drag yaw/Y-pan, FOV zoom), `InputRouter` & `InputLockGuard`, `HVGF` Noto typography shaping (`UAX #29`/`#9`/`#14`, Latin diacritics, Arabic contextual shaping), `H3DC` v1 command-list generation, Julian Date + Proleptic Gregorian UTC clock HUD, and all 7 native apps (`Pre-3D Vault Lock`, `System Status` + `System Log`, `Guide`, `Persona Picker`, `Journal/Mesh`, `Contacts`, `Live Verdandi Code`). |
| **Tier 5: Hardware Host Wrapper** | **C# 15 / .NET 11 + Avalonia UI** *(hardware emulation ONLY)* | `os/desktop/Hermjoll.NativeDesktop/` | `ChipSimulator` + `PeripheralBus` + simulated edge tiles (`DeviceDirectory`, `Clock`, `Display`, `Keyboard`, `Pointer`, `Imu`, `Nic`, `Entropy`, `Disk`, `AudioDsp`, `Crypto`) + pure RGBA `WriteableBitmap` viewport and raw HID/audio/socket/disk bindings. **Zero OS logic, zero OS UI chrome.** |

### 3.2 Zero-C#-OS-Logic Invariant

To guarantee Ring `R7` never silently falls back to C# OS code, **`Hermjoll.NativeDesktop`** enforces a **mechanically verified assembly-graph boundary** (checked automatically by a `R7-08` acceptance test):

- **Allowed project references:** `Laeradr.Isa`, `Laeradr.Simulator`, `Laeradr.Peripherals`, `Laeradr.Peripherals.Audio`, and Avalonia UI packages.
- **Strictly forbidden project/assembly references:** `Hermjoll.OS.Microkernel`, `Hermjoll.OS.Persistence`, `Hermjoll.OS.IdentityPayments`, `Hermjoll.OS.UxShell`, `Hermjoll.OS.Host`, `Hermjoll.Network.CacheEngine`, `Verdandi.Frontend`, `Verdandi.Interpreter`, and `Verdandi.Compiler`.
- **Forbidden host UI chrome:** `Hermjoll.NativeDesktop` presents **only** the simulated display framebuffer (plus window chrome for title/close/resize). There is no C# Vault passphrase box, no C# toolbar, and no C# Peers/FLIP drawer; every interactive control is rendered natively by Verdandi OS compartments inside the Display framebuffer and driven strictly through `KeyboardEdgeActor` / `PointerEdgeActor`.

### 3.3 Hardware Edge-Tile Boundaries (Display `H3DC` & Crypto/Entropy/Disk)

| Edge Tile | `DeviceKind` | Proposed Hardware Contract | Rationale |
|---|---|---|---|
| **`DisplayEdgeActor` (`H3DC` v1)** | `0x0002` *(existing)* | Wire `SubmitCommandList (0x0106)` (`FEATURE_COMMAND_LIST`) to execute Hermjoll's custom `H3DC` v1 command buffers (`Clear`, `FillRoundedRect`, `BlitCurvedQuad`, `DrawSdfGlyph`, `DrawCurvedShadow`, `SetClipRect`, `BlendLayer`) directly into the target framebuffer `BufferCap` (still **zero OpenGL/Vulkan/Metal**). | Per `ADR-001` & `SPEC-HARDWARE-DISPLAY`: rasterizing `921,600` pixels at 60 FPS in software-simulated interaction nets leaves `< 2` interactions/pixel. Executing Hermjoll's own `H3DC` command list on the display edge tile preserves 100% Verdandi ownership of 3D math, scene graph, layout, and typography while hitting real-time 60 FPS and matching the Stage 3 FPGA display controller 1:1. |
| **`EntropyEdgeActor`** | `0x0005` *(reserved)* | `GetRandomBytes(count <= 4096)` into a `BufferCap` or inline chunk, strictly recorded via `IoReply` for deterministic replay. | Real hardware TRNG/CSPRNG source; cannot be fabricated deterministically inside pure interaction nets without a hardware seed. |
| **`DiskEdgeActor`** | `0x0006` *(reserved)* | Capability-gated raw 4 KiB block device (`GetDiskInfo`, `ReadBlocks`, `WriteBlocks`, `FlushBarrier`, `TrimBlocks`) over `BufferCap` DMA, backed by a single raw host disk image file (`.hdsk`) per machine instance with crash-safe fsync barriers. | Exposes realistic raw block hardware (matching Stage 3/4 NVMe/flash) so 100% of `HJOB` framing, `SignedRoot` journaling, `DeltaJournal`, and `vault.hvl` persistence live in native Verdandi `os-native/persistence/`. |
| **`CryptoEdgeActor`** | `0x0008` *(new, accepted)* | Stateless, deterministic, replay-logged (`IoReply`) hardware crypto engine exposing `Sha256`, `ChaCha20Poly1305Seal/Open`, `Ed25519Keygen/Sign/Verify`, `X25519Keygen/Dh`, `MlKem768Keygen/Encap/Decap`, `MlDsa65Keygen/Sign/Verify`, and `Argon2idDerive` over `BufferCap` DMA. | Matches real modern SoCs (ARMv8 Crypto / Apple SEP / RISC-V Zk). Keeps Argon2id (64 MiB memory-hard) and PQ lattice operations (`ML-KEM-768`, `ML-DSA-65`) interactive (< 200 ms) on `ChipSimulator` while keeping 100% of key management, vault state machine, PQ-FLIP protocol, and capability policy in native Verdandi. |

---

## 4. Laeradr ISA & Runtime Bridge Extensions (`R7-02`)

Minimal, backwards-compatible extensions to `Laeradr.Isa` (`.lbc` v1/v2) and `Laeradr.Simulator` preserving 100% of existing `R2`–`R6` differential tests:

1. **Capability-Gated `EXT_MEM` Bound to `BufferCapTable`:**
   - `ExtMemOp` (`Load`, `Store`, `LoadChunk`, `StoreChunk`, plus new sub-ops `LoadU8`, `StoreU8`, `LoadU32`, `StoreU32`, `CopyRange`, `FillZero`) accepts a **`BufferCap` descriptor** `(bufferId: u32, generation: u32)` + `byteOffset: u32` rather than a raw global `ulong` address.
   - `TileEngine` validates ownership (`BufferOwner.ComputeOwned`), `generation`, bounds (`offset + width <= ByteLength`), and `CapPermissions` (`Read`/`Write`) in `O(1)` directly over flat `byte[]` spans (`0 B` heap allocs).
   - Legacy raw-address `MemoryHierarchy` remains available only when `BufferCap` binding is not active (for backwards compatibility with `R2-04` unit tests).
2. **Structured Edge-Tile `SEND` & Full `EdgeIoResponse` Delivery:**
   - Outbound `SEND` to a hardware-tagged `CAP` accepts a canonical 3-tuple or `Tag(CommandOrTag)` carrying `(Argument: u64, Payload: Chunk | BufferCap | None)` without erasing `Aux0`.
   - Inbound `EdgeIoResponse` delivers a structured 3-tuple `(StatusCode: u32, ScalarResult: u64, Payload: Chunk | BufferCap | None)` to the caller's `Later[T]` — preserving full `DeviceManifest`, `CapabilityToken`, `JulianDateClockReading`, `DisplayInfo`, `NicInfo`, and `DiskInfo` payloads!
   - `PeripheralBus.DeliverPushedEvent` directly enqueues `InterconnectMessage(SendMsg)` into `ChipSimulator.Router` targeting the subscriber's `MERGE` mailbox (credit-gated, deterministic replay logged).
3. **Compact ISA Compute Completions:**
   - `BitOp`: add `Not(8)`, `Rotl(9)`, `Rotr(10)`, `Ctz(11)`, `Bswap(12)`.
   - `IntOp`: add `SignExtend(19)`, `ZeroExtend(20)`, `Truncate(21)` for clean `i8/u8/i16/u16/i32/u32/i64/u64` conversions.
   - `FltOp`: add `Abs(12)`, `Floor(13)`, `Ceil(14)`, `Min(15)`, `Max(16)` (transcendentals `Sin`/`Cos`/`Atan2` remain polynomial implementations in `verdandi/stdlib` per our prior ISA decision!).
4. **Multi-Bundle Residency & `ExternalImport` Resolution:**
   - `ChipSimulator` adds `RegisterCodeBundle(ContentHash, LaeradrContainer)` and `SpawnActorFromBundle(ContentHash, entryTemplate, initialTile, regionId, rootCaps)` without resetting running tiles.
   - `TileEngine.ExpandRefNode` resolves `RefTarget.ExternalImport` via the chip's `CodeBundleRegistry` (keyed by `(ContentHash, memberIdx)`), replacing the current `ContractViolation` stub.

---

## 5. Verdandi Compiler, Linker & Systems Stdlib Extensions (`R7-03`)

Minimal, grammar-clean extensions to `Verdandi.Frontend`, `Verdandi.Compiler`, and a new `verdandi/stdlib/` package:

1. **Bitwise, Wrapping/Saturating Arithmetic & Numeric Conversions (Accepted Syntax — Typed Method Intrinsics):**
   - To preserve Verdandi's unambiguous LL(k) grammar (no infix precedence hierarchy and no collision with `|` union / `&` intersection types), numeric primitives expose zero-overhead compiler-intrinsic methods compiled directly to single Laeradr `OpBit`/`OpInt`/`OpFlt` nodes:
     - Bitwise: `x.BitAnd(y)`, `x.BitOr(y)`, `x.BitXor(y)`, `x.BitNot()`, `x.Shl(bits)`, `x.Shr(bits)`, `x.Sar(bits)`, `x.Rotl(bits)`, `x.Rotr(bits)`, `x.Clz()`, `x.Ctz()`, `x.Popcnt()`, `x.Bswap()`.
     - Wrapping/saturating: `x.AddWrap(y)`, `x.SubWrap(y)`, `x.MulWrap(y)`, `x.AddSat(y)`, `x.SubSat(y)`, `x.MulSat(y)`.
     - Conversions & float helpers: `x.ToU8()`, `x.ToU16()`, `x.ToU32()`, `x.ToU64()`, `x.ToI32()`, `x.ToI64()`, `x.ToF32()`, `x.ToF64()`, `x.Sqrt()`, `x.Abs()`, `x.Floor()`, `x.Ceil()`.
   - Typed numeric literals via contextual type inference (e.g., `let x : u64 = 42` or explicit suffix `42u64`, `0xFFu8`, `1.5f32`).
2. **Arrays, Byte Slices, `BufferCap` & Indexing:**
   - Array literals `[a, b, c]` and repeat syntax `[0u8; 64]`.
   - Indexing expressions `a[i]` and indexed mutation `a[i] = v` (plus multi-level field mutation `a.b.c = v`), lowering to `ChunkOp` (`<= 64 B`) or `ExtMemOp` (`BufferCap`-backed linear byte arrays).
   - Built-in `string` byte access (`s.ByteLen()`, `s.ByteAt(index)`, `s.Slice(start, length)`, `s.Concat(other)`).
3. **Compile-Time Monomorphization:**
   - Specialize generic `struct`/`func`/`interface` instantiations into concrete `LaeradrTemplate`s during lowering — eliminating the current single-impl `TryFindUniqueMethodTemplate` limitation with zero runtime dispatch tables.
4. **Restricted `extern lasm` Intrinsic Boundary:**
   - Only modules annotated `@tcb` or living in `verdandi/stdlib/core/intrinsic` may declare `extern lasm` stubs bound to raw `.lasm` TCB templates (`@tcb_io_send`, `@tcb_buf_read_u32`, `@tcb_cap_attenuate`, etc.). Ordinary user compartments cannot construct privileged `CAP`s or invoke raw hardware templates (`IsaValidator` fail-closed).
5. **Multi-Module Compilation & Content-Addressed `.lbc` Linker (`verdandi/compiler/linking/`):**
   - `VerdandiCompiler.CompileProject(IReadOnlyList<SourceModule>)` compiles multi-namespace module graphs, emitting `ImportTable` entries referencing dependency `ContentHash`es.
   - `LbcLinker` links a DAG of compiled `.lbc` modules + embedded binary asset chunks (e.g., `NotoSans-Regular.hvgf`, `NotoSansMono-Regular.hvgf`, `NotoSansArabic-Regular.hvgf`) into either (a) individual content-addressed `CodeBundle`s per OS service (installed in `"HBMF"` `BootManifest`), or (b) a self-contained signed native boot image (`"HNBI"`).
   - Dead-template elimination + SHA-256 deduplication across shared `stdlib` templates.
6. **Native Verdandi Systems Stdlib (`verdandi/stdlib/`):**
   - `Std.Bytes` & `Std.Codec`: zero-copy `BufferCap` binary readers/writers (LE `u16/u32/u64/i64/f32`), UTF-8 decoder/validator, hex/base64.
   - `Std.Collections`: fixed-capacity/arena-backed `Vec[T]`, `RingBuf[T]`, `HashMap[K, V]` (Robin Hood open addressing, `O(1)` expected), `S3FifoCache`.
   - `Std.Math`: `Vec2/Vec3/Vec4`, `Mat4`, `Quat`, fast polynomial `Sin`/`Cos`/`Tan`/`Atan2` (`< 1e-6` error), `JulianDate` (split `i64 Jdn` + `u64 DayFractionNs`) & Proleptic Gregorian UTC formatter.
   - `Std.Io`: typed linear capability wrappers around `DeviceDirectory`, `Clock`, `Display` + `H3DC` encoder, `Keyboard`/`Pointer`/`Imu`, `Nic`, `Disk`, `Entropy`, `AudioDsp`, and `Crypto`.

---

## 6. In-OS `Live Verdandi Code` Execution Path

To honor the Zero-C#-OS-Logic invariant even when the user edits and clicks **Run** inside the in-Gallery `Live Verdandi Code` compartment (`R7-07` / `R7-08`):

- **Proposed Phase 1 (`R7-07`):** Ship a compact **native Verdandi compiler compartment (`VerdandiMiniCompiler`, written in Verdandi)** inside the signed `.lbc` boot image that compiles Verdandi functions/expressions directly to Laeradr `.lbc` templates on-chip, validates them via an on-chip `IsaValidator`, and spawns/runs them in a fresh capability-confined child compartment on `ChipSimulator` — achieving true on-chip live coding with zero C# compiler involvement!
- **Future Phase 2 (Post-R7):** Expand `VerdandiMiniCompiler` to full self-hosting of the entire Verdandi language compiler.

---

## 7. Approved Architectural Decisions (Signed Off 2026-12-11)

All five Ring `R7` boundary decisions plus parallel tile execution were explicitly approved by the human architect on `2026-12-11`:

| # | Decision Topic | Approved Choice |
|---:|---|---|
| **1** | **Display Rasterizer Boundary** | Wire `DisplayEdgeActor.SubmitCommandList (0x0106)` to execute Hermjoll's custom `H3DC` v1 command buffers emitted by native Verdandi `os-native/ux-shell` (zero OpenGL/Vulkan/Metal, 60 FPS interactive, matches Stage 3 FPGA display silicon). |
| **2** | **Cryptography Hardware Boundary** | Add stateless, deterministic, replay-logged `CryptoEdgeActor` (`DeviceKind = 0x0008`) alongside `EntropyEdgeActor` (`0x0005`) for primitive crypto ops (`SHA-256`, `ChaCha20-Poly1305`, `Ed25519`, `X25519`, `ML-KEM-768`, `ML-DSA-65`, `Argon2id`), keeping 100% of identity, vault, FLIP, and HJOB policy in native Verdandi. |
| **3** | **Verdandi Bitwise, Wrapping & Cast Syntax** | Typed intrinsic methods (`x.BitAnd(y)`, `x.Shl(bits)`, `x.AddWrap(y)`, `x.ToU64()`) + `a[i]` indexing + literal suffixes (`42u64`, `0xFFu8`), preserving Verdandi's unambiguous LL(k) grammar and avoiding `|`/`&` type-operator ambiguity. |
| **4** | **Default Desktop Laeradr Mesh Size** | **`16x16`** (`256` tiles, `256 MiB` on-chip SRAM, `HighScale` — promoted from `8x8` in `R8-03` on `2026-12-18`) as the default desktop OS profile, with **`8x8`** (`DesktopNative`) and **`4x4`** (`CompactTest`) retained via `--mesh` and verified by `1x -> 8x` scaling benchmarks. |
| **5** | **In-OS `Live Verdandi Code` Execution** | Ship the native Verdandi-in-Verdandi `VerdandiMiniCompiler` compartment inside the signed `.hnbi` boot image so user code compiles and executes 100% on-chip with zero C# compiler references. |
| **6** | **Parallel Tile Simulation (`R7-02`)** | Run `ChipSimulator` tiles **in parallel** across host CPU cores via deterministic Bulk Synchronous Parallel (BSP) epochs (`EpochBatchSize = 64..256` local steps/tile, lock-free tile-private outboxes, canonical `(SourceTileId, LocalSeq)` barrier merge, `0 B` steady-state hot-loop allocs, cross-grid `(MergeChoice, IoReply)` replay invariance). |
