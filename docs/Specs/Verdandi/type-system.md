---
id: SPEC-VERDANDI-TYPES
title: Verdandi Type System, Dependent Generics, and Constraints
status: Accepted
date: 2026-12-02
dag_item: R1-01
tags:
  - spec
  - verdandi
  - type-system
---

# Verdandi Type System, Dependent Generics, and Constraints

Related: [[Specs/Verdandi/README|Verdandi Spec Index]] · [[Specs/Verdandi/syntax|Syntax]] · [[Specs/Verdandi/linearity-and-memory|Linearity & Memory]] · [[plan_dag]]

## Goals & Non-Goals

- **Expressive static safety without theorem-prover ergonomics tax:** Dependent value parameters and `needs` preconditions catch bounds and invariant bugs early, while keeping type checking predictable and decidable.
- **Canonical structural algebra:** Union (`|`) and intersection (`&`) types have a single canonical representation (ordered Disjunctive Normal Form) so type equality and content-addressed AST hashes are deterministic.
- **Interface-based polymorphism:** No class inheritance hierarchies; polymorphism is strictly through `interface` conformance and union/intersection composition.

## 1. Primitive, Singleton & Built-In Types

| Category | Proposed Types | Notes |
|---|---|---|
| Signed integers | `i8`, `i16`, `i32`, `i64` | Two's complement; default arithmetic operators throw an effect on overflow or division by zero |
| Unsigned integers | `u8`, `u16`, `u32`, `u64` | Native Laeradr numeric payloads; default arithmetic throws on overflow/underflow or division by zero |
| Floating point | `f32`, `f64` | IEEE 754 |
| Boolean / Bottom / Singleton Unit | `bool`, `Never`, `None` | `Never` is the bottom type; `None` is the sole 1-value singleton (no separate `Unit` type — used both for side-effect-only returns and optional unions `(T \| None)`) |
| Singletons (`singleton`) | `None`, `NotFound`, user-defined `singleton`s | Unlike Pony's `primitive`, Verdandi `singleton` types can declare data fields, methods, and `implements` clauses (e.g., `NotFound` for map lookups rather than conflating with `None`) |
| Positional Tuples | `(T1, T2, ...)` | Lightweight structural product types for multi-value returns (e.g. `(result, capability)`) |
| Fixed-size / Indexed Arrays | `Array[n, T]` | `n : i32` (with `n >= 0`) is a dependent length parameter |
| Strings | `string` | UTF-8 sequence (chunked tree / byte array under the hood) |

## 2. Dependent Value Parameters, Generics (`where`), and Preconditions (`needs`)

### `where` Clauses

A `where` clause introduces two kinds of parameters on `struct`, `interface`, or `func`:

- **Dependent value parameter:** `n : i32` — a compile-time or runtime-tracked value that may appear in types (`Array[n, i64]`) and `needs` predicates.
- **Bounded type parameter:** `t <: Bound` — a type variable constrained to be a subtype of `Bound` (which may itself be a union, intersection, or interface, e.g., `t <: (i32 | Array[n, i64])` or `t <: (ISerializable & IHashable)`). Unbounded type parameters may be written `t : Type` (or `t <: Any`).

### `needs` Preconditions & Struct Invariants

A `needs` clause states boolean predicates over parameters and `where` values—acting as **preconditions** on `func` and **type invariants** on `struct`:

```verdandi
struct Window
where
    n : i32
needs
    n >= 0
has
    _data : Array[n, i64]
    count : i32
end

func Slice
    a : Array[n, t]
    start : i32
    len : i32
where
    n : i32
    t : Type
needs
    (start >= 0) and (len >= 0) and ((start + len) <= n)
yields Array[len, t]
```

**Enforcement strategy (hybrid static + runtime):**

1. **Separate clauses:** `where` (parameter declarations & type bounds) and `needs` (boolean preconditions/invariants) remain distinct clauses on both `struct` and `func`.
2. **Static discharge first:** The type checker discharges provable linear-arithmetic inequalities (such as `0 <= m < n` after an `if (m >= 0) and (m < n) then` guard) at compile time with zero runtime overhead.
3. **Compiler-inserted runtime checks:** When a `needs` predicate cannot be statically discharged, the compiler inserts a runtime check (throwing a contract-violation effect on failure). These runtime checks may be **elided in a dedicated performance build mode**.

## 3. Union (`|`) and Intersection (`&`) Types & DNF Canonicalization

*(Clarifying notation: `|` is **Union** — "A or B", e.g., `(i32 | None)`; `&` is **Intersection** — "A and B", e.g., `(MyStruct & IDebug)`.)*

### Subtyping Rules

- `A <: (A | B)` and `B <: (A | B)`.
- `(A & B) <: A` and `(A & B) <: B`.
- `Never <: T <: Any` for all `T`.
- `S <: I` if and only if `struct S` or `singleton S` explicitly declares `implements I` (**strictly nominal** interface conformance).

### Disjunctive Normal Form (DNF) Canonicalization

Every composite type is canonicalized during type checking (and before AST hashing) by:

1. **Distributing `&` over `|`:** `A & (B | C)` -> `(A & B) | (A & C)`.
2. **Flattening** nested `|` and `&`.
3. **Simplifying identities & absorptions:**
   - `T & T` -> `T`, `T | T` -> `T`
   - `T & Any` -> `T`, `T | Never` -> `T`
   - `T & Never` -> `Never`, `T | Any` -> `Any`
   - Subtype absorption: if `A <: B`, then `A | B` -> `B` and `A & B` -> `A`.
   - Disjointness: intersection of two distinct concrete `struct` types simplifies to `Never`.
