---
id: SPEC-HARDWARE-NIC
title: Protocol-Agnostic Network Interface (NIC) Edge-Tile Contract
status: Accepted
date: 2026-12-06
dag_item: R3-01
tags:
  - spec
  - hardware
  - networking
  - nic
---

# Protocol-Agnostic Network Interface (NIC) Edge-Tile Contract

Related: [[Specs/Hardware/README|Hardware Spec Index]] · [[Specs/Hardware/io-capability-model|I/O Capability Model]] · [[Specs/Laeradr/observability-and-io|Laeradr Edge-Tile I/O]] · [[Specs/Decisions/bootstrapping-stack|ADR-001]] · [[plan_dag]]

## Goals & Non-Goals

- **Strictly protocol-agnostic hardware boundary (FLIP-ready for `R3-02`):** Per [[Specs/Laeradr/observability-and-io|Laeradr Edge-Tile I/O]], the NIC edge tile moves raw L2-style opaque frames without baking IPv4, IPv6, TCP, or UDP assumptions into Laeradr silicon or hardware contracts. Hermjoll's FLIP-inspired networking and content-addressed caching protocol (`R3-02` / `R3-04`) sits cleanly above this raw-frame interface, while standard IP encapsulation remains a clean backend/link adapter.
- **Zero-copy linear TX & pre-posted RX `BufferCap` pools:** High-throughput packets never copy megabytes of bytes through the 2D tile mesh. Software hands linear `BufferCap`s to TX (reclaimed via `Later[TxResult]`) and pre-posts empty `BufferCap`s to an RX pool (returned filled via credit-gated RX push events), alongside an optional `<= 64 B` inline fast path for tiny control/discovery frames.
- **Dual-mode simulator backing (`ADR-001`):** Behind the **exact same** edge-tile contract, `R3-03` supports (1) a **local deterministic virtual switch** connecting multiple Hermjoll instances in-process / on one machine with scriptable latency, loss, reordering, and partitions, and (2) **real host UDP/IP encapsulation** (`System.Net.Sockets`) for testing Hermjoll nodes across multiple physical machines on a LAN/WAN.
- **Non-goals (deferred):** FLIP-inspired routing/addressing, content-addressed chunk framing, peer discovery, encryption/auth, and multi-tier caching belong to `R3-02` (`docs/Specs/Network/`) and `R3-04` (`network/cache-engine/`).

## Design Decisions & Rationale

| Topic | Decision | Rationale |
|---|---|---|
| **Framing & addressing** | Protocol-agnostic L2-style frames: **64-bit hardware node address (`u64`)** (supporting unicast, multicast, and all-1s broadcast; cleanly embeds standard 48-bit IEEE MACs in the low 48 bits when bridged to Ethernet PHYs), **16-bit `protocol_tag`** (Hermjoll FLIP `0x88F0` reserved, standard EtherTypes compatible), and opaque payload up to configurable **MTU** (`1500 B` standard default, up to `9000 B` jumbo). | Keeps hardware completely independent of IP while mapping effortlessly to both custom FPGA/ASIC links, standard Ethernet PHYs (via low-48-bit MAC), local virtual switches, and host UDP/IP tunnels. |
| **TX & RX data path** | **Linear `BufferCap` TX handoff** (`TransmitBuffer`, returned via `Later[TxResult]`), **pre-posted `BufferCap` RX pool** (`PostRxBuffer`, returned filled via credit-gated `RxFrame` push events), plus an **optional inline fast path** (`TransmitInline` / `RxInline` for `<= 64 B` control frames). | Eliminates per-packet heap/mesh copying for `1x -> 8x` scaling (`<= 9x` ceiling), guarantees zero data races via Laeradr linearity, and avoids `BufferCap` ceremony for tiny keepalive/discovery packets. |
| **Flow control & drops** | RX delivery requires **both** an available `Subscribe` credit **and** (for non-inline frames) a pre-posted RX `BufferCap`. If either is exhausted when a frame arrives, hardware drops the incoming frame and increments `rx_dropped_no_credit` or `rx_dropped_no_buffer` (reported in stats and in the next delivered `RxFrame` header). | Prevents unbounded NIC buffering under flood/DoS conditions and ensures packet loss is always explicit and observable by `R3-02` / `R3-04` transport protocols. |
| **Dual-mode simulator bridge** | Simulator `NicEdgeActor` (`R3-03`) attaches to an abstract `INicLinkBackend` with two implementations: `VirtualSwitchBackend` (deterministic multi-instance switch) and `UdpEncapBackend` (real cross-platform `System.Net.Sockets` UDP tunnel encapsulating raw Hermjoll frames). | Software inside Laeradr cannot tell whether it is talking to a local simulated cluster, a LAN machine over UDP, or a future FPGA Ethernet/SerDes PHY. |

