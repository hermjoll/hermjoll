# Hermjoll: a partitioned interaction-net language and machine

Nov 5, 2026 · @Gordon Tisher -- These are some inspiration ideas, not intended to be anywhere near final specifications.

Verdandi (after Verðandi, the Norn of what is becoming) is a Pony- and Verona-flavoured language that compiles to interaction nets carrying an inferred tree of regions; Laeradr (after Læraðr, the tree that stands over Valhalla) is a many-tile machine that keeps each region in one tile's SRAM and turns the few wires between regions into messages.

## Goals and non-goals

The aim is a general-purpose language whose programs are parallel by default, with no data races, no locks and no garbage collector, running on a chip that needs no cache coherence.

Goals:

- **Parallel without ceremony.** Ordinary code exposes all the parallelism its data dependencies allow. Threads, kernels and locks do not exist in the language.
- **Locality without annotations.** The compiler infers a recursive tree of regions from program structure. The machine keeps each region in one tile's SRAM, so most wires never leave a tile.
- **Memory safety from linearity.** Every wire joins exactly two ports, so aliasing, dangling pointers and data races cannot be expressed. Memory is freed by erasure interactions, not by a collector.
- **Deterministic results.** Interaction nets are confluent, so a program gives the same answer on 1 tile or 4,096. Only explicit actor messaging introduces scheduling order.
- **Familiar surface.** Classes, actors, generics and pattern matching in the style of Pony and Verona, not raw nets.

Non-goals:

- Running unmodified C, C++ or Rust. Shared mutable memory is the thing this design removes.
- Peak single-thread performance. A long chain of dependent operations will run slower than on an out-of-order CPU core; the bet is on breadth, not depth.
- Exact syntax. Examples below are illustrative.

## Language core

Verdandi has values, not objects: every value is a tree owned by exactly one place, and the type system tracks how many times each value may be used.

### Use modes instead of reference capabilities

Pony needs six reference capabilities because heap objects can be aliased. In Verdandi nothing can be aliased, so the only question is whether a value may be copied or discarded. Every type has one of four **use modes**:

| Mode | May copy | May drop | Typical use |
| --- | --- | --- | --- |
| `once` | no | no | resources: files, sockets, capabilities, obligations |
| `opt` | no | yes | one-shot closures, tokens that may be abandoned |
| `dup` | yes | no | rarely used; values whose destruction must be explicit |
| `val` | yes | yes | numbers, strings, records, most data |

A use of a `val` more than once inserts a duplication; an unused `val` gets an erasure. Both are interaction-net nodes, so copying is lazy: a large structure is copied only as far as each copy is actually read.

```
class val Point
  let x: F64
  let y: F64

class once File
  fun close(self: File): Result[(), IOError]

fun norm(p: Point): F64 =>
  (p.x * p.x) + (p.y * p.y)   // p is used four times: forked implicitly
```

The compiler rejects a `File` that is used twice or not at all, which gives you Pony's `iso` guarantees and Rust's must-use resources from one rule.

### Places, mutation and references

Local `var`s are places that can be reassigned. A reference `&T` is a linear handle on a place: the current value plus an obligation to put a value back. There is no shared borrow, because nothing can be shared; a struct reference can be split into disjoint field references.

```
class val Counter
  var n: U64

fun bump(c: &Counter) =>
  c.n = c.n + 1

fun bump_both(pair: &(Counter, Counter)) =>
  let (a, b) = split pair     // two disjoint references
  bump(a); bump(b)            // independent: may run in parallel
```

Under the hood a reference compiles to a pair of wires, one carrying the old value in and one carrying the new value out, as Vine does with its inverse type. Verdandi exposes the inverse only as a low-level `Later[T]` (an unfilled slot), used for out-parameters and promises.

### Data structures

