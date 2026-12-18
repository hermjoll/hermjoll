---
id: SPEC-UX-LOGIN-LOCK-SCREEN
title: Pre-3D Multi-Persona Login, Lock Screen & FLIP Mesh Enrollment UX
status: Accepted
date: 2026-12-18
dag_item: R8-01
tags:
  - spec
  - ux
  - login
  - vault
  - identity
  - flip-mesh
  - hermjoll-os
---

# Pre-3D Multi-Persona Login, Lock Screen & FLIP Mesh Enrollment UX

Related: [[Specs/UX/README|UX Spec Index]] · [[Specs/UX/capability-and-identity-ux|Capability & Identity UX]] · [[Specs/HermjollOS/identity|Cryptographic Identity]] · [[Specs/Network/ip-protocol|FLIP Transport]] · [[Specs/Decisions/native-self-hosted-os|ADR-002]] · [[plan_dag]]

> **Status: Accepted (`R8-01` — Sealed `Done:`; refined in `R8-03`)** — Approved by the human architect on `2026-12-18`. Governs **`R8-02`** and **`R8-04`–`R8-06`** (native Verdandi zero-default-user multi-persona Login & Lock Screen with mixed-case typography, `U3` busy-disabled controls, Primary Gallery Lock button, live UDP/FLIP mesh Persona search, and isolated per-Persona Argon2id vaults).

---

## 1. Approved Architectural Decisions (Signed Off 2026-12-18)

| # | Decision Topic | Approved Choice |
|---:|---|---|
| **1** | **Login/Lock Screen Layout** | **Flow B — Split Two-Pane Atelier Card**: recessed left rail (`LOCAL` + `NETWORK (FLIP MESH)` search & Persona roster + pinned `+ New Persona` action) paired with a context-sensitive right pane (`Unlock Vault` / `Enroll & Unlock` for a selected Persona, or `Create New Persona` form). |
| **2a** | **Remote Persona Device Enrollment** | **Always enroll the machine** when authenticating a remote Persona fetched over the FLIP mesh. Do **not** offer temporary/guest sessions or an enroll-vs-temporary toggle. |
| **2b** | **Remote Persona Authentication Factor (v1)** | Fetch the remote Persona's encrypted `SyncedVault` blob over PQ-FLIP and **unseal it locally with the Persona's Argon2id passphrase** (then persist the enrolled local vault slot + `DeviceDelegationCert`). *"Approve from an existing device"* is explicitly deferred to a later Ring `R8` task. |
| **3** | **Vault & Passphrase Granularity** | **Independent Argon2id + ChaCha20-Poly1305 vault per Persona** (zero shared vault keys across Personas on the same machine). Unlocking Persona `A` never unwraps key material belonging to Persona `B`. |
| **4** | **First-Boot Zero Default User, Admin & Roster Visibility** | Fresh boots (`0` enrolled local Personas) create **no default user automatically**. The **first Persona created or enrolled** on a blank machine receives `MachineAdminCapSet` ([[Specs/UX/capability-and-identity-ux|Capability & Identity UX]] §6). On returning boots, **local Persona Petnames and owning Domain names are shown by default** in the left rail (with zero balances, notifications, or workspace content disclosed while locked). |

---

## 2. Visual Direction (Flow B Reference Mockup)

![Flow B: Split Two-Pane Atelier Login & Lock Screen](assets/login-flow-b-mockup.jpg)

*Note: Visual inspiration strictly within HermjollOS's Refined Atelier token set (`#EAE7E0` calm blank space, `#F6F4EF` elevated ivory card, `#EFECE5` recessed left rail, `#D0CCC3` thin borders, `#3A6EA5` focus/selection accent, `#B87333` primary action button). Per Decision 2b, the v1 right pane omits the deferred "Approve from Existing Device" link.*

---

## 3. Pre-3D Presentation & State Machine

### 3.1 Blank-Space Zero-Disclosure Invariant

