---
id: SPEC-LAERADR-NET-MODEL
title: Laeradr Interaction-Net Calculus, Port Model, and Native Payloads
status: Accepted
date: 2026-12-02
dag_item: R2-01
tags:
  - spec
  - laeradr
  - interaction-nets
---

# Laeradr Interaction-Net Calculus, Port Model, and Native Payloads

Related: [[Specs/Laeradr/README|Laeradr Spec Index]] · [[Specs/Laeradr/action-nodes-and-rules|Action Nodes & Rules]] · [[Specs/Verdandi/linearity-and-memory|Verdandi Linearity]] · [[plan_dag]]

## Goals & Non-Goals

- **Minimal universal core:** Ground Laeradr in Lafont's **2-symmetric interaction combinators** (constructor `CON`, duplicator `DUP`, eraser `ERA`) so the hardware rewrite engine is tiny, uniform, and formally confluent.
- **Fixed-width hardware slots:** Keep all standard interaction nodes to **arity `<= 2`** (1 principal port + up to 2 auxiliary ports) so every node fits in one fixed-size slot with zero variable-length heap headers.
- **Native machine values:** Represent numbers (`i8..i64`, `u8..u64`, `f32`, `f64`), booleans, singletons, and chunked byte/array leaves directly—never unary/Church encodings.

## 1. The 2-Symmetric Interaction Combinator Core

In Lafont's symmetric interaction combinators, every structural computation reduces to three node kinds:

| Symbol | Arity (aux ports) | Role |
|---|---|---|
| `ERA` (`ε`) | 0 | Erases/frees any connected subnet lazily |
| `CON` (`γ`) | 2 | Binary constructor / pair / lambda / application (label `0`) |
| `DUP` (`δ`) | 2 | Lazy duplicator (label `>= 1`, or single label `1` in pure 2-combinator mode) |

### Why "2-Symmetric" Is So Attractive for Silicon

- Every node has **1 principal port** and **at most 2 auxiliary ports** (`aux0`, `aux1`).
- **Exactly two structural interaction laws** govern all combinator pairs:
  1. **Annihilation (same label):** Connecting two nodes with the same label (`CON-CON` or `DUP_k-DUP_k`) wires their corresponding auxiliary ports directly together (`a0 <-> b0`, `a1 <-> b1`) and frees both nodes.
  2. **Commutation (different labels):** Connecting two nodes with different labels (`CON-DUP_k` or `DUP_j-DUP_k` with `j != k`) allocates 4 nodes (2 of each kind) and swaps/cross-wires their auxiliary ports, lazily propagating duplication one constructor layer at a time.
  3. **Erasure (`ERA` vs. anything):** `ERA` meeting any arity-`k` node frees both nodes and attaches `k` fresh `ERA` nodes to its auxiliary ports.

### Labeled 2-Symmetric Combinators (`0 = CON`, `1..65535 = DUP_k`)

Laeradr uses a **16-bit combinator label** (`0` for `CON`, `1..65535` for `DUP_k`):

- **Identical minimal hardware:** A single 16-bit equality comparator decides annihilate (`labelA == labelB`) vs. commute (`labelA != labelB`).
- **Effortless higher-order sharing:** Nested `DUP`s from distinct scopes carry distinct labels so they commute cleanly instead of accidentally annihilating, eliminating bracket/multiplexer encoding overhead for Verdandi closures and generic `Free` duplication.

## 2. Port & 16-Byte Slot Representation

- Every wire connects **exactly two ports** (strict linearity at the hardware level).
- An **active pair** exists whenever two nodes are connected principal-port to principal-port.
- **16-byte fixed node slots (32-bit ports):** Every standard node occupies one **16-byte slot** (4-byte header: kind, 16-bit label/sub-op, region ID; plus 32-bit port fields), giving **32,768 live nodes per 512 KiB tile SRAM** and a narrow 128-bit SRAM datapath for FPGA/ASIC efficiency.
- A **32-bit Port Value** encodes one of:
  - **Local Wire:** `(slot_index, port_id)` pointing to a slot inside the same tile's SRAM.
  - **Inline Immediate:** Unboxed `ERA`, `None`/singleton tag, `bool`, or 32-bit/smaller scalar (`i8..i32`, `u8..u32`, `f32`) with zero extra slot allocation.
  - **1-Slot `NUM64` Leaf:** 64-bit scalars (`i64`, `u64`, `f64`) occupy a single 16-byte `NUM64` leaf slot (4-byte header + 8-byte payload), erased or duplicated in 1 cycle.
  - **Global Proxy Reference:** Points to a local `PROXY` slot holding `(tile_id, remote_slot, remote_port)` when a wire crosses a tile/region boundary.

## 3. Native Value Payloads, Checked Arithmetic & 64-Byte Chunks

- **Scalars:** `i8..i32`, `u8..u32`, `f32`, `bool`, and singleton tags (`None`, `NotFound`, user `singleton` IDs) travel inline in 32-bit ports; `i64`, `u64`, and `f64` use 1-slot `NUM64` leaves.
- **Verdandi Checked Arithmetic (Single Output Port + Hardware `ERR` Propagation):**
  - Per [[Specs/Verdandi/type-system|Verdandi Type System]], default integer ops throw an abortive effect on overflow or division by zero.
  - On success, `OP_INT` emits the **raw unboxed value** on its single output port (preserving `<= 2` aux ports and **zero happy-path overhead** for chained expressions like `(a + b) * c`).
  - On overflow or division by zero, `OP_INT` emits an **`ERR(code)`** node. Any `OP_*` or `SWI` node meeting `ERR(code)` executes a 1-cycle hardwired short-circuit rule that erases the other operand and forwards `ERR(code)` straight to the enclosing `handle` boundary.
- **64-Byte Fused Chunk Leaves:** `Array[n, T]` and `string` are balanced trees of **64-byte leaf chunks** (64 × `u8` or 8 × `i64`), matching standard 64-byte DRAM/cache/AXI burst lines for FPGA/ASIC efficiency, `O(log n)` indexing, and parallel splitting across tiles.

## 4. Confluence & Determinism Guarantee

- The pure core (`ERA`, `CON`, `DUP_k`, `REF`, `NUM64`, `ERR`, native math/switch/chunk nodes) is **strongly confluent**: any reduction order on any number of tiles produces the exact same normal form.
- Non-determinism enters **exclusively** through hardware `MERGE` (actor mailbox) nodes and external I/O replies (see [[Specs/Laeradr/action-nodes-and-rules|Action Nodes & Rules]]).

## Open Questions

*(All interaction-net model open questions resolved on 2026-12-02; ready for final `R2-01` cross-check.)*
