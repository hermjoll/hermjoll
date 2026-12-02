---
id: SPEC-LAERADR-ACTION-NODES
title: Laeradr Action-Node Catalog, Reduction Rules, and Universal Actor Messaging
status: Accepted
date: 2026-12-02
dag_item: R2-01
tags:
  - spec
  - laeradr
  - isa
  - messaging
---

# Laeradr Action-Node Catalog, Reduction Rules, and Universal Actor Messaging

Related: [[Specs/Laeradr/README|Laeradr Spec Index]] · [[Specs/Laeradr/interaction-net-model|Interaction-Net Model]] · [[Specs/Verdandi/effects-and-concurrency|Verdandi Effects & Concurrency]] · [[plan_dag]]

## Goals & Non-Goals

- **Small, orthogonal action-node set:** Keep the hardware action-node catalog compact enough to implement cleanly in both C# (`R2-04`) and eventual FPGA/ASIC silicon.
- **One universal communication fabric:** Every component in Hermjoll—user actors, OS services, hardware edge tiles, and remote-machine actors—communicates via the same capability-based actor messaging primitives (`SEND`, `MERGE`, `CAP`, `Later[T]`). There are no traditional privilege rings (`ring 0` / `ring 3`) and no separate `SYSCALL` trap mechanism.

## 1. Core Structural & Control Action Nodes

| Node Kind | Aux Ports | Behavior When Active |
|---|---|---|
| `ERA` | 0 | Erases partner node (spawns `ERA` on each partner aux port). |
| `CON` / `DUP_k` | 2 | Same label -> annihilate; different label -> commute. |
| `REF` | 1 *(or 2)* | Lazy named net-template reference (by template ID / content hash). Expands into its template net when it meets an active constructor/value, or erases in `O(1)` when meeting `ERA` (preventing infinite recursion!). |
| `SWI` (Switch) | 2 | Meets a scalar integer/tag `v`: routes to `aux0` (zero/tag-0 branch) or `aux1` (non-zero / `v - 1` or jump-table dispatch). Short-circuits on `ERR`. |
| `TAG` | 1 | Tags a union/struct/singleton variant with a compact type/variant ID for Verdandi `match` and nominal interface dispatch. |
| `NUM64` | 0 | 1-slot 16-byte leaf carrying a 64-bit scalar (`i64`, `u64`, `f64`). |
| `ERR` | 0 | Abortive error signal (`Overflow`, `DivByZero`, `ContractViolation`, user error tag); short-circuits through `OP_*`/`SWI` in 1 cycle to the enclosing `handle` boundary. |

## 2. Native Mathematical & Data Operation Nodes

All binary ops take one operand on their principal port and curry/bind the second operand via a 2-step interaction (standard IVM/HVM `OP2` -> `OP1` pattern, keeping every node strictly `<= 2` aux ports!):

| Node Kind | Aux Ports | Operations Covered |
|---|---|---|
| `OP_INT` | 2 | Checked `add`, `sub`, `mul`, `div`, `rem` (`i8..i64`, `u8..u64` — signals `Overflow` / `DivByZero` on failure), plus explicit wrapping/saturating variants. |
| `OP_BIT` | 2 | `and`, `or`, `xor`, `shl`, `shr`, `sar`, `clz`, `popcnt`. |
| `OP_CMP` | 2 | `eq`, `ne`, `lt`, `le`, `gt`, `ge` (signed, unsigned, float) -> `bool`. |
| `OP_FLT` | 2 | IEEE 754 `f32`/`f64` `add`, `sub`, `mul`, `div`, `sqrt`, `fma`, conversions. |
| `CHUNK` | 0–2 | Fused 64-byte leaf chunk for `Array[n, T]` and `string`; supports `load_elem`, `store_elem` (linear in-place update!), `slice`, and `concat`. |

## 3. External Nodes: Memory, Region Spilling, and Actor Messaging