At cold boot, user switch, manual lock (`Super+L` / `Super+Shift+L`), or idle lock:
- The compositor renders **zero** 3D Gallery geometry, **zero** compartment surfaces, **zero** `EnergyCredit` balances, **zero** notifications, and **zero** Audio DSP output.
- Top chrome shows only the calm monospace live UTC clock (`YYYY-MM-DD HH:MM:SS UTC`) on the left and hardware/mesh readiness (`Laeradr 16x16 · FLIP Mesh Online/Local`, reflecting the active mesh grid) on the right.
- Centered in the blank space sits the **Flow B Split Two-Pane Atelier Card**.

### 3.2 Boot & Lock States

| Machine Disk State | Initial Left-Rail Selection | Right-Pane Active View |
|---|---|---|
| **Fresh Machine (`0` local Personas)** | Search bar at top (`Find existing Persona on mesh…`); empty local list (*"No local Personas yet. Search above to sign in from the network."*); **`+ New Persona`** highlighted active at bottom. | **`Create New Persona`** form immediately ready for keyboard input (first Persona created or enrolled from mesh receives `MachineAdminCapSet`). |
| **Returning Machine (`>= 1` local Personas)** | Search bar at top (`Search local or mesh…`); **`LOCAL`** list showing enrolled Persona Petnames + owning Domain names; **`NETWORK (FLIP MESH)`** section populated dynamically when searching; **`+ New Persona`** pinned at bottom. Most recently unlocked local Persona is pre-selected. | **`Unlock Vault`** pane for the selected local Persona, with keyboard focus placed directly in the **Passphrase** field. |
| **Locked Active Session (`Super+L` or Gallery `Lock` Button)** | Same as Returning Machine, with the previously active Persona pre-selected in the left rail (volatile keys and plaintext buffers already zeroized). | **`Unlock Vault`** pane for the active Persona (switching to another Persona or creating a new one is also allowed directly from the left rail). |

### 3.3 Returning to the Login/Lock Screen from the Gallery (`R8-03`)

Users MUST have an unmistakable pointer/touch/AR affordance to return to the Flow B Login/Lock screen without relying solely on keyboard shortcuts (`Super+L`):
- The unlocked Gallery's top-center **`Primary Gallery`** compositor HUD pill MUST include an integrated tactile **`Lock / Login`** button (separated by a thin vertical divider inside the pill, rendered in compositor chrome so compartments cannot spoof or occlude it).
- Clicking **`Lock / Login`** executes the exact same full-wipe lock path as `Super+L`: unconditionally zeroizing volatile Ed25519 keys, passphrase buffers, PQ-FLIP peer session keys (`RamFlipPeersOff`), Live Verdandi Code buffers, and active Gallery state before presenting Flow B with the previously active Persona pre-selected.

### 3.4 Mixed-Case Input & `U3` Pending-Operation Disabling (`R8-03`)

- **Mixed-Case Preservation:** All text inputs (Search, Persona Name, Owning Domain, Passphrase, Confirm Passphrase) MUST accept, store, and render full mixed-case ASCII (`'a'..'z'`, `'A'..'Z'`, digits, punctuation, and symbols) with distinct lowercase and uppercase glyphs—never folding displayed text to all-caps. Search matching remains case-insensitive.
- **`U3` Busy-Disabled Controls:** Per [[Specs/UX/ux-principles|UX Principles]] Invariant **`U3`**, clicking **`Unlock Vault`**, **`Unlock & Enroll Device`**, or **`Create Persona & Unlock`** (or pressing `Enter` to submit) MUST use a two-phase busy transition:
  1. **Immediate Disabled Frame (Tick `N`):** Sets `pending_submit_op != 0`, visually dims all input fields and the primary submit button (replacing the button label with `"Unlocking..."`, `"Enrolling..."`, or `"Creating Vault..."`), disables left-rail switching / `+ New Persona`, and suppresses all subsequent pointer and keyboard events while presenting that frame to `DisplayEdgeActor`.
  2. **Execution & Settlement (Tick `N+1`):** Executes the Argon2id KDF, AEAD seal/unseal, and disk flush; upon completion (unlock) or error (inline message + passphrase zeroization), clears `pending_submit_op` and re-enables interactive controls cleanly.

