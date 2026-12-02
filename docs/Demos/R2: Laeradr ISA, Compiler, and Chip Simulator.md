---
id: DEMO-R2-LAERADR
title: "R2: Laeradr ISA, Compiler, and Chip Simulator"
status: Accepted
date: 2026-12-02
dag_item: R2-05
tags:
  - demo
  - laeradr
  - verdandi
  - ring-r2
---

# R2: Laeradr ISA, Compiler, and Chip Simulator

Related: [[The Hermjoll Project]] · [[Specs/Laeradr/README|Laeradr Specification]] · [[Demos/R1: Verdandi Language and Reference Interpreter|R1 Demo]] · [[plan_dag]]

With **Ring `R2` sealed (`5/5` done)**—covering the Laeradr ISA specification (`R2-01`), the `.lbc`/`.lasm` binary codec & `O(n)` validator (`R2-02`), the Verdandi-to-Laeradr compiler (`R2-03`), the tiled chip simulator (`R2-04`), and end-to-end differential verification (`R2-05`)—you can now **compile Verdandi programs into validated Laeradr interaction-net binaries (`.lbc`) and execute them on the simulated tiled processor**, comparing results side-by-side against the Ring `R1` reference interpreter!

All runnable Ring `R2` example programs live in [`examples/laeradr/`](../../examples/laeradr/) (and the Ring `R1` pure Verdandi examples in [`examples/verdandi/`](../../examples/verdandi/) also compile and run directly on Laeradr).

---

## Quickstart: Running Verdandi & `.lasm` on the Laeradr Chip Simulator

First, build the solution once in `Release` mode from the repository root:

```bash
dotnet build Hermjoll.slnx --configuration Release
```

Then run any `.vrd` (Verdandi) or `.lasm` (Laeradr assembly) file through `Laeradr.Simulator.Cli`:

```bash
dotnet run --project laeradr/simulator/Laeradr.Simulator.Cli/Laeradr.Simulator.Cli.csproj \
  --configuration Release --no-build -- --grid 4x4 --stats --compare examples/laeradr/01_parallel_recursion.vrd
```

### Useful CLI Flags

| Flag | What It Does |
|---|---|
| `<file.vrd \| file.lasm>` | Compile `.vrd` (or assemble `.lasm`), validate with `IsaValidator`, round-trip through `.lbc` binary codec, and execute on `Laeradr.Simulator` |
| `--grid <WxH>` | Select the Laeradr 2D tile mesh size (default `4x4` = 16 tiles; try `1x1`, `2x2`, `4x4`) |
| `--stats` | Print `.lbc` binary size, template count, total interactions, annihilations, commutations, erasures, `REF` expansions, and peak live 16-byte slots |
| `--compare` | Execute the exact same `.vrd` program through `Verdandi.Interpreter` (`R1-03`) side-by-side to verify equivalence |
| `--lasm` | Disassemble and print the compiled Laeradr interaction-net assembly (`.lasm`) |
| `--trace` | Print the first 20 full-trace interaction events `(tile, step, region, kindA <-> kindB)` |
| `--max-steps <n>` | Cap total simulator interaction steps (default `1000000`) |

---

## Guided Tour of Ring `R2`

### 1. Compiling Verdandi to Interaction Nets & Multi-Tile Confluence

Example: [`examples/laeradr/01_parallel_recursion.vrd`](../../examples/laeradr/01_parallel_recursion.vrd)

Verdandi compiles without threads, locks, or a register file: independent calls (`Fib(10)` and `SquarePlus(7, 3)`) lower to confluent 16-bit labeled 2-symmetric combinator nets with semantics-preserving region placement hints (`@spread`, `@together`). Because interaction nets are confluent, the result is **bit-identical** on `1x1`, `2x2`, or `4x4` tile grids:

```bash
# Run on a 4x4 (16-tile) mesh with stats and side-by-side interpreter check:
dotnet run --project laeradr/simulator/Laeradr.Simulator.Cli/Laeradr.Simulator.Cli.csproj \
  --configuration Release --no-build -- --grid 4x4 --stats --compare examples/laeradr/01_parallel_recursion.vrd
# Output:
# Laeradr (4x4): (55:i32, 52:i32)
# Stats: 1664 bytes .lbc, 5 templates, 2570 interactions across 1/16 tiles (annihilations=355, commutations=266, erasures=531, ref_expansions=355, peak_slots=637)
# Verdandi Interpreter: (55:i32, 52:i32)

# Run the exact same binary on a 1x1 mesh — bit-identical normal form:
dotnet run --project laeradr/simulator/Laeradr.Simulator.Cli/Laeradr.Simulator.Cli.csproj \
  --configuration Release --no-build -- --grid 1x1 --stats examples/laeradr/01_parallel_recursion.vrd
# Output:
# Laeradr (1x1): (55:i32, 52:i32)
```

---

### 2. Vine-Style Loops, Checked `DivByZero` & Right-Rail Effects on Silicon

Example: [`examples/laeradr/02_checked_effects_and_loops.vrd`](../../examples/laeradr/02_checked_effects_and_loops.vrd)

Laeradr has no jump instructions or exception stack frames:

- `for i in 1..=limit do ... end` lowers to a **tail-recursive `REF` net template** threading mutated `var` wire pairs from iteration $k$ to $k+1$.
- Checked integer division (`num / den`) and abortive `perform RangeErr.Negative(...)` lower to tagged error envelopes dispatched by `SWI`, with both `handle ... on ... end` and `\` right-rail sugar compiling to identical `.lbc` bytes.

```bash
dotnet run --project laeradr/simulator/Laeradr.Simulator.Cli/Laeradr.Simulator.Cli.csproj \
  --configuration Release --no-build -- --grid 4x4 --stats --compare examples/laeradr/02_checked_effects_and_loops.vrd
