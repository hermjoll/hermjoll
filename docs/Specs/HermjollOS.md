---
id: MOC-HERMJOLLOS
title: HermjollOS Microkernel & Spatial UX
status: Stub
date: 2026-12-01
dag_item: R0-02
tags:
  - moc
  - hermjoll-os
---

# HermjollOS Microkernel & Spatial UX

Related: [[The Hermjoll Project]] · [[Specs/README|Spec Conventions]] · [[Specs/Laeradr]] · [[Specs/Verdandi]] · [[plan_dag]]

**HermjollOS** is Hermjoll's capability-based microkernel operating system and 3D spatial user interface.

## Stated Design Goals (from [[The Hermjoll Project]])

- Capability security
- Networking protocol on IP
- Transparent orthogonal persistence — no traditional file system, just automatic caching across `network -> disk -> memory -> chip` over content-addressed network-transparent storage
- Identity management
- Micropayments
- Workspaces in 3D space

## Planned Specifications (`R3-02`, `R4-01`, `R5-01`)

All concrete networking, caching, capability, persistence, identity, micropayment, and 3D UX decisions are intentionally deferred to `R3-02`, `R4-01`, and `R5-01` in [[plan_dag]]:

- [[Specs/Network/README|FLIP-Inspired Networking & Content-Addressed Caching]] — Content addressing, FLIP/UDP transport & PQ security, and multi-tier cache semantics (`R3-02` — `Accepted`)
- `docs/Specs/HermjollOS/capability-model.md` — Object capabilities, attenuation, delegation, and revocation (`R4-01 / cap-model`)
- `docs/Specs/HermjollOS/microkernel-abi.md` — Boot sequence, scheduling, and actor/domain isolation (`R4-01 / kernel-abi`)
- `docs/Specs/HermjollOS/orthogonal-persistence.md` — Transparent `network -> disk -> memory -> chip` caching hierarchy (`R4-01 / persistence-spec`)
- `docs/Specs/HermjollOS/identity.md` — Cryptographic identity and trust delegation (`R4-01 / identity-spec`)
- `docs/Specs/HermjollOS/micropayments.md` — Micropayment protocol, metering, and settlement (`R4-01 / payments-spec`)
- `docs/Specs/UX/` — UX principles, 3D spatial workspace model, input grammar, capability UX, and rendering pipeline (`R5-01`)

## Implementation & Verification Roadmap

- `R3-04` & `R3-05` — Prototype IP networking & content-addressed caching engine integrated with simulated NIC
- `R4-02` — Capability microkernel and isolated execution runtime
- `R4-03` & `R4-04` — Transparent multi-tier persistence manager and identity/micropayment services
- `R4-05` — Headless multi-node integration, security invariant, and fault-recovery suite
- `R5-02` & `R5-03` — 3D spatial workspace compositor/shell and full-stack system acceptance showcase