---

## 4. Detailed Pane Specifications

### 4.1 Left Rail — Search, Local Roster & `+ New Persona`

1. **Search Input (`Search local or mesh…`):**
   - Filters the **`LOCAL`** section live by case-insensitive substring match against Petname, owning Domain name, or hex `PrincipalId` prefix.
   - When non-empty (`>= 2` characters), dispatches a non-blocking **FLIP Mesh Persona Discovery Query** (`PktPersonaQuery` / `Directory` lookup) across connected peers / mesh cache and renders matching remote identities under **`NETWORK (FLIP MESH)`** with a **`Remote`** pill, owning Domain, and truncated self-certifying `PrincipalId` fingerprint (`id: 4c91…e08`).
   - Personas already enrolled locally are deduplicated out of the `NETWORK` section so each identity appears once.
2. **`LOCAL` Section:**
   - Lists enrolled local Personas (`Petname` + `Domain` subtitle; zero balances or workspace data).
   - Clicking a row (or moving with `Up`/`Down` arrows) selects it with a slate-blue left indicator bar and switches the right pane immediately to **`Unlock Vault`**, clearing any partially typed passphrase buffer and zeroizing it.
3. **`+ New Persona` Button (Pinned Footer):**
   - Clicking `+ New Persona` switches the right pane to **`Create New Persona`** (and clears/zeroizes any active unlock passphrase buffer).

### 4.2 Right Pane — Mode 1: Unlock Local Persona

- **Header:** Circular monogram badge, Persona **Petname**, owning **Domain**, and short `PrincipalId` fingerprint (`id: …`).
- **Passphrase Field:** Masked `•` bullets, active slate-blue focus ring, visible vertical caret, full `Backspace` editing, and `Enter` submit.
- **Primary Button:** Warm bronze **`Unlock Vault`**.
- **Unlock Flow:**
  1. Derives the per-Persona `LocalVaultWrappingKey` via RFC 9106 `Argon2id` using that Persona slot's unique 16-byte salt from `.hdsk`.
  2. Unseals that Persona's independent `ChaCha20-Poly1305` `"HVLT"` slot (with 52-byte header AAD).
  3. **Unconditionally zeroizes** the plaintext passphrase buffer (RAM + DMA scratch) on both success and failure.
  4. On failure: displays inline red **`Invalid passphrase — try again`** without revealing whether other Personas share passphrases or leaking key state.
  5. On success: loads that Persona's isolated `GalleryState` (`"HGAL"` slot) and transitions into the 3D Gallery.

### 4.3 Right Pane — Mode 2: Remote Persona Sign-In & Machine Enrollment (Mesh)

Selected when the user clicks a **`Remote`** Persona returned under **`NETWORK (FLIP MESH)`**:
- **Header:** Monogram badge, remote Persona **Petname**, owning **Domain**, full verifiable `PrincipalId` prefix (`id: …`), and subtle **`New Device Enrollment`** pill.
- **Subtitle:** *"First sign-in on this machine. Enter passphrase to fetch and unseal your vault."*
- **Passphrase Field + Primary Button:** Masked `•` passphrase input + warm bronze **`Unlock & Enroll Device`**.
- **Authentication & Enrollment Flow (Decisions 2a & 2b):**
  1. Fetches the remote Persona's content-addressed, signed `PersonaManifest` and encrypted `"HVLT"` `SyncedVault` blob over PQ-FLIP (verifying SHA-256 content hash and Ed25519 signature binding `SHA-256(ed25519_pub) == PrincipalId`).
  2. Runs live RFC 9106 `Argon2id` + `ChaCha20-Poly1305` unseal on `CryptoEdgeActor` against the fetched encrypted blob using the user-supplied passphrase.
  3. **Unconditionally zeroizes** the plaintext passphrase and any temporary DMA scratch.
  4. **Fail-closed on bad passphrase or invalid signature:** Zeroizes all scratch buffers, persists **nothing** to local disk, and displays **`Invalid passphrase or unverifiable vault`**.
  5. **On success (always enrolls, zero temporary sessions):** Persists the verified encrypted `"HVLT"` blob into a fresh local Persona vault slot on `.hdsk` (re-sealed with a fresh local salt or preserving canonical encrypted blob + local roster metadata), grants `MachineAdminCapSet` **only if this is the machine's first enrolled Persona (`local_persona_count == 0`)**, initializes/hydrates the Persona's `"HGAL"` Gallery, and enters the 3D Gallery!