- **Algebraic types and pattern matching** are the main tool: `match` compiles to a single interaction on the scrutinee's constructor node.
- **Machine numbers** are native node payloads (8 to 64 bits, IEEE floats), not unary encodings.
- **`Array[A]`** is a balanced tree of fixed-size leaf chunks (one SRAM line each). Indexing is O(log n), and `map`, `fold` and `zip` over it split at every level.
- **`String`** is an `Array[U8]` with UTF-8 helpers; text processing gets the same chunked layout.

### Functions, closures and generics

Functions are named nets expanded on call. Closures carry a use mode (`fun once`, `fun opt`, `fun val`) saying how many times they may be called. Generics are monomorphized, and a type parameter states the mode it needs: `fun [A: val] repeat(a: A, n: USize): Array[A]`.

## Regions

The compiler, not the programmer, divides the net into a recursive tree of **regions**; the machine decides at run time which levels of that tree to actually split across tiles.

A region is a connected subnet whose links to the rest of the net pass through a known, small set of **boundary ports**. Because every wire is linear, the compiler can count those ports exactly. Regions nest: a region's children are its candidate split points.

### Where seams come from

The compiler marks a **seam** (a potential region boundary) wherever program structure guarantees a narrow boundary:

- **Independent calls.** Two calls that share no argument (after forking) are sibling regions. Each has one wire in per argument and one out for the result.
- **Recursive data.** A constructor's recursive fields (a tree's children, a chunked array's subtrees) are child regions of the node that holds them.
- **Function frames** whose estimated work is large relative to their argument count.
- **Actors**, which are hard seams: an actor's state is always its own region (see the concurrency section).

Each seam carries three numbers into the binary: boundary width (wires crossing), estimated work (interactions, from a static cost model refined by profiles) and estimated footprint (node slots).

```
fun sum(t: Tree[I64]): I64 =>
  match t
  | Leaf(v) => v
  | Node(l, r) => sum(l) + sum(r)   // two sibling seams, width 2 each
  end

let blurred = image.map({(px) => blur(px)})   // one seam per chunk-tree level
```

No annotation is needed in either case. On a small input the runtime keeps everything in one region; on a large one it splits the top few levels across tiles and keeps each subtree whole.

### Optional placement hints

Hints change placement, never meaning, in the way `inline` or `cold` do in C-family languages:

```
@together                    // keep this structure in one region if it fits
class val SpatialIndex ...

@spread                      // split eagerly; I know this is big
fun render(scene: Scene): Image => ...
```

### Diagnostics and profiles

- **Wide-seam warnings.** The compiler warns when a value crosses many seams, for example a `Later[T]` that fans back out to every iteration of a long loop, or a large `val` forked into every child of a split.
- **Region profiles.** A profiling run records, per seam: interactions, critical-path depth, how often it was split, and messages that crossed it. The next build uses these instead of the static estimates.
- **Determinism makes this safe.** Since results never depend on placement, any region decision the compiler or runtime makes is a pure performance choice and can be revised freely.

## Concurrency, actors and effects

Pure code is parallel and deterministic for free; actors exist only for the things that need state shared over time or contact with the outside world, and they are the one place where execution order can vary.

### Two kinds of parallelism

- **Implicit parallelism** covers ordinary computation. Every independent subexpression may reduce at the same time, and confluence guarantees the same result. There is no `spawn`, no `par` and no thread type.
- **Actors** cover long-lived state and I/O. As in Pony, an actor has private state and behaviours (`be`) that run one at a time. Unlike Pony, a behaviour's body is itself implicitly parallel.

### Actors as pinned regions

An actor's state is a hard seam: always its own region, never merged into a caller. Its mailbox is a **merge node**, the only non-confluent primitive in the language, which accepts messages from many senders and orders them one at a time. Messages from one sender keep their order, as in Pony's causal messaging.

An actor address is a `val`: copying it fans more senders into the merge tree. Sending a message moves the argument value, which was already exclusively the sender's, so no copy and no isolation check are needed. Every `val` and `once` value is already sendable.

```
actor Cache
  var table: Map[String, Bytes]

  be put(key: String, value: Bytes) =>
    table = table.insert(key, value)

  be get(key: String, reply: Later[Option[Bytes]]) =>
    reply.fill(table.get(key))
```

