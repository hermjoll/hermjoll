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

## Running HermjollOS & the Simulator Workbench

Both interactive desktop applications share [`Hermjoll.OS.Host`](./os/desktop/Hermjoll.OS.Host/) (running the full verified 2-stage PQ `KernelBoot`, 4×4 `ChipSimulator`, `PeripheralBus`, `UdpEncapBackend` + `FlipPeerNode` 1-RTT PQ `X25519 + ML-KEM-768` networking, Argon2id Vault Gate, and pure-managed 3D Gallery compositor):

- **Dedicated HermjollOS Desktop Launcher (`Hermjoll.Desktop`):**
  ```bash
  # Launch two persistent machines on localhost (auto-discovers ports 4318..4325 & establishes PQ-FLIP sessions!):
  # Shut either one down and re-run the same command to cold-boot from disk, keep its NodeId/Vault/Gallery/Notes, and auto-reconnect!
  dotnet run --project os/desktop/Hermjoll.Desktop/Hermjoll.Desktop.csproj -- --name Alice --persist --unlock
  dotnet run --project os/desktop/Hermjoll.Desktop/Hermjoll.Desktop.csproj -- --name Bob --persist --unlock
  ```
- **Laeradr Simulator Workbench (`Laeradr.Workbench`) with "Boot HermjollOS" mode:**
  ```bash
  # Start in bare-metal hardware mode, optionally enter an OS disk dir, and click "Boot HermjollOS" — or boot straight into the OS:
  dotnet run --project laeradr/peripherals/Laeradr.Workbench/Laeradr.Workbench.csproj -- --boot-os --name Workbench --persist --unlock
  ```
- **Multi-machine LAN & disk persistence options:** `--port <udp>`, `--peer <host:port>` (repeatable), `--listen-any`, `--persist` (stores per-machine disk state in `~/.local/share/hermjoll/machines/<name>`), `--data-dir <path>` (explicit persistent disk folder: `machine.json`, `vault.hvl`, `t2/`, `roots.hsrj`, `delta.hdlt`), `--passphrase <secret>` (default `hermjoll`), `--unlock`, `--no-auto-discover`.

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