| Node Kind | Aux Ports | Confluent? | Behavior |
|---|---|---|---|
| `PROXY` | 1 | Yes | Boundary stub for a wire crossing to another tile/cluster (`tile_id`, `slot`, `port`). Transparent to program semantics. |
| `EXT_MEM` *(Load/Store)* | 2 | Yes *(linear)* | Linear off-tile / cluster-SRAM / off-chip HBM / content-addressed chunk load & store. Takes a linear memory/region token + address/hash and returns `(data, next_token)` so ordering is guaranteed by linearity without cache coherence! |
| `SEND` | 2 | **No** *(causal)* | Sends a message payload (and optional `Later[T]` reply wire) to a target **Actor Capability (`CAP`)**; preserves per-sender causal ordering. |
| `MERGE` | 2 | **No** *(fair)* | Hardware actor mailbox node: merges incoming `SEND` messages from arbitrary senders into a single ordered stream processed one message at a time by the owning actor. |
| `CAP` | 0 | Yes *(linear/attenuated)* | Unforgeable capability handle `(target_id, generation, permissions)` protected by both the `R2-02` binary validator and a hardware tag bit; identifies any actor (peer, OS service, hardware edge tile, or remote proxy). |

### Strictly Fixed Hardwired Rules (v1)

In v1 Laeradr, **all action-node reduction rules are strictly fixed and hardwired** (~15 node kinds above), with all user-defined functions, constructors, and `match` arms expressed via `REF` net templates:

- Keeps hardware/FPGA logic minimal and single-cycle, and makes wire linearity, confluence, and capability unforgeability statically provable once at the architecture level.
- A reserved feature flag in `.lbc` leaves room for optional fused super-rules in a future v2 silicon revision if profiling warrants it.

## 4. Universal Capability-Based Actor Messaging (Everything Talks the Same Way)

In Hermjoll, **capability-based actor messaging is the single universal communication mechanism for everything**—actor-to-actor IPC, OS services, hardware I/O, actor/compartment spawning, and cross-machine networking all use the exact same primitives, so there is no separate syscall instruction, `SPAWN` opcode, interrupt trap table, or kernel/user CPU privilege ring:

1. **Every stateful entity is an actor:**
   - Application actors inside a `compartment`
   - OS service actors (compartment lifecycle & spawning via `CompartmentManager`, quotas, content-addressed cache manager, identity, micropayments)
   - Edge-tile hardware actors (display framebuffer / custom 3D tile, keyboard/mouse/3-axis accelerometer, protocol-agnostic/FLIP-ready NIC, clock/entropy)
   - Remote-machine proxy actors bridged over Hermjoll's custom FLIP-inspired networking protocol (`R3-02`)
2. **Defense-in-depth unforgeability:**
   - **Static layer (`R2-02` validator):** Rejects any unprivileged template attempting to encode raw `CAP` literals or widen permissions.
   - **Hardware layer (slot tag bit):** Every tile SRAM slot carries a hardware-enforced capability tag bit that ordinary data/arithmetic operations can never set; only boot initialization or `CAP_ATTENUATE` (monotonically narrowing an existing `CAP`) can produce a valid tagged `CAP`.
3. **Principled capability revocation (two complementary layers):**
   - **Hardware generation/epoch (`O(1)` bulk/actor revocation):** Each `CAP` carries `(target_id, generation, permissions)`. Bumping an actor's generation (or terminating an actor/compartment) causes any stale `CAP` `SEND` to fail immediately at delivery with `ERR(Revoked)`—without scanning tiles or remote machines.
   - **Caretaker / membrane actors (fine-grained per-delegate revocation):** Delegating revocable access to a specific untrusted client is composed purely in software by handing out a `CAP` to a lightweight forwarding caretaker actor; revoking *only* that client simply stops the caretaker actor.
4. **Request/response without blocking tiles:**
   - Whenever any caller wants a reply from any actor (peer actor, OS service, hardware tile, or remote peer), it creates a `Later[T]` wire pair `(slot, future)`, sends `(request, slot)` via `SEND` to the target's `CAP`, and keeps reducing independent work in parallel; only the subnet needing `future` waits until the target fills `slot`.

## Invariants & Verification Criteria

- Every pure action-node pair (`ERA`, `CON`, `DUP_k`, `REF`, `SWI`, `TAG`, `NUM64`, `ERR`, `OP_*`, `CHUNK`) satisfies strong confluence.
- No unprivileged template or runtime data operation can synthesize or widen a `CAP` node (defense-in-depth unforgeability).
- Revoked `CAP` generations always fail deterministically with `ERR(Revoked)`.
- Every `EXT_MEM` and `SEND` interaction preserves wire linearity (zero leaked slots, zero dangling proxies).

## Open Questions

*(All action-node, hardwired-rule, universal-messaging, and capability-revocation open questions resolved on 2026-12-02; ready for final `R2-01` cross-check.)*
