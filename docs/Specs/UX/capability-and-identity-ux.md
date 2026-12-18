---
id: SPEC-UX-CAPABILITY-IDENTITY
title: Human-Legible Capability, Identity, Persona Filter, and Micropayment UX
status: Accepted
date: 2026-12-09
dag_item: R5-01
tags:
  - spec
  - ux
  - capabilities
  - identity
  - micropayments
---

# Human-Legible Capability, Identity, Persona Filter, and Micropayment UX

Related: [[Specs/UX/README|UX Spec Index]] · [[Specs/UX/ux-principles|UX Principles]] · [[Specs/UX/spatial-workspaces|Spatial Workspaces & Gallery]] · [[Specs/UX/interaction-grammar|Interaction Grammar]] · [[Specs/HermjollOS/capability-model|Capability Model]] · [[Specs/HermjollOS/identity|Cryptographic Identity]] · [[Specs/HermjollOS/micropayments|Micropayments]] · [[plan_dag]]

## Goals & Non-Goals

- **Security by designation, never by opaque modal nagging:** Make object capabilities, attenuation, Membranes, Personas, Domains, Introductions, and micropayments intuitively visible in normal spatial interactions so the secure action is always the natural action.
- **Pre-3D cryptographic vault isolation:** Protect local secrets cleanly before any 3D Gallery or compartment state is loaded or revealed on screen (`R4-04` Argon2id `Locked` / `Unlocked` vault gate).
- **Clear Persona ownership & balance visibility:** Prevent accidental cross-identity leaks (e.g., posting a personal note under a corporate Persona) by making Persona filtering first-class and showing formatted `EnergyCredit` (`μJ`–`GJ`) balances everywhere a `Persona` is displayed.
- **Non-goals (deferred):** Low-level cryptographic key formats, Shamir math, and voucher binary codecs are already sealed in [[Specs/HermjollOS/identity|Identity]] and [[Specs/HermjollOS/micropayments|Micropayments]] (`R4-01` / `R4-04`).

## Normative Specification

### 1. Local Vault Gate (Pre-3D Multi-Persona Login, Mesh Enrollment & Lock Lifecycle)

Backed directly by `IdentityService` (`R4-04` Argon2id `Locked` / `Unlocked` state, [[Specs/HermjollOS/identity|Identity Spec]] §6) and specified in full detail in [[Specs/UX/login-and-lock-screen|Pre-3D Multi-Persona Login, Lock Screen & FLIP Mesh Enrollment UX]] (`R8-01`):

1. **Blank-space pre-3D presentation & zero default user:** At machine boot, user switch, or idle/manual lock, the compositor renders **zero** 3D Gallery geometry, zero compartment surfaces, zero `EnergyCredit` balances, zero Notification Drawers, and zero world-tracked AR notes. Fresh machines create **no default user** automatically. Instead, the compositor presents the **Flow B Split Two-Pane Atelier Card** in calm blank space: a recessed left rail (`LOCAL` Personas + live `NETWORK (FLIP MESH)` search + pinned `+ New Persona`) paired with a context-sensitive right pane (`Unlock Vault`, `Unlock & Enroll Device`, or `Create New Persona`).
2. **Independent per-Persona vaults & mesh enrollment:**
   - Each enrolled local Persona has its own independent Argon2id + ChaCha20-Poly1305 passphrase-sealed `"HVLT"` vault on disk; local Persona Petnames and owning Domain names are shown in the left rail while locked (zero balances or workspace data).
   - Searching for a Persona not yet enrolled locally queries the PQ-FLIP mesh, fetches the remote Persona's encrypted `SyncedVault` blob, authenticates via Argon2id passphrase unseal, and **always enrolls the machine** (no temporary sessions; *"Approve from an existing device"* deferred to a later task).
   - On a brand-new machine (`0` local Personas), the first Persona created or enrolled receives `MachineAdminCapSet`.
   - While `Locked`, `IdentityService` refuses all signing, `ReadCap` unwrapping, and private checkpoint hydration. Upon valid Argon2id unlock, the compositor transitions smoothly from blank space into that Persona's active Gallery.