## Normative Specification

### 1. Device Identity & Feature Flags (`DeviceKind = 0x0004`)

Each network interface registers in `DeviceDirectory` (`actorId = 0`) with `device_kind = 0x0004` (`NetworkInterface`).

#### `DeviceDescriptor.flags` (Bitmask)

| Bit | Flag | Meaning |
|---|---|---|
| `0` (`0x0001`) | `NIC_SUPPORTS_JUMBO` | Supports MTU `> 1500` bytes (up to `max_mtu`, max `9000` bytes). |
| `1` (`0x0002`) | `NIC_SUPPORTS_INLINE_FASTPATH` | Supports `TransmitInline` and `RxInline` for payloads `<= 64` bytes. |
| `2` (`0x0004`) | `NIC_SUPPORTS_PROMISCUOUS` | Supports `Admin` toggle of promiscuous RX mode (for diagnostics/bridges). |
| `3` (`0x0008`) | `NIC_SUPPORTS_MULTICAST_FILTER` | Supports hardware multicast address filter list. |
| `4` (`0x0010`) | `NIC_HARDWARE_CRC` | Hardware appends/validates frame integrity CRC (bad frames dropped and counted in `rx_crc_errors`). |
| `5` (`0x0020`) | `NIC_VIRTUAL_BACKEND` | Informational flag indicating simulator virtual switch / UDP tunnel backing (software MUST NOT alter protocol logic based on this bit). |

### 2. Raw L2 Frame Envelope & Reserved Protocol Tags

Every frame transmitted or received across the NIC edge tile carries a **fixed 24-byte little-endian `NicFrameHeader`** (metadata passed alongside `BufferCap`, or prepended in inline payloads):

| Offset | Size | Field | Description |
|---|---|---|---|
| `0` | `8` | `dst_addr : u64` | Destination 64-bit hardware address (`0xFFFF_FFFF_FFFF_FFFF` = link-local broadcast; bit `40` = multicast group bit matching IEEE EUI-48/EUI-64 convention). |
| `8` | `8` | `src_addr : u64` | Source 64-bit hardware address (stamped automatically by hardware on TX unless `Admin` spoof flag is enabled). |
| `16` | `2` | `protocol_tag : u16` | Upper-layer protocol discriminator (opaque to NIC hardware). Reserved defaults: `0x88F0` = Hermjoll FLIP-inspired protocol (`R3-02`), `0x88F1` = Hermjoll Link Discovery / Diagnostics, `0x0800`/`0x86DD` = optional IPv4/IPv6 interop. |
| `18` | `2` | `payload_length : u16` | Exact byte length of payload (`0 <= payload_length <= active_mtu`). |
| `20` | `2` | `flags : u16` | Bit `0`: `BROADCAST`, Bit `1`: `MULTICAST`, Bit `2`: `TRUNCATED` (RX buffer smaller than received frame — frame rejected unless truncation opt-in), Bit `3`: `INLINE` (carried inline without `BufferCap`). |
| `22` | `2` | `reserved : u16` | Must be `0`. |

