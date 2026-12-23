---
id: SPEC-GOV-INDEX
title: Hermjoll Legal, Ethical & Governance Specification Index
status: Accepted
date: 2026-12-23
dag_item: R9-01
tags:
  - spec
  - governance
  - ethics
  - legal
  - index
---

# Hermjoll Legal, Ethical & Governance Specification Index

Related: [[The Hermjoll Project]] · [[Specs/README|Spec Conventions]] · [[Specs/HermjollOS|HermjollOS]] · [[Specs/Network/README|Network]] · [[plan_dag]]

> **Status: Accepted (Ring `R9-01`–`R9-03` Sealed `Done:` on 2026-12-23)** — All three governance specifications below have been reviewed and approved by the human architect, unblocking parallel native implementation across `R9-04`, `R9-05`, and `R9-06`.

---

## Purpose

Decentralized, encrypted, content-addressed networks with built-in micropayments can inadvertently create severe ethical, abuse, and legal failure modes if governance and incentive alignment are treated as an afterthought. Ring **`R9` (Legal, Ethical & Governance Foundations)** addresses three foundational questions directly in the protocol and OS architecture:

1. **Preventing perverse bulk-hosting abuse incentives** so the network rewards healthy human-scale participation (text, journals, code, personal backups) rather than subsidizing high-volume illicit media farms.
2. **Evaluating lawful-process capability mechanisms** rigorously — separating authorization from decryption, exposing single-key and global-backdoor threat models honestly, and comparing concrete cryptographic architectures.
3. **Ensuring protocol evolvability and emergency recovery** via explicit version negotiation, cryptographic `NetworkEpoch` domain separation, and coordinated network-wide reset procedures without introducing remote device-bricking kill switches.

---

## Specifications in This Directory

| Document | ID | DAG Item | Status | Summary |
|---|---|---|---|---|
| [[Specs/Governance/anti-abuse-storage-economics\|Anti-Abuse Diminishing-Return Storage & Compute Economics & Trust-Scoped Pinning]] | `SPEC-GOV-STORAGE-ECONOMICS` | `R9-01` | `Accepted` | Replaces linear storage & compute credits with a unified `u64` Option A1 saturating hyperbolic curve (`R_cap = B_half = 800 J/day`, `24 kJ/mo`, `72 kJ` reserve cap), `25%` counterparty diversity caps, and `ContactsAndDomainsOnly` default pinning. |
| [[Specs/Governance/legal-process-capabilities\|Legal-Process Capabilities, Threshold Custody & Warrant Transparency]] | `SPEC-GOV-LEGAL-PROCESS` | `R9-02` | `Accepted` | Adopts Option A: `Domain`-scoped opt-in `3-of-5` `DomainComplianceAnchor` (zero global Personal backdoor), independent `7-day` `StorageEpochKey(e)` rotation, `<= 90-day` single-target read-only `"HLGC"` tokens, mandatory Warrant Transparency Log, and unspoofable UX disclosure. |
| [[Specs/Governance/protocol-versioning-and-reset\|FLIP Protocol Versioning, Negotiation & Emergency Network-Epoch Reset]] | `SPEC-GOV-PROTOCOL-RESET` | `R9-03` | `Accepted` | Adopts Option A: `"HDP3"` replacing `"HDP2"`, `NetworkId`/`NetworkEpoch` wire & crypto separation, anti-downgrade `min..max` negotiation + `PktVersionAdvisory`, `3-of-5` Steward-signed `"HESN"` + Relay/Seed hard-cut, and Selective Local Archive Import. |

---

## Cross-Spec Dependencies

- [[Specs/HermjollOS/micropayments|Micropayments & EnergyCredit Ledger]] — Storage hosting rates, notional mutual credit, and double-entry conservation (`R9-01` -> `R9-04`).
- [[Specs/Network/caching-semantics|Multi-Tier Caching Semantics]] — `StorageReceipt`, `PinManifest`, and `IStorageQuotaPolicy` admission (`R9-01` -> `R9-04`).
- [[Specs/HermjollOS/capability-model|Capability Model]] & [[Specs/HermjollOS/identity|Cryptographic Identity]] — `CapToken`, `ReadCap`, `Domain`/`Persona` key hierarchies, and local vaults (`R9-02` -> `R9-05`).
- [[Specs/Network/ip-protocol|FLIP Transport & Security]] & [[Specs/HermjollOS/native-boot-and-tcb|Native Boot & TCB]] — Wire headers, PQ-FLIP handshakes, `NativeBootTrustAnchor` anti-rollback, and headless relays (`R9-03` -> `R9-06`).
- [[Specs/UX/capability-and-identity-ux|Capability & Identity UX]] — Human-legible disclosure of storage quotas, compliance/escrow anchors, and epoch migration notices (`R9-04`–`R9-06`).
