---
id: SPEC-VERDANDI-EFFECTS
title: Verdandi Algebraic Effects, 2D Handler Syntax, and Concurrency
status: Accepted
date: 2026-12-02
dag_item: R1-01
tags:
  - spec
  - verdandi
  - effects
  - concurrency
---

# Verdandi Algebraic Effects, 2D Handler Syntax, and Concurrency

Related: [[Specs/Verdandi/README|Verdandi Spec Index]] · [[Specs/Verdandi/syntax|Syntax]] · [[Specs/Verdandi/linearity-and-memory|Linearity & Memory]] · [[Ideas/Verdandi Ideas]] · [[plan_dag]]

## Goals & Non-Goals

- **Explicit, typed error handling via abortive algebraic effects (`v1`):** Errors (including integer overflow, division by zero, `needs` contract violations, and domain/network errors) are typed abortive effects (`does E`), checked statically in function signatures. General resumable one-shot effects are reserved for a second pass without breaking v1 syntax; I/O in v1 uses explicit `Linear` capability values.
- **Zero implicit control flow:** Linear resource cleanup on abort paths uses explicit `defer` / `errdefer` blocks—never hidden destructors.
- **Readable happy path with 2D-friendly handler projection:** Keep normal straight-line logic clean down the left column while handlers live cleanly to the right (in a visual/3D editor) with an unambiguous plain-text form.
- **Clean concurrency & distribution boundary:** Implicit interaction-net parallelism handles compute within a chip; single-chip `actor`s handle stateful I/O and mailboxes; multi-actor `compartment`s provide the application/process boundary across machines with clean actor migration.

## 1. Algebraic Effects (`effect`, `does`, `perform` / `throw`)

### Declaring an Effect

```verdandi
effect Error
where
    e : Type
has
    op Throw
        err : e
    yields Never
end
```

- **v1 scope — Abortive effects (`yields Never`):** An effect operation yielding `Never` never resumes its caller, requiring zero continuation allocation and lowering cleanly to tagged error-exit wires on interaction nets.
- **Second-pass extension — Resumable one-shot effects:** The `effect` / `op` / `perform` / `does` surface syntax is designed to extend naturally to strictly linear (one-shot) resuming effects (`yields T`) in a later revision without breaking v1 code.

### Declaring Effectful Functions

```verdandi
func CanThrow
    n : i32
yields i32
does Error[string]
    if n < 0 then
        perform Error.Throw(err = "negative")
    end
    ret n * 2
end
```

*(Sugar: `throw expr` is shorthand for `perform Error.Throw(err = expr)`.)*

### Explicit Linear Cleanup on Abort (`defer` / `errdefer`)

Verdandi forbids hidden RAII destructors (no implicit control flow). Whenever a `Linear` value is live in a scope that may exit via an aborting effect:

- **`defer ... end`:** Executes explicitly on **both** normal exit and abort exit (in LIFO order).
- **`errdefer ... end`:** Executes explicitly **only** on abort exit (in LIFO order).
- **Static linearity check:** The compiler verifies that every live `Linear` variable is consumed **exact once** on every normal exit path *and* every abort exit path (via `defer`, `errdefer`, or local handling). Leaving a `Linear` variable unconsumed on any abort path is a compile-time error.

```verdandi
func ReadHeader
    path : string
    fs : borrow! FileSystem
yields Header
does Error[IOError]
    let file = fs.Open(path)
    defer file.Close() end
    ret ParseHeader(source = borrow file)
end
```

## 2. Happy-Path-Left / Handler-Right Syntax (Text + 2D Visual Projection)

Verdandi uses a **dual-form** handler syntax that keeps the happy path clean down the left column while supporting lossless 2D visual projection in HermjollOS (`R5-01`):

1. **Canonical Structured Form (unambiguous AST core):**

   ```verdandi
   let baz = handle
       CanThrow(n = bar)
   on Error.Throw(err) then
       let qux = 345
       ret qux * 2
   end
   ```

2. **Compact Right-Rail Text Sugar (happy-path-left readability):**

   ```verdandi
   let bar = 123
   let baz = CanThrow(n = bar) \ on Error.Throw(err)
       \ let qux = 345
       \ ret qux * 2
   ```

   - The parser treats `\` at the end of a statement (and leading `\` on immediately following lines) as a right-rail handler attachment—requiring **no fragile column-alignment math** in plain text.
   - Both forms desugar to the **exact same canonical AST hash**. A visual/3D editor renders the happy path on the left and connected handler boxes on the right, round-tripping losslessly.

## 3. Concurrency & Distribution: `actor` and `compartment`

Pure interaction nets provide automatic, deterministic, lock-free parallelism for all pure computation. For stateful identity over time, external I/O, capability confinement, failure isolation, and multi-machine execution, Verdandi separates two clean layers:

### `actor` — Single-Chip Concurrency & State Unit

- An **`actor`** is confined to a **single Laeradr chip (CPU)** so its private linear state and mailbox never require distributed consensus or risk split-brain.
- Its mailbox is a hardware/runtime **merge node** (the sole source of scheduling non-determinism), processing incoming messages sequentially with per-sender causal ordering.
- Inside each message handler, ordinary pure computation still **auto-parallelizes across that chip's tiles**.
- Actors communicate by transferring ownership of `Free` or `Linear` values (including `Later[T]` promise slots for callback-free request/response).

### `compartment` — Application / Process Boundary & Multi-Machine Distribution

- A **`compartment`** corrals a group of cooperating `actor`s into a single security, capability, resource-quota, and supervision boundary (the OS equivalent of a process or application; higher-level UI coordination such as "Viewer" is deferred to `R5-01`).
- **Spanning machines:** Actors belonging to the same `compartment` may execute on **different machines** over HermjollOS's IP networking layer (`R3-02`), communicating via typed actor messages with explicit network-fault effects.
- **Actor migration:** Because Verdandi code is **content-addressed by AST hash** and an `actor`'s state is a **self-contained linear graph with zero shared mutable memory**, an `actor` can be paused, serialized as content-addressed chunks + code hashes, shipped to another machine, and resumed cleanly with a forwarding reference.

## Invariants & Verification Criteria

- Every aborting effect performed inside a function must either be handled locally or declared in its `does` clause (effect soundness).
- Every `Linear` variable must be statically verified as consumed on every normal and abort exit path (via explicit `defer` / `errdefer` or local consumption—never silently dropped).
- Plain-text `\` right-rail handlers and canonical `handle ... on ... end` blocks desugar to identical canonical AST hashes.
- Pure code with no actor fan-in is 100% deterministic regardless of tile count or scheduling order.

## Open Questions

*(All effects, linear cleanup, and actor/compartment open questions resolved on 2026-12-01; ready for final `R1-01` cross-check.)*