- **Address compatibility with Ethernet PHYs:** Standard 48-bit IEEE MAC addresses occupy bits `0..47` with bits `48..63 == 0` (`0x0000_AABB_CCDD_EEFF`), so future FPGA/ASIC Ethernet MACs map 1:1 with zero address-translation tables.
- **MTU limits:** Default `active_mtu = 1500` bytes; minimum `256` bytes; maximum `9000` bytes (when `NIC_SUPPORTS_JUMBO` is set). Any TX frame with `payload_length > active_mtu` fails immediately with `ERR(HardwareError.InvalidArgument)`.

### 3. NIC Command Protocol

| Command (`u64`) | Required Perms | Request Arguments / Payload | Reply (`Later[T]`) |
|---|---|---|---|
| `0x0300` `GetNicInfo` | `Send \| Read` | `Argument = 0` | `NicInfo`: `(hw_addr: u64, feature_flags: u32, active_mtu: u16, max_mtu: u16, max_tx_in_flight: u16, max_rx_pool: u16, link_up: u8, promiscuous: u8, link_speed_mbps: u32)`. |
| `0x0301` `GetNicStats` | `Send \| Read` | `Argument = 0` | `NicStats`: `(tx_frames: u64, tx_bytes: u64, rx_frames: u64, rx_bytes: u64, tx_dropped: u64, rx_dropped_no_credit: u64, rx_dropped_no_buffer: u64, rx_crc_errors: u64)`. |
| `0x0302` `ConfigureNic` | `Send \| Admin` | `Payload = (mtu: u16 [0=keep], promiscuous: u8 [0/1/255=keep], inline_rx_threshold: u8 [0..64])` | `Later[NicConfig]` (confirmed settings). Fails with `ERR(InvalidArgument)` if `mtu < 256` or `mtu > max_mtu`. |
| `0x0303` `AllocPacketBuffer` | `Send \| Write` | `Argument = byte_length` (rounded up to 64-byte multiple, `>= active_mtu`). | `Later[BufferCap]` (64-byte aligned). Fails with `ERR(OutOfDeviceMemory)` if NIC DMA budget exceeded. |
| `0x0304` `FreePacketBuffer` | `Send \| Write` | Moves `BufferCap` | `Later[None]`. Bumps generation and reclaims DMA memory. |
| `0x0305` `TransmitBuffer` | `Send \| Write` | Moves `BufferCap` + `TxMeta(dst_addr: u64, protocol_tag: u16, payload_offset: u16, payload_length: u16, flags: u16)` | `Later[TxResult]` returning the **owned `BufferCap`** + `(tx_seq: u64, clock_ticks: u64, status: u16 [`0=Sent`, `1=LinkDown`, `2=Dropped`])`. Fails with `ERR(QueueFull)` if `tx_in_flight >= max_tx_in_flight`, `ERR(InvalidArgument)` if `payload_length > active_mtu`, or `ERR(BufferFault)` if `payload_offset + payload_length > buf.byte_length` (`buf` itself is 64-byte aligned; `payload_offset` may be any byte offset within `buf` to support zero-copy protocol headroom in `R3-02`). |
| `0x0306` `TransmitInline` *(optional)* | `Send \| Write` | `TxMeta` + inline `payload_bytes[0..64]` (requires `NIC_SUPPORTS_INLINE_FASTPATH` and `payload_length <= 64`). | `Later[TxInlineResult(tx_seq: u64, clock_ticks: u64, status: u16)]`. |
| `0x0307` `PostRxBuffer` | `Send \| Receive` | Moves an empty `BufferCap` (size `>= active_mtu`) into the NIC's RX buffer pool. | `Later[u16]` (current RX pool depth). Fails with `ERR(QueueFull)` if pool `>= max_rx_pool` or `ERR(BufferFault)` if `buf.byte_length < active_mtu`. |
| `0x0308` `DrainRxBuffers` | `Send \| Receive` | `Argument = max_count` (`0` = drain all unconsumed RX buffers). | `Later[RxBufferList]` returning unconsumed `BufferCap`s back to software (for clean shutdown or MTU resize). |
| `0x0010` `Subscribe` | `Send \| Receive` | Standard Section 5 (`stream_mask`: bit `0` = `RxFrames`, bit `1` = `LinkState`). | Pushes `NicEvent` messages subject to credit balance. |
| `0x0011` `GrantCredits` | `Send \| Receive` | Standard Section 5 credit replenishment. | `Later[u32]` (new credit balance). |
| `0x0012` `Unsubscribe` | `Send \| Receive` | Standard Section 5 unsubscribe. | Stops RX/link pushes and returns `Later[None]`. |