### Promises are free

`Later[T]` gives request and response without callbacks. The caller makes a slot and a value; code that uses the value simply waits, at net level, until the slot is filled. Everything that does not depend on it keeps running.

```
let (slot, answer) = Later[Option[Bytes]]
cache.get("config", slot)
let stats = expensive_report(data)       // runs while the cache answers
render(stats, answer)                    // waits only here, only for answer
```

### Effects as linear capabilities

I/O comes from object capabilities, all `once`. `Env` hands out one capability per device or file system root, and each operation consumes a capability and returns its successor:

```
actor Main
  new create(env: Env) =>
    let (out, env) = env.take_stdout()
    let total = sum(build_tree(1_000_000))   // parallel, deterministic
    out.print("total: " + total.string())
```

This is Vine's single linear `IO` handle split into many: operations on one capability are totally ordered, while operations on different capabilities, owned by different actors, can proceed at the same time.

### What is guaranteed

- A program with no actors other than `Main`, or whose actors receive messages from only one sender each, is fully deterministic.
- With fan-in to an actor, the only nondeterminism is the order in which its mailbox interleaves senders.
- Data races are impossible in all cases: there is no shared mutable state to race on.

## Compilation

The compiler's output is not a list of instructions but a set of net templates, a rule table and a seam tree; nothing in it fixes which tile runs what.

