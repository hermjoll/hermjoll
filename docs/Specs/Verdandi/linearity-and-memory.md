---
id: SPEC-VERDANDI-LINEARITY
title: Verdandi Linearity, Borrowing, Mutability, and Region Hints
status: Accepted
date: 2026-12-02
dag_item: R1-01
tags:
  - spec
  - verdandi
  - linearity
  - memory
---

# Verdandi Linearity, Borrowing, Mutability, and Region Hints

Related: [[Specs/Verdandi/README|Verdandi Spec Index]] · [[Specs/Verdandi/type-system|Type System]] · [[Specs/Verdandi/effects-and-concurrency|Effects & Concurrency]] · [[Ideas/Verdandi Ideas]] · [[plan_dag]]

## Goals & Non-Goals

- **Memory safety & zero GC from linearity:** Every value has a single owner; resources cannot be leaked or double-freed, and data races cannot be expressed.
- **Simple, Austral-inspired 2-universe model with universe polymorphism:** Just `Free` and `Linear` (plus top kind `Type`), without affine/relevant mode proliferation or Rust lifetime annotations (`'a`).
- **Strict separation of binding mutability vs. data mutability:** `let` vs. `var` controls only whether a variable slot can be reassigned; `T` vs. `mut T` controls whether the held value's contents can be modified (preserving Pony's clarity without needing 6 reference capabilities).
- **Clean compilation to interaction nets:** Linear values map to raw wires; `Free` values use lazy `dup`/`era` nodes; lexical borrows compile to paired input/output wires with disjoint field/tuple splitting; loops lower to tail-recursive net templates.

## 1. Type Universes: `Free`, `Linear`, and Universe Polymorphism (`Type`)

Verdandi has **exactly two concrete type universes** (no separate affine/`opt` or relevant/`dup` modes):

| Kind / Universe | May Copy? | May Discard? | Typical Examples |
|---|---|---|---|
| `Free` | Yes (lazy `dup`) | Yes (`era`) | `i32`, `f64`, `bool`, `string`, `Range`, pure value structs |
| `Linear` | **No** (use once) | **No** (must consume) | Capabilities, sockets, device handles, `Later[T]`, `linear struct` |
| `Type` *(polymorphic kind)* | No (inside generic) | No (inside generic) | Generic parameter accepting **either** `Free` or `Linear` |

### Universe Propagation & Polymorphism Rules

- A `struct` or tuple containing any `Linear` field/element is automatically `Linear`.
- A `struct` whose fields are all `Free` is `Free` by default, unless declared `linear struct`.
- **Universe polymorphism:**
  - `where t : Type` promises to treat `t` linearly (use once, never copy or drop), so **both** `Free` and `Linear` types may be instantiated for `t`.
  - `where t : Free` allows copying/dropping `t` inside the generic body, restricting instantiation to `Free` types.
  - A generic struct (e.g., `Array[n, t]`, `Box[t]`) is `Free` when all of its instantiated type arguments are `Free`, and `Linear` if any instantiated type argument is `Linear`.
- On every control-flow branch (`if`/`else`, `match` arms), every `Linear` value must be consumed **exact once**.

## 2. Orthogonal Binding (`let`/`var`) vs. Data Mutability (`T` / `mut T`)

Verdandi strictly separates **variable slot reassignability** from **value/data mutability**:

| Declaration | Reassign variable (`x = ...`)? | Mutate contents (`x.f = ...`, `borrow! x`)? | Pony equivalent |
|---|---|---|---|
| `let x : Foo` | No | No | `let x: Foo val` |
| `var x : Foo` | **Yes** | No | `var x: Foo val` |
| `let x : mut Foo` | No | **Yes** | `let x: Foo ref` |
| `var x : mut Foo` | **Yes** | **Yes** | `var x: Foo ref` |

- **Immutable by default:** A plain type `Foo` is immutable—its fields cannot be mutated and it may only be borrowed read-only (`borrow Foo`), even when stored in a `var` slot.
- **Mutable values (`mut Foo`):** Constructed via `mut Foo with ... end` (or cloned from a `Free` `Foo`). Because there is no aliasing, an owned `mut Foo` can be **frozen** into an immutable `Foo` in $O(1)$ with zero copy!
- **Per-field immutability:** Struct fields declared with `let` cannot be mutated even through a `mut` owner; ordinary/mutable fields can be mutated when the owning value is `mut`.

### Method Receiver Modes (`func`, `mut func`, `consume func`)