*Note on `BufferCap` safety on `TransmitBuffer` error:* If `TransmitBuffer` is rejected before enqueuing (e.g., `QueueFull`, `InvalidArgument`, `BufferFault`), the hardware/simulator MUST NOT leak the linear `BufferCap` — Verdandi's wrapper either validates bounds/MTU before moving `BufferCap` or receives `(BufferCap, HardwareError)` on recoverable rejection, while fatal `ERR(DeviceDisconnected)` / `ERR(DeviceReset)` reclaims the buffer cleanly per [[Specs/Hardware/io-capability-model|I/O Capability Model]] Section 3.1 & 4.

### 4. Asynchronous NIC Event Stream (`Subscribe`)

| Event Tag (`u16`) | Stream Bit | Payload | Zero-Credit / Pool-Empty Policy |
|---|---|---|---|
| `0x0001` `RxBufferFrame` | Bit `0` | Moves filled **`BufferCap`** + `(rx_seq: u64, clock_ticks: u64, header: NicFrameHeader, dropped_since_last: u32)` | **Drop with counter:** If `credits == 0` OR RX `BufferCap` pool is empty, drops incoming frame and increments `rx_dropped_no_credit` / `rx_dropped_no_buffer` (reflected in `dropped_since_last` on next delivered frame). |
| `0x0002` `RxInlineFrame` | Bit `0` | `(rx_seq: u64, clock_ticks: u64, header: NicFrameHeader, dropped_since_last: u32, payload[0..64])` (used when `payload_length <= inline_rx_threshold` and `NIC_SUPPORTS_INLINE_FASTPATH`). | **Drop with counter** if `credits == 0` (does not consume an RX `BufferCap`). |
| `0x0003` `LinkStateChanged` | Bit `1` | `(clock_ticks: u64, link_up: u8, reserved[3], link_speed_mbps: u32, active_mtu: u16, reserved2: u16)` | **Coalesce-to-latest** (never dropped; latest link state always delivered once credits return). |

### 5. Dual-Mode Simulator Backends (`R3-03` & `R3-05`)

1. **Local Virtual Switch Backend (`VirtualSwitchBackend`):**
   - Connects $N$ simulated Laeradr chips in the same process (or over local IPC) through an in-memory learning L2 switch keyed by 64-bit `hw_addr`.
   - 100% deterministic under a fixed simulation schedule and hooks directly into `IFaultInjector`:
     - `ShouldDropFrame(src, dst, seq)` — deterministic packet loss.
     - `ShouldReorderFrame(src, dst, seq)` — deterministic packet reordering.
     - `GetIoDelaySteps(edgeTileId, seq)` — deterministic link latency / jitter.
     - Scriptable **network partition matrix** (`Partition(groupA, groupB)` / `Heal()`) for `R3-05` and `R4-05` split-brain and resilience suites.
