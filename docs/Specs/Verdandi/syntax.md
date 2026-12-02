---
id: SPEC-VERDANDI-SYNTAX
title: Verdandi Syntax, Grammar, Namespaces, and Code Store
status: Accepted
date: 2026-12-02
dag_item: R1-01
tags:
  - spec
  - verdandi
  - syntax
---

# Verdandi Syntax, Grammar, Namespaces, and Code Store

Related: [[Specs/Verdandi/README|Verdandi Spec Index]] · [[Specs/Verdandi/type-system|Type System]] · [[Ideas/Verdandi Ideas]] · [[plan_dag]]

## Goals & Non-Goals

- **Line-edit friendliness:** Adding, removing, or reordering a field, parameter, constraint, or argument should touch a single line—no dangling punctuation (`{`, `}`, `,`) entangled with code lines.
- **Unambiguous Wirthian parsing:** Explicit `end` delimiters close every block construct (`struct`, `singleton`, `interface`, `effect`, `actor`, `func`, `with`, `if`, `match`, `for`, `while`, `borrow`, `defer`, `errdefer`, `handle`), keeping the grammar LL(k)-friendly and easy to read and recover from syntax errors.
- **Explicit call sites:** Positional argument ambiguity is eliminated by requiring named arguments except for single-identifier punning.
- **Content-addressed future:** Source text is a human-editable projection of a canonical, content-addressed AST store (Unison-style).

## 1. Lexical Conventions & Layout

- **Encoding:** UTF-8; LF line endings; comments `// line comment` and `/* nested /* block */ comment */`.
- **Identifiers & Casing:**
  - Casing is a **convention, not a lexer rule**: types, interfaces, and effects are conventionally `PascalCase` (`I`-prefix optional/conventional for interfaces), while value/field/parameter identifiers are conventionally `snake_case` or `camelCase`.
  - **Visibility by leading underscore:** Any top-level declaration, field, or method whose name begins with `_` (e.g., `_data`, `_helper`) is **namespace-private** (accessible only within the same namespace). All other identifiers are public to importers of that namespace.
- **Line-oriented separators & multi-line expressions:**
  - Newlines terminate statements and separate items inside `has`, `where`, `needs`, `with`, and parameter lists—no semicolons required.
  - **Multi-line expressions require explicit parentheses `(...)`**; there are no implicit Pony-style newline continuation heuristics.
  - Trailing commas are permitted (and optional when newline-separated) inside parenthesized argument lists.
- **Compact single-line vs. multi-line rule:**
  - A declaration that fits cleanly on one line may be written inline:

    ```verdandi
    struct MinimalStruct has f : Array[4, i64] end
    func MinimalFunc n : i32 yields i32 ret n + 1 end
    ```

  - When a declaration spans multiple lines, each parameter, field, `where` clause, and `needs` clause occupies its own line.

## 2. Core Declarations

### Structs

```verdandi
struct DependentAndGenericStruct
where
    n : i32
    t <: (i32 | Array[n, i64])
needs
    n >= 0
has
    f : t
end
```

Struct fields may declare an optional default value (`field : Type = expr`). Struct construction always uses `with ... end` (distinct from parenthesized function calls, emphasizing that construction and function invocation are different operations):

```verdandi
let dags = DependentAndGenericStruct
    with
        f = 123
    end
```

### Interfaces & Implementations

```verdandi
interface IFoo
has
    func DoSomething yields bool end
end

struct StructThatImplements
has
    f : i32 = 123
implements IFoo
    func DoSomething yields bool
        ret f < 256
    end
implements IBar
    func SomethingElse yields i32
        ret baz
    end
end
```

*Note:* Standardizing on `implements` (consistent spelling) and requiring explicit return types (`yields T`) on methods keeps declarations uniform. Methods declare their receiver mode directly before `func`:

- `func Name ...` — read-only receiver (`borrow self`, default; callable on both `T` and `mut T`).
- `mut func Name ...` — mutable receiver (`borrow! self`; callable only on `mut T` or `borrow! T`).
- `consume func Name ...` — consuming receiver (takes ownership of `self`, e.g., `consume func Close` on a `Linear` resource).

### Type Aliases

Transparent `typealias` declarations are allowed at namespace, `struct`/`singleton`/`interface`, and `func` scope (and may carry a `where` clause for generic aliases):

```verdandi
typealias T = (Foo[i32] | Bar[3, f64])
```

### Functions

