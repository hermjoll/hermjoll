---
id: PLAN-HETZNER-FLIP-RELAYS
title: Hetzner Cloud Headless FLIP Relay Fleet Setup
status: Active
date: 2026-12-24
dag_item: R10-01
tags:
  - planning
  - operations
  - network
  - flip
  - nat-traversal
  - relay
  - hetzner
  - deployment
---

# Hetzner Cloud Headless FLIP Relay Fleet Setup

Related: [[The Hermjoll Project]] · [[Specs/Network/ip-protocol|FLIP Transport & §7 NAT Traversal]] · [[Specs/Governance/protocol-versioning-and-reset|Protocol Versioning & Network Epoch]] · [[Specs/HermjollOS/micropayments|Micropayments]] · [[plan_dag|Plan DAG (R8-13, R9-06, R10-01)]]

> **Purpose:** Step-by-step operational blueprint for provisioning and deploying a low-cost, zero-trust fleet of headless **`Hermjoll.FlipRelay`** servers (`R8-13` + `R9-06`) on **Hetzner Cloud**, plus preparing the host for automated GitHub Actions build-and-deploy workflows (**`R10-01`**).

---

## 1. Why Hetzner Cloud? Security Model & Resource Profile

Per [[Specs/Network/ip-protocol|SPEC-NET-IP]] §7 and [[Specs/Governance/protocol-versioning-and-reset|SPEC-GOV-PROTOCOL-RESET]]:

- **Zero plaintext exposure:** Relays forward opaque end-to-end PQ-encrypted `FlipPacket`s (`X25519 + ML-KEM-768` + `ChaCha20-Poly1305`). A relay sees only outer UDP endpoints, `(src_hw_addr, dst_hw_addr)`, `(network_id, network_epoch)`, and packet lengths—never actor payloads, `ReadCap` keys, Persona vaults, or `HJOB` content blocks.
- **Stateless & disposable:** Relays hold **no user state, no disk vaults, and no private user/Steward keys**. Any node can be wiped and reprovisioned in under 2 minutes with zero data loss.
- **Tiny hardware footprint & predictable billing:** `~50–100 MB` RAM and `1–2` shared vCPUs easily handle hundreds of concurrent NAT-traversal sessions and fallback forwarding streams. Hetzner Cloud offers static public IPv4 + `/64` IPv6, generous bandwidth (`1–20 TB/mo` included, `~$1/TB` overage), US + EU regions, free Cloud Firewalls, and a clean API/CLI (`hcloud`).

---

## 2. Recommended Starter Topology

Start with **1 node** for initial internet testing (`~$4–6/month`), then grow to **2–3 nodes** (US West + US East + EU) for low-latency hole-punch signaling and regional fallback:

| Node Name | Hetzner Location | Suggested Instance | Included Traffic | Typical Role |
|---|---|---|---|---|
| `relay-us-west` | **Hillsboro, OR (`hil`)** | `CPX11` *(2 vCPU x86_64, 2 GB RAM, 40 GB NVMe)* | 1 TB/mo *(~\$1/TB extra)* | Primary North America West / Pacific |
| `relay-us-east` | **Ashburn, VA (`ash`)** | `CPX11` *(2 vCPU x86_64, 2 GB RAM, 40 GB NVMe)* | 1 TB/mo *(~\$1/TB extra)* | North America East & transatlantic failover |
| `relay-eu` | **Falkenstein (`fsn1`)** or **Helsinki (`hel1`)** | `CAX11` *(2 vCPU ARM64, 4 GB RAM, 40 GB NVMe)* or `CX22` *(x86_64)* | **20 TB/mo** | Europe primary & high-egress fallback |

- **Estimated cost:** `~$4–6/month` for a single node, or **`~$12–16/month`** for all 3 nodes with static public IPv4 + `/64` IPv6.
- **Architecture note:** `Hermjoll.FlipRelay` publishes as a self-contained single-file .NET 11 binary (`linux-x64` for `CPX11`/`CX22` and `linux-arm64` for `CAX11`), so **no .NET runtime needs to be installed on the Hetzner VMs**.