2. **Real Host UDP/IP Encapsulation Backend (`UdpEncapBackend`):**
   - Uses cross-platform `System.Net.Sockets` UDP sockets (Linux, macOS, Windows) to encapsulate `[NicFrameHeader (24 B) || payload (0..MTU)]` inside UDP datagrams between physical machines configured with static peer endpoints or LAN multicast/broadcast discovery.
   - Keeps IP/UDP completely hidden below the `NicEdgeActor` hardware boundary so Laeradr/HermjollOS code sees only protocol-agnostic raw frames.

### 6. Deterministic Replay & Verdandi v1 Surface Binding

- **Replay:** Every `TransmitBuffer`/`TransmitInline` completion (`TxResult`) and every received `RxBufferFrame` / `RxInlineFrame` / `LinkStateChanged` event is recorded as `(IoReply, MergeChoice)`. Replaying a multi-node network trace reproduces identical RX frames, drop counts, and timing without touching live sockets or virtual switches.

```verdandi
module Hermjoll.Hardware.Nic

linear struct NicCap
    -- Wraps hardware-tagged CAP for DeviceKind.NetworkInterface (0x0004)
end

struct NicFrameHeader
    dst_addr : u64
    src_addr : u64
    protocol_tag : u16
    payload_length : u16
    flags : u16
end

struct TxResult
    buffer : BufferCap
    tx_seq : u64
    clock_ticks : u64
    status : u16
end
```

## Invariants & Verification Criteria

1. **Protocol agnosticism:** The NIC edge tile never parses, mutates, or requires IPv4/IPv6/TCP/UDP headers inside frame payloads; arbitrary `protocol_tag` and opaque bytes `0..active_mtu` round-trip bit-identically.
2. **Exclusive `BufferCap` conservation:** Every `BufferCap` submitted to `TransmitBuffer` is returned via `Later[TxResult]` (or reclaimed cleanly on `DeviceDisconnected`/`DeviceReset`); every `BufferCap` posted to `PostRxBuffer` is returned via either an `RxBufferFrame` event or `DrainRxBuffers` (never duplicated, never silently lost).
3. **Strict credit & RX-pool backpressure:** Under a flood of `K > credits` or `K > rx_pool_depth` frames, the NIC never exceeds `credits` pushes, never allocates unbounded host/tile memory, and accurately reports `rx_dropped_no_credit` / `rx_dropped_no_buffer` and `dropped_since_last`.
4. **Dual-mode backend transparency:** The identical `R3-05` test program passes bit-identically over `VirtualSwitchBackend` and loopback `UdpEncapBackend`.
5. **Negative controls (for `R3-03` & `R3-05`):**
   - Transmitting a frame with `payload_length > active_mtu` MUST fail with `ERR(InvalidArgument)`.
   - Posting an RX `BufferCap` smaller than `active_mtu` MUST fail with `ERR(BufferFault)`.
   - Sending 10 frames when `credits == 3` (with ample RX buffers) MUST deliver at most 3 `RxBufferFrame` events and report `rx_dropped_no_credit == 7`.
   - Sending 10 frames when `rx_pool_depth == 2` (with ample credits) MUST deliver at most 2 `RxBufferFrame` events and report `rx_dropped_no_buffer == 8`.
   - Calling `ConfigureNic` with a `Write`-only (non-`Admin`) `CAP` MUST fail with `ERR(PermissionDenied)`.
   - Injecting `ShouldDropFrame` or `ShouldReorderFrame` via `IFaultInjector` MUST deterministically drop/reorder the exact targeted sequence across repeated runs.

## Open Questions

*(All `R3-01 / nic-spec` architectural decisions — protocol-agnostic 64-bit-addressed L2-style frames with 16-bit `protocol_tag` and configurable `1500..9000 B` MTU, FLIP-ready `0x88F0` tag, dual-mode virtual switch + host UDP/IP encapsulation backends, pre-posted `BufferCap` RX pool + linear `BufferCap` TX handoff + `<= 64 B` inline fast path — were reviewed and accepted by the human architect on 2026-12-07.)*