1. **Check.** Parse, resolve names, type-check, and check use modes: every `once` value is consumed exactly once on every path. Generics are monomorphized.
2. **Linearize.** Lower to a linear IR, turning loops and mutable places into dataflow (in the manner of Vine's stacked flow graphs) and inserting explicit duplicate and erase nodes wherever a `val` is used many times or not at all.
3. **Find seams.** Build the region tree from independent calls, recursive constructors, large frames and actors. Record each seam's boundary width, estimated work and footprint; merge seams too small to ever be worth splitting.
4. **Emit templates.** Each function becomes a named net template, the same idea as Vine's global nets: a short list of "make node, link ports" steps. A template expanded at a seam carries a flag telling the tile to open a child region for the nodes it creates.
5. **Synthesize the rule table.** Every pair of node kinds that can meet (constructor against matcher, number against operator, duplicate against anything) gets a rule, either a fixed hardware rule or a short microcode routine.
6. **Package.** The binary holds the templates, the rule table, the seam tree with its estimates, and the entry template for `Main`.

Two things are deliberately absent. There are no boundary ports in the binary: they appear only when the runtime actually splits a region. And there is no schedule: the order of interactions is the hardware's business, and confluence makes every order correct.

## Hardware overview

Laeradr is a grid of small tiles grouped into clusters: each tile runs interactions out of its own SRAM, and the network between tiles carries only messages for the few wires that cross region boundaries.

&#91;embedded content: Laeradr chip · one cluster of tiles, its services, the chip mesh and the host\]

In this example, region R1 started on tile 1, its child R1.2 was split off to tile 2, and the actor R2 lives on tile 3; the dashed proxy wires are the only links between tiles, and tile 4 is idle and will steal the next child region offered.

## The tile

A tile is a small pipelined rewrite engine with its own SRAM, built to finish about one interaction per cycle without a register file, branch predictor, reorder buffer or coherent cache.

### Pipeline

1. **Pop** an active pair from the tile's queue. The queue holds pairs of slot indices; with the net stored as trees, every active pair sits where two tree roots meet, so there is never a search.
2. **Read** both nodes from node SRAM (two read ports).
3. **Dispatch** on the two node kinds. Common rules are hardwired: annihilation of equal kinds, duplication and erasure passing through constructors, and arithmetic on native numbers. Everything else, including template expansion for function calls, runs as short microcode from the rule table.
4. **Allocate and write** the new nodes from the tile's free-slot stack, and free the two consumed slots.
5. **Link** the new ports. Linking two principal ports pushes a new active pair; linking an auxiliary port writes a pointer; linking to a boundary proxy emits a network message instead.

Pairs never conflict with each other, since a node has only one principal port, so many can be in flight at once without hazard detection between them. The one exception is two in-flight interactions resolving opposite ends of the same auxiliary wire; a small table of wire endpoints currently being rewritten catches that case and serializes just those two.

### Illustrative design targets

| Parameter | Target | Note |
| --- | --- | --- |
| Node SRAM per tile | 512 KiB | 32,768 slots of 16 bytes |
| Interactions per tile | \~1 per cycle | sustained, local pairs |
| Clock | \~1.5 GHz | short pipeline, no wide issue |
| Tiles per chip | 1,024 to 4,096 | 16 to 64 per cluster |
| Active-pair queue | 256 entries | spills into node SRAM when full |

These numbers are placeholders to make the trade-offs concrete, not results; the real values would come from simulation.

## Memory

Every pointer a tile follows is local to that tile; only boundary proxies hold global addresses, which is what makes regions cheap to move and spill.

### Node slots

A node is one 16-byte slot: a kind (16 bits), the id of the region it belongs to (16 bits), and up to three 32-bit port fields. A port field is either a local slot index plus port number, or a native number payload. Array and string leaves use a fused 64-byte slot of raw bytes.

When a wire must cross to another tile, it ends at a **proxy** slot on each side. The proxy holds the global address of its partner: tile, slot and port. Ordinary nodes never contain global addresses.

### Allocation and freeing

- Each tile keeps a hardware stack of free slots. Allocation pops it; every interaction frees its two consumed slots, and erasure frees a whole subtree slot by slot as it propagates.
- There is no garbage collector and no reference count. Linearity means a slot with no wire to it is already free.
- Each region has a small header counting its slots, active pairs and proxies. The scheduler reads these counters; the tile updates them in the same cycle as the interaction.

### Spilling

A tile under memory pressure first asks the scheduler to move a child region elsewhere. Only if no neighbour has room does it **spill**: a region with no active pairs is copied out as one image to cluster SRAM, or further to off-chip memory.

Because a region's internal pointers are all local slot indices and its only exits are proxies, an image needs no pointer fixups. It is copied back as a block when one of its proxies becomes active.

### Hierarchy

| Level | Holds | Roughly |
| --- | --- | --- |
| Tile SRAM | live regions, active-pair queue | 512 KiB per tile |
| Cluster SRAM | template and rule-table cache, spilled regions, staging for migration | 8 to 32 MiB per cluster |
| Off-chip HBM | cold region images, large input data | tens of GiB per chip |

## Interconnect and the region scheduler

The network, Ratatoskr (after the squirrel who carries messages up and down Yggdrasil), carries messages, never loads and stores: it moves whole nodes or whole regions, and a per-cluster scheduler decides when to split a region apart or pull two back together.

### Network

Tiles in a cluster share a 2D mesh; clusters are joined by a wider mesh, and chiplets by die-to-die links. There is no coherence traffic because there is no shared memory to keep coherent.

| Message | Sent when | Carries |
| --- | --- | --- |
| Interact | a proxy's partner becomes a principal port | the active node, moved to the other side |
| Pull | an interaction needs a subtree that lives on another tile | a request for that subtree |
| Migrate | the scheduler moves a region | the region image |
| Merge request | two regions talk too much | a proposal to co-locate them |
| Load report | periodically | queue depth, free slots, cross-traffic per region |

### When an active pair spans two tiles

The rule is to move the cheap side. Usually that is the single node arriving through the proxy: it is shipped to the tile holding the larger region and interacts there. If that node is a constructor whose subtrees stay behind, they stay remote behind new proxies and are pulled only if a later interaction actually touches them.

### Splitting, stealing and merging

- **Split** when a tile's queue stays deep and its region has a child seam with enough estimated work: the child region migrates to a less loaded neighbour, opening proxies only at that seam's boundary ports.
- **Steal** when a tile goes idle: it asks neighbours for work, and the donor gives away its largest unstarted child region. This is Cilk-style work stealing over the seam tree instead of over a task deque.
- **Merge** when two regions on different tiles exchange many messages over a window and would fit together: one migrates to the other's tile and the proxies between them collapse back into ordinary wires.
- **Hysteresis** on all three, with minimum residency times, so regions do not oscillate between tiles.

Placement can change at any moment without changing results, which is what lets the scheduler be aggressive.

## I/O, host interface and debugging

I/O lives in dedicated edge tiles that own the capability nodes, and debugging leans on determinism: a run can be replayed exactly by recording only mailbox order and I/O results.

### I/O tiles

A few tiles on the chip edge hold the external objects behind capabilities: file handles, sockets, clocks, random sources. When a capability node meets an operation node, the interaction is a message to the I/O tile, which performs the operation through the host link and sends back the result together with the successor capability.

The first product would be an accelerator card (PCIe or CXL) beside a host CPU running an ordinary OS, which provides files, network and process control. A standalone system would add its own I/O tiles for storage and network.

### Merge nodes in hardware

Actor mailboxes are the one non-deterministic primitive. Each merge node lives in its actor's region and takes arriving messages in arrival order, with round-robin fairness among senders and per-sender ordering preserved.

### Debugging and observability

- **Replay.** Record each merge node's choices and each I/O result. Replaying them reproduces a run exactly on any number of tiles, because everything else is confluent.
- **Region counters.** Interactions, critical-path depth, splits, migrations and cross-region messages per region, readable live and saved for profile-guided builds.
- **Breakpoints by rule.** Halt a region when a given pair of node kinds interacts, for example when a particular constructor is matched, and inspect the region as a net.
- **Placement-independent tests.** A test that passes on one tile passes on all of them, apart from actor ordering, which replay pins down.

## Open problems and risks

The biggest risk is code with little parallelism: on a long chain of dependent interactions, Laeradr runs at one interaction's latency per step and will lose to a CPU.

| Problem | Why it matters | Possible mitigation |
| --- | --- | --- |
| Sequential critical paths | Depth, not total work, bounds run time; one interaction does far less than one CPU instruction stream | Fuse common rule chains into microcoded super-rules; pair the chip with a conventional host core for serial phases |
| Large shared read-mostly data | Forking a big `val` into many regions copies it, lazily but repeatedly | A `frozen` region kind that many regions may read without copying, at the cost of region-level reference counting |
| Random access into arrays | Chunk trees give O(log n) indexing; scattered writes cross many regions | Keep chunk size tuned to SRAM lines; group updates by chunk before applying them |
| Wide seams from `Later[T]` | A promise read by every loop iteration becomes a fan-out tree across tiles | Compiler warnings; keep such loops in one region unless the programmer says `@spread` |
| Scheduler thrash | Split and merge decisions on bad estimates waste network bandwidth | Profile-guided estimates, hysteresis, minimum residency |
| Merge-node fairness | Fan-in to a busy actor can starve senders | Bounded mailboxes with back-pressure, as in Pony's later runtimes |
| Interop | No shared memory means no direct C or Rust interop | Foreign calls run on the host, reached through capabilities |

History is a warning as well as an inspiration: 1980s dataflow and graph-reduction machines lost to out-of-order CPUs on per-operation overhead. This design wagers that the trade has changed: single-thread speed has stalled while coherence limits core counts, and interaction nets remove coherence entirely.

Tendrils Compute is building hardware on the same model of computation; its microarchitecture is not public, and nothing here describes it.

### Sources

- [Tendrils: On Interaction Nets and Hardware](https://tendrils.co/background)
- [Vine docs: Fork and Drop](https://vine-dev.pages.dev/docs/features/traits/fork-drop)
- [Vine docs: References](https://vine-dev.pages.dev/docs/features/references)
- [Vine docs: IVM Overview](https://vine-dev.pages.dev/docs/ivy-ivm/ivm)