3. **Instant Lock (`Super+L` / `Super+Shift+L` or idle timeout):** Immediately blanks the display back to the Flow B Login/Lock screen, unconditionally zeroizes volatile unwrapped keys and passphrase scratch buffers, and mutes active Audio DSP playback streams until unlocked.

### 2. Persona Picker: Visibility, Input & Audio Filter

Every user machine includes the trusted **`Persona Picker`** system object, backed by `IdentityService` and `PaymentService` (`R4-04`):

1. **Persona entries & omnipresent `EnergyCredit` balances:**
   - Every display of a `Persona` anywhere in HermjollOS—inside the **Persona Picker**, on **Journal / message thread author headers**, in **`Contacts` cards**, on **Introduction requests**, and inside the **Capability Attenuation Card**—MUST display:
     - Zooko-safe **Petname** (with verified Domain membership indicator and distinct Persona accent hue), and
     - The Persona's current signed **`EnergyCredit` balance** formatted with automatic SI scaling (`μJ`, `mJ`, `J`, `kJ`, `MJ`, `GJ`, per [[Specs/HermjollOS/micropayments|Micropayments]] §1 and `CurrencyIds.FormatEnergyMicroJoules`).
   - Individual compartment window headers show the owning **Persona badge** (Petname + accent cue) for instant ownership clarity, **without** cluttering window chrome with duplicate balance readouts.
2. **Active visibility, input, and audio filtering:**
   - Each `Persona` in the Persona Picker has an explicit tactile visibility toggle (`On` / `Off`).
   - Toggling a `Persona` **`Off`** immediately:
     1. **Fades out** all compartments owned by that Persona in the active Gallery (e.g., low translucent silhouette preserving spatial slot stability without triggering disruptive reflow);
     2. **Disables all input** (`InputRouter` skips faded compartments completely for pointer hover, clicks, drops, and keyboard focus; if the currently focused compartment belongs to that Persona, keyboard focus clears safely);
     3. **Softly mutes** that Persona's unpinned Audio DSP streams (`R3-06` `SetRoute(..., muted: 1, ramp_frames: 64)`).
   - Toggling the `Persona` back **`On`** restores full opacity, interactivity, and audio smoothly.
3. **Explicit Persona prompt on new compartment creation:**
   - Whenever the user instantiates a **new compartment** (from `Directory`, opening a new Journal/Notes object, or dragging a link to an empty Gallery slot), the compositor presents a compact **Persona Ownership Picker** prompting explicitly which `Persona` should own the new compartment (pre-highlighting the single enabled Persona if only one is toggled on, while always requiring explicit confirmation when multiple Personas are active).

### 3. Capability Attenuation Card (`CapDescriptor`)

Whenever the user shares, attaches, copies-for-sharing, or **drops** a capability onto another compartment, `Contacts` Persona card, or `Journal` entry (via [[Specs/UX/interaction-grammar|Two-Phase Typed Drag-and-Drop]] or `Share Cap`), the trusted compositor renders a **Capability Attenuation Card** in `TransientSheetLayer` (Layer 2)—never spoofable by any app:

1. **Human-legible summary from `CapDescriptor` (`R4-01 / cap-model`):**
   - **Source Object:** Title, kind, owning Persona badge, and content-hash fingerprint prefix.
   - **Recipient / Target:** Target compartment title or recipient Persona (with Petname + `EnergyCredit` balance + Domain affiliation).
2. **Interactive monotonic attenuation controls** (the user may only narrow rights already held on the source `OsCap`, never amplify):
   - **Access Mode:** `Read-only` (default safest selection) vs. `Read & Write` vs. `Comment / Annotate` (`CommentCap`).
   - **Re-shareability (`Linkable` / `DELEGATABLE`):** Toggle (`Off` by default for private shares) controlling whether the recipient may attach/forward the capability further.
   - **Revocable `Membrane`:** Toggle (`On` by default) wrapping the delegated capability in a named `Membrane` listed in the compartment's *Active Shares* panel for instant 1-click `O(1)` revocation (severing compute, persistence, payment, and audio access atomically).
   - **Optional Caveats:** Expiry duration (`1 hour`, `24 hours`, `7 days`, `No expiry`), single-use / max-invocation count, or `BudgetCap` ceiling (for payment delegations).