### 4.4 Right Pane — Mode 3: Create New Persona

Selected automatically on a fresh machine (`0` local Personas) or when clicking **`+ New Persona`**:
- **Fields (tab-navigable with clear blue focus ring on the active field):**
  1. **Persona Name** (1–32 printable UTF-8 chars; e.g., `Gordon`, `Work`).
  2. **Owning Domain** segmented toggle:
     - **`New Personal Domain`** *(default)* — derives a fresh Personal Domain (`<name>.personal` or custom Domain name) and mints its Ed25519 Domain keypair.
     - **`Join Domain`** — accepts an existing local Domain or Domain ID/name to associate with (full remote corporate/household `MembershipCert` approval remains wired to `id/hierarchy`).
  3. **Passphrase** (masked `•`, non-empty, `<= 200` bytes).
  4. **Confirm Passphrase** (masked `•`, must match **Passphrase** byte-for-byte before creation proceeds; inline mismatch error **`Passphrases do not match`**).
- **Primary Button:** Warm bronze **`Create Persona & Unlock`** (also triggered by pressing `Enter` in the Confirm Passphrase field).
- **Provisioning Flow:**
  1. Generates fresh hardware entropy via `EntropyEdgeActor` and real `Ed25519` keypairs via `CryptoEdgeActor` (computing self-certifying `PrincipalId`).
  2. If `local_persona_count == 0`, mints **`MachineAdminCapSet`** bound exclusively to this first Persona.
  3. Seals an **independent `"HVLT"` vault** for this Persona via `Argon2id` + `ChaCha20-Poly1305` and persists it to a dedicated `.hdsk` Persona vault slot + updates the dual-slot `"HDSK"` superblock & local Persona roster.
  4. Unconditionally zeroizes both passphrase and confirm-passphrase buffers in RAM and DMA scratch.
  5. Initializes a clean default 3D Gallery for this Persona, saves its `"HGAL"` snapshot, and unlocks into the 3D Gallery!

---

## 5. On-Disk Multi-Persona Storage Layout (`.hdsk` — `R8-02`)

