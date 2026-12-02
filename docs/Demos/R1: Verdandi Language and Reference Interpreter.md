---
id: DEMO-R1-VERDANDI
title: "R1: Verdandi Language and Reference Interpreter"
status: Accepted
date: 2026-12-02
dag_item: R1-03
tags:
  - demo
  - verdandi
  - ring-r1
---

# R1: Verdandi Language and Reference Interpreter

Related: [[The Hermjoll Project]] · [[Specs/Verdandi/README|Verdandi Specification]] · [[plan_dag]]

With **Ring `R1` sealed (`3/3` done)**—covering the accepted language specification (`R1-01`), the C# 15 / .NET 11 frontend (`R1-02`), and the reference interpreter & CLI (`R1-03`)—you can now write, type-check, linearity-check, trace, and execute real **Verdandi** programs directly on your machine.

All runnable example programs live in [`examples/verdandi/`](../../examples/verdandi/).

---

## Quickstart: Running Verdandi Programs

First, build the solution once in `Release` mode from the repository root:

```bash
dotnet build Hermjoll.slnx --configuration Release
```

Then run any `.vrd` file with the reference interpreter CLI (`Verdandi.Interpreter.Cli`):

```bash
dotnet run --project verdandi/interpreter/Verdandi.Interpreter.Cli/Verdandi.Interpreter.Cli.csproj \
  --configuration Release --no-build -- examples/verdandi/01_wirthian_and_named_args.vrd
```

### Useful CLI Flags

| Flag | What It Does |
|---|---|
| `<file.vrd>` | Lex, parse, resolve, type-check, linearity-check, lower to IR, and evaluate `Main` |
| `-e`, `--eval "<code>"` | Run a Verdandi snippet directly from the command line |
| `--entry <func>` | Invoke a specific entry function instead of `Main` |
| `--trace` | Print step-by-step execution trace events (calls, `needs` checks, `defer`, effects, `Later`, actors) |
| `--check-determinism` | Run the program 3 times and verify bit-identical outcomes and trace hashes |
| `--elide-needs` | Performance build mode: elide runtime `needs` precondition checks |
| `--max-steps <n>` | Cap evaluation steps (default `100000`) |
| `--repl` | Launch an interactive Verdandi expression REPL (`:quit` to exit) |

Quick one-liner smoke test:

```bash
dotnet run --project verdandi/interpreter/Verdandi.Interpreter.Cli/Verdandi.Interpreter.Cli.csproj \
  --configuration Release --no-build -- --eval "func Main yields i32 ret (20 + 1) * 2 end"
# Output: 42:i32
```

---

## Guided Tour of Verdandi's Unique Features

### 1. Line-Edit-Friendly Wirthian Syntax, Named-Argument Punning & No Hidden Precedence

Example: [`examples/verdandi/01_wirthian_and_named_args.vrd`](../../examples/verdandi/01_wirthian_and_named_args.vrd)

Verdandi borrows Wirthian clarity (`end`-delimited blocks, explicit `ret`, no semicolons) and adds three strict anti-ambiguity rules:

- **Named arguments everywhere, with single-identifier punning:** You cannot pass anonymous positional arguments like `WeightedSum(3, 1, 4)`. Every argument must be named (`offset = bump`), *except* a bare variable whose name matches the parameter (`scale`).
- **No mixed infix operator precedence (Pony-style):** Repeating the same operator (`a + b + c`) is allowed, but mixing distinct operators (`i * scale + offset`) is a compile-time syntax error—you must parenthesize `((i * scale) + offset)`.
- **Explicit parentheses for multi-line expressions** and **zero-allocation lazy ranges** (`0..limit`, `0..=limit`) in `for` loops.

```verdandi
func WeightedSum
    scale : i32
    offset : i32
    limit : i32
needs
    limit >= 0
yields i32
    var total : i32 = 0
    for i in 0..=limit do
        total = total + ((i * scale) + offset)
    end
    ret total
end
```

Run it:

```bash
dotnet run --project verdandi/interpreter/Verdandi.Interpreter.Cli/Verdandi.Interpreter.Cli.csproj \
  --configuration Release --no-build -- examples/verdandi/01_wirthian_and_named_args.vrd
# Output: 35:i32
```

