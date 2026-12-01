---
id: MOC-VERDANDI
title: Verdandi Programming Language
status: Stub
date: 2026-12-01
dag_item: R0-02
tags:
  - moc
  - verdandi
---

# Verdandi Programming Language

Related: [[The Hermjoll Project]] · [[Specs/README|Spec Conventions]] · [[Specs/Laeradr]] · [[plan_dag]]

**Verdandi** is Hermjoll's general-purpose programming language that compiles to interaction nets.

## Stated Design Goals (from [[The Hermjoll Project]])

- Wirthian surface syntax
- Dependent generic types
- Union and intersection types
- Interface-based polymorphism
- Memory safety from linearity
- Automatic parallelism from interaction nets
- Algebraic effects for error handling and I/O

## Planned Specifications (`R1-01`)

All concrete syntax, type-system, linearity, and effect decisions are intentionally deferred to `R1-01` in [[plan_dag]]:

- `docs/Specs/Verdandi/syntax.md` — Lexical grammar, Wirthian surface syntax, and module structure (`R1-01 / syntax`)
- `docs/Specs/Verdandi/type-system.md` — Dependent generics, union/intersection types, and interface polymorphism (`R1-01 / types`)
- `docs/Specs/Verdandi/linearity-and-memory.md` — Linearity/ownership rules, duplication/erasure, and mutation (`R1-01 / linearity`)
- `docs/Specs/Verdandi/effects-and-concurrency.md` — Algebraic effects, I/O capabilities, and concurrency/determinism (`R1-01 / effects`)

## Implementation & Verification Roadmap

- `R1-02` — Bootstrap frontend in C# 15 / .NET 11 (lexer, parser, resolver, type & linearity checker)
- `R1-03` — Reference interpreter/simulator and conformance suite (unlocks early self-hosting per [[Specs/Decisions/bootstrapping-stack|ADR-001]])
- `R2-03` — Verdandi-to-Laeradr compiler (linearization, region partitioning, ISA codegen)
- `R2-05` — Differential verification against compiled programs on the [[Specs/Laeradr|Laeradr]] chip simulator