To support independent per-Persona vaults cleanly on raw 4 KiB `DiskEdgeActor` blocks with atomic crash-consistency:
- **Blocks `0..1`:** Dual-slot `"HDSK"` superblock (stores monotonic `epoch`, `boot_count`, `machine_node_id`, `admin_persona_id`, `local_persona_count` [`0..8`], `last_active_slot`, and CRC-32C).
- **Blocks `2..3` (`"HPRS"` — Dual-Slot Local Persona Roster Directory, 4 KiB each):** Crash-safe dual-slot public non-secret index (selected in lockstep with `"HDSK"` `epoch % 2`) of up to `8` locally enrolled Personas: `(slot_active, is_machine_admin, persona_id[32], domain_id[32], petname_utf8[32], domain_name_utf8[32], vault_block_lba, hgal_block_lba, accent_hue_u8)` + CRC-32. Contains **zero** private keys, **zero** balances, and **zero** workspace data. If valid `"HDSK"` reports `local_persona_count > 0` while both `"HPRS"` slots fail validation, boot fails closed (`ROSTER CORRUPT - LOCKED`) without permitting slot-0 takeover.
- **Per-Persona Isolated Disk Regions (slot `k in 0..7`):**
  - `vault_block_lba = 16 + (k * 4)` (1 block = independent sealed `"HVLT"` v1 Argon2id + ChaCha20-Poly1305 vault blob for Persona `k`).
  - `hgal_block_lba = 17 + (k * 4)` (up to 2 blocks = Persona `k`'s persisted `"HGAL"` Gallery state).
- **Zero-Default-User Boot Invariant:** When a blank `.hdsk` disk has no valid `"HDSK"` superblock, `OsColdBoot` initializes ONLY the machine's hardware `NodeId` (or leaves `local_persona_count = 0`, `admin_persona_id = 0`) and **writes zero Persona records** until the user explicitly creates or enrolls a Persona.

---

## 6. Security Invariants & Acceptance Gate Criteria (`R8-02`)

1. **Zero Default User on Fresh Boot:** Cold-booting a blank `.hdsk` disk MUST result in `local_persona_count == 0`, `vault_locked == true`, zero `"HVLT"` blocks written, and the Flow B `Create New Persona` view active alongside the mesh search bar.
2. **Independent Per-Persona Vault Isolation:** Creating Persona `A` (passphrase `alpha`) and Persona `B` (passphrase `beta`) on the same machine MUST:
   - Reject `beta` when attempting to unlock Persona `A` (and reject `alpha` for Persona `B`).
   - Keep Persona `A`'s private keys and `"HGAL"` state strictly unreadable while Persona `B` is logged in (and vice versa).
3. **First-Persona `MachineAdminCapSet` Exclusivity:** Only the first Persona created or enrolled on a fresh machine (`slot 0`) receives `is_machine_admin = 1` / `MachineAdminCapSet`; subsequent Personas created on the same machine receive `is_machine_admin = 0`.
4. **Live FLIP Mesh Search & Remote Enrollment (2-Instance Cluster Gate):**
   - Instance `Alice` creates Persona `Alice` (`alice@tisher.household`) on Disk A.
   - Instance `Bob` boots on a **brand-new blank Disk B (`0` local Personas)** connected over `VirtualSwitchBackend` / UDP PQ-FLIP, searches `"alice"` in the login search bar, receives `Alice` under `NETWORK (FLIP MESH)`, rejects a wrong passphrase (persisting `0` local Personas on Disk B!), then enters `Alice`'s valid passphrase -> fetches & verifies `Alice`'s encrypted `"HVLT"` blob over PQ-FLIP -> unseals with `Argon2id` -> **enrolls `Alice` permanently onto Disk B** -> grants `MachineAdminCapSet` (as Disk B's first Persona) -> survives a cold reboot of Instance `Bob` as a `LOCAL` Persona!
5. **Unconditional Passphrase & Confirm-Passphrase Zeroization:** Switching rows, toggling `+ New Persona`, failing unlock, mismatching confirm-passphrase, completing creation/enrollment, or locking with `Super+L` MUST unconditionally zeroize all 256 B passphrase + 256 B confirm-passphrase RAM & DMA scratch buffers under strict interaction-net `SWI` barriers.
6. **Zero-C#-OS-Logic Boundary & Scaling:** `Hermjoll.NativeDesktop` remains 100% hardware-only (zero `Hermjoll.OS.*`/`Hermjoll.Network.*`/`Verdandi.*` references), and all existing + new `1x -> 8x` scaling benchmarks pass `<= 9.0x`.
7. **Live Multi-Instance UX & Networking Gate (`R8-04`–`R8-06`):**
   - Mixed-case Persona names and Search queries render distinct lowercase/uppercase glyphs (never folded to all-caps).
   - Submitting Unlock / Create / Enroll renders a `U3` busy-disabled frame before Argon2id runs and rejects duplicate clicks / keystrokes while busy.
   - Clicking the `Lock / Login` button inside the unlocked Gallery's `Primary Gallery` HUD pill performs a full volatile wipe and returns to Flow B.
   - Two `Hermjoll.NativeDesktop` instances launched locally with zero manual `--peer` wiring automatically discover each other over real loopback `UdpEncapBackend` (`4318..4325`), returning remote Personas in Flow B Search and populating live discovered peers in the unlocked `Contacts` compartment via autonomous periodic `HDP2` beacons.
