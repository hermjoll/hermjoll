# Hermjoll Repository Guide for AI Agents

This repository develops the **Hermjoll Project**: the **Verdandi** programming language, the **Laeradr** tiled interaction-net processor, simulated hardware peripherals and content-addressed IP networking, and **HermjollOS** (capability microkernel, transparent orthogonal persistence, identity/micropayments, and 3D spatial workspaces).

## Repository Layout

- `docs/` — **Obsidian vault** for all human-readable documentation.
  - `docs/The Hermjoll Project.md` — Root overview hub.
  - `docs/plan_dag.md` — Authoritative three-level development plan DAG (`## Rings`, `## Items by level`, `## Module sub-DAGs`, `## Status`, `## Completion log`).
  - `docs/Specs/` — Normative specifications and ADRs (see `docs/Specs/README.md` for frontmatter, status lifecycle, and templates).
  - `docs/Ideas/` — Early inspiration notes (**non-normative**; never treat examples here as finalized specs).
- `.github/skills/make-no-mistakes/` — Git submodule providing the `make-no-mistakes` methodology skill (registered for auto-discovery in `.agents/skills.json`) and live DAG viewer/validator (native Rust binary `target/release/make-no-mistakes`, built via `cargo build --release`).

## Bootstrapping Stack (`ADR-001`)

Per `docs/Specs/Decisions/bootstrapping-stack.md`:

- **Host stack:** C# 15 on .NET 11 (`net11.0`, `LangVersion=15`), targeting **cross-platform desktop (Linux, macOS, Windows)** with **Avalonia UI** for the simulator workbench.
- **Custom 3D & Framebuffer UI:** 3D rendering is custom to Hermjoll (no OpenGL/Vulkan/Metal host APIs); the Avalonia workbench presents a pure managed RGBA framebuffer alongside virtual peripheral controls (keyboard, mouse, accelerometers, tile/network inspectors).
- **Dual-Mode Networking:** Headless core supports both a local simulated virtual switch (multi-instance on one machine) and real cross-platform IP sockets (multi-machine).
- **Self-hosting:** Begin self-hosting Verdandi components once a functioning Verdandi interpreter exists (`R1-03`); write HermjollOS and UX in Verdandi once differential verification (`R2-05`) seals.
- **Hardware roadmap:** Cross-platform software chip simulator -> FPGA -> custom ASIC and custom main board with peripherals.

## Required Workflow (`make-no-mistakes`)

1. **Load the skill first:** Activate the `make-no-mistakes` skill and read `docs/plan_dag.md` before starting any engineering or design task.
2. **Work strictly from `Ready` items in waves:**
   - Never start a task whose `Needs` are not all `Done:` (Merge-and-Seal rule).
   - Respect the `Files` ownership column so parallel workers never collide.
   - Keep `docs/plan_dag.md` owned by a single coordinator during a wave.
3. **No silent architectural decisions:**
   - Do not invent or lock in language syntax, ISA encodings, hardware protocols, OS ABIs, or UX details without explicit human-architect sign-off.
   - Record approved decisions as ADRs or specs in `docs/Specs/` with Obsidian `[[wikilinks]]` and frontmatter referencing their `dag_item`.
4. **V-model verification & scaling discipline (for code milestones):**
   - Require correctness and completeness tests targeting near-perfect to perfect coverage.
   - Maintain separate-tree `Release`-mode `1x -> 8x` scaling benchmarks (`<= 9x` ceiling for work and allocations) to preserve `O(n log n)` or better scaling across layers.
   - Use an independent verifier/auditor (`Verifying [auditor]:`) before flipping to `Verified:` (no stale owner pill) and sealing `Done:`.
5. **Keep the live DAG healthy:**
   - Update `## Status`, node prefixes, and `## Completion log` (with UTC timestamp, test/coverage/scaling results, and notable fixes) on every transition.
   - After any edit to `docs/plan_dag.md`, validate zero structural problems via the live viewer (`http://127.0.0.1:4317/api/state` -> `problems: []`) and audit semantic dependencies.
6. **Always monitor CI after pushing:**
   - After every `git push` to `main`, locate the triggered GitHub Actions CI run (`gh run list --commit <sha>`) and watch it to completion (`gh run watch <run-id> --exit-status`).
   - Do not consider a push or milestone seal finished until CI reports `success`; if CI fails, immediately inspect `--log-failed`, diagnose the root cause, fix it cleanly, push, and confirm a green CI run.
