---
id: SPEC-OS-NATIVE-BOOT
title: Native Self-Hosted HermjollOS Boot, Scaled Laeradr Mesh Profile, and Thin Host Wrapper Contract
status: Accepted
date: 2026-12-11
dag_item: R7-01
tags:
  - spec
  - hermjoll-os
  - laeradr
  - self-hosting
  - boot
  - tcb
  - mesh-scaling
---

# Native Self-Hosted HermjollOS Boot, Scaled Laeradr Mesh Profile, and Thin Host Wrapper Contract

Related: [[Specs/Decisions/native-self-hosted-os|ADR-002: Native Self-Hosted OS]] · [[Specs/Decisions/bootstrapping-stack|ADR-001: Bootstrapping Stack]] · [[Specs/HermjollOS/microkernel-abi|Microkernel ABI]] · [[Specs/HermjollOS/capability-model|Capability Model]] · [[Specs/HermjollOS/orthogonal-persistence|Orthogonal Persistence]] · [[Specs/Laeradr/tile-and-interconnect|Tile & Interconnect]] · [[Specs/Hardware/display-interface|Display Interface]] · [[Specs/Governance/protocol-versioning-and-reset|R9-03 NetworkEpoch & Steward Trust Anchor]] · [[plan_dag]]

> **Status: Accepted (`R7-01` — Sealed `Done:`; defaults updated in `R8-03`)** — Approved normative companion specification to [[Specs/Decisions/native-self-hosted-os|ADR-002]] defining (1) scaled `16x16` default / `8x8` & `4x4` optional Laeradr mesh profiles and required deterministic BSP parallel tile execution (`R7-02`, `R8-04`), (2) native bare-metal `.lasm` TCB boot and `"HNBI"` signed boot image layout (`R7-04` / `R7-08`), and (3) the strict hardware-only Avalonia wrapper contract (`1920x1080` default viewport, full mixed-case HID forwarding, zero-config localhost UDP underlay discovery) for `Hermjoll.NativeDesktop` (`R7-08`, `R8-04`).

---

## 1. Scaled Laeradr Mesh Profiles (`R7-02`)

### 1.1 Standard Chip Profiles

`ChipSimulator` remains parameterized by `(Width, Height, SlotsPerTile, ActiveQueueCapacity, ClusterSramBytes)`, with three normative profiles:

| Profile | Grid | Tiles | `SlotsPerTile` (`16 B` each) | Total On-Chip Tile SRAM | Cluster SRAM (`T0` Spill) | Target Use Case |
|---|---:|---:|---:|---:|---:|---|
| **`CompactTest`** | `4x4` | `16` | `32,768` (`512 KiB`) | `8 MiB` | `16 MiB` | Fast unit tests, differential parity (`R2-05`), minimal multi-node clusters. |
| **`DesktopNative`** | **`8x8`** | **`64`** | **`65,536` (`1 MiB`)** | **`64 MiB`** | **`128 MiB`** | Compact multi-instance workstations (`--mesh 8x8`) and acceptance clusters. |
| **`HighScale`** *(default OS, `R8-03`)* | **`16x16`** | **`256`** | **`65,536` (`1 MiB`)** | **`256 MiB`** | **`256 MiB`** | Default desktop `Hermjoll.NativeDesktop` boot (`--mesh 16x16`), heavy multi-compartment workloads, and FPGA/ASIC sizing studies. |

### 1.2 Default `8x8` Tile Placement & Compartment Zones

Honoring Verdandi's `@together` / `@spread` / `@pin` hints and `BudgetSlice.tile_mask` (`u64` directly covers all 64 tiles of `8x8`; for `16x16`+, `tile_mask` extends to a 4-word `u64[4]` bitset in `BudgetSlice` v2):