3. **Commit / Cancel:** Clicking **Grant Attenuated Capability** mints the narrowed `OsCap` via `CapabilityTable.Attenuate` (`R4-02`) and completes the drop/attachment; clicking **Cancel** or pressing `Esc` aborts cleanly with zero capabilities transferred.

### 4. Notional Content Metering, Creator Fees, Reciprocal Network Credit & Disputes

Backed by `PaymentService` (`R4-04`, [[Specs/HermjollOS/micropayments|Micropayments]]), debt and credit in HermjollOS are primarily **notional reciprocal energy accounting** (`EnergyCredit`, `1 microunit = 1 μJ`, signed `+`/`-` balances) rather than intrusive commercial paywalls:

1. **System-Default Content Viewing Rate (Automatic, No Approval Needed):**
   - Viewing content published by another `Persona` (a Journal entry, Hypertext Mesh object, or media stream) automatically debits the viewing Persona and credits the creator's Persona at a modest **system-set baseline viewing rate** (default `100 μJ / second` ≈ `360 mJ / hour`) with **zero approval popups**.
   - **Initial Grace Period:** Metering does **not** begin until the compartment has been open and viewed past a short grace window (default **`5` seconds**), so opening a link briefly or glancing and closing incurs `0 μJ`.
   - **Focused Metering:** Once past the grace period, notional payment ticks continuously while that compartment holds active user focus.
   - **Unfocused Idle Timeout & Gray-Out:** When the compartment loses focus, notional metering continues for a short idle buffer (default **`3` minutes**) in case the user is glancing between compartments, after which **metering stops automatically and the compartment grays out** (soft idle veil with a quiet *"Focus to resume"* cue) until the user focuses it again—guaranteeing background compartments never silently accumulate debt.
2. **Creator-Specified Premium Fees & Rates (Explicit Approval Required):**
   - A creator or service provider may attach a signed `"HQUO"` `PriceQuote` specifying a one-time fee or viewing rate **above** the system baseline rate (or a resource charge exceeding `ConfirmAboveMicrounits`).
   - Because this exceeds the automatic notional baseline, the compartment slides open its **Notification Drawer** with a soft **attention glow** (never stealing keyboard focus!), presenting:
     - Creator / payee `Persona` (Petname + verified Domain + balance),
     - Requested `EnergyCredit` (`μJ`–`GJ`) fee or rate alongside the system baseline for comparison,
     - Explicit tactile buttons: **`Approve Once`**, **`Approve Rate up to Cap`**, **`Deny`**, and **`Revoke Payment Membrane`**.
3. **System-Set Reciprocal Credit for Provable Compute & Storage:**
   - Any machine/Persona contributing **provable storage** (verified `StorageReceipt` leases / audit challenges) or **provable compute** (verified Laeradr interaction-step `ExecutionReceipt`s) to the network automatically earns notional `EnergyCredit` at the **system-set reciprocal credit rate** ([[Specs/HermjollOS/micropayments|Micropayments]] §1: e.g., `4 μJ / KiB·hour` storage, `5 mJ / 1M` steps, `250 mJ / 64 KiB` WAN relay), naturally offsetting everyday reading and consumption.
4. **Dispute & Fraud-Proof Transparency:**
   - If a peer fails to honor a paid `StorageReceipt` or delivery obligation and `DisputeChannel` triggers, the Notification Drawer surfaces a concise status card showing the escrowed amount, fraud-proof verification status, and settled refund credited back to the Persona's `EnergyCredit` balance.

### 5. Identity Lifecycle, Introductions & Scoped Directory UX