# Output:
# Laeradr (4x4): (55:i32, (100:i32, -999:i32))
# Stats: 18880 bytes .lbc, 39 templates, 422 interactions across 1/16 tiles (annihilations=136, commutations=49, erasures=98, ref_expansions=39, peak_slots=93)
# Verdandi Interpreter: (55:i32, 100:i32, -999:i32)
```

*(Note: 3-tuples appear as right-nested 2-symmetric `CON` pairs `(a, (b, c))` in Laeradr's fixed 2-aux-port slot layout, matching `(a, b, c)` in the interpreter.)*

---

### 3. Structs, `mut func`, Linear Resources & Union `match` on 16-Byte Slots

Example: [`examples/laeradr/03_structs_unions_and_linearity.vrd`](../../examples/laeradr/03_structs_unions_and_linearity.vrd)

- Structs compile to `TAG(typeId, fieldTree)` nodes; `mut func` return-threads the updated `self` wire without shared mutable heap aliasing.
- `linear struct Token` threads its sole wire through `Peek()` and consumes it exact once in `Claim()`.
- Union types `(i32 | Missing)` carry a uniform discriminator tag matched via `SWI`, with rich `singleton` fields (`Missing.Code()`) projected directly.

```bash
dotnet run --project laeradr/simulator/Laeradr.Simulator.Cli/Laeradr.Simulator.Cli.csproj \
  --configuration Release --no-build -- --grid 4x4 --stats --compare examples/laeradr/03_structs_unions_and_linearity.vrd
# Output:
# Laeradr (4x4): (25:i32, (36:i32, 84:i32))
# Stats: 5376 bytes .lbc, 12 templates, 95 interactions across 1/16 tiles (annihilations=24, commutations=23, erasures=28, ref_expansions=8, peak_slots=65)
# Verdandi Interpreter: (25:i32, 36:i32, 84:i32)
```

---

### 4. Hand-Written `.lasm` Interaction-Net Assembly & Full Interaction Trace

Example: [`examples/laeradr/04_raw_combinators.lasm`](../../examples/laeradr/04_raw_combinators.lasm)

You can also write raw Laeradr interaction-net assembly directly in `.lasm`, inspect how every port is wired exact-once (enforced in `O(n)` by `IsaValidator`), and watch every single interaction step with `--trace`:

```text
entry @double_21

template @double_21 roots 1
  node n0 : IMM_I32(21)
  node n1 : DUP(1)
  node n2 : OP_INT.ADD_CHECKED
  wire n0.p  <-> n1.p
  wire n1.a0 <-> n2.p
  wire n1.a1 <-> n2.a0
  wire n2.a1 <-> root.0
end
```

Run it with `--trace --stats`:

```bash
dotnet run --project laeradr/simulator/Laeradr.Simulator.Cli/Laeradr.Simulator.Cli.csproj \
  --configuration Release --no-build -- --grid 1x1 --trace --stats examples/laeradr/04_raw_combinators.lasm
# Output:
# === Full Interaction Trace (first 20 of 3) ===
#   tile=0 step=1 region=0 ImmI32 <-> Comb
#   tile=0 step=2 region=0 ImmI32 <-> OpInt
#   tile=0 step=3 region=0 OpInt <-> ImmI32
# Laeradr (1x1): 42:i32
# Stats: 320 bytes .lbc, 1 templates, 3 interactions across 1/1 tiles (annihilations=0, commutations=1, erasures=0, ref_expansions=0, peak_slots=4)
```

---

## Directory of Ring `R2` Examples & Cross-Checks

| Example File | What It Demonstrates | Laeradr Output |
|---|---|---|
| [`examples/laeradr/01_parallel_recursion.vrd`](../../examples/laeradr/01_parallel_recursion.vrd) | Parallel recursion (`Fib(10)` + `SquarePlus`), `@spread`/`@together` hints, `1x1` vs `4x4` confluence | `(55:i32, 52:i32)` |
| [`examples/laeradr/02_checked_effects_and_loops.vrd`](../../examples/laeradr/02_checked_effects_and_loops.vrd) | Tail-recursive `REF` loop, `RangeErr` + `\` right-rail handler, checked `DivByZero` | `(55:i32, (100:i32, -999:i32))` |
| [`examples/laeradr/03_structs_unions_and_linearity.vrd`](../../examples/laeradr/03_structs_unions_and_linearity.vrd) | `TAG` structs, `mut func`, `linear struct` return-threading, rich `singleton` & union `match` | `(25:i32, (36:i32, 84:i32))` |
| [`examples/laeradr/04_raw_combinators.lasm`](../../examples/laeradr/04_raw_combinators.lasm) | Hand-written `.lasm` `DUP(1)` + `OP_INT.ADD_CHECKED` with `--trace` | `42:i32` |

You can also run the Ring `R1` pure Verdandi examples (`examples/verdandi/01..04*.vrd`) directly on the Laeradr chip simulator and inspect their compiled `.lasm` assembly:

```bash
for f in examples/verdandi/01_*.vrd examples/verdandi/02_*.vrd examples/verdandi/03_*.vrd examples/verdandi/04_*.vrd; do
  echo "=== $f ==="
  dotnet run --project laeradr/simulator/Laeradr.Simulator.Cli/Laeradr.Simulator.Cli.csproj \
    --configuration Release --no-build -- --grid 4x4 --stats --compare "$f"
done

# Inspect the compiled interaction-net assembly for any .vrd file:
dotnet run --project laeradr/simulator/Laeradr.Simulator.Cli/Laeradr.Simulator.Cli.csproj \
  --configuration Release --no-build -- --lasm examples/laeradr/01_parallel_recursion.vrd
```