| Tile Coordinates (`8x8`) | Tile Count | Primary Resident Role | Priority Class |
|---|---:|---|---|
| `(0, 0)` | `1` | **Bare-Metal `.lasm` TCB (`@tcb_boot`) & `RootCompartmentManager`** | `RealtimeUi` (pinned) |
| `(1, 0)..(3, 0)` | `3` | **Microkernel (`CapabilityTable`, `Scheduler`, `Supervisor`, `DeviceDirectory` driver bindings)** | `RealtimeUi` |
| `(4, 0)..(7, 0)` | `4` | **Persistence & `HJOB` Store (`DiskEdgeActor` driver, `S3-FIFO`, `SignedRoot`/`DeltaJournal`, `ChipMemPager`)** | `Interactive` |
| `(0, 1)..(3, 1)` | `4` | **Native `FLIP` Router (`NicEdgeActor` driver, PQ handshake state, `ActorSend`, `PushBlock`, NAT relay)** | `Interactive` |
| `(4, 1)..(7, 1)` | `4` | **Identity, `Argon2id` Vault Gate & Micro-Joule Payments (`Entropy` + `Crypto` edge bindings)** | `Interactive` |
| `(0, 2)..(7, 3)` | `16` | **3D Gallery UX Shell (`GallerySceneGraph`, `InputRouter`, `HVGF` Noto Bidi/Arabic layout, `H3DC` builder, `AudioDsp` pose bridge)** | `RealtimeUi` |
| `(0, 4)..(7, 5)` | `16` | **Built-in Native Apps (`Vault Lock`, `System Status` + `System Log`, `Guide`, `Persona Picker`, `Journal/Mesh`, `Contacts`, `Live Verdandi Code`)** | `Interactive` |
| `(0, 6)..(7, 7)` | `16` | **Dynamic User Compartments & `TcbPreviewSandbox` / Cilk Work-Stealing Spillover Pool** | `Interactive` / `Background` |

*Note:* Compartments remain free to work-steal across permitted tiles in their `tile_mask`; the table defines initial boot pinning to minimize cross-tile wire latency between tightly coupled services.

### 1.3 Bulk Synchronous Parallel (BSP) Deterministic Tile Execution

To scale throughput across host CPU cores **without sacrificing interaction-net confluence or deterministic replay**:

1. **Epoch Structure (`EpochBatchSize = 64..256` local steps/tile/epoch):**
   - **Phase A — Parallel Local Reductions:** Active tiles execute up to `EpochBatchSize` purely tile-local interactions in parallel across a dedicated host worker pool (`Environment.ProcessorCount` threads, zero per-epoch task allocations via reusable barrier latches).
     - Each tile writes outbound cross-tile frames (`INTERACT`, `SEND_MSG`, `MIGRATE`, `STEAL_REQ`) into its own **tile-private value-struct outbox** (`StructRingBuffer<InterconnectFrame>`) — zero locks, zero heap allocations.
     - Each tile writes `MergeChoice` replay events into its own **tile-private replay buffer**.
     - `EXT_MEM` accesses read/write directly against immutable-metadata `BufferCap` slabs (exclusive `ComputeOwned` ownership guarantees data-race freedom).
   - **Phase B — Deterministic Barrier & Interconnect Delivery:**
     - Once all tiles finish Phase A, the coordinator merges tile outboxes in strict ascending `(SourceTileId, LocalSeq)` order into destination tile inboxes (`O(total_outbox_msgs)`).
     - Delivers outbound edge-tile `SEND_MSG`s to `PeripheralBus` in canonical `(SourceTileId, LocalSeq)` order, records `IoReply` entries, and enqueues replies into caller tile inboxes.
     - Drains pending hardware-pushed events (`Keyboard`, `Pointer`, `Imu`, `Nic` RX, `Display` VSync/ModeChanged, `AudioDsp` quantum) from `PeripheralBus` and injects `SEND_MSG`s directly into subscribed tile `MERGE` mailboxes (credit-gated, logged to `ReplayRecorder`).
     - Runs periodic work-stealing (`STEAL_REQ`) and automatic region spilling/demand-restore.
2. **Automatic Demand-Restore for Spilled Regions:**
   - When an incoming `INTERACT` or `SEND_MSG` targets a `RegionId` currently resident in `ClusterSram` or `OffChip`, Phase B automatically restores its zero-fixup `RegionImage` into the tile (evicting the coldest non-root region if needed) before Phase A resumes.
3. **Performance & Scaling Targets (`R7-02` Gate):**
   - **Throughput:** `>= 60M` aggregate interactions/sec on an 8-core host in `Release` (`>= 1M` interactions per 16.6 ms 60 FPS frame) on `8x8` and `16x16` meshes.
   - **Allocation discipline:** **`0 B`** steady-state per-interaction heap allocation in both Phase A and Phase B.
   - **Replay equivalence:** Identical `(MergeChoice, IoReply)` replay log produces bit-identical final root values and framebuffer SHA-256 hashes across `1x1`, `4x4`, `8x8`, and `16x16` meshes.
   - **Scaling ceiling:** Separate-tree `1x -> 8x` scaling benchmarks (`benchmarks/laeradr-scaled-sim/`) MUST pass `<= 9.0x` work and allocation ratios across workload sizes and tile counts.