---

## 3. Step-by-Step Hetzner Cloud Provisioning

### Step 1: Create a Hetzner Cloud Project & SSH Keys

1. Sign in to the [Hetzner Cloud Console](https://console.hetzner.cloud/) and create a dedicated project (e.g., `hermjoll-relays`).
2. Generate two separate Ed25519 SSH keypairs locally on your workstation (**never commit either private key to git**):
   ```bash
   # 1. Your personal admin key (if you don't already have one)
   ssh-keygen -t ed25519 -a 64 -f ~/.ssh/hermjoll_relay_admin -C "hermjoll-relay-admin"

   # 2. A dedicated CI/CD deploy key ONLY for GitHub Actions (no passphrase so Actions can load it from Secrets)
   ssh-keygen -t ed25519 -N "" -f ~/.ssh/hermjoll_relay_ci_deploy -C "hermjoll-relay-github-actions"
   ```
3. In Hetzner Cloud Console → **Security → SSH Keys → Add SSH Key**, upload the **public** key `~/.ssh/hermjoll_relay_admin.pub` as `hermjoll-relay-admin`.
4. *(Optional, for locked-down SSH during CI)* In **Security → API Tokens**, generate a **Read & Write** token (`github-actions-firewall`) if you want `R10-01` to dynamically open and close `TCP 22` only for the GitHub runner's temporary IP.

### Step 2: Create the Shared Hetzner Cloud Firewall (`hermjoll-flip-relay`)

In Hetzner Cloud Console → **Firewalls → Create Firewall**, name it `hermjoll-flip-relay` and add these **Inbound** rules (keep **Outbound** default `Allow All`):

| Direction | Protocol | Port | Source | Purpose |
|---|---|---|---|---|
| **Inbound** | `UDP` | `4318` | `Any IPv4`, `Any IPv6` | Primary FLIP rendezvous, `EndpointObserve`, `PunchCoordinate`, `RelayForward` (`HRLY` v2) |
| **Inbound** | `UDP` | `443` | `Any IPv4`, `Any IPv6` | Alternate UDP port for restrictive hotel/corporate Wi-Fi (`--alt-udp 443`) |
| **Inbound** | `ICMP` | All | `Any IPv4`, `Any IPv6` | Path MTU Discovery (`PMTUD`) — do **not** drop ICMPv6 / fragmentation-needed |
| **Inbound** | `TCP` | `22` | Your static admin IP/CIDR *(or `Any` — see note below)* | SSH admin & CI deploy (key-only, root & password login disabled) |

> **SSH & GitHub Actions note:** GitHub-hosted runners use rotating public IPs. You have two clean choices:
> - **Locked-down (recommended):** Restrict `TCP 22` to your own IP/VPN at rest, and configure the `production-relay` GitHub Environment with the `HCLOUD_TOKEN` secret and `HCLOUD_FIREWALL_ID` variable so `tooling/scripts/deploy-relay-hetzner.sh` temporarily adds `<runner-ip>/32 -> TCP 22` before deploy and unconditionally removes only that rule in its `EXIT` trap (even if `scp`/`ssh` fails).
> - **Simple starter:** Leave `TCP 22` open to `Any` with `PasswordAuthentication no`, `PermitRootLogin no`, `fail2ban`, and the locked-down `hermjoll-deploy` user below. (If `TCP 22` is already open to `0.0.0.0/0` or the runner IP, the deploy script detects it automatically and skips modifying the firewall.)

### Step 3: Provision the VM with `cloud-init`

Create a server in Hetzner Cloud Console (or via `hcloud server create`):
- **Location:** `Hillsboro, OR (hil)` (or `Ashburn (ash)` / `Falkenstein (fsn1)`)
- **Image:** **Debian 13** (or **Ubuntu 24.04 LTS**)
- **Type:** `CPX11` (`linux-x64`) or `CAX11` (`linux-arm64` in EU)
- **Networking:** Public IPv4 + Public IPv6 enabled
- **SSH Key:** `hermjoll-relay-admin`
- **Firewall:** `hermjoll-flip-relay`
- **Cloud config (`User data`):** paste the snippet below after replacing the two `<PASTE_...>` public keys:

```yaml
#cloud-config
package_update: true
package_upgrade: true
packages:
  - unattended-upgrades
  - ca-certificates
  - curl
  - fail2ban

users:
  - name: admin
    groups: [sudo]
    shell: /bin/bash
    sudo: ALL=(ALL) NOPASSWD:ALL
    ssh_authorized_keys:
      - <PASTE_CONTENT_OF_hermjoll_relay_admin.pub>

  - name: hermjoll-deploy
    shell: /bin/bash
    homedir: /home/hermjoll-deploy
    ssh_authorized_keys:
      - <PASTE_CONTENT_OF_hermjoll_relay_ci_deploy.pub>

  - name: hermjoll-relay
    system: true
    shell: /usr/sbin/nologin
    homedir: /var/lib/hermjoll-relay

write_files:
  - path: /etc/sysctl.d/99-hermjoll-relay.conf
    permissions: '0644'
    content: |
      net.core.rmem_max=8388608
      net.core.wmem_max=8388608
      net.core.rmem_default=1048576
      net.core.wmem_default=1048576
      net.ipv4.conf.all.rp_filter=1

  - path: /etc/ssh/sshd_config.d/99-hermjoll-hardening.conf
    permissions: '0644'
    content: |
      PasswordAuthentication no
      KbdInteractiveAuthentication no
      PermitRootLogin no
      AllowUsers admin hermjoll-deploy

  - path: /etc/hermjoll-relay/relay.env
    permissions: '0644'
    content: |
      BIND_ADDRESS=::
      LISTEN_UDP=4318
      ALT_UDP=443
      NETWORK_ID=HMJ1
      NETWORK_EPOCH=1
      HOP_LIMIT=1
      MAX_PEERS=4096
      MAX_PEER_KBPS=2048
      PEER_TTL_SECONDS=120
      METRICS_BIND=127.0.0.1:9108

  - path: /etc/systemd/system/hermjoll-relay.service
    permissions: '0644'
    content: |
      [Unit]
      Description=Hermjoll Zero-Trust FLIP UDP Relay & Rendezvous Server
      After=network-online.target
      Wants=network-online.target

      [Service]
      Type=simple
      User=hermjoll-relay
      Group=hermjoll-relay
      WorkingDirectory=/var/lib/hermjoll-relay
      Environment=DOTNET_BUNDLE_EXTRACT_BASE_DIR=/var/lib/hermjoll-relay/.net
      EnvironmentFile=/etc/hermjoll-relay/relay.env
      ExecStart=/opt/hermjoll-relay/Hermjoll.FlipRelay \
        --bind-address ${BIND_ADDRESS} \
        --listen-udp ${LISTEN_UDP} \
        --alt-udp ${ALT_UDP} \
        --network-id ${NETWORK_ID} \
        --network-epoch ${NETWORK_EPOCH} \
        --hop-limit ${HOP_LIMIT} \
        --max-peers ${MAX_PEERS} \
        --max-peer-kbps ${MAX_PEER_KBPS} \
        --peer-ttl-seconds ${PEER_TTL_SECONDS} \
        --metrics-bind ${METRICS_BIND}
      Restart=always
      RestartSec=2

      # Minimal privilege sandbox
      AmbientCapabilities=CAP_NET_BIND_SERVICE
      CapabilityBoundingSet=CAP_NET_BIND_SERVICE
      NoNewPrivileges=true
      ProtectSystem=strict
      ProtectHome=true
      PrivateTmp=true
      ProtectKernelTunables=true
      ProtectKernelModules=true
      ProtectControlGroups=true
      RestrictAddressFamilies=AF_INET AF_INET6
      ReadWritePaths=/var/lib/hermjoll-relay
      MemoryMax=256M
      TasksMax=64

      [Install]
      WantedBy=multi-user.target

  - path: /usr/local/sbin/hermjoll-relay-install
    permissions: '0755'
    owner: root:root
    content: |
      #!/usr/bin/env bash
      set -euo pipefail
      STAGE_DIR="/var/lib/hermjoll-deploy/staging"
      BIN_NAME="Hermjoll.FlipRelay"
      SHA_FILE="${STAGE_DIR}/${BIN_NAME}.sha256"
      STAGED_BIN="${STAGE_DIR}/${BIN_NAME}"
      TARGET_DIR="/opt/hermjoll-relay"
      TARGET_BIN="${TARGET_DIR}/${BIN_NAME}"
      PREV_BIN="${TARGET_DIR}/${BIN_NAME}.prev"

      if [[ -L "${STAGE_DIR}" || ! -d "${STAGE_DIR}" ]]; then
        echo "ERROR: Invalid staging directory ${STAGE_DIR}" >&2
        exit 1
      fi
      if [[ -L "${STAGED_BIN}" || ! -f "${STAGED_BIN}" || -L "${SHA_FILE}" || ! -f "${SHA_FILE}" ]]; then
        echo "ERROR: Missing or symlinked staged binary or sha256 file in ${STAGE_DIR}" >&2
        exit 1
      fi

      WORK_DIR="$(mktemp -d)"
      chmod 0700 "${WORK_DIR}"
      cleanup_work() {
        rm -rf "${WORK_DIR}"
      }
      trap cleanup_work EXIT

      cp --no-dereference "${STAGED_BIN}" "${WORK_DIR}/${BIN_NAME}"
      cp --no-dereference "${SHA_FILE}" "${WORK_DIR}/${BIN_NAME}.sha256"

      if [[ -L "${WORK_DIR}/${BIN_NAME}" || ! -f "${WORK_DIR}/${BIN_NAME}" \
        || -L "${WORK_DIR}/${BIN_NAME}.sha256" || ! -f "${WORK_DIR}/${BIN_NAME}.sha256" ]]; then
        echo "ERROR: Staged artifact is not a regular file" >&2
        exit 1
      fi

      if [[ "$(wc -l < "${WORK_DIR}/${BIN_NAME}.sha256")" -ne 1 ]] \
        || ! grep -Eq '^[0-9a-fA-F]{64} [ *]Hermjoll\.FlipRelay$' "${WORK_DIR}/${BIN_NAME}.sha256"; then
        echo "ERROR: Invalid sha256 checksum file format" >&2
        exit 1
      fi

      (cd "${WORK_DIR}" && sha256sum -c "${BIN_NAME}.sha256")

      install -o root -g root -m 0755 "${WORK_DIR}/${BIN_NAME}" "${TARGET_BIN}.new"
      if ! runuser -u hermjoll-relay -- env DOTNET_BUNDLE_EXTRACT_BASE_DIR=/var/lib/hermjoll-relay/.net "${TARGET_BIN}.new" --help >/dev/null; then
        rm -f "${TARGET_BIN}.new"
        echo "ERROR: Unprivileged --help check failed for staged binary" >&2
        exit 1
      fi

      if [[ -f "${TARGET_BIN}" ]]; then
        cp -f "${TARGET_BIN}" "${PREV_BIN}"
      fi

      mv -f "${TARGET_BIN}.new" "${TARGET_BIN}"

      systemctl daemon-reload
      systemctl enable hermjoll-relay.service
      systemctl restart hermjoll-relay.service

      for _ in $(seq 1 15); do
        if [[ "$(curl -fsS --max-time 2 http://127.0.0.1:9108/healthz || true)" == "ok" ]]; then
          echo "DEPLOY_OK: hermjoll-relay healthy"
          exit 0
        fi
        sleep 1
      done

      echo "ERROR: Health check failed; rolling back to previous binary" >&2
      if [[ -f "${PREV_BIN}" ]]; then
        mv -f "${PREV_BIN}" "${TARGET_BIN}"
        systemctl restart hermjoll-relay.service || true
      fi
      journalctl -u hermjoll-relay --no-pager -n 40 >&2 || true
      exit 1

  - path: /etc/sudoers.d/hermjoll-deploy
    permissions: '0440'
    owner: root:root
    content: |
      hermjoll-deploy ALL=(root) NOPASSWD: /usr/local/sbin/hermjoll-relay-install

runcmd:
  - sysctl --system
  - mkdir -p /opt/hermjoll-relay /var/lib/hermjoll-relay/.net /var/lib/hermjoll-deploy/staging
  - chown root:root /opt/hermjoll-relay
  - chmod 0755 /opt/hermjoll-relay
  - chown -R hermjoll-relay:hermjoll-relay /var/lib/hermjoll-relay
  - chmod 0750 /var/lib/hermjoll-relay /var/lib/hermjoll-relay/.net
  - chown -R hermjoll-deploy:hermjoll-deploy /var/lib/hermjoll-deploy
  - systemctl enable --now fail2ban
  - systemctl daemon-reload
  - systemctl reload ssh || systemctl reload sshd
```

> **Dual-stack note:** Passing `--bind-address ::` (`BIND_ADDRESS=::`) activates dual-mode IPv4+IPv6 on `Hermjoll.FlipRelay`'s UDP sockets automatically (`FlipRelayServer.BindUdpSocket`), so one service instance serves both `A` and `AAAA` clients.

### Step 4: Configure DNS Records & Capture SSH Host Key

1. Point dedicated `A` (IPv4) and `AAAA` (IPv6) records at each VM's public addresses from the Hetzner Console:
   ```text
   relay-us-w.hermjoll.example   A     <hillsboro-ipv4>
   relay-us-w.hermjoll.example   AAAA  <hillsboro-ipv6>
   relay-us-e.hermjoll.example   A     <ashburn-ipv4>
   relay-us-e.hermjoll.example   AAAA  <ashburn-ipv6>
   relay-eu.hermjoll.example     A     <falkenstein-ipv4>
   relay-eu.hermjoll.example     AAAA  <falkenstein-ipv6>
   ```
   > **Hetzner IPv6 tip:** The Hetzner Console displays the `/64` subnet prefix (ending in `::/64`), whereas the VM's actual network interface address ends in **`::1`** (verify on the VM via `ip -6 addr show scope global`). Make sure your `AAAA` record points to `...::1`, not `...::`!
2. Verify SSH access and record the server's pinned SSH host key (for GitHub Actions `known_hosts` verification — prevents MITM during CI deploys):
   ```bash
   ssh -i ~/.ssh/hermjoll_relay_admin admin@relay-us-w.hermjoll.example "cloud-init status --wait"
   ssh-keyscan -t ed25519 relay-us-w.hermjoll.example
   ```

### Step 5: Optional Manual First Deploy (or Run `R10-01` Workflow)

To test manually from your dev workstation before enabling the `R10-01` GitHub Actions workflow:

```bash
# Publish self-contained single-file binary (use linux-arm64 for Hetzner CAX11)
dotnet publish os/relay/Hermjoll.FlipRelay/Hermjoll.FlipRelay.csproj \
  -c Release -r linux-x64 --self-contained true \
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
  -o ./artifacts/relay-linux-x64

# Generate checksum, upload, and run atomic install + /healthz check
(cd ./artifacts/relay-linux-x64 && sha256sum Hermjoll.FlipRelay > Hermjoll.FlipRelay.sha256)
scp -i ~/.ssh/hermjoll_relay_ci_deploy \
  ./artifacts/relay-linux-x64/Hermjoll.FlipRelay \
  ./artifacts/relay-linux-x64/Hermjoll.FlipRelay.sha256 \
  hermjoll-deploy@relay-us-w.hermjoll.example:/var/lib/hermjoll-deploy/staging/

ssh -i ~/.ssh/hermjoll_relay_ci_deploy \
  hermjoll-deploy@relay-us-w.hermjoll.example \
  "sudo /usr/local/sbin/hermjoll-relay-install"
```

### Step 6: Verify Health, Metrics & Connect `Hermjoll.NativeDesktop`

1. Inspect live `/healthz` and Prometheus `/metrics` strictly over an SSH tunnel (never expose port `9108` publicly; `Hermjoll.FlipRelay` enforces loopback-only binding fail-closed):
   ```bash
   ssh -i ~/.ssh/hermjoll_relay_admin -L 9108:127.0.0.1:9108 -N admin@relay-us-w.hermjoll.example
   # In another terminal:
   curl http://127.0.0.1:9108/healthz
   curl http://127.0.0.1:9108/metrics
   ```
2. Launch two `Hermjoll.NativeDesktop` machines from anywhere on the Internet (behind separate NATs) pointing at your relay(s):
   ```bash
   dotnet run --no-build -c Release --project os/desktop/Hermjoll.NativeDesktop/Hermjoll.NativeDesktop.csproj -- \
     --boot-image ./hermjoll-os.hnbi \
     --trust-anchor ./hermjoll-os.trust \
     --disk-image ./node1.hdsk \
     --relay relay-us-w.hermjoll.example:4318
   ```
   *(Pass multiple `--relay <host:port>` flags for automatic multi-relay failover, or `--relay relay-us-w.hermjoll.example:443` on networks blocking UDP `4318`.)*

---

## 4. GitHub Actions CI/CD Secrets & Variables Contract (`R10-01`)

The automated build, verification, packaging, and Hetzner deployment workflow lives in:

- **Workflow:** `.github/workflows/deploy-relay.yml` (**`Deploy FLIP Relay (Hetzner Cloud)`**)
- **Deploy script:** `tooling/scripts/deploy-relay-hetzner.sh`
- **Offline verification & negative-control test suite:** `tooling/scripts/test-deploy-relay-hetzner.py`

### Triggers & Manual Inputs

| Trigger / Input | Type / Pattern | Default | Behavior |
|---|---|---|---|
| **Tag push** | `relay-v*` | — | Runs `build-and-package`, then deploys to all hosts in `RELAY_HOSTS_JSON` via `production-relay`. |
| **`workflow_dispatch` → `target_host`** | `string` | `""` | Optional relay `name` or `host` from `RELAY_HOSTS_JSON`. Empty deploys all configured hosts sequentially. |
| **`workflow_dispatch` → `dry_run`** | `boolean` | `false` | Runs unit tests, deploy-script self-tests, `linux-x64` + `linux-arm64` single-file publish, and loopback `/healthz` + `/metrics` smoke test without running `deploy-hetzner`. |
| **`workflow_dispatch` → `skip_firewall_pinhole`** | `boolean` | `false` | Skips the ephemeral Hetzner Cloud Firewall `TCP/22` pinhole even when `HCLOUD_TOKEN` and `HCLOUD_FIREWALL_ID` are configured. |

### `production-relay` Environment Secrets & Variables

Create a GitHub Environment named **`production-relay`** (Settings → Environments → New environment; optionally require manual reviewer approval) with:

| Kind | Name | Value |
|---|---|---|
| **Secret** | `RELAY_SSH_PRIVATE_KEY` | Contents of `~/.ssh/hermjoll_relay_ci_deploy` (dedicated deploy-only Ed25519 private key) |
| **Secret** | `RELAY_HOSTS_JSON` | JSON array of target nodes (see schema below) |
| **Secret** | `RELAY_SSH_KNOWN_HOSTS` | Output of `ssh-keyscan -t ed25519 <host>` for each target relay (strict `StrictHostKeyChecking=yes` verification) |
| **Secret** *(optional)* | `HCLOUD_TOKEN` | Hetzner Cloud API token for ephemeral `TCP 22` firewall pinhole during deploy |
| **Variable** *(optional)* | `HCLOUD_FIREWALL_ID` | Numeric Hetzner Cloud Firewall ID of `hermjoll-flip-relay` |

### `RELAY_HOSTS_JSON` Entry Schema

```json
[
  {
    "name": "relay-us-west",
    "host": "relay-us-w.hermjoll.example",
    "port": 22,
    "user": "hermjoll-deploy",
    "rid": "linux-x64",
    "address_family": "ipv4"
  }
]
```

| Field | Required | Default | Allowed Values / Notes |
|---|---|---|---|
| `name` | Yes | — | Logical node label matching `^[A-Za-z0-9._-]{1,64}$` (cannot start with `-`). Usable with `target_host`. |
| `host` | Yes | — | DNS hostname, IPv4, or IPv6 literal (strictly validated; no whitespace or shell metacharacters). Usable with `target_host`. |
| `port` | No | `22` | Integer in `1..65535`. |
| `user` | No | `"hermjoll-deploy"` | POSIX username matching `^[a-z_][a-z0-9_-]{0,31}$`. |
| `rid` | No | `"linux-x64"` | `"linux-x64"` (`CPX11`/`CX22`) or `"linux-arm64"` (`CAX11`). |
| `address_family` | No | `"ipv4"` | `"ipv4"` (`ssh -4`/`scp -4`, recommended default so GitHub IPv4 runners and IPv4 firewall pinholes never stall on IPv6), `"ipv6"` (`-6`), or `"any"`. |

### Operational & Safety Guarantees

- **Non-canceling concurrency:** Concurrency group `deploy-relay-production` sets `cancel-in-progress: false` so an in-flight binary swap is never interrupted mid-deployment.
- **Pre-flight fail-closed checks:** `deploy-relay-hetzner.sh` validates all secrets, host entries, and local `sha256sum -c Hermjoll.FlipRelay.sha256` checksums before contacting the Hetzner API or initiating SSH.
- **Atomic rolling rollout:** Hosts are updated sequentially. Each host runs `sudo -n /usr/local/sbin/hermjoll-relay-install` and must emit `DEPLOY_OK` with exit status `0`, after which `/var/lib/hermjoll-deploy/staging/` is cleaned up. If any host fails health checks, it automatically rolls back to `Hermjoll.FlipRelay.prev` and the workflow aborts before touching remaining hosts.
- **Safe ephemeral firewall pinhole:** When enabled and `TCP/22` does not already cover the runner IPv4, the script appends a uniquely tagged rule (`gh-deploy-relay-<run_id>`) for `<runner-ip>/32`, then on `EXIT` re-fetches current rules (preserving concurrent manual edits) and removes only its own tagged rule alongside wiping the temporary `0700` SSH key directory.

---

## 5. Anti-Abuse, Epoch Resets & Future Metering

- **Amplification & flood protection (`SPEC-NET-IP` §7.3 & `SPEC-GOV-PROTOCOL-RESET`):**
  - Stateless `HandshakeCookie` on unknown UDP sources (zero session allocation before return-routability proof).
  - Strict `hop_limit == 1` enforcement (drops `hop_limit == 0` immediately to prevent relay loops).
  - Strict `network_id` (`HMJ1`) and `network_epoch` (`1`) enforcement on `"HRLY"` v2 frames with `O(1)` rate-limited 20-byte `EpochMismatchAdvisory` responses and zero cross-epoch byte forwarding.
  - Per-`HwAddr` token-bucket rate limits (`--max-peer-kbps`) so no single client can exhaust monthly egress.
- **Coordinated Network Epoch Bump (`SPEC-GOV-PROTOCOL-RESET` §3.2):**
  - To migrate a relay after a `3-of-5` Steward-signed `"HESN"` `EpochSunsetNotice`, edit `NETWORK_EPOCH=2` in `/etc/hermjoll-relay/relay.env` and run `sudo systemctl restart hermjoll-relay`.
- **Future micropayment evolution:** Once WAN `EnergyCredit` (`μJ`) vouchers are enabled on public relays, Domain-operated or community Hetzner relays can optionally advertise signed `PriceQuote(BandwidthBlock)` offers to offset hosting costs automatically while continuing zero-fee peering inside shared `Domain`s.