1. **Introduction Protocol — Online Vouching & Offline Nonce-Passphrase Introductions (`R4-01 / identity` §3):**
   - **Online Mutual-Acquaintance Vouching:** Sending a message or making annotations visible to an unintroduced `Persona` outside an `AutoIntroPolicy` `Domain` automatically shows mutual connections from `PetnameBook` and lets the user send an `IntroductionRequest`. Incoming `IntroductionRequest`s and `Vouch` notifications arrive in the `Contacts` compartment's Notification Drawer (showing voucher Petname + `EnergyCredit` balance + requested `ContactCap`/`CommentCap` scope).
   - **Offline / Out-of-Band Nonce-Passphrase Introductions:** Two people meeting in person, on a call, or exchanging a printed card do not need an online mutual intermediary:
     - In **`Contacts` -> *Create Offline Introduction***, Persona `A` generates a **single-use, time-bounded human-pronounceable nonce passphrase** (e.g., 4–6 words backed by a 128-bit cryptographic nonce, with optional QR/NFC encoding) scoped to the offered `ContactCap` / `CommentCap` (passed through the Attenuation Card).
     - Persona `A` shares the passphrase out-of-band (spoken, written, or scanned).
     - In **`Contacts` -> *Accept Offline Introduction***, Persona `B` enters the passphrase. Both nodes authenticate the shared nonce via a password-authenticated / salted PQ commitment handshake (`X25519 + ML-KEM-768`)—queuing seamlessly through the delay-tolerant Outbox/Mailbox ([[Specs/HermjollOS/orthogonal-persistence|Orthogonal Persistence]] §6) if either peer is temporarily offline—verify each other's 3-tier PQ `Persona` certificates (displaying a Petname assignment prompt), mint reciprocal `ContactCap`/`CommentCap` capabilities, and **immediately burn the single-use nonce** so it can never be replayed.
2. **Domain Membership, Transfer & Key Recovery:**
   - The `Persona Picker` -> *Manage Persona* sheet exposes clear workflows for:
     - **Ownership transfer (`OwnershipTransferCert`):** e.g., transferring a child's Persona from a Household `Domain` to their own Personal `Domain` with explicit dual-Domain confirmation.
     - **Device Key Reset (`PersonaKeyResetCert`) & Shamir Recovery:** Guided recovery card for revoking a lost/compromised device subkey or assembling `k`-of-`n` guardian shares (`R4-04`).
3. **Scoped `Directory` Filtering & Ontology:**
   - The `Directory` object binds directly to `IMetadataQueryView` with an explicit top-level scope selector (**`Personal`** -> **`Domain / Sub-Domain`** -> **`Global`**) and facet filters over the standardized **`DirectoryKind` ontology** ([[Specs/UX/ux-principles|UX Principles]] §4.6: `Utility & Tool`, `Journal & Channel`, `Hypertext Mesh`, `Media & Stream`, `Asset & Data`, `Service & Host`, `Domain & Community`, plus Domain-defined sub-types).
   - Every entry displays its publisher Persona (Petname + `EnergyCredit` balance), optional `"HQUO"` rate hint (for metered services/hosts), signed `.lbc` `CodeBundle` / `SignedRoot` verification badge, and—when instantiating an interactive utility or subscribing to a remote service—a capability summary rendered via the **Capability Attenuation Card** before minting access.

### 6. Machine Administrator Capability Set (`MachineAdminCapSet`), Local `System Log` & `TransientOverlayCap`

Machine-wide governance follows the exact same object-capability discipline as user objects—no ambient `root` user or global privilege ring exists:

1. **First-Boot `MachineAdminCapSet` Provisioning & Delegation:**
   - During initial machine provisioning (first boot), `KernelBoot` mints a composable **`MachineAdminCapSet`** delegated exclusively to the initial machine-owner `Persona`:
     - **`MachineConfigCap`:** Configure machine-level properties (display modes/DPI, default Audio DSP rate/quantum/endpoints, FLIP/NAT network settings, `T2` disk cache budgets, idle vault lock timeout, power policies).
     - **`SystemCodeAdminCap` / `TcbUpgradeCap`:** Inspect, edit, debug, preview, and hot-swap system services and the microkernel TCB ([[Specs/UX/live-coding-and-debugging|Live Coding & Debugging]] §6).
     - **`SystemLogAdminCap`:** Configure machine log retention, filtering levels, and export.
   - Any subset of `MachineAdminCapSet` may be delegated to another `Persona` (e.g., delegating `MachineConfigCap` to a household admin, or delegating `SystemCodeAdminCap` narrowed to `AudioService` only) through the standard **Capability Attenuation Card** wrapped in a revocable **`Membrane`**.
