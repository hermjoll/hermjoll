---
id: SPEC-HERMJOLLOS-INDEX
title: HermjollOS Microkernel, Persistence, Identity, and Micropayments Specifications
status: Accepted
date: 2026-12-08
dag_item: R4-01
tags:
  - spec
  - hermjoll-os
  - index
---

# HermjollOS Microkernel, Persistence, Identity, and Micropayments Specifications

Related: [[Specs/HermjollOS]] · [[Specs/Hardware/README|Hardware Device Specs]] · [[Specs/Network/README|Networking & Caching Specs]] · [[Specs/Laeradr/README|Laeradr ISA Spec]] · [[Specs/Verdandi/README|Verdandi Language Spec]] · [[plan_dag]]

> **Status: Accepted (`R4-01` — Done)** — Normative HermjollOS capability microkernel, transparent orthogonal persistence (`network -> disk -> memory -> chip`), cryptographic identity, and micropayment specifications feeding directly into `R4-02`, `R4-03`, `R4-04`, `R4-05`, and `R5-01`.

## Specification Documents

1. [[Specs/HermjollOS/capability-model|Object-Capability Model, Attenuation, Delegation & Revocation]] (`R4-01 / cap-model` — `Accepted`)
   - Strict POLA (zero ambient authority), unified 3-layer `OsCap` (`HardwareCap` / `ReadCap` / PQ-signed `CapToken` + `CapBridge`), composable `Caveat` chains, 3-tier revocation with transitive `RevokeHandle` membranes, and truthful `CapDescriptor` introspection for `R5-01`.
2. [[Specs/HermjollOS/microkernel-abi|Microkernel Boot Sequence, Scheduling & Compartment Isolation ABI]] (`R4-01 / kernel-abi` — `Accepted`)
   - Minimal verified `BootManifest` microkernel TCB, `CompartmentManager`, hierarchical `BudgetSlice` fair scheduling, Erlang/OTP fault supervision, and attenuated `LogStream`/`InspectPort`/`CodeUpgrade` diagnostic ports.
3. [[Specs/HermjollOS/identity|Cryptographic Identity, Key Management & Trust Delegation]] (`R4-01 / identity-spec` — `Accepted`)
   - Hierarchical `Domain` + single-owner transferable `Persona` with multi-`Domain` memberships, 3-tier PQ-agile key hierarchy, owned-`Persona` & `M-of-N` recovery, local machine `Locked`/`Unlocked` Argon2id vault gate, capability-enforced Introduction Protocol, and Zooko-safe Petname + `Domain`-Scoped Directory naming.
4. [[Specs/HermjollOS/orthogonal-persistence|Transparent Caching & Orthogonal Persistence]] (`R4-01 / persistence-spec` — `Accepted`)
   - Epoch-coordinated per-compartment copy-on-write checkpoints (`"HCHK"`), unified `T0`–`T3` `RegionImage` demand-paging over `R3-02` `TieredCacheEngine`/`PinSet`, atomic two-phase `SignedRoot` commit + bounded `(MergeChoice, IoReply)` delta-log crash recovery, and pervasive non-destructive Undo & fork preservation.
5. [[Specs/HermjollOS/micropayments|Micropayment Protocol, Resource Metering & Settlement]] (`R4-01 / payments-spec` — `Accepted`)
   - Currency-agnostic PQ-signed bidirectional Payment Channels + `O(1)` monotonic cumulative `PaymentVoucher`s (`"HVCH"`) over pluggable `ISettlementAdapter` rails, capability-scoped `BudgetCap` + signed `PriceQuote` (`"HQUO"`) metering over `IStorageQuotaPolicy`/`StorageReceipt`, and zero-fee `Domain` peering.
6. [[Specs/HermjollOS/native-boot-and-tcb|Native Self-Hosted HermjollOS Boot, Scaled Laeradr Mesh Profile & Thin Host Wrapper Contract]] (`R7-01` — `Accepted`, companion to [[Specs/Decisions/native-self-hosted-os|ADR-002]])
   - Scaled `8x8` default / `16x16` optional Laeradr mesh profiles with deterministic BSP parallel tile stepping, minimal raw `.lasm` TCB vs. pure Verdandi OS split, `"HNBI"` PQ-signed boot image format, `DiskEdgeActor` / `EntropyEdgeActor` / `CryptoEdgeActor` / `DisplayEdgeActor(H3DC)` boundaries, native Verdandi-in-Verdandi `VerdandiMiniCompiler`, and mechanically audited zero-C#-OS-logic `Hermjoll.NativeDesktop` wrapper contract.
