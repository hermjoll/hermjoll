---
name: make-no-mistakes
description: >-
  Plan, schedule, audit, verify, and visualize complex multi-module software
  projects across three upfront planning levels (nested architectural layers /
  rings, goal-level milestones, and fine-grained task sub-DAGs for every goal)
  in docs/plan_dag.md before starting implementation, with V-model verification,
  near-perfect coverage, separate-tree O(n log n) scaling benchmarks,
  wave-batched multi-agent execution, and a live interactive browser viewer.
  Activate when designing a large software roadmap, decomposing work into
  acyclic parallel waves, auditing structural and semantic dependencies,
  establishing verification and scaling checks, tracking
  active/verifying/verified/done state across workers, or running the live DAG
  visualizer.
---

# Nested Architectural Layers & Three-Level Development DAG Methodology

Use this skill to organize any multi-component software engineering project so
that work progresses inside-out in verifiable, parallel waves with zero cyclic
dependencies, zero file-ownership collisions, strict semantic dependency
ordering, and a live visual progress map.

Live viewer repository: `https://github.com/zedlanguage/make-no-mistakes`

---

## 1. Architectural Methodology: Strictly Nested Architectural Layers

Decompose the project into concentric rings (`R0, R1, R2, ...`, or project
phases `P0, P1, ...`) where every outer ring strictly nests every inner ring:

1. **Every inner ring is a complete, working system on its own.**
   - `R0` builds, tests, and verifies cleanly before `R1` starts.
   - `R1` delivers the smallest complete end-to-end vertical slice (input ->
     validation -> core execution -> verified output) before `R2` adds
     extensions and richer capabilities.
2. **Outer rings extend inner rings — they never break or rewrite them.**
   - All dependency edges flow strictly forward (`R_a -> R_b` with `a <= b`).
   - Inner rings hold small, stable, high-fan-in primitives; higher-level
     features, plugins, and operational tooling live in outer rings.
3. **Never carry broken stubs forward.**
   - Every item marked `Done:` must pass full build, lint, unit/integration
     tests, coverage, and performance checks before downstream items depend on
     its interface.

### 1.1 Mandatory Three-Level Upfront Planning Before Implementation

**Non-negotiable rule:** Plan and audit the **full DAG across all three levels
before starting any implementation work**:

1. **Outer level — Nested Architectural Layers / Rings -> Implementation Phases (`## Rings`):**
   Define every concentric ring or implementation phase from the innermost core
   to the outermost layer so strict additive nesting is settled upfront.
2. **Goal level — Milestone DAG (`## Items by level`):**
   Plan every goal-level milestone across every ring with exact longest-path
   levels, strict transitive reduction of `Needs`, and disjoint `Files`
   ownership boundaries.
3. **Task level — Fine-Grained Sub-DAGs (`## Module sub-DAGs`):**
   Build out a concrete, fine-grained task/module sub-DAG for **every**
   goal-level item (**zero unrefined goals!**) before writing implementation
   code.

Task sub-DAGs can always be refined, split, or adapted as implementation
unfolds — brainstorming and auditing all three levels upfront prevents
architectural blind spots, missed prerequisites, and hidden dependency cycles
before any worker commits to code.

---

## 2. Three-Level Plan Specification (`docs/plan_dag.md`)

Keep the entire project roadmap and live status in one authoritative Markdown
file (typically `docs/plan_dag.md`) with three core tables (one per planning
level) plus optional `## Status` and `## Completion log` sections:

### 2.1 Ring / Layer / Phase Band Titles (`## Rings`)

Declare the ordered visual swimlane bands for the viewer (also accepts
`## Layers` or `## Phases`):

```markdown
# Project Implementation Plan DAG

Current wave: Wave 2 (R1 Core Service Pipeline)

## Rings

| Ring | Title |
|---|---|
| R0 | Foundation & Primitives |
| R1 | Core End-to-End Pipeline |
| R2 | Extensions & Operations |
```