```verdandi
func MoreComplicatedFunction
    m : i32
    v : i32
    a : Array[n, t]
where
    n : i32
    t <: (string | None)
needs
    (m >= 0) and (m < n)
yields i32
    ret a.slice(start = 0, length = m) * v
end
```

Clause order on `func` (each optional except name and body):

1. Parameter list (`name : Type`, one per line when multi-line)
2. `where` — dependent value parameters (`n : i32`) and generic type parameters (`t <: Bound`)
3. `needs` — boolean preconditions over parameters and `where` values
4. `yields <Type>` — return type (omitted or `yields None` for side-effect-only functions returning the `None` singleton)
5. `does <EffectSet>` — algebraic effect row (see [[Specs/Verdandi/effects-and-concurrency|Effects]])
6. Body statements, terminated by `end`. **Explicit `ret` is always required:** a function with a `yields <Type>` return type must return via `ret <expr>` on every exit path, and a bare trailing expression on the last line is a compile-time error (never an implicit return).

## 3. Named-Argument Call Discipline

Every function or method call uses **parentheses `(...)`** (both single-line and multi-line—distinct from `with ... end` struct constructors) and must pass arguments **by name**, with one ergonomic exception (**punning**): a bare variable identifier `x` is allowed if and only if the target parameter is also named `x`.

```verdandi
let m = 123
let o = MyFunc(n = m)       // explicit name required because m != n
let n = 345
let p = MyFunc(n)           // punning allowed: variable n matches parameter n
let q = MyFunc
    (
        n = 1 + 2
    )
```

- **Zero-argument calls:** `DoSomething()` (or `obj.DoSomething()`).
- **Method receivers:** `receiver.Method(arg = val)` passes `receiver` implicitly as `self` (borrowing or consuming per the method's signature).
- **Operators (no infix precedence mixing):** Infix operators (`+`, `-`, `*`, `/`, `%`, `==`, `!=`, `<`, `<=`, `>`, `>=`, `and`, `or`) have **no implicit precedence hierarchy** (as in Pony):
  - Repeating the *same* associative operator without parentheses is allowed (`a + b + c`, `a and b and c`, left-associative).
  - Mixing *different* infix operators without explicit parentheses (such as `a + b * c` or `a and b or c`) is a **compile-time syntax error**; write `(a + b) * c` or `(m >= 0) and (m < n)`.
  - Unary prefix operators (`-x`, `not x`) bind tightly to their operand.
- **No anonymous positional arguments:** `MyFunc(1 + 2)` is a compile error; write `MyFunc(n = 1 + 2)`.

## 4. Control Flow (Wirthian `end`-Delimited)

```verdandi
if condition then
    ...
elsif other_condition then
    ...
else
    ...
end

match value
    case i : i32 then
        ...
    case None then
        ...
end

for i in 0..100 do
    ...
end

while condition do
    ...
end

borrow! buf as r do
    ...
end
```

## 5. Namespaces & Content-Addressed Code Store

### Bootstrap Phase (Filesystem Hierarchy)

- Like Pony, each directory is a namespace, and `import` supports relative paths (`import ../foo`, `import ./bar`) as well as package-root paths (`import std/collections`).
- Importing a namespace brings its non-`_` symbols into scope under a qualifier (`foo.MyFunc(...)`) or explicit alias (`import ../foo as f`).

### Target Phase (Unison-Style Content-Addressed AST Store)

- Every compiled top-level definition (struct, interface, effect, function) is normalized (alpha-equivalent local names, canonical DNF types, resolved hash references) and identified by a cryptographic hash of its AST (`#a9f3...`).
- **Namespaces become metadata labels** mapping human names to AST hashes, enabling:
  - Zero-cost incremental compilation and caching across machines (aligning directly with HermjollOS's content-addressed storage in `R3-02` / `R4-01`).
  - Rename-safe refactoring and Smalltalk-style code browsing in HermjollOS's 3D workspace (`R5-01`).
- During bootstrap (`R1-02`–`R1-03`), the compiler parses `.vrd` files from disk and computes canonical AST hashes in parallel so the content-addressed store representation is exercised from day one.

## Invariants & Verification Criteria

- Grammar must be unambiguous (zero shift/reduce conflicts on all `end`-delimited blocks and newline-separated clauses).
- Named-argument punning rule must be checked strictly during name resolution/type checking, with actionable diagnostics suggesting `param = expr`.
- Canonical AST hashing must be invariant under whitespace, comments, and local-variable alpha-renaming.

## Open Questions

*(All syntax open questions resolved on 2026-12-01; ready for final `R1-01` cross-check.)*