2. **Machine-Wide `System Log` Pane (`SystemLogReadCap`):**
   - Every local authenticated user on the machine receives a read-only **`SystemLogReadCap`** powering the **`System Log`** pane (reachable from `System Status` or as its own sheet/compartment).
   - Aggregates verified boot events, `DeviceDirectory` hot-plug/detach records, FLIP networking & NAT relay status, `T0`–`T3` checkpoint/self-heal events, Audio DSP XRuns, and compartment fault summaries, searchable/sortable/filterable via `IMetadataQueryView`.
   - **Privacy invariant:** `SystemLogReadCap` NEVER exposes vault secrets, private key material, `ReadCap` keys, or private user compartment payloads.
3. **Exclusive `TransientOverlayCap` for `Guide`:**
   - The compositor mints a single attenuated **`TransientOverlayCap`** granted **exclusively** to the built-in **`Guide`** (*System Documentation & Interactive Tutorial*) compartment, authorizing non-focus-stealing coach-marks and callouts on `TransientSheetLayer`.
   - Regular user/third-party apps NEVER receive `TransientOverlayCap`; users may revoke or suspend `Guide`'s `TransientOverlayCap` at any time; and `VaultUnlock` + `CapabilityAttenuationCard` always suppress or render strictly above `TransientOverlayCap` overlays to guarantee zero phishing/spoofing risk.

## Invariants & Verification Criteria

1. **Pre-unlock zero disclosure:** While `IdentityService` is `Locked`, the rendered framebuffer contains strictly the blank-space Vault Unlock card—zero compartment titles, zero Persona balances, zero notifications, and zero Audio DSP playback output.
2. **Monotonic attenuation enforcement:** The Attenuation Card NEVER offers a permission bit or ceiling absent from the source `OsCap`; attempting to forge an amplified attenuation request fails closed in `CapabilityTable.Attenuate` (`CapErrorCodes.PermissionEscalation`).
3. **Persona balance omnipresence:** Every UI component rendering a `Persona` identifier binds through a single shared `PersonaBadgeView` primitive that formats `CurrencyIds.FormatEnergyMicroJoules(signedBalance)` consistently.
4. **Negative controls (for `R5-02` & `R5-03`):**
   - Attempting to unlock with an invalid passphrase MUST keep the Gallery unrendered and `IdentityService` strictly `Locked`.
   - Toggling Persona `A` off in Persona Picker MUST immediately set Persona `A` compartments to faded/non-interactive (`0` pointer/keyboard events delivered) and mute their unpinned Audio DSP routes while Persona `B` compartments stay fully interactive.
   - Triggering a creator rate above the system baseline (or `ConfirmAboveMicrounits` payment prompt) while typing in another compartment MUST slide open only the requesting compartment's Notification Drawer + attention glow without stealing a single keystroke, and MUST debit `0 μJ` above baseline until explicitly approved.
   - Closing a remote-content compartment within the initial grace period (`< 5 s`) MUST incur `0 μJ`; leaving a metered compartment unfocused past the idle timeout (`> 3 min`) MUST automatically stop metering and gray out the compartment until refocused.
   - Reusing an already-redeemed or expired offline introduction nonce passphrase MUST fail closed without issuing any `ContactCap` or `CommentCap`.
   - Attempting to place a `TransientSheetLayer` overlay from a compartment lacking `TransientOverlayCap` MUST be rejected with `ERR(PermissionDenied)`; active `VaultUnlock` or `CapabilityAttenuationCard` sheets MUST suppress/occlude any `TransientOverlayCap` overlay.
   - Attempting to modify machine-level settings or hot-swap system/TCB code from a `Persona` lacking the corresponding capability in `MachineAdminCapSet` MUST fail with `ERR(PermissionDenied)`.
   - Clicking **Revoke Membrane** on an active share MUST immediately sever the recipient's `OsCap` across IPC, persistence, payment, and Audio DSP (`ERR(Revoked)`).

## Open Questions

*(All `R5-01 / cap-ux` architectural decisions — centered pre-3D Vault Unlock card, Persona Picker as visibility/input/audio filter, explicit Persona prompt on new compartment creation, `EnergyCredit` μJ–GJ balances on every Persona display, notional automatic content-viewing rate with grace period & unfocused idle gray-out + creator-above-baseline approval + reciprocal compute/storage credit, mandatory Capability Attenuation Card, and offline nonce-passphrase Introductions — were reviewed and accepted by the human architect on 2026-12-09.)*
