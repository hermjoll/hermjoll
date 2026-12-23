---
id: HERMJOLL-HOME
title: The Hermjoll Project
status: Accepted
date: 2026-12-01
dag_item: R0-02
tags:
  - home
  - overview
---

# The Hermjoll Project

The goal of the Hermjoll Project is to develop a novel computing system, from silicon to networked applications.

## Navigation & Planning

- [[Specs/Architecture-Overview|Architecture Overview Guide]] *(Full-stack six-ring guide, Mermaid diagrams, spec index, and hardware roadmap)*
- [[plan_dag|Live Implementation & Design Plan DAG]] (`make-no-mistakes`)
- [[Planning/Hetzner Cloud FLIP Relay Setup|Hetzner Cloud Headless FLIP Relay Setup]] *(Multi-region NAT-traversal relay fleet blueprint for `R8-13`)*
- [[Specs/README|Specification Conventions & Index]]
- [[Specs/Governance/README|Legal, Ethical & Governance Foundations]] *(Ring `R9` proposed specs: anti-abuse storage economics, legal-process capabilities, and protocol versioning & epoch reset)*
- [[Specs/Decisions/bootstrapping-stack|ADR-001: Bootstrapping Implementation Stack]] (Cross-platform C# 15 / .NET 11 + Avalonia UI simulator -> early self-hosting -> FPGA -> custom ASIC)
- [[Ideas/Some Ideas from Claude|Early Inspiration Notes]] *(non-normative brainstorming)*

## Components

- [[Specs/Laeradr]] is a tiled processor that executes partitioned interaction nets.
- [[Specs/Verdandi]] is a general-purpose programming language that compiles to interaction nets.
	- Wirthian syntax
	- Dependent generic types
	- Union and intersection types
	- Interface-based polymorphism
	- Memory safety from linearity
	- Automatic parallelism from interaction nets
	- Algebraic effects for error handling and IO
- [[Specs/HermjollOS]] is a microkernel operating system and user interface.
	- Capability security
	- Networking protocol on IP
	- Transparent orthogonal persistence -- there is no file system, just various levels of automatic caching from content-addressed network-transparent storage
	- Identity management
	- Micropayments
	- Workspaces in 3D space