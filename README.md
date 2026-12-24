# The Hermjoll System

The Hermjoll project is a novel computing system that goes from silicon to
a networked operating system.

It is inspired by numerous sources, including but not limited to:

- Interaction nets in the form of [2-symmetric interaction combinators](https://ezb.io/thoughts/interaction_nets/lambda_calculus/2025-04-25_normalization.html)
- [Oberon](https://projectoberon.net/)
- [Amoeba](https://cs.vu.nl/pub/amoeba/amoeba.html)
- [Plan 9](https://plan9.io/plan9/)
- [OS/2 Workplace Shell](https://wiki.os2world.com/index.php/OS/2_Warp_4:_New_Workplace_Shell)
- [IBM i](https://www.ibm.com/products/ibm-i)
- [KeyKOS](http://www.cap-lore.com/CapTheory/upenn/)
- [Smalltalk](https://en.wikipedia.org/wiki/Smalltalk)
- [Unison](https://www.unison-lang.org/)
- [Pony](https://www.ponylang.io/)

## Moving Parts

### Laeradr

- [**Laeradr**](docs/Specs/Laeradr.md) — A tiled processor architecture that executes partitioned interaction nets (progressing from a software simulator to an FPGA, then a custom ASIC and main board).

### Verdandi

- [**Verdandi**](docs/Specs/Verdandi.md) — A general-purpose, Wirthian-syntax programming language with dependent generics, union/intersection types, interface polymorphism, linear memory safety, automatic interaction-net parallelism, and algebraic effects.

### Hermjoll OS

- [**HermjollOS**](docs/Specs/HermjollOS.md) — A capability-secure orthogonally-persistent single-system-image networked operating system, with objects everywhere (no file system), with cryptographic identity, micropayments, 3D spatial workspaces, and where you have to be introduced to someone before you spam them.

## Status and Roadmap

Currently the system contains:

- A simulator for the Laeradr chip design and associated peripherals.
- A compiler from Verdandi to machine code for the chip.
- An initial version of the Hermjoll OS, with networking tunnelled over UDP (with NAT traversal), a 3D graphical interface with messaging.

Planned:

- A Smalltalk- and Unison-inspired code browser and editor with version control.
- An MCP connector to let your agents access the system.
- An HDL chip design.
- An FPGA version of the Laeradr chip.
- A custom ASIC version of the Laeradr chip.
- A hardware system with a Laeradr chip and peripherals.

## Documentation & Obsidian Vault

The [`docs/`](./docs/) directory is an **Obsidian vault** containing the project's human-readable architecture documentation:

- [`docs/The Hermjoll Project.md`](./docs/The%20Hermjoll%20Project.md) — Root overview and component hub.
- [`docs/Specs/Architecture-Overview.md`](./docs/Specs/Architecture-Overview.md) — Cohesive full-stack Architecture Overview Guide spanning all six rings (`R0`–`R5`), Mermaid diagrams, V-model verification, and the simulator-to-ASIC hardware roadmap.
- [`docs/Specs/`](./docs/Specs/README.md) — Authoritative specifications and Architecture Decision Records (starting with [`ADR-001`](./docs/Specs/Decisions/bootstrapping-stack.md): cross-platform C# 15 / .NET 11 + Avalonia UI bootstrapping and simulator stack with custom 3D framebuffer rendering, virtual peripherals, and simulated + real IP networking).
- [`docs/plan_dag.md`](./docs/plan_dag.md) — Live three-level development and design DAG (`make-no-mistakes`).
- [`docs/Ideas/`](./docs/Ideas/) — Early brainstorming and inspiration notes *(non-normative)*.

## Running HermjollOS

[`Hermjoll.NativeDesktop`](./os/desktop/Hermjoll.NativeDesktop/) is the hardware-only Avalonia desktop host that boots the signed native Verdandi HermjollOS image directly on a simulated Laeradr processor mesh (default `16×16`) with raw virtual peripherals (H3DC display framebuffer, HID input, 4 KiB block disk, crypto/entropy edge tiles, and UDP-encapsulated PQ-FLIP networking).

1. **Build the signed native boot image (`.hnbi`) and PQ trust anchor (`.trust`):**

   ```bash
   dotnet run --project os-native/boot-image/Hermjoll.Native.BootImage.Builder/Hermjoll.Native.BootImage.Builder.csproj \
     -c Release -- --out ./hermjoll-os.hnbi --trust-out ./hermjoll-os.trust
   ```

2. **Launch one or more persistent machines on localhost:**

   ```bash
   # Terminal 1 (binds first free discovery port in 4318..4325):
   dotnet run --project os/desktop/Hermjoll.NativeDesktop/Hermjoll.NativeDesktop.csproj \
     -c Release -- --boot-image ./hermjoll-os.hnbi --trust-anchor ./hermjoll-os.trust --disk-image /tmp/node1.hdsk \
     --relay relay-eu-central.hermjoll.net:4318

   # Terminal 2 (auto-discovers Terminal 1 over loopback UDP & establishes a PQ-FLIP session):
   dotnet run --project os/desktop/Hermjoll.NativeDesktop/Hermjoll.NativeDesktop.csproj \
     -c Release -- --boot-image ./hermjoll-os.hnbi --trust-anchor ./hermjoll-os.trust --disk-image /tmp/node2.hdsk \
     --relay relay-eu-central.hermjoll.net:4318
   ```

   Each machine starts at the Flow B login screen (create a new Persona on a fresh disk or search/unlock an existing one). Shutting down and re-launching with the same `--disk-image` cold-boots from disk, preserves your Personas, encrypted Vault, Gallery layout, Contacts, Messages, and Notes, and automatically reconnects to peers.

3. **Networking, mesh size, and replay options:**
   - `--mesh <4x4|8x8|16x16>` — Laeradr tile mesh size (default `16x16`).
   - `--disk-image <path.hdsk>` — Persistent 4 KiB block disk file (omitting uses volatile in-memory storage).
   - `--udp-port <port>` — Explicit UDP port (default `0`, auto-selecting `4318..4325` for local discovery).
   - `--peer <host:port>` — Bootstrap peer over LAN/WAN (repeatable; supports IPv4, bracketed IPv6, and DNS hostnames).
   - `--relay <host:port>` — Zero-trust [`Hermjoll.FlipRelay`](./os/relay/Hermjoll.FlipRelay/) endpoint for NAT traversal and UDP hole punching (repeatable).
   - `--headless` / `--headless-ticks <n>` — Run without opening a desktop window.
   - `--record-replay <path>` / `--replay <path>` — Record or deterministically replay hardware I/O and interaction-net merge traces.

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
