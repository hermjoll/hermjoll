---
id: SPEC-VERDANDI-INDEX
title: Verdandi Language Specification
status: Accepted
date: 2026-12-02
dag_item: R1-01
tags:
  - spec
  - verdandi
  - accepted
---

# Verdandi Language Specification

Related: [[Specs/Verdandi]] · [[The Hermjoll Project]] · [[Ideas/Verdandi Ideas]] · [[plan_dag]]

> **Status: Accepted (`R1-01` — Sealed `Done:`)** — All design decisions across syntax, type system, linearity/mutability, and effects/concurrency have been approved by the human architect and sealed.

## Specification Documents

1. [[Specs/Verdandi/syntax|Syntax, Grammar, Namespaces & Code Store]] (`R1-01 / syntax` — `Accepted`)
   - Line-edit-friendly Wirthian syntax (`end`-delimited blocks, explicit `ret`, parentheses for calls and multi-line expressions, `with ... end` for constructors, no mixed infix operator precedence)
   - Named-argument call discipline with single-identifier punning
   - `_` namespace-private visibility, Pony-style hierarchical namespaces -> Smalltalk-style metadata labels, Unison-style content-addressed AST store
2. [[Specs/Verdandi/type-system|Type System, Dependent Generics & Constraints]] (`R1-01 / types` — `Accepted`)
   - Separate `where` (dependent value/type parameters) and `needs` (static discharge + elidable runtime checks)
   - `None` as sole 1-value singleton (no `Unit`), rich `singleton` types, positional tuples with semantic product-over-union subtyping, `typealias`, strictly nominal interfaces with F-bounded polymorphism, checked default integer arithmetic
   - Union (`|`) and intersection (`&`) types canonicalized into ordered DNF
3. [[Specs/Verdandi/linearity-and-memory|Linearity, Borrowing, Mutability & Regions]] (`R1-01 / linearity` — `Accepted`)
   - 2 concrete universes (`Free`, `Linear`) + universe polymorphism (`Type`), orthogonal `let`/`var` (binding) vs. `T`/`mut T` (data), explicit method receiver modes (`func`, `mut func`, `consume func`), lexical `borrow` / `borrow!`, built-in `Later[T]`, `for`/`while` loops with lazy `a..b` ranges, and semantics-preserving region hints
4. [[Specs/Verdandi/effects-and-concurrency|Algebraic Effects, 2D Handler Syntax & Concurrency]] (`R1-01 / effects` — `Accepted`)
   - Abortive algebraic effects (`does E`) in v1 (resumable effects deferred to v2), explicit `defer`/`errdefer` linear cleanup (no implicit control flow), dual-form `handle ... on ... end` + `\` right-rail syntax, single-chip `actor`s corralled into multi-machine `compartment`s with actor migration

## End-to-End Taste of Proposed Verdandi

```verdandi
import ../collections

effect OutOfBounds
has
    op Fail
        index : i32
        length : i32
    yields Never
end

interface ISummable
has
    func Sum yields i64 end
end

struct Window
where
    n : i32
needs
    n >= 0
has
    _data : Array[n, i64]
    count : i32
implements ISummable
    func Sum yields i64
        ret _data.fold(init = 0, step = func acc : i64, x : i64 yields i64 ret acc + x end)
    end
end
```

## Cross-Check Status

All specifications (`syntax.md`, `type-system.md`, `linearity-and-memory.md`, `effects-and-concurrency.md`) are **Accepted** (`R1-01` sealed `Done:` on 2026-12-02), unblocking `R1-02` (Verdandi frontend in C# 15 / .NET 11).
