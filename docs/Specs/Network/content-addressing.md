---
id: SPEC-NETWORK-CONTENT-ADDRESSING
title: Hermjoll Content-Addressing Hash Scheme, Chunking, and Immutable Object Graph
status: Accepted
date: 2026-12-07
dag_item: R3-02
tags:
  - spec
  - network
  - content-addressing
  - merkle-dag
---

# Hermjoll Content-Addressing Hash Scheme, Chunking, and Immutable Object Graph

Related: [[Specs/Network/README|Network Spec Index]] · [[Specs/Laeradr/isa-encoding|Laeradr ISA & ContentHash]] · [[Specs/Verdandi/syntax|Verdandi AST Code Store]] · [[Specs/Hardware/network-interface|NIC Edge-Tile Contract]] · [[Specs/HermjollOS]] · [[plan_dag]]

## Goals & Non-Goals

- **One universal immutable address space (`network -> disk -> memory -> chip`):** Every immutable artifact in Hermjoll — Verdandi ASTs (`R1-01`), Laeradr `.lbc` net templates & `CHUNK` constants (`R2-01`/`R2-02`), spilled cold region images (`R2-04`), actor migration checkpoints, structured records, and large opaque byte streams — lives in a single verifiable Merkle DAG addressed by 32-byte `ContentHash`.
- **Zero-trust verification at every cache tier:** Any peer, relay, disk cache, or chip memory controller can verify an object's integrity in `O(size)` using only its `ContentHash`, without trusting the sender and (for private objects) without ever seeing plaintext.
- **Deterministic canonical binary encoding:** Fixed-width little-endian headers (matching `.lbc` and `R3-01` hardware conventions) ensure identical semantic objects always hash identically across architectures and languages, enabling `O(log n)` indexed seeking, `O(links)` DAG traversal without parsing app schemas, and `O(n)` / `O(n log n)` scaling (`1x -> 8x <= 9x`).
- **Non-goals (deferred):** Wire transport, peer discovery, and FLIP-inspired routing live in [[Specs/Network/ip-protocol|IP & FLIP-Inspired Protocol]] (`R3-02 / ip-protocol`); eviction, pinning, and replication live in [[Specs/Network/caching-semantics|Multi-Tier Caching Semantics]] (`R3-02 / cache-policy`); cryptographic identity, key rotation, and mutable-root authorization rules live in `R4-01` (`docs/Specs/HermjollOS/`).

## Design Decisions & Rationale

| Topic | Decision | Rationale |
|---|---|---|
| **Hash algorithm & domain separation** | **32-byte SHA-256** (directly reusing sealed `R2-02` `ContentHash`) with explicit **domain-separated hashing** (`SHA256("HERMJOLL-OBJ-V1\0" || canonical_envelope)`) + a `hash_alg : u8` agility byte (`0x01 = SHA-256`, `0x02 = BLAKE3` reserved) in every envelope header. | Directly aligns with sealed `.lbc` template hashes and `.NET 11` built-in hardware-accelerated `SHA256.HashData`, prevents cross-kind hash confusion attacks (e.g., a raw leaf spoofing a `MerkleBranch` or `CodeBundle`), and preserves clean crypto-agility without variable-length Multihash overhead on every 32-byte link. |
| **Chunking & block size bounds** | **Fixed 4 KiB (`4096 B`) blocks** (64 × Laeradr 64-byte `CHUNK` leaves) for structured/random-access arrays, `.lbc` artifacts, and region images + **optional FastCDC** (`4 KiB` min / `16 KiB` avg / `64 KiB` max) for large opaque byte streams/media, with a **hard `64 KiB` (`65536 B`) max block payload ceiling**. | Gives exact OS-page & 64-byte `CHUNK` alignment and `O(1)` stride math for structured/region data, deduplicates insertions in large opaque streams via deterministic FastCDC, and strictly bounds per-block memory, verification latency, and network fragmentation. |
| **Immutable Merkle object graph** | Fixed-width canonical binary envelope (`HermjollObject`) with **6 typed kinds**: `RawLeaf`, `MerkleBranch` (carrying `(child_hash, subtree_bytes)`), `StructNode` (separating explicit `links: ContentHash[]` from inline payload), `CodeBundle`, `RegionImage`, and `SignedRoot` (hook for `R4-01`). | Lets caches, prefetchers, and garbage collectors walk the entire DAG in `O(links)` and seek byte ranges in `O(log n)` without knowing application schemas, while keeping hot code/region objects distinguishable from cold bulk media. |
| **Confidentiality & untrusted caches** | **Ciphertext-addressed blocks** for private data (`ContentHash = H(envelope(ciphertext))`) paired with an unforgeable **read capability** `ReadCap(content_hash, aead_key_256, cipher_id, flags)` (random per-object key by default; opt-in convergent key allowed for non-secret deduplication), alongside plaintext-addressed public code/data. | Allows untrusted network peers and micropayment relays (`R4-04`) to store, verify, and serve encrypted blocks blindly without ever seeing plaintext, while naturally fitting HermjollOS's object-capability security model (`R4-01`). |