Every method on a `struct`, `singleton`, or `interface` explicitly declares how it accesses `self`:

| Method Declaration | Receiver Mode | Callable On | Rules |
|---|---|---|---|
| `func Name ...` *(default)* | `borrow self` (read-only) | `T`, `mut T`, `borrow T`, `borrow! T` | Mutating `self` or calling a `mut func` on `self` is a **compile-time error**. |
| `mut func Name ...` | `borrow! self` (exclusive mutable) | `mut T`, `borrow! T` | May mutate non-`let` fields of `self`. Failing to mutate `self` is a **compile-time error** on non-interface concrete methods with a non-empty body (permitted on `implements` methods, e.g., no-op/mock implementations, and on empty bodies). |
| `consume func Name ...` | Owned `self` (moved/consumed) | Owned `T` / `mut T` | Consumes `self` (especially for `Linear` resources such as `consume func Close`). |

## 3. Lexical Borrowing (`borrow` Everywhere)

Borrowing uses the `borrow` keyword consistently (avoiding `ref` / pointer ambiguity) and is **strictly lexically scoped** (zero lifetime annotations):

- **`borrow T`:** Read-only lexical borrow (allowed on both `T` and `mut T`). May be aliased read-only within its scope; cannot mutate; cannot escape its scope.
- **`borrow! T`:** Exclusive mutable lexical borrow (requires `mut T`). Unique within its scope; may mutate contents; cannot alias any other borrow of overlapping paths; cannot escape its scope.

```verdandi
let buf : mut Buffer = mut Buffer with capacity = 64 end

borrow! buf as r do
    r.Append(byte = 0x42)
end

// Call-site sugar for function parameters of type `borrow T` / `borrow! T`:
Inspect(data = borrow buf)
AppendByte(target = borrow! buf, byte = 0x43)
```

### Interaction-Net Lowering & Disjoint Splitting

- `borrow T` on a `Linear` value compiles to a **return-threaded wire** (value goes in, unchanged value returns at scope exit).
- `borrow! T` compiles to a **wire pair** (old value wire in, updated value wire out).
- **Disjoint field / tuple splitting:** Borrowing disjoint fields (`borrow! pair.0` and `borrow! pair.1`, or `borrow! s.left` and `borrow! s.right`) produces independent wire pairs that execute **in parallel** on Laeradr!

## 4. Promises (`Later[T]`)

Verdandi includes **`Later[T]`** (`where t : Type`) as a built-in `Linear` promise/out-slot primitive (exposed as a `(slot, future)` wire pair):

- The producer fills `slot` once; the consumer reads `future` and automatically blocks at net level only when `future` is actually needed—enabling callback-free asynchronous request/response with actors.

## 5. Loops & Lazy Ranges

Verdandi provides two Wirthian `end`-delimited loop forms:

```verdandi
for item in collection do
    ...
end

for i in 0..100 do
    ...
end

while condition do
    ...
end
```

- **Lazy ranges:** `a..b` (half-open `[a, b)`) and `a..=b` (inclusive `[a, b]`) construct a lightweight 2-integer `Free` `Range` value (zero heap allocation) implementing iteration; `for i in 0..100 do ... end` lowers directly to a tight counter loop.
- **Interaction-net lowering (Vine-style):** Loops lower to tail-recursive net templates where every live mutated `var` or `mut` value is threaded as a linear wire pair from iteration $k$ to $k+1$ and out to the loop continuation. Pure reductions/maps over ranges and chunked arrays can also split across Laeradr tiles.

## 6. Region & Placement Annotations (Semantics-Preserving Hints)

- By default, the compiler infers interaction-net **regions** automatically from program structure.
- Optional annotations (`@together`, `@spread`, `@pin`, `@frozen`) may be placed on structs, fields, or functions as **pure performance hints**.
- **Strict invariant:** Adding, changing, or removing any placement hint must **never** alter the observable result of a deterministic program (verified by differential testing in `R2-05`).

## Invariants & Verification Criteria

- No `Linear` value may be duplicated, silently dropped, or used after move on any control-flow path.
- `let` bindings can never be reassigned; immutable `T` values can never be mutated or `borrow!`ed.
- No `borrow T` or `borrow! T` may escape its lexical scope; `borrow! T` excludes all overlapping borrows.
- All placement hints are strictly semantics-preserving.

## Open Questions

*(All linearity, borrowing, mutability, loop, and region-hint open questions resolved on 2026-12-01; ready for final `R1-01` cross-check.)*
