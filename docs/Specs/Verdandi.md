---
id: MOC-VERDANDI
title: Verdandi Programming Language
status: Accepted
date: 2026-12-02
dag_item: R1-01
tags:
  - moc
  - verdandi
---

# Verdandi Programming Language

Related: [[The Hermjoll Project]] · [[Specs/README|Spec Conventions]] · [[Specs/Laeradr]] · [[Ideas/Verdandi Ideas]] · [[plan_dag]]

**Verdandi** is Hermjoll's general-purpose programming language that compiles to interaction nets.

## Stated Design Goals (from [[The Hermjoll Project]])

- Wirthian surface syntax
- Dependent generic types
- Union and intersection types
- Interface-based polymorphism
- Memory safety from linearity
- Automatic parallelism from interaction nets
- Algebraic effects for error handling and I/O

## Accepted Specifications (`R1-01` — Sealed `Done:`)

- [[Specs/Verdandi/README|Verdandi Specification Index & Overview]] (`Accepted`)
- [[Specs/Verdandi/syntax|Syntax, Grammar, Namespaces & Code Store]] (`R1-01 / syntax` — `Accepted`)
- [[Specs/Verdandi/type-system|Type System, Dependent Generics & Constraints]] (`R1-01 / types` — `Accepted`)
- [[Specs/Verdandi/linearity-and-memory|Linearity, Borrowing, Mutability & Regions]] (`R1-01 / linearity` — `Accepted`)
- [[Specs/Verdandi/effects-and-concurrency|Algebraic Effects, 2D Handler Syntax & Concurrency]] (`R1-01 / effects` — `Accepted`)

## Implementation & Verification Roadmap

- `R1-02` — Bootstrap frontend in C# 15 / .NET 11 (lexer, parser, resolver, type & linearity checker)
- `R1-03` — Reference interpreter/simulator and conformance suite (unlocks early self-hosting per [[Specs/Decisions/bootstrapping-stack|ADR-001]])
- `R2-03` — Verdandi-to-Laeradr compiler (linearization, region partitioning, ISA codegen)
- `R2-05` — Differential verification against compiled programs on the [[Specs/Laeradr|Laeradr]] chip simulator