## Normative Specification

### 1. Identifiers, Hash Algorithms & Domain Separation

#### `ContentHash` (32 bytes, fixed-width)

Identical to `Laeradr.Isa.Model.ContentHash` (`R2-02`): 32 raw bytes (`4 x u64` little-endian words in memory; 64 lowercase hex characters in human-readable displays/logs).

#### `HashAlg : u8`

| Code | Algorithm | Digest Length | Status |
|---|---|---|---|
| `0x01` | `SHA-256` (FIPS 180-4) | `32` bytes | **Mandatory (v1)** — 128-bit post-quantum preimage security |
| `0x02` | `BLAKE3` | `32` bytes | Reserved for future 32-byte upgrade |
| `0x03` | `SHA-384` (FIPS 180-4) | `48` bytes | Reserved for future `version = 2` 48-byte CNSA-2.0-margin envelope |

#### Canonical Object Digest Computation

Every immutable object in Hermjoll is serialized as a **Canonical Object Envelope** (`header (32 B) || body`) and hashed with a 16-byte fixed domain prefix so no raw byte string or foreign protocol artifact can collide with a typed `HermjollObject`:

$$\text{ContentHash}(\text{obj}) = \text{SHA256}(\texttt{"HERMJOLL-OBJ-V1\textbackslash 0"} \parallel \text{CanonicalEnvelope}(\text{obj}))$$

- **Verification invariant:** When any tier (network peer, local disk store, RAM cache, or chip loader) receives `(claimed_hash, raw_envelope_bytes)`, it MUST validate the 32-byte header bounds, compute `SHA256("HERMJOLL-OBJ-V1\0" || raw_envelope_bytes)`, and reject the object immediately on any mismatch (`ERR(HashMismatch)`).
- **Bridge to `R2-02` `.lbc` templates:** A `CodeBundle` object (`ObjectKind = 0x04`) wraps a canonical `.lbc` container whose internal template table already carries per-template `SHA-256` digests (`R2-02`), making both whole-bundle and template-level content addressing verifiable end-to-end.

### 2. Canonical Object Envelope (`32-Byte Fixed Header`)

All integers are **little-endian**. Maximum total envelope size for any single stored block is **`32 + 65536 = 65568` bytes** (64 KiB body ceiling).