If `## Rings` is omitted, the viewer automatically groups items by their ID
prefix (for example `R0`, `P1`, `M2`, or `CORE`).

### 2.2 Macro Milestone DAG (`## Items by level`)

```markdown
## Items by level

| Level | Id | Title | Size | Hard | Needs | Files |
|---|---|---|---|---|---|---|
| 0 | R0-01 | Done: Repository layout, lint configuration, and CI checks | S | no | none | `config/build`, `.github/` |
| 1 | R0-02 | Verified: Core data model and serialization codecs | M | no | R0-01 | `modules/model/` |
| 1 | R0-03 | Verifying [auditor]: Durable journal and recovery replay | M | yes | R0-01 | `modules/journal/` |
| 1 | R0-04 | Active [worker-a]: Schema and invariant validator | M | no | R0-01 | `modules/validator/` |
| 2 | R1-01 | Core request execution and output pipeline | L | yes | R0-02, R0-03, R0-04 | `modules/engine/` |
```

Rules for `## Items by level`:
- **`Level`** is the exact longest-path depth from a root (`0` when `Needs` is
  `none`; otherwise `1 + max(level of each prerequisite)`).
- **`Needs`** lists ONLY direct, irredundant prerequisites (the graph must be
  its own **transitive reduction** — if `C` needs `B` and `B` needs `A`, do not
  list `A` in `C`'s `Needs`).
- **`Id`** carries the ring prefix (`R0-01`, `R1-02a`, `P2-01`) and must be
  unique across the table.
- **`Files`** declares the explicit directory/file ownership boundary for that
  item so parallel workers never edit overlapping paths.
- Escape literal pipe characters inside titles as `\|`.

### 2.3 Live Status Title Prefixes

Every row (macro and sub-DAG) encodes its live state at the start of `Title`:

| Prefix | Meaning | Owner Pill |
|---|---|---|
| `Done:` | Verified, committed, and pushed to `main`. | None |
| `Verified:` | Passed independent verification; queued for batched wave commit. | **None** (never leave an idle verifier pill) |
| `Verifying [auditor]:` | Implementation complete; currently under active audit by `auditor`. | `@auditor` |
| `Active [worker]:` | Currently being built or repaired by `worker`. | `@worker` |
| `Blocked [reason]:` | Held on an explicit unresolved dependency or design question. | `@reason` |
| `Waiting:` / `Deferred:` | Intentionally deferred (never auto-marked `Ready`). | Optional |
| *(no prefix)* | Scheduled; automatically shown as **`Ready`** once all `Needs` are `Done:`. | `ready` when unblocked |

Consistency invariants enforced by the plan reader and validator:
- A `Done:` item may only depend on `Done:` prerequisites.
- A `Verified:` item may only depend on `Done:` or `Verified:` prerequisites.
- A `Done:` macro item must have all its module sub-nodes marked `Done:`.
- A `Verified:` macro item must have all its module sub-nodes marked `Done:` or
  `Verified:`.

### 2.4 Fine-Grained Task / Module Sub-DAGs (`## Module sub-DAGs`)

Decompose **every** goal-level item in `## Items by level` into its internal
task/module dependency sub-DAG before starting implementation (Section 1.1),
then refine it as the concrete code layout evolves:

```markdown
## Module sub-DAGs

| Parent | Id | Title | Needs | Files |
|---|---|---|---|---|
| R0-02 | types | Done: Core record structures and identifiers | none | `modules/model/types` |
| R0-02 | checksum | Done: Record integrity checksums | none | `modules/model/checksum` |
| R0-02 | codec | Verified: Framed encoding and decoding | types, checksum | `modules/model/codec` |
```

Rules for `## Module sub-DAGs`:
- **Complete goal coverage before execution:** Every goal-level item in
  `## Items by level` must have a task sub-DAG before implementation begins
  (zero unrefined goals). While the viewer renders unrefined cards compactly
  during initial drafting, do not start execution waves until every goal is
  decomposed and audited.
- `Parent` must match an `Id` in `## Items by level`.
- `(Parent, Id)` pairs must be unique.
- `Needs` references sibling `Id`s within the **same** `Parent` (or `none`).
- Each parent's sub-DAG must be strictly acyclic and transitively reduced.
- Refine and adapt sub-DAG tasks as implementation unfolds so the diagram
  always reflects real architecture rather than stale assumptions.

### 2.5 Live Status Box (`## Status`)

Include an optional `## Status` section in `docs/plan_dag.md` to summarize what
is actively happening right now; the viewer renders it as sanitized HTML inside
a dedicated **Status** box directly above **Live queue**:

```markdown
## Status

### Active Focus — Wave 2

- **Core model (`R0-02`):** Verified and queued to land.
- **Journal (`R0-03`):** Under independent review for crash-recovery edge cases.
- **Validator (`R0-04`):** Active implementation of schema invariant checks.

> Next up once Wave 2 seals: `R1-01` core execution pipeline.
```

Rules for `## Status`:
- **Heading-level rule:** `## Status` follows the tracking document's normal
  heading structure. Never place `# ` or `## ` headings inside the status body
  (any `# ` or `## ` line outside a fenced code block terminates the `## Status`
  section). All lower headings (`###` through `######`) and general Markdown
  (paragraphs, bold/italic/strikethrough, inline and fenced code blocks,
  bulleted and numbered lists, blockquotes, links, tables, and horizontal rules)
  are supported.
- **Mandatory live updates:** **Update the `## Status` entry whenever what is
  currently being worked on changes** — whenever a wave starts or seals, a
  worker begins or hands off a milestone, verification raises or clears issues,
  or active priorities shift.

### 2.6 Completion Log (`## Completion log`)

Include an optional top-level `## Completion log` section (typically at the end
of `docs/plan_dag.md`) to record a concise verification summary for each
completed macro item. The viewer renders each item's full title and status
paragraph directly inside its **Completed** card (growing vertically with no
ellipsizing) and sorts the **Completed** list in **reverse chronological order**
(newest completed first), while also displaying the completion entry in the
node's detail inspector:

```markdown
## Completion log

### R0-01 — 2026-11-28T16:15Z

Workspace skeleton, strict lint rules, and continuous verification checks
landed cleanly (`18/18` tests passing, `98.2%` line coverage, `1x -> 8x`
scaling `7.4x` work / `7.8x` memory). Resolved a subtle path-ordering mismatch
between local and clean-checkout test runs.

### R0-02 — 2026-11-29T09:40Z

Core data model and framed binary codecs sealed (`64/64` tests passing,
`97.6%` lines / `100%` functions, `1x -> 8x` scaling `7.9x` work / `8.1x`
allocations). Caught and fixed an edge case where zero-length payloads triggered
a spurious checksum mismatch on truncated frames.
```

Rules for `## Completion log`:
- **Entry heading format:** Each entry starts with `### <Id>` or
  `### <Id> — <ISO timestamp>` (UTC ISO 8601 such as `2026-11-30T00:47Z` or
  `2026-11-30 00:47`; separators `—`, `–`, `--`, `-`, `|`, or
  `(<timestamp>)` are all accepted). Every `<Id>` must match an item in
  `## Items by level` and appear at most once.
- **Heading-level rule:** Each entry ends at the next `### `, `## `, or `# `
  line outside a fenced code block. Inside an entry, `####` through `######`
  and general Markdown (paragraphs, emphasis, inline and fenced code blocks,
  lists, blockquotes, links, tables, and horizontal rules) are supported and
  rendered as sanitized HTML.
- **Reverse-chronological sorting:** Completed items with valid timestamps sort
  newest-first ahead of untimestamped items; ties and untimestamped items fall
  back to reverse `## Completion log` order, then higher DAG level, then ID.
- **Mandatory logging on completion:** Whenever marking a macro item `Done:`,
  **append a `## Completion log` entry** with its UTC completion timestamp,
  number of tests written and passing, coverage summary, separate-tree
  `1x -> 8x` scaling factor (work and memory), and any notable issues
  encountered and solved during implementation or verification.

---

## 3. Mandatory Dependency Audit (Initial Plan & Every Live Edit)

**Non-negotiable requirement:** Execute a complete **two-part structural and
semantic dependency audit** at two mandatory points:

1. **When the initial or finalized DAG is produced** — before scheduling or
   launching any execution wave.
2. **Whenever ANY subsequent live edit is made to `plan_dag.md`** — adding,
   splitting, merging, reparenting, or modifying any macro item OR any module
   sub-DAG row.

Never skip this audit, and never assume that passing a build-level or
package-level acyclic check proves the plan DAG is semantically complete.

### 3.1 Structural Audit (Automated)

Verify mechanically (via the viewer's `/api/state` `problems` array and any
repository DAG checker) that **every** structural invariant holds with zero
errors:

- **Acyclicity:** zero cycles and zero self-loops in `## Items by level` and in
  every parent's `## Module sub-DAGs` graph.
- **Exact longest-path `Level`:** every macro row satisfies
  `Level = 0` (when `Needs` is `none`) or `Level = 1 + max(Level(need))`.
- **Strict transitive reduction:** zero redundant direct edges in either the
  macro DAG or any module sub-DAG (if `C` needs `B` and `B` needs `A`, `C`
  must not list `A`).
- **Valid references and uniqueness:** unique ring IDs, unique macro IDs,
  unique `(Parent, Id)` pairs, every sub-DAG `Parent` exists in
  `## Items by level`, and every `Needs` target exists in its scope.
- **Complete three-level planning coverage:** before starting any
  implementation wave, confirm every goal-level row in `## Items by level`
  maps to a declared ring in `## Rings` and has a fine-grained task sub-DAG
  in `## Module sub-DAGs` (zero unrefined goals).
- **Status consistency and clean badges:** `Done:` rows only depend on `Done:`
  rows; `Verified:` rows only depend on `Done:` or `Verified:` rows; `Done:` /
  `Verified:` parents contain no unfinished sub-nodes; and `Done:` / `Verified:`
  rows carry **no** stale `[owner]` badge.

### 3.2 Semantic & Soundness Audit (Line-by-Line Review of Every Node)

Inspect **every single macro row and every single module sub-DAG row** one by
one against the system's end-to-end semantics to guarantee no consumer bypasses
an essential upstream prerequisite:

- **Enforce semantic pipeline prerequisites, not just build-time edges:**
  never justify omitting a dependency merely because two packages or modules
  can build in parallel against shared data definitions. If the system forbids
  running downstream stage `B` without verified output from upstream stage `A`,
  `B` MUST depend on `A` (directly or transitively). Every execution or output
  consumer MUST depend on its upstream validation and invariant-checking
  producer, never on unvalidated raw inputs.
- **Extension and refinement items MUST depend on their base capability:**
  any item that extends, windows, patches, indexes, schedules, or queries an
  underlying mechanism MUST depend on the base item implementing that
  mechanism.
- **Specialized features MUST depend on their shared engine or framework:**
  domain-specific rules, plugins, adapters, or policies MUST depend on the core
  engine they plug into; independent verifiers and proof/certificate producers
  MUST declare the exact format and producer ordering they rely on.
- **Boundary and capstone milestones MUST collect all ring prerequisites:**
  ring-completion milestones, end-to-end integration suites, and operational
  deployment/release milestones MUST transitively cover every subsystem
  required to deliver that ring.
- **Audit every `## Module sub-DAGs` row with the same rigor:** every internal
  module MUST declare all intra-parent data, contract, invariant, and runtime
  dependencies — for example an execution or output module depending on its
  sibling validation module, and a public facade module depending on all
  internal subsystems it wires together.

After fixing any missing semantic edge, recompute strict transitive reduction
and longest-path `Level` for all downstream rows, then re-run the automated
structural audit (Section 3.1) until `problems` is empty.

---

## 4. Rigorous Software Engineering, V-Model Verification & Scaling Discipline

Structure architecture, implementation, and verification around rigorous
software-engineering best practices, exemplified by the
[V-model](https://en.wikipedia.org/wiki/V-model_(software_development)):

### 4.1 V-Model Alignment (Tailored to the Project)

Pair every specification and decomposition level on the left side of the V with
its corresponding verification level on the right side:

| Left Side (Decomposition & Design) | Right Side (Verification & Validation) |
|---|---|
| System requirements & architectural layer boundaries (`## Rings`) | Acceptance & layer-completion end-to-end validation |
| Macro subsystem interfaces & dependency DAG (`## Items by level`) | Subsystem integration & contract verification |
| Internal module architecture (`## Module sub-DAGs`) | Module-level correctness, completeness, and invariant tests |
| Implementation & data-structure/algorithm design | Static analysis, coverage analysis, and separate-tree scaling benchmarks |

**Tailor to the project, never apply rigidly:** Adapt the exact requirements
artifacts, decomposition granularity, and verification levels to the specific
project and the nature of what is being architected (for example, a real-time
data service, an embedded device controller, a distributed storage engine, and
a UI toolkit all share V-model rigor while choosing different concrete
artifacts and test harnesses).

### 4.2 Correctness, Completeness, and Near-Perfect Coverage

- Require standard tests covering **both correctness and completeness**: normal
  execution paths, boundary values, malformed or adversarial inputs, error and
  recovery paths, state invariants, and regression cases for every fixed defect.
- Target **near-perfect to perfect code coverage** across every source module
  and architectural layer before marking any milestone `Verified:` or `Done:`.
- Verify every invariant independently of the author's implementation
  assumptions whenever a subsystem carries critical state or algorithmic
  complexity.

### 4.3 Separate-Tree `O(n log n)` Scaling Benchmarks (`1x -> 8x`)

- Keep scaling benchmarks in a **separate testing tree**, cleanly isolated from
  correctness unit tests and built/run under realistic optimized settings so
  debug overhead never masks algorithmic complexity.
- Measure **`1x -> 8x`** input sizes across both work/runtime and
  memory/allocations as appropriate for each component.
- Enforce a scaling ceiling of **`<= 9x`** for `1x -> 8x` growth as the
  standard target, permitting **`<= 10.5x`** only in the most extraneous cases
  where no better algorithm exists for the task.
- **Why `O(n log n)` composes cleanly across layers:** Each new layer may
  operate in `O(1)`, `O(n)`, or `O(n log n)`, but no worse — because composing
  `O(n log n)` layers on top of sealed `O(n log n)` layers still yields an
  overall system that scales in roughly `O(n log n)`, whereas even a single
  worse-than-`O(n log n)` layer (such as a quadratic `~64x` bottleneck)
  contaminates the asymptotic scaling of every layer built above it.

### 4.4 Merge-and-Seal Rule

- **No merge without full verification:** Code MUST pass **both** its full
  correctness/completeness test suite (with near-perfect to perfect coverage)
  **and** its separate-tree `1x -> 8x` scaling benchmarks (`<= 9x`, or
  `<= 10.5x` only in the most extraneous cases) **before it can be merged**.
- **Build only on merged, sealed foundations:** Any new or downstream DAG item
  may **only** depend on upstream code that has already passed full
  verification, been merged, and is **sealed** as `Done:`. Never start or build
  downstream layers on top of unverified or unmerged upstream code.

---

## 5. Wave-Batched Multi-Agent Execution Discipline

Run work in clean inside-out waves drawn strictly from **`Ready`** macro items
after completing the Section 3 dependency audit:

1. **Strict disjoint ownership:** Assign each parallel worker exclusive
   directories/modules from the `Files` column. Keep `docs/plan_dag.md` owned
   by one steward (or the coordinator) during a wave so parallel workers never
   conflict on it.
2. **Enforce the Merge-and-Seal Rule:** Never build downstream items on
   unverified or unmerged code; downstream items stay unstarted until every
   prerequisite has passed full tests and scaling benchmarks, been merged, and
   is sealed as `Done:` on `main` (Section 4.4).
3. **Independent V-model verification before landing:** Every completed item is
   audited by a separate verifier (algorithmic soundness, edge cases,
   lint/format/doc, correctness and completeness tests targeting near-perfect
   to perfect coverage, and separate-tree `1x -> 8x` scaling checks per
   Section 4) before transitioning to `Verified:`.
4. **Update `docs/plan_dag.md`, `## Status`, and `## Completion log` on every transition:**
   - Worker starts -> `Active [worker]:` (and mark root sub-nodes `Active`).
   - Worker finishes -> `Verifying [auditor]:` (mark completed leaf sub-nodes
     `Done:`, top integration sub-node `Verifying [auditor]:`).
   - Auditor requests fixes -> flip back to `Active [worker]:` on the macro
     item and affected sub-nodes.
   - Auditor posts PASS -> flip to `Verified:` (no `@auditor` pill!).
   - Wave lands cleanly on `main` -> flip all wave items and sub-nodes to
     `Done:`, append a timestamped `## Completion log` entry for every newly
     completed macro item (recording tests written/passing, coverage,
     `1x -> 8x` scaling factor, and issues encountered and solved), update
     `Current wave:`, and commit/push the whole wave together.
   - On **every** change to what is currently being worked on, update the
     `## Status` narrative so the live **Status** box above **Live queue**
     always reflects current focus and recent progress.

---

## 6. Running and Validating the Live Visualizer

Requires Node.js >= 22.6 (native TypeScript type stripping, zero build step).

### Start the live server

```bash
# Foreground
node <skill-dir>/src/server.ts \
  --plan /path/to/project/docs/plan_dag.md \
  --repo /path/to/project \
  --port 4317

# Detached background daemon (persists across shell exits)
setsid -f node <skill-dir>/src/server.ts \
  --plan /path/to/project/docs/plan_dag.md \
  --repo /path/to/project \
  --port 4317 > /tmp/dag-viewer.log 2>&1
```

CLI options (all optional; env vars shown in parentheses):
- `--plan <path>` (`DAG_PLAN`): Markdown plan file to watch and render.
- `--repo <path>` (`DAG_REPO`): Optional git checkout for the live `HEAD / origin` badge.
- `--port <num>` (`PORT`): Listen port (default `4317`).
- `--host <addr>` (`HOST`): Bind address (default `127.0.0.1`).
- `--title <text>` (`DAG_TITLE`): Header title override (defaults to the `# H1` heading of `plan_dag.md`).
- `--cache <path>` (`DAG_CACHE`): Layout cache JSON file path (defaults to a per-plan file in the OS temp directory so target repos stay clean).

When the server has started, show the localhost URL of the server, and then launch the URL in the default web browser.

### Validate live health and zero DAG problems

After editing `docs/plan_dag.md` or starting the server, verify:

```bash
# Confirm HTTP 200 and zero validation problems (cycles, bad levels, redundant edges, bad statuses)
curl -sf http://127.0.0.1:4317/api/state | node -e '
  const s = JSON.parse(require("fs").readFileSync(0, "utf8"));
  console.log({ title: s.title, ...s.summary, problems: s.problems });
  if (s.problems.length > 0) process.exit(1);
'
```

HTTP endpoints:
- `GET /` — Interactive browser UI (auto-updates live over SSE when `plan_dag.md` changes).
- `GET /api/state` — Full JSON state (`title`, `statusMarkdown`, `statusHtml`, `summary`, `nodes` including per-item `completedAt`/`completionOrder`/`completionMarkdown`/`completionHtml`, `problems`, `machine`).
- `GET /api/layout?mode=compound|compact` — Layout worker freshness/status.
- `POST /api/layout` — Compute or fetch cached compound/compact Sugiyama layout.
- `GET /api/events` — Server-Sent Events stream (`fs.watch` + 2s mtime fallback + 25s heartbeat).

### Run the viewer test suite

```bash
cd <skill-dir> && node --test src/*.test.ts
```
