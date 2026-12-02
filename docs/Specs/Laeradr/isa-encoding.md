---
id: SPEC-LAERADR-ISA-ENCODING
title: Laeradr Binary ISA Encoding, Net Templates, and Container Format
status: Accepted
date: 2026-12-02
dag_item: R2-01
tags:
  - spec
  - laeradr
  - isa-encoding
---

# Laeradr Binary ISA Encoding, Net Templates, and Container Format

Related: [[Specs/Laeradr/README|Laeradr Spec Index]] · [[Specs/Laeradr/action-nodes-and-rules|Action Nodes & Rules]] · [[Specs/Verdandi/syntax|Verdandi Code Store]] · [[plan_dag]]

## Goals & Non-Goals

- **Compact, deterministic binary format:** Every compiled Verdandi definition produces a canonical, deterministic Laeradr binary artifact whose SHA-256 content hash matches across builds (aligning with HermjollOS's content-addressed storage).
- **Schedule-free binaries:** Binaries encode *net templates* and *seam metadata*—never hardcoded tile IDs or thread schedules.
- **Fast validation (`R2-02`):** Structural linearity, port arity, and capability-unforgeability checks run in linear `O(n)` time before any template is loaded onto a tile.

## 1. Template Representation (Global Nets)

Instead of linear register-machine instructions, a compiled function is a **Net Template** (similar to Vine's IVM global nets):

- **Header:** Template content hash (32-byte SHA-256), root port count, local node count, wire count, seam metadata (`boundary_width`, `estimated_work`, `estimated_slots`, optional placement hints `@together`/`@spread`/`@pin`/`@frozen`).
- **Node Table:** Flat array of constant-width node descriptors (`kind`, `sub_op` / `dup_label`, optional inline immediate payload).
- **Wire / Link Table:** Flat array of `(port_a, port_b)` pairs wiring local template nodes and the template's root port(s). Every port appears **exact once** (trivially verifiable in `O(n)`!).
- **Initial Active Pairs:** Any redexes present immediately upon template expansion.

## 2. Binary Container Format (`.lbc` — Laeradr Binary Container)

All `.lbc` sections use **fixed-width little-endian records** (zero varint decoding overhead, enabling direct DMA/hardware loading on future FPGA/ASIC targets). `REF` nodes store a compact **32-bit local index** into the container's Content Hash / Template Table, preserving 16-byte `REF` slots, deduplicating repeated callees, integrating directly with HermjollOS's content-addressed cache, and handling mutually recursive definitions cleanly inside a single content-addressed bundle (referencing siblings by local index and external bundles by `(SHA-256 hash, member_index)`).

| Section | Contents |
|---|---|
| Magic & Version | 8-byte magic (`LAERADR\0`) + format version + reserved feature flags (little-endian) |
| Content Hash Table | Fixed-width 32-byte SHA-256 hashes of all external templates and immutable `CHUNK` constants |
| Template Directory | Fixed-width `(offset, length, member_index)` index for `O(1)` lookup by 32-bit local template index |
| Template Payloads | Fixed-width node tables, wire tables, and seam hints |
| Constant Chunks | 64-byte aligned immutable data chunks (strings, constant arrays) |
| Entry Metadata | Entrypoint template index (e.g., `Main` actor behavior) |

## 3. Textual Assembly Format (`.lasm`)

`R2-02` includes a lossless human-readable textual assembler/disassembler (`.lasm`) so humans and tests can write raw interaction nets directly, inspect compiler output, and round-trip `lasm -> lbc -> lasm` identically.

```text
template @inc
  node n0 : OP_INT.ADD_CHECKED
  node n1 : IMM_I32(1)
  wire root.0 <-> n0.p
  wire n0.a0  <-> n1.p
  wire n0.a1  <-> root.1
end
```

## Invariants & Verification Criteria

- **Exact-once port wiring:** Every port of every node in a template appears in exact one wire entry (`R2-02` validator rejects dangling or multiply-wired ports in `O(n)`).
- **Canonical encoding:** Re-encoding a decoded container produces byte-for-byte identical output and identical SHA-256 hash.
- **No forged `CAP` nodes:** Unprivileged templates cannot encode raw `CAP` literals.

## Open Questions

*(All ISA encoding, fixed-width `.lbc` container, 32-bit local hash-table index, and `.lasm` open questions resolved on 2026-12-02; ready for final `R2-01` cross-check.)*
