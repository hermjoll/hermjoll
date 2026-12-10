# The Hermjoll System

The Hermjoll Project is a clean-slate computing system spanning from silicon to networked applications:

- **Laeradr** (`docs/Specs/Laeradr.md`) — A tiled processor architecture that executes partitioned interaction nets (progressing from a software simulator to an FPGA, then a custom ASIC and main board).
- **Verdandi** (`docs/Specs/Verdandi.md`) — A general-purpose, Wirthian-syntax programming language with dependent generics, union/intersection types, interface polymorphism, linear memory safety, automatic interaction-net parallelism, and algebraic effects.
- **HermjollOS** (`docs/Specs/HermjollOS.md`) — A capability-based microkernel operating system featuring an IP-based networking protocol, transparent orthogonal persistence (`network -> disk -> memory -> chip` over content-addressed storage with no traditional file system), cryptographic identity, micropayments, and 3D spatial workspaces.

## Documentation & Obsidian Vault

The [`docs/`](./docs/) directory is an **Obsidian vault** containing the project's human-readable architecture documentation:

- [`docs/The Hermjoll Project.md`](./docs/The%20Hermjoll%20Project.md) — Root overview and component hub.
- [`docs/Specs/Architecture-Overview.md`](./docs/Specs/Architecture-Overview.md) — Cohesive full-stack Architecture Overview Guide spanning all six rings (`R0`–`R5`), Mermaid diagrams, V-model verification, and the simulator-to-ASIC hardware roadmap.
- [`docs/Specs/`](./docs/Specs/README.md) — Authoritative specifications and Architecture Decision Records (starting with [`ADR-001`](./docs/Specs/Decisions/bootstrapping-stack.md): cross-platform C# 15 / .NET 11 + Avalonia UI bootstrapping and simulator stack with custom 3D framebuffer rendering, virtual peripherals, and simulated + real IP networking).
- [`docs/plan_dag.md`](./docs/plan_dag.md) — Live three-level development and design DAG (`make-no-mistakes`).
- [`docs/Ideas/`](./docs/Ideas/) — Early brainstorming and inspiration notes *(non-normative)*.

## Live Plan DAG Viewer

Project planning and progress tracking use the [`make-no-mistakes`](./.github/skills/make-no-mistakes/) methodology and native Rust live browser visualizer (requires Cargo/Rust to build once):

```bash
# On a fresh clone, initialize the skill submodule and build the Rust visualizer binary:
git submodule update --init
cargo build --release --manifest-path .github/skills/make-no-mistakes/Cargo.toml

# Start the live DAG viewer at http://127.0.0.1:4317/
.github/skills/make-no-mistakes/target/release/make-no-mistakes \
  --plan docs/plan_dag.md \
  --repo . \
  --port 4317
```

## License

See [LICENSE.md](./LICENSE.md).