---

### 2. Rich `singleton` Types, Ordered DNF Unions, Tuples & F-Bounded Interfaces

Example: [`examples/verdandi/02_types_unions_singletons_tuples.vrd`](../../examples/verdandi/02_types_unions_singletons_tuples.vrd)

- **No `Unit` type — `None` everywhere, plus rich `singleton` types:** Unlike Pony's `primitive`, Verdandi `singleton` types (like `NotFound`) can hold fields, methods, and `implements` clauses—so map/collection lookups return `(T | NotFound)` rather than conflating missing keys with `None`.
- **Canonical Union (`|`) & Intersection (`&`) types + `typealias`:** Composite types canonicalize into ordered Disjunctive Normal Form (DNF) with semantic product-over-union subtyping for positional tuples `(T1, T2)`.
- **Separate `where` and `needs` clauses:** `where` declares dependent value/type parameters and F-bounded nominal interfaces (`t <: IComparable[t]`); `needs` states preconditions statically discharged where provable, or checked at runtime (elidable via `--elide-needs`).

```verdandi
singleton NotFound
has
    code : i32 = 404
    func StatusCode yields i32
        ret code
    end
end

typealias LookupResult = (i32 | NotFound)
```

Run it:

```bash
dotnet run --project verdandi/interpreter/Verdandi.Interpreter.Cli/Verdandi.Interpreter.Cli.csproj \
  --configuration Release --no-build -- examples/verdandi/02_types_unions_singletons_tuples.vrd
# Output: (2:i32, 404:i32)
```

---

### 3. Orthogonal Mutability, Explicit Method Modes & Zero-Aliasing Linearity

Example: [`examples/verdandi/03_linearity_mutability_borrowing.vrd`](../../examples/verdandi/03_linearity_mutability_borrowing.vrd)

Verdandi eliminates shared mutable heap aliasing and garbage collection using an Austral-inspired 2-universe model (`Free` vs. `Linear`, plus polymorphic kind `Type`):

- **Binding mutability (`let`/`var`) is strictly separate from data mutability (`T`/`mut T`):**
  - `let orig : mut Counter` cannot be reassigned, *can* mutate its contents.
  - `var x : Counter` *can* be reassigned, cannot mutate its contents.
- **Explicit method receiver modes (`func`, `mut func`, `consume func`):** Mutating `self` inside a plain `func` is a compile error; failing to mutate `self` in a non-empty standalone `mut func` is also a compile error; `consume func` moves and consumes a `Linear` resource (`ticket.Redeem()`).
- **Value-copy isolation + lexical `borrow`/`borrow!`:** Copying a `Free` `mut` struct duplicates it (never silently aliases!), while `borrow! orig` mutates in place within its lexical scope—no lifetime annotations (`'a`) needed.

```verdandi
let orig : mut Counter = mut Counter with n = 10 end
let copy : mut Counter = orig      // duplicates `orig` — zero shared aliasing!
copy.Add(delta = 5)
BumpViaBorrow(target = borrow! orig, amount = 20)

let ticket = Ticket with id = 7 end
let peeked = ticket.PeekId()
let payout = ticket.Redeem()       // consumes Linear `ticket` exact once
```

Run it:

```bash
dotnet run --project verdandi/interpreter/Verdandi.Interpreter.Cli/Verdandi.Interpreter.Cli.csproj \
  --configuration Release --no-build -- examples/verdandi/03_linearity_mutability_borrowing.vrd
# Output: (30:i32, 15:i32, 77:i32)
```

---

### 4. Abortive Algebraic Effects, 2D Right-Rail `\` Handlers & Explicit `defer`

Example: [`examples/verdandi/04_effects_right_rail_defer.vrd`](../../examples/verdandi/04_effects_right_rail_defer.vrd)