---

## 2. Bare-Metal `.lasm` TCB & Signed Native Boot Image (`R7-04`, `R7-08`)

### 2.1 Signed Native Boot Image Format (`"HNBI"` — `.hnbi` / `.lbc` Super-Bundle)

The offline build pipeline (`os-native/boot-image/`) compiles all native OS modules (`os-native/tcb`, `microkernel`, `network`, `persistence`, `identity`, `payments`, `ux-shell`, `apps`, plus `verdandi/stdlib`) and packages them into a single immutable, content-addressed, PQ-signed boot image:

| Offset | Field | Type | Description |
|---:|---|---|---|
| `0` | `magic` | `[u8; 4]` | `"HNBI"` (`0x48, 0x4E, 0x42, 0x49`) |
| `4` | `version` | `u16` | `1` (little-endian) |
| `6` | `flags` | `u16` | Reserved (`0`; unknown non-zero fails closed) |
| `8` | `boot_manifest_offset` | `u64` | Byte offset of signed `"HBMF"` `SignedRoot` (`R4-01`) |
| `16` | `boot_manifest_length` | `u32` | Byte length of `"HBMF"` `SignedRoot` |
| `20` | `tcb_bundle_hash` | `[u8; 32]` | SHA-256 `ContentHash` of the `.lasm` TCB `.lbc` bundle |
| `52` | `bundle_count` | `u32` | Number of embedded `.lbc` `CodeBundle` records (`1..256`) |
| `56` | `asset_count` | `u32` | Number of embedded immutable asset blobs (e.g., Noto `HVGF` font files, Guide docs) |
| `60` | `reserved` | `u32` | Must be `0` |
| `64` | `bundle_dir` | `BundleEntry[]` | `(content_hash: [u8; 32], offset: u64, length: u32, kind: u16 [0=TcbLasm, 1=VerdandiService, 2=App], flags: u16)` |
| `...` | `asset_dir` | `AssetEntry[]` | `(asset_id_utf8[32], content_hash: [u8; 32], offset: u64, length: u32, reserved: u32)` |
| `...` | `payload_blobs` | `byte[]` | 64-byte-aligned `.lbc` bundles + `"HBMF"` `SignedRoot` + `HVGF` asset blobs |

- **Integrity invariant:** Every `BundleEntry` and `AssetEntry` MUST match its SHA-256 `content_hash` AND be enumerated in the PQ-signed `"HBMF"` `BootManifest`. Any mismatch, unknown flag, or invalid signature halts boot with `ERR(BootVerificationFailed)` before any OS service spawns.
- **Network Epoch & Governance Steward Anchor (`R9-03` — [[Specs/Governance/protocol-versioning-and-reset]]):** `"HBMF"` carries the immutable `(network_id: u32, network_epoch: u32)` coordinates for this boot image, and `BootTrustAnchorCap` carries an optional `3-of-5` (`Hybrid Ed25519 + ML-DSA-65`) **`StewardTrustAnchor`** strictly for verifying in-band `"HESN"` `EpochSunsetNotice` advisories (strictly separate from any `R9-02` `DomainComplianceAnchor`, with zero remote device-bricking or disk-wipe authority). Upgrading across an epoch cutover bumps `NativeBootTrustAnchor.min_epoch` and supports **Selective Local Archive Import** of verified local user documents/notes/code into a fresh `Epoch E + 1` Persona/vault.

### 2.2 Cold-Boot Flow on Simulated Silicon (Zero C# OS Participation)

