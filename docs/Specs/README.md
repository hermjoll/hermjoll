---
id: SPEC-INDEX
title: Hermjoll Specification Conventions & Index
status: Accepted
date: 2026-12-01
dag_item: R0-02
tags:
  - meta
  - conventions
  - index
---

# Hermjoll Specification Conventions & Index

Related: [[The Hermjoll Project]] · [[plan_dag]]

This directory (`docs/Specs/`) is the **authoritative design and specification store** for the Hermjoll Project inside the Obsidian vault (`docs/`). Every architectural decision, language rule, ISA encoding, hardware interface, network protocol, OS contract, and UX model lives here so a human can understand the full system without digging through source code.

## Vault Layout

| Path | Role | Normative? |
|---|---|---|
| `docs/The Hermjoll Project.md` | Root overview and entry hub | Index |
| `docs/plan_dag.md` | Live three-level implementation & design DAG (`make-no-mistakes`) | Operational |
| `docs/Ideas/` | Early brainstorming and inspiration notes (e.g., [[Ideas/Some Ideas from Claude]]) | **No** (inspiration only) |
| `docs/Specs/Decisions/` | Architecture Decision Records (`ADR-NNN`) | **Yes** (once `Accepted`) |
| `docs/Specs/Verdandi.md` & `docs/Specs/Verdandi/` | [[Specs/Verdandi\|Verdandi]] language specification (`R1-01`) | **Yes** (once `Accepted`) |
| `docs/Specs/Laeradr.md` & `docs/Specs/Laeradr/` | [[Specs/Laeradr\|Laeradr]] interaction-net ISA & chip architecture (`R2-01`) | **Yes** (once `Accepted`) |
| `docs/Specs/Hardware/` | Hardware device interfaces: display, keyboard, mouse, NIC (`R3-01`) | **Yes** (once `Accepted`) |
| `docs/Specs/Network/` | IP networking protocol & content-addressed caching (`R3-02`) | **Yes** (once `Accepted`) |
| `docs/Specs/HermjollOS.md` & `docs/Specs/HermjollOS/` | [[Specs/HermjollOS\|HermjollOS]] capability microkernel, orthogonal persistence, identity & micropayments (`R4-01`) | **Yes** (once `Accepted`) |
| `docs/Specs/UX/` | HermjollOS 3D spatial workspaces & interaction UX (`R5-01`) | **Yes** (once `Accepted`) |
| `docs/Specs/Governance/` | [[Specs/Governance/README\|Legal, Ethical & Governance]] anti-abuse storage economics, legal-process capabilities & protocol versioning/reset (`R9-01`–`R9-03`) | **Yes** (once `Accepted`) |

## Document Status Lifecycle

Every spec and ADR carries YAML frontmatter with a `status` field:

- **`Stub`** — Placeholder Map of Content or outline; design decisions have not yet been made.
- **`Draft`** — Actively being authored during a design task (`Active` in [[plan_dag]]).
- **`Proposed`** — Complete draft ready for human review (`Verifying` in [[plan_dag]]).
- **`Accepted`** — Approved by the project architect and sealed (`Done` in [[plan_dag]]). Downstream implementation tasks may rely on it.
- **`Superseded`** — Replaced by a newer ADR or spec (must link to its successor).

## Standard YAML Frontmatter

```yaml
---
id: SPEC-XXX # or ADR-NNN
title: Human-Readable Title
status: Draft # Stub | Draft | Proposed | Accepted | Superseded
date: YYYY-MM-DD
dag_item: R1-01
tags:
  - spec
  - component-name
---
```

## ADR Template (`docs/Specs/Decisions/<slug>.md`)

```markdown
# ADR-NNN: <Decision Title>

Related: [[The Hermjoll Project]] · [[plan_dag]]

## Context
## Evaluation Criteria
## Options Considered
## Decision
## Consequences & Mitigations
```

## Specification Template (`docs/Specs/<Component>/<topic>.md`)

```markdown
# <Topic Specification>

Related: [[Specs/<Component>]] · [[plan_dag]]

## Goals & Non-Goals
## Design Decisions & Rationale
## Normative Specification
## Invariants & Verification Criteria
## Open Questions (must be empty before status: Accepted)
```

## Authoring Rules

1. **No silent decisions:** If a design choice has not been approved yet, record it as an open question or a DAG task rather than smuggling it into an unrelated document.
2. **Obsidian-native links:** Use `[[wikilinks]]` between vault notes so Obsidian's graph view and backlinks stay accurate.
3. **Traceability to [[plan_dag]]:** Every spec and ADR lists its owning `dag_item` in frontmatter.
4. **Human-first clarity:** Explain *why* a design looks the way it does, not just *what* the rules are.

## Active Architecture Decision Records

- [[Specs/Decisions/bootstrapping-stack|ADR-001: Bootstrapping Implementation Stack]] (`Accepted` — `R0-01`)