- **Typed abortive effects (`does E`) & checked arithmetic:** Default integer operators throw `Overflow` / `DivByZero` effects instead of silently wrapping.
- **Zero implicit control flow (`defer` / `errdefer`):** No hidden RAII destructors—every live `Linear` value must be explicitly consumed on both normal and abort exit paths (`defer guard.Close() end`).
- **Dual-form 2D-friendly handler syntax:** Both canonical `handle ... on ... end` and compact right-rail `\` sugar desugar to the **exact same canonical SHA-256 AST hash**, keeping the happy path clean down the left column and projecting losslessly to visual side boxes in HermjollOS (`R5`).

```verdandi
// Canonical structured form
let ok = handle
    ParseValue(input = 21)
on ParseErr.Fail(line, code) then
    ret 0
end

// Right-rail `\` sugar (identical canonical AST hash!)
let recovered = ParseValue(input = -5) \ on ParseErr.Fail(line, code)
    \ ret line + code
```

Run it:

```bash
dotnet run --project verdandi/interpreter/Verdandi.Interpreter.Cli/Verdandi.Interpreter.Cli.csproj \
  --configuration Release --no-build -- examples/verdandi/04_effects_right_rail_defer.vrd
# Output: (42:i32, 434:i32, -1:i32)
```

---

### 5. Single-Chip `actor`s, `Later()` Promises & Verified Determinism

Example: [`examples/verdandi/05_actors_and_later.vrd`](../../examples/verdandi/05_actors_and_later.vrd)

Pure Verdandi code auto-parallelizes deterministically on Laeradr's interaction nets; stateful I/O and mailboxes live in single-chip `actor`s that reply via callback-free `Later()` promise slots:

```verdandi
let acc : mut Accumulator = mut Accumulator with total = 100 end
acc.Deposit(amount = 25)
acc.Deposit(amount = 17)

let promise = Later()
let ready_before = promise.IsReady()
acc.ComputeAsync(factor = 2, reply = promise)
let doubled = promise.Read()
let final_total = acc.Finalize()
```

Run it with **determinism verification** and **execution tracing**:

```bash
dotnet run --project verdandi/interpreter/Verdandi.Interpreter.Cli/Verdandi.Interpreter.Cli.csproj \
  --configuration Release --no-build -- --check-determinism --trace examples/verdandi/05_actors_and_later.vrd
# Output:
# Determinism: PASS (3 runs, 22 steps, trace=48cb5061caf175df6511c3ab6192283cd7ef59a71cc87134259f170ab4b7eba1)
# OK:(284:i32, 142:i32, false)
```

---

## Directory of All Example Programs

| Example File | Features Highlighted | Expected Output |
|---|---|---|
| [`examples/verdandi/01_wirthian_and_named_args.vrd`](../../examples/verdandi/01_wirthian_and_named_args.vrd) | Wirthian `end` blocks, named args & punning, no mixed infix precedence, `0..=n` ranges | `35:i32` |
| [`examples/verdandi/02_types_unions_singletons_tuples.vrd`](../../examples/verdandi/02_types_unions_singletons_tuples.vrd) | Rich `singleton`, unions & `typealias`, positional tuples, F-bounded `interface`, `where`/`needs` | `(2:i32, 404:i32)` |
| [`examples/verdandi/03_linearity_mutability_borrowing.vrd`](../../examples/verdandi/03_linearity_mutability_borrowing.vrd) | Orthogonal `let`/`var` vs `T`/`mut T`, `func`/`mut func`/`consume func`, `borrow!`, `linear struct` | `(30:i32, 15:i32, 77:i32)` |
| [`examples/verdandi/04_effects_right_rail_defer.vrd`](../../examples/verdandi/04_effects_right_rail_defer.vrd) | Abortive `effect`/`perform`, `handle` & `\` right-rail sugar, LIFO `defer`, checked `DivByZero` | `(42:i32, 434:i32, -1:i32)` |
| [`examples/verdandi/05_actors_and_later.vrd`](../../examples/verdandi/05_actors_and_later.vrd) | Single-chip `actor`, `Later()` promise slot, `--check-determinism --trace` | `(284:i32, 142:i32, false)` |

Run the entire example suite in one loop:

```bash
for f in examples/verdandi/*.vrd; do
  echo "=== $f ==="
  dotnet run --project verdandi/interpreter/Verdandi.Interpreter.Cli/Verdandi.Interpreter.Cli.csproj \
    --configuration Release --no-build -- "$f"
done
```