4. **Canonical sorting:**
   - Within each conjunction (`&`), sort atomic terms lexicographically by canonical qualified name (or AST hash in the code store).
   - Across disjunctions (`|`), sort conjunction clauses lexicographically.

This guarantees `(B | A) == (A | B)` and `A & (C | B) == (A & B) | (A & C)` structurally, making both type equality and Unison-style AST hashing rock-solid.

## 4. Interface-Based & F-Bounded Polymorphism

- An `interface` declares method signatures (including `where`, `needs`, `yields`, `does`, and receiver linearity/borrow mode).
- A `struct` or `singleton` declares explicit `implements InterfaceName ... end` blocks (strictly nominal).
- **F-bounded polymorphism:** Type parameter bounds in `where` clauses may refer recursively to the bounded type parameter itself (e.g., `t <: IComparable[t]`), supporting self-referential interfaces such as `IComparable`, `IEquatable`, and algebraic operators:

  ```verdandi
  interface IComparable
  where
      self <: IComparable[self]
  has
      func Compare
          other : self
      yields i32
  end

  func Max
      a : t
      b : t
  where
      t <: IComparable[t]
  yields t
      if a.Compare(other = b) >= 0 then
          ret a
      else
          ret b
      end
  end
  ```

  The subtyping checker uses an assumption set (coinductive guard) when verifying recursive F-bounds so checking terminates cleanly without infinite expansion.
- **Generics vs. Existentials:**
  - `where t <: IFoo` is statically specialized (monomorphized or dictionary-passed with zero boxing).
  - Using `IFoo` directly as a value type (or `(IFoo & IBar)`) represents a dynamic/existential interface value (fat pointer / tagged interaction-net node).

## 5. Type Aliases (`typealias`)

Verdandi supports transparent **`typealias`** declarations at **namespace**, **`struct` / `singleton` / `interface`**, and **function** scope to keep complex unions, intersections, tuples, and dependent types readable:

```verdandi
typealias ValueOrArray = (Foo[i32] | Bar[3, f64])

typealias Maybe
where
    t : Type
= (t | None)
```

- **Transparency:** A `typealias` is purely an alias—it expands to its underlying canonical DNF type during type checking and content-addressed AST hashing (it does not create a distinct nominal type).
- **Acyclicity:** Direct or mutually recursive `typealias` cycles are compile-time errors (recursive data types must be declared with `struct`).
- **Visibility:** Leading `_` marks a namespace- or type-scoped `typealias` as namespace-private.

## 6. Type & Value Parameter Inference

- **Type parameters (`t <: ...`)** are inferred from argument types and expected return types whenever uniquely determined; explicit instantiation `Foo[t = i32]` is available when ambiguous.
- **Dependent value parameters (`n : i32`)**:
  - Inferred automatically when structurally bound by an argument type (e.g., passing `a : Array[5, i32]` to `a : Array[n, t]` infers `n = 5`).
  - Must be provided explicitly when not determined by any argument (e.g., constructing an empty `Array[5, i32]` or specifying a return-only dimension).

## 7. Positional Tuples & Tuple–Union–Intersection Algebra

Verdandi includes lightweight **positional tuples** `(T1, T2, ...)` (arity `>= 2`) as structural product types, especially ergonomic for multi-value returns such as `(result, next_capability)` without forcing one-off nominal struct definitions.

- A tuple's universe is `Linear` if any element is `Linear`, and `Free` otherwise.
- Tuples support destructuring (`let (a, b) = pair`) and element indexing (`pair.0`, `pair.1`).

### Semantic Subtyping Laws for Products, Unions, and Intersections

Tuples integrate systematically with `|` and `&` via set-theoretic (semantic) subtyping:

1. **Product distributes over union:**
   - `((A | B), C) == (A, C) | (B, C)` and `(A, (B | C)) == (A, B) | (A, C)`
   - In particular, `((a | b), (c | d)) == (a, c) | (a, d) | (b, c) | (b, d)`, so `(a, c) | (b, d) <: ((a | b), (c | d))` (while the reverse is false because `(a, d)` and `(b, c)` inhabit the larger type).
2. **Intersection distributes pointwise into tuples of equal arity:**
   - `(A1, B1) & (A2, B2) == (A1 & A2, B1 & B2)`
3. **Bottom (`Never`) absorption:**
   - `(A, Never) == Never` and `(Never, B) == Never` (any tuple with an uninhabited element is uninhabited).
4. **Arity disjointness:**
   - Tuples of different arities have empty intersection (`(A, B) & (C, D, E) == Never`).

### Factored Canonical Form (Preventing Exponential Blowup)

To preserve `O(n log n)` type-checker scaling and avoid $2^k$ blowup on $k$-tuples of unions:

- **Canonical representation stays factored:** Each tuple element is canonicalized to ordered DNF independently (`(dnf(T1), dnf(T2), ...)`), pointwise tuple intersections are merged, and any tuple containing `Never` collapses to `Never`.
- **Exact semantic subtyping & `match` exhaustiveness:** Subtyping `S <: T` and pattern-match exhaustiveness/narrowing apply product-over-union distributivity lazily during checking so nested tuple/union matches are exact without eagerly expanding every tuple in memory.

## Invariants & Verification Criteria

- DNF canonicalization must be idempotent (`dnf(dnf(T)) == dnf(T)`), associative, commutative, and distributive (verified via property-based tests in `R1-02`).
- Subtyping must be reflexive and transitive (preorder).
- Type checking + static constraint discharge must terminate on all inputs (decidable fragment).
- Default integer operators must never silently wrap or trap-without-effect on overflow or division by zero.

## Open Questions

*(All type-system open questions resolved on 2026-12-01; ready for final `R1-01` cross-check.)*