1. **Hardware Reset (Boot ROM in `ChipSimulator`):**
   - Loads the immutable `"HNBI"` file into read-only Boot ROM `BufferCap` (simulating onboard SPI/NOR flash).
   - Verifies the `.lasm` TCB bundle's SHA-256 hash against `tcb_bundle_hash`, runs `IsaValidator(AllowPrivilegedCapConstruction = true)`, registers it on Tile `(0, 0)`, and invokes `@tcb_boot` passing **exactly four hardware-tagged `CAP`s**:
     1. `DeviceDirectoryCap` (`actorId = 0`, full `Admin`)
     2. `ClockCap` (`actorId = 1`, `Read | Admin`)
     3. `BootRomBufferCap` (`Read`-only `BufferCap` containing `"HNBI"`)
     4. `BootTrustAnchorCap` (`Read`-only `BufferCap` containing the board's immutable PQ root public key + monotonic anti-rollback epoch register)
2. **Stage 1 — TCB Boot Verification (`.lasm` on Tile `(0, 0)`):**
   - `@tcb_boot` subscribes to `DeviceDirectory`, enumerates attached edge tiles, claims `CryptoEdgeActor` (`0x0008`, if present) and `EntropyEdgeActor` (`0x0005`), and verifies `"HBMF"` `BootManifest`'s `Hybrid Ed25519 + ML-DSA-65` signature and `boot_rollback_epoch`.
   - Registers every verified `.lbc` `CodeBundle` into the chip's `CodeBundleRegistry` and validates each with `IsaValidator(AllowPrivilegedCapConstruction = false)`.
3. **Stage 2 — Native Verdandi OS Service Bring-Up:**
   - `@tcb_boot` spawns the native Verdandi `RootMicrokernel` compartment (handing it attenuated `TcbControlCap` + claimed peripheral `CAP`s), which in turn spawns in topological order:
     1. `PersistenceDaemon` (attenuated `DiskCap` + `ClockCap`) — opens `.hdsk` block store, recovers `SignedRoot` + `DeltaJournal` + `vault.hvl` (or provisions fresh three-tier `Machine -> Domain -> Persona` identity on first boot).
     2. `FlipRouter` (attenuated `NicCap` + `PersistenceCap` + `CryptoCap` + `EntropyCap` + `ClockCap`) — starts peer discovery & PQ-FLIP transport.
     3. `IdentityAndPayments` (attenuated `PersistenceCap` + `CryptoCap` + `EntropyCap` + `FlipCap` + `ClockCap`) — starts **strictly in `VaultState.Locked`** (zero decrypted user keys in SRAM until unlocked).
     4. `UxShell` (attenuated `DisplayCap`, `KeyboardCap`, `PointerCap`, `ImuCap`, `AudioDspCap`, `BootRomAssetsCap` [Noto `HVGF`], `IdentityCap`, `PersistenceCap`, `ClockCap`) — immediately presents the **Pre-3D Vault Lock screen** into `DisplayEdgeActor` via `H3DC`!
4. **Stage 3 — User Unlock & Live 3D Gallery:**
   - User types their passphrase via physical keyboard (`Avalonia -> KeyboardEdgeActor -> UxShell -> IdentityAndPayments -> CryptoEdgeActor.Argon2id`).
   - On unlock, `IdentityAndPayments` unseals `vault.hvl` (`ChaCha20-Poly1305`), restores the persisted `HGAL` Gallery state, and spawns the 7 native Verdandi core apps (`System Status` + `System Log`, `Guide`, `Persona Picker`, `Journal/Mesh`, `Contacts`, `Live Verdandi Code`, plus user compartments) directly on Laeradr tiles!

### 2.3 Minimal `.lasm` TCB Entrypoint Surface (`os-native/tcb/`)

All TCB primitives are exposed to `RootMicrokernel` via a single attenuated `TcbControlCap` (never delegated to user compartments):

| TCB Primitive | Direction | Purpose |
|---|---|---|
| `@tcb_boot` | Reset entry | Claims root hardware, verifies `"HNBI"`/`"HBMF"`, boots `RootMicrokernel`. |
| `@tcb_spawn_actor` | `Kernel -> TCB` | Instantiates a validated `CodeBundle` entry template on a target tile/region with initial `CAP`s and `BudgetSlice`. |
| `@tcb_revoke_generation` | `Kernel -> TCB` | Atomically bumps an actor or `BufferCap` generation counter in hardware (`O(1)` instant revocation). |
| `@tcb_freeze_resume_region` | `Kernel -> TCB` | Quiesces or resumes a compartment's tile regions at epoch boundary (used for `FreezeForDebug` & atomic `T1`/`T2` checkpoints). |
| `@tcb_io_send` / `@tcb_extmem_*` | `Stdlib -> TCB` | Thin, bounds-checked `.lasm` wrappers around hardware `SEND` and `BufferCap`-gated `EXT_MEM`. |
| `@tcb_hot_swap` | `TcbUpgradeCap -> TCB` | Executes nested `TcbPreviewSandbox` validation and A/B warm-quiesce TCB swap with 15 s watchdog rollback (`R5-01`). |

---

## 3. Thin Avalonia Hardware-Only Wrapper Contract (`R7-08`)

### 3.1 Exact Scope of `Hermjoll.NativeDesktop`

`os/desktop/Hermjoll.NativeDesktop/` replaces `Hermjoll.Desktop` as the canonical self-hosted desktop launcher (while `Laeradr.Workbench` gains a `--boot-native-os` mode that wraps the exact same `NativeMachineHost` inside the developer tile-heatmap / replay inspector).

```
┌─────────────────────────────────────────────────────────────────────────┐
│  Avalonia Window (Hermjoll.NativeDesktop)  —  ZERO OS UI / ZERO OS CODE │
│  ┌───────────────────────────────────────────────────────────────────┐  │
│  │  Pure Managed WriteableBitmap (RGBA8888)                          │  │
│  │  • Blits DisplayEdgeActor front BufferCap on FramePresented       │  │
│  │  • Window resize   ──▶ DisplayEdgeActor.SetDynamicViewportSize    │  │
│  │  • KeyDown/KeyUp   ──▶ KeyboardEdgeActor.InjectKeyEvent           │  │
│  │  • Pointer/Wheel   ──▶ PointerEdgeActor.InjectPointer*            │  │
│  └───────────────────────────────────────────────────────────────────┘  │
└──────────────────────────────────┬──────────────────────────────────────┘
                                   │  Raw Hardware Signals Only
┌──────────────────────────────────▼──────────────────────────────────────┐
│  NativeMachineHost (C# Hardware Emulation Only)                         │
│  • Scaled ChipSimulator (16x16 default, BSP parallel epochs)            │
│  • Initial Display Viewport: 1920x1080 (2x larger; clamped to screen)   │
│  • Full Mixed-Case & Punctuation HID Forwarding (Avalonia KeySymbol)    │
│  • PeripheralBus + BufferCapTable                                       │
│  • Simulated Hardware Edge Tiles:                                       │
│      [0x0000] DeviceDirectory    [0x0004] Nic (Auto-UDP 4318..4325 /    │
│      [0x0001] Clock (Host UTC)                 VirtualSwitch + --peer)  │
│      [0x0002] Display (H3DC v1)  [0x0005] Entropy (OS CSPRNG)           │
│      [0x0003] Keyboard/Ptr/Imu   [0x0006] Disk (Raw .hdsk image)        │
│                                  [0x0007] AudioDsp (Host audio bridge)  │
│                                  [0x0008] Crypto (stateless primitives) │
│  • Immutable Boot ROM loader (.hnbi file -> BootRomBufferCap)           │
│  • Optional ReplayRecorder / ReplayPlayer (--record-replay / --replay)  │
└─────────────────────────────────────────────────────────────────────────┘
```

### 3.2 CLI Contract for Multi-Instance & Multi-Machine Native Execution

```bash
# Instance 1 (auto-binds 16x16 mesh, 1920x1080 window, UDP port 4318, unique MAC)
dotnet run --project os/desktop/Hermjoll.NativeDesktop/Hermjoll.NativeDesktop.csproj --configuration Release -- \
  --boot-image ./hermjoll-os.hnbi \
  --trust-anchor ./hermjoll-os.trust \
  --disk-image ~/.local/share/hermjoll/native/node1.hdsk

# Instance 2 (auto-binds next free UDP port 4319 & auto-discovers 4318..4325 over loopback UDP!)
dotnet run --project os/desktop/Hermjoll.NativeDesktop/Hermjoll.NativeDesktop.csproj --configuration Release -- \
  --boot-image ./hermjoll-os.hnbi \
  --trust-anchor ./hermjoll-os.trust \
  --disk-image ~/.local/share/hermjoll/native/node2.hdsk
```

- **Zero-Config Localhost & Multi-Machine UDP Underlay (`R8-04`, pure hardware NIC layer):**
  - When launched interactively without an injected `INicLinkBackend`, `NativeMachineHost` binds `UdpEncapBackend` to `--udp-port` (or automatically scans and binds the first available port in `4318..4325` when `--udp-port` is omitted), assigns a unique non-zero 64-bit `NicHwAddr` derived from the bound port/instance (preventing L2 MAC collisions), and registers `127.0.0.1:4318..4325` plus any user-supplied `--peer <host:port>` endpoints as L2 broadcast bootstrap peers on `UdpEncapBackend`.
  - No FLIP/OS protocol logic lives in C#: `UdpEncapBackend` simply delivers opaque L2 broadcast/unicast Ethernet-style frames (`NicFrameHeader` + payload) so native Verdandi `HPQ1`/`HPA1`/`HVF1`/`HVR1` and `HDP2` frames traverse real host UDP sockets transparently.
- **Default Viewport & Mesh Profile (`R8-04`):** Interactive desktop boot defaults to **`--mesh 16x16`** (`HighScale`, dynamic window title `HermjollOS Native (Laeradr 16x16)`) and **`1920x1080`** initial viewport/window size (clamped gracefully to the host monitor's working area when smaller).
- **Cold-Boot Persistence:** Shutting down and relaunching with the same `--disk-image` boots a brand-new `ChipSimulator` (zero SRAM, `GlobalStep = 0`), while the native Verdandi `PersistenceDaemon` and `IdentityAndPayments` recover the machine's `NodeId`, `HJOB` blocks, `SignedRoot`, `HGAL` Gallery, and sealed `"HVLT"` vaults directly from `DiskEdgeActor` blocks!
- **Headless Mode (`--headless`):** Runs `NativeMachineHost` without Avalonia for CI integration tests (`tests/native-os-acceptance/`), multi-instance `VirtualSwitchBackend` clusters, and deterministic replay verification.

### 3.3 Mechanical Verification Gate (`R7-08`)

Every `R7-02` through `R7-08` milestone inherits Hermjoll's strict V-model verification & scaling bar:

| Milestone | Verification & Separate-Tree `1x -> 8x` Scaling Gate (`<= 9.0x` ceiling) |
|---|---|
| **`R7-02`** | `benchmarks/laeradr-scaled-sim/`: BSP `8x8` & `16x16` throughput (`>= 60M` ops/s on 8 cores, `0 B` steady-state alloc), `DiskEdgeActor` / `EntropyEdgeActor` / `CryptoEdgeActor` / `DisplayEdgeActor(H3DC)` unit & fault-injection suites, cross-grid (`1x1` vs `4x4` vs `8x8` vs `16x16`) replay determinism. |
| **`R7-03`** | `benchmarks/verdandi-stdlib/`: differential parity (`Verdandi.Interpreter` vs compiled `.lbc` on `ChipSimulator`) for all new bitwise/wrapping/cast/array/slice/monomorphized constructs, multi-module `LbcLinker`, and `Std.*` collections/codecs/math. |
| **`R7-04`** | `benchmarks/os-native-kernel/`: native `.lasm` TCB + Verdandi microkernel confinement, revocation, hierarchical `BudgetSlice` conservation, `TcbPreviewSandbox` hot-swap, and parity against `R4-02` security invariants. |
| **`R7-05`** | `benchmarks/os-native-net-persist/`: native Verdandi `HJOB` Merkle store, `S3-FIFO`, `SignedRoot`/`DeltaJournal`, power-loss disk recovery, and 2-instance native `PQ-FLIP` messaging over `NicEdgeActor`. |
| **`R7-06`** | `benchmarks/os-native-idpay/`: native Verdandi three-tier identity, `Argon2id` locked-vault isolation (zero plaintext keys while locked), offline/online introductions, and micro-Joule ledger conservation. |
| **`R7-07`** | `benchmarks/os-native-ux/`: native Verdandi 3D Gallery (`5.0 m` / `3:4` portrait), `HVGF` Noto Bidi/Arabic shaping, `H3DC` emission, `InputLockGuard`, `JulianDate` UTC clock HUD, and all 7 native apps running on `8x8` `ChipSimulator`. |
| **`R7-08`** | `tests/native-os-acceptance/`: automated `.csproj` + IL/assembly dependency audit proving **zero** `Hermjoll.OS.*`/`Hermjoll.Network.*`/`Verdandi.*` references in `Hermjoll.NativeDesktop`, end-to-end 2-instance native PQ-FLIP + cold-reboot disk persistence + interactive 3D Gallery + on-chip `Live Verdandi Code` execution, and full green CI. |