| Offset | Size | Field | Description |
|---|---|---|---|
| `0` | `4` | `magic : [u8; 4]` | ASCII `"HJOB"` (`0x48, 0x4A, 0x4F, 0x42`). |
| `4` | `1` | `version : u8` | Envelope format version (`0x01` in v1). |
| `5` | `1` | `hash_alg : u8` | Digest algorithm (`0x01 = SHA-256`). |
| `6` | `1` | `object_kind : u8` | One of the 6 normative `ObjectKind` values (Section 3). |
| `7` | `1` | `flags : u8` | Bit `0`: `ENCRYPTED` (body is AEAD ciphertext envelope, Section 5); Bit `1`: `COMPRESSED_ZSTD` *(optional, only on plaintext `RawLeaf`/`RegionImage` before hashing, never on ciphertext)*; Bits `2..7`: reserved (`0`). |
| `8` | `4` | `link_count : u32` | Number of outgoing `ContentHash` references stored at the start of `body` (`0` for `RawLeaf` and `ENCRYPTED` blocks). |
| `12` | `4` | `payload_length : u32` | Byte length of the non-link payload section following the link table (`link_section_bytes + payload_length <= 65536`). |
| `16` | `8` | `logical_size : u64` | Total logical uncompressed byte size represented by this node (for `MerkleBranch`, exact sum of children's `logical_size`; for leaves, uncompressed payload length). |
| `24` | `4` | `schema_or_codec_tag : u32` | Kind-specific subtype tag (`0` for generic raw bytes; chunker/codec tag for `MerkleBranch`; Verdandi nominal type hash prefix for `StructNode`; `.lbc` format version for `CodeBundle`; tile architecture ID for `RegionImage`). |
| `28` | `4` | `reserved : u32` | Must be `0` in v1 (non-zero rejected by canonical validator). |

### 3. The 6 Normative `ObjectKind` Values

| Code | Name | Body Layout (immediately following 32-byte header) | Cache / DAG Traversal Role |
|---|---|---|---|
| `0x01` | `RawLeaf` | `link_count == 0`; raw bytes `[0..payload_length]` (up to `65536 B`; aligned `4096 B` multiples for structured/region chunks). | Terminal data block (`Array[n, T]` 64-byte `CHUNK` subtrees, strings, blob leaves). |
| `0x02` | `MerkleBranch` | `link_count` entries of fixed **40-byte `BranchEntry(child_hash: ContentHash [32 B], subtree_bytes: u64 [8 B])`** (up to `1638` entries within 64 KiB, recommended fan-out `<= 128` for `5120 B` balanced nodes), `payload_length == 0`. | Balanced Merkle tree interior node supporting **`O(log n)` random byte-offset seeking** and partial range verification without fetching sibling subtrees. |
| `0x03` | `StructNode` | `link_count` raw **`ContentHash` entries (`32 B` each)** sorted/ordered deterministically by field declaration order, followed by `payload_length` bytes of inline fixed-width scalar fields. | Canonical typed data structure / directory / workspace graph node. Separating `links[]` from inline scalars lets GC, pinning, and prefetchers traverse the full object graph in **`O(links)`** without application schema knowledge. |
| `0x04` | `CodeBundle` | `link_count` external import `ContentHash` entries + canonical `.lbc` container bytes (or `MerkleBranch` root if a bundle exceeds 64 KiB). | Immutable Verdandi AST / compiled Laeradr `.lbc` code unit; eligible for high-priority cluster template-cache pinning. |
| `0x05` | `RegionImage` | `link_count` referenced cold child-region / `CodeBundle` `ContentHash` entries + fixed 32-byte region metadata header `(slot_count, proxy_count, root_port_count, flags, ...)` + zero-fixup contiguous 16-byte `NodeSlot` block bytes. | Spilled Laeradr compute region or paused actor state snapshot (`R2-04`, `R4-03`), migrating cleanly across `chip <-> memory <-> disk <-> network` with zero pointer fixups. |
| `0x06` | `SignedRoot` | `link_count >= 1` (`links[0]` = target immutable root `ContentHash`, optional `links[1]` = previous `SignedRoot` hash for causal history) + **post-quantum-agile 32-byte `SignedRootHeader`** `(seq_epoch: u64, clock_ticks: u64, sig_alg: u16, flags: u16, pubkey_len: u16, sig_len: u16, signer_id_hint: [u8; 8])` followed by `signer_pubkey[pubkey_len]` and `signature[sig_len]` (`32 + pubkey_len + sig_len == payload_length`). | Normative hook for `R4-01` mutable roots, actor checkpoints, and workspace heads: mutable pointers are monotonically-sequenced signed claims into the immutable Merkle DAG, sized to carry classical or post-quantum signatures natively within the 64 KiB cap. |

#### `SignedRoot` Signature Algorithms (`sig_alg : u16`, Post-Quantum Agile)

| Code | Algorithm | `pubkey_len` | `sig_len` | Status |
|---|---|---|---|---|
| `0x0001` | `Ed25519` | `32` B | `64` B | Classical baseline (fast tests / legacy interop) |
| `0x0002` | `ML-DSA-65` (FIPS 204) | `1952` B | `3309` B | Post-quantum lattice signature (NIST Level 3) |
| `0x0003` | `Hybrid Ed25519 + ML-DSA-65` | `1984` B | `3373` B | Recommended PQ-transition default for `R4-01` (`Ed25519 \|\| ML-DSA-65`, both MUST verify) |
| `0x0004` | `SLH-DSA-SHA2-128s` (FIPS 205) | `32` B | `7856` B | Reserved hash-based PQ fallback |

- **`signer_id_hint`:** First 8 bytes of `SHA256("HERMJOLL-SIGNER-ID-V1\0" || sig_alg_le || signer_pubkey)` for `O(1)` index lookup before loading or verifying full PQ key material.
- **Canonical signing transcript:** Signatures cover `SHA256("HERMJOLL-ROOT-SIG-V1\0" || links[] || seq_epoch_le || clock_ticks_le || sig_alg_le || flags_le || pubkey_len_le || signer_pubkey)`, binding algorithm choice, signer key, causal parent, and epoch against downgrade attacks. Exact identity/trust-delegation policies are finalized in `R4-01` (`docs/Specs/HermjollOS/identity.md`).

#### Strict Acyclicity & Depth Bounds

- Because every `ContentHash` is a cryptographic digest of its children's `ContentHash`es, the object graph is **mathematically acyclic (a strict Merkle DAG)**.
- To prevent stack-overflow / algorithmic-complexity DoS in parsers and cache walkers (`R3-04`), every validator enforces:
  - Iterative (non-recursive) DAG traversal.
  - `MerkleBranch` height `<= 32` (with fan-out 128 and 4 KiB leaves, height 6 already addresses $> 10^{16}$ bytes).
  - Exact sum check: for `MerkleBranch`, `header.logical_size == sum(entry.subtree_bytes)` with overflow rejection (`ERR(InvalidEnvelope)`).

### 4. Chunking Modes & Deterministic Boundaries

Hermjoll supports two normative chunking profiles (recorded in `MerkleBranch.schema_or_codec_tag`):

1. **Profile `0x0001` — Fixed 4 KiB Structured Chunker (Default for Arrays, Code & Region Images):**
   - Splits input deterministically into exact **`4096`-byte** `RawLeaf` blocks (`64 ×` Laeradr 64-byte `CHUNK` leaves; final block may be `1..4096` bytes).
   - Builds a canonical balanced `MerkleBranch` tree with fan-out **`128`** (`128 × 40 B = 5120 B` per interior node, matching the 64 KiB cap easily while keeping tree depth tiny: a 1 GiB object has height 3!).
   - Enables exact `O(log_128(N))` random access and clean single-block copy-on-write updates (mutating 1 page updates only $O(\log N)$ path nodes to the root).
2. **Profile `0x0002` — Deterministic FastCDC Content-Defined Chunker (Opt-In for Large Opaque Byte Streams / Media):**
   - Parameters fixed normatively so all implementations produce bit-identical cut points:
     - `min_size = 4096 B` (`4 KiB`)
     - `avg_size = 16384 B` (`16 KiB`)
     - `max_size = 65536 B` (`64 KiB`, hard envelope cap)
     - Rolling Gear hash with canonical 256-entry `u64` lookup table derived deterministically from `SHA256("HERMJOLL-FASTCDC-GEAR-V1" || byte_index)` (first 8 bytes LE), normalized dual masks (`mask_s` for `< avg_size`, `mask_l` for `>= avg_size`).
   - Interior `MerkleBranch` nodes carry exact `subtree_bytes` per child so random-offset seeking still runs in **`O(log n)`** even with variable-sized FastCDC leaves!

### 5. Ciphertext-Addressed Encryption & `ReadCap` Capabilities

Because Hermjoll caches blocks transparently across untrusted peer caches and micropayment storage relays (`R4-04`), private objects use **ciphertext-addressed storage**:

1. **Encrypted Object Envelope (`flags & ENCRYPTED != 0`):**
   - Plaintext `inner_envelope` (a valid canonical `HermjollObject` of any kind, including its own `links[]` — so even the internal graph structure and link counts are hidden from untrusted peers!) is encrypted with an AEAD cipher:
     - `CipherId = 0x01`: **ChaCha20-Poly1305** (256-bit key, 96-bit nonce, 128-bit auth tag) — **Mandatory (v1)**.
     - `CipherId = 0x02`: **AES-256-GCM** (256-bit key, 96-bit nonce, 128-bit auth tag) — Optional / hardware-accelerated.
   - The outer stored `HermjollObject` sets `flags = ENCRYPTED`, `link_count = 0` (or optional plaintext `EncryptedDagRefs` only when an owner explicitly delegates opaque pinning to an untrusted pinner — see `R3-02 / cache-policy`), and stores `EncryptedBody = (cipher_id: u8, key_mode: u8 [`0=Random`, `1=Convergent`], reserved: u16, nonce: [u8; 12], ciphertext_and_tag: bytes)` inside `payload` (capped so `payload_length <= 65536`, meaning plaintext inner envelope `<= 65504 B`).
   - Associated Data (AAD) binds the outer 32-byte header so no peer can tamper with header metadata.
   - The object's network/disk address is `ciphertext_hash = ContentHash(outer_encrypted_envelope)`.
2. **Read Capability (`ReadCap` — 68 bytes):**
   - `ReadCap = (ciphertext_hash: ContentHash [32 B], key: [u8; 32], cipher_id: u8, key_mode: u8, flags: u16)`.
   - Inside an encrypted `StructNode` or `MerkleBranch`, child references store `ReadCap`s rather than bare hashes, forming a **capability-bearing encrypted Merkle DAG**: holding the root `ReadCap` transitively grants read + decrypt + verify authority for the entire reachable subgraph, while untrusted cache nodes only ever see opaque `ciphertext_hash` blobs!
3. **Key Modes:**
   - **`Random` (`0x00`, default for private data):** Fresh CSPRNG 256-bit key per object/subtree; provides semantic security against confirmation-of-a-file attacks.
   - **`Convergent` (`0x01`, explicit opt-in only):** `key = SHA256("HERMJOLL-CONV-KEY-V1\0" || owner_domain_salt || plaintext_envelope)` — allows controlled deduplication within a domain or public/semi-public dataset without exposing global cross-user confirmation leaks.

### 6. Verdandi Surface Types Sketch

```verdandi
module Hermjoll.Network.Addressing

struct ContentHash
    w0 : u64
    w1 : u64
    w2 : u64
    w3 : u64
end

struct ReadCap
    hash : ContentHash
    key_0 : u64
    key_1 : u64
    key_2 : u64
    key_3 : u64
    cipher_id : u8
    key_mode : u8
    flags : u16
end
```

## Invariants & Verification Criteria

1. **Canonical round-trip & hash determinism:** Encoding, decoding, and re-encoding any valid `HermjollObject` produces byte-for-byte identical output and identical `ContentHash`; independent runs of both Fixed 4 KiB and FastCDC chunkers on identical byte streams produce bit-identical leaf sets and identical root `ContentHash`.
2. **Domain separation:** Identical body bytes wrapped in different `ObjectKind`s (e.g., `RawLeaf` vs. `CodeBundle`) MUST produce distinct `ContentHash`es.
3. **`O(log n)` seek & `1x -> 8x` scaling (`<= 9x`):** Chunking, Merkle tree construction, full-tree verification, and `O(log n)` indexed range reads scale linearly / `O(n log n)` across `1x -> 8x` input sizes in `R3-04` benchmarks.
4. **Zero-trust ciphertext verification:** An untrusted cache node with zero keys verifies `ciphertext_hash` cleanly; decrypting with `ReadCap` verifies the AEAD tag and inner `HermjollObject` structure; any 1-bit flip in header, nonce, ciphertext, or tag fails deterministically.
5. **Negative controls (for `R3-04` & `R3-05`):**
   - Any object with `payload_length + link_section_bytes > 65536` or non-zero `reserved` bytes MUST be rejected (`ERR(InvalidEnvelope)`).
   - Flipping any single bit in a stored envelope MUST fail `ContentHash` verification (`ERR(HashMismatch)`).
   - A `MerkleBranch` whose `header.logical_size` does not equal the exact sum of its children's `subtree_bytes` (or overflows `u64`) MUST be rejected (`ERR(InvalidEnvelope)`).
   - A `SignedRoot` with `32 + pubkey_len + sig_len != payload_length`, unrecognized `sig_alg`, or lengths inconsistent with the declared `sig_alg` (e.g., wrong key/sig length for `Ed25519` or `ML-DSA-65`) MUST be rejected (`ERR(InvalidEnvelope)`).
   - Decrypting an `ENCRYPTED` object with a wrong key, altered outer header (AAD mismatch), or truncated tag MUST fail AEAD authentication (`ERR(DecryptionFailed)`).

## Open Questions

*(All `R3-02 / addressing` architectural decisions — 32-byte SHA-256 with domain separation & `HashAlg` agility byte, Fixed 4 KiB structured chunking + deterministic FastCDC (`4..64 KiB`, `64 KiB` hard cap), 6-kind fixed-width canonical Merkle DAG envelope with post-quantum-agile `SignedRoot` (`Ed25519` / `ML-DSA-65` / Hybrid), and ciphertext-addressed private blocks with `ReadCap` capabilities — were reviewed and accepted by the human architect on 2026-12-07.)*
