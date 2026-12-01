The goal of the Hermjoll Project is to develop a novel computing system, from silicon to networked applications.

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
	