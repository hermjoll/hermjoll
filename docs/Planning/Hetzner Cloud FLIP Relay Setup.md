---
id: PLAN-HETZNER-FLIP-RELAYS
title: Hetzner Cloud Headless FLIP Relay Fleet Setup
status: Draft
date: 2026-12-19
dag_item: R8-13
tags:
  - planning
  - operations
  - network
  - flip
  - nat-traversal
  - relay
  - hetzner
---

# Hetzner Cloud Headless FLIP Relay Fleet Setup

Related: [[The Hermjoll Project]] · [[Specs/Network/ip-protocol|FLIP Transport & §7 NAT Traversal]] · [[Specs/HermjollOS/micropayments|Micropayments]] · [[plan_dag|Plan DAG (R8-13)]]

> **Purpose:** Operational blueprint for deploying a small, low-cost, zero-trust fleet of headless **Hermjoll FLIP Relay / Seed Servers** on **Hetzner Cloud** once **`R8-13`** ships, enabling HermjollOS machines behind consumer IPv4 NATs, CGNAT, or restrictive firewalls across the Internet to discover each other, hole-punch direct UDP paths, and fall back to end-to-end PQ-encrypted relaying.

---

## 1. Security Model & Resource Profile

Per [[Specs/Network/ip-protocol|SPEC-NET-IP]] §7:

- **Zero plaintext exposure:** Relays forward opaque end-to-end PQ-encrypted `FlipPacket`s (`X25519 + ML-KEM-768` + `ChaCha20-Poly1305`). A relay sees only outer UDP endpoints, `(src_node_id, dst_node_id)`, and packet lengths—never actor payloads, `ReadCap` keys, Persona vaults, or content blocks.
- **Stateless & disposable:** Relays hold **no user state, no disk vaults, and no trusted credentials** (only an ephemeral or per-relay `NodeId` keypair for its own authenticated control channel). Any node can be wiped and reprovisioned in under 2 minutes with zero data loss.
- **Tiny hardware footprint:** `~50–100 MB` RAM and `1–2` shared vCPUs easily handle hundreds of concurrent NAT-traversal sessions and fallback forwarding streams.

---

## 2. Recommended Multi-Region Starter Topology

Start with **2 nodes** (1 North America + 1 Europe) or **3 nodes** (US West + US East + EU) for low-latency hole-punch signaling and regional fallback:

| Node Name | Hetzner Location | Suggested Instance | Included Traffic | Typical Role |
|---|---|---|---|---|
| `relay-us-west` | **Hillsboro, OR (`hil`)** | `CPX11` *(2 vCPU x86, 2 GB RAM, 40 GB NVMe)* | 1 TB/mo *(~\$1/TB extra)* | Primary North America West / Pacific |
| `relay-us-east` | **Ashburn, VA (`ash`)** | `CPX11` *(2 vCPU x86, 2 GB RAM, 40 GB NVMe)* | 1 TB/mo *(~\$1/TB extra)* | North America East & transatlantic failover |
| `relay-eu` | **Falkenstein (`fsn1`)** or **Helsinki (`hel1`)** | `CAX11` *(2 vCPU ARM64, 4 GB RAM, 40 GB NVMe)* or `CX22` *(x86)* | **20 TB/mo** | Europe primary & high-egress fallback |

- **Estimated cost:** ~\$4–6/month per VM (~**\$12–16/month** for all 3 nodes with static public IPv4 + `/64` IPv6).
- **Architecture note:** Building `Hermjoll.FlipRelay` (`R8-13`) as self-contained .NET 11 (`linux-x64` and `linux-arm64`) lets you mix `CAX11` (ARM64) in EU and `CPX11` (x86_64) in US cleanly.

---

## 3. DNS & Client Bootstrap Configuration

Assign dedicated `A` (IPv4) and `AAAA` (IPv6) records for each relay so endpoints can be rotated without updating client configs:

```text
relay-us-w.hermjoll.example   A     <hillsboro-ipv4>
relay-us-w.hermjoll.example   AAAA  <hillsboro-ipv6>
relay-us-e.hermjoll.example   A     <ashburn-ipv4>
relay-us-e.hermjoll.example   AAAA  <ashburn-ipv6>
relay-eu.hermjoll.example     A     <falkenstein-ipv4>
relay-eu.hermjoll.example     AAAA  <falkenstein-ipv6>
```

Clients (`Hermjoll.NativeDesktop`, post-`R8-13`) connect with repeatable `--relay` flags:

```bash
dotnet run --no-build -c Release --project os/desktop/Hermjoll.NativeDesktop/Hermjoll.NativeDesktop.csproj -- \
  --disk-image ./node1.hdsk \
  --relay relay-us-w.hermjoll.example:4318 \
  --relay relay-eu.hermjoll.example:4318
```

- Clients maintain lightweight authenticated keepalives (`25 s` interval) to their lowest-RTT relays, discover reflexive `(ip, port)` via `EndpointObserve`, attempt direct UDP hole-punching via `PunchCoordinate`, and fall back seamlessly to `RelayForward` only when symmetric CGNAT/firewalls block direct UDP.

---

## 4. Hetzner Cloud Firewall Rules

Attach a single shared **Hetzner Cloud Firewall** (`hermjoll-flip-relay`) to all relay VMs with strict inbound filtering:

| Direction | Protocol | Port | Source | Purpose |
|---|---|---|---|---|
| **Inbound** | `UDP` | `4318` | `Any IPv4 / Any IPv6` | Primary FLIP rendezvous, `EndpointObserve`, `PunchCoordinate`, `RelayForward` |
| **Inbound** | `UDP` | `443` | `Any IPv4 / Any IPv6` | Secondary UDP port for restrictive hotel/corporate Wi-Fi |
| **Inbound** *(optional)* | `TCP` | `443` | `Any IPv4 / Any IPv6` | Future TLS-framed fallback when all outbound UDP is blocked (`SPEC-NET-IP` §7.3) |
| **Inbound** | `TCP` | `22` | `<Admin Static IP / VPN CIDR>` | SSH administration (key-only, password auth disabled) |
| **Inbound** | `ICMP` | All | `Any IPv4 / Any IPv6` | Path MTU Discovery (`PMTUD`) — do **not** drop ICMPv6 / fragmentation-needed |
| **Outbound** | `Any` | All | `Any` | Replies, reflexive probes, and OS security updates |

---

## 5. Server Provisioning (`cloud-init` + `systemd`)

### 5.1 Base Image & `cloud-init`

Provision minimal **Debian 13** (or **Ubuntu 24.04 LTS**) VMs with SSH-key-only login, unattended security upgrades, a dedicated unprivileged `hermjoll-relay` user, and enlarged kernel UDP socket buffers (for bursty `64 KiB` `HJOB` relayed frames):

```yaml
#cloud-config
package_update: true
package_upgrade: true
packages:
  - unattended-upgrades
  - ca-certificates

users:
  - name: hermjoll-relay
    system: true
    shell: /usr/sbin/nologin
    home: /var/lib/hermjoll-relay

write_files:
  - path: /etc/sysctl.d/99-hermjoll-relay.conf
    content: |
      net.core.rmem_max=8388608
      net.core.wmem_max=8388608
      net.core.rmem_default=1048576
      net.core.wmem_default=1048576
      net.ipv4.conf.all.rp_filter=1

runcmd:
  - sysctl --system
  - sed -i 's/^#\?PasswordAuthentication.*/PasswordAuthentication no/' /etc/ssh/sshd_config
  - sed -i 's/^#\?PermitRootLogin.*/PermitRootLogin no/' /etc/ssh/sshd_config
  - systemctl reload ssh || systemctl reload sshd
  - mkdir -p /opt/hermjoll-relay /var/lib/hermjoll-relay
  - chown -R hermjoll-relay:hermjoll-relay /opt/hermjoll-relay /var/lib/hermjoll-relay
```

### 5.2 Hardened `systemd` Unit (`/etc/systemd/system/hermjoll-relay.service`)

Template for the `R8-13` self-contained `Hermjoll.FlipRelay` executable:

```ini
[Unit]
Description=Hermjoll Zero-Trust FLIP UDP Relay & Rendezvous Server
After=network-online.target
Wants=network-online.target

[Service]
Type=simple
User=hermjoll-relay
Group=hermjoll-relay
WorkingDirectory=/var/lib/hermjoll-relay
ExecStart=/opt/hermjoll-relay/Hermjoll.FlipRelay \
  --listen-udp 4318 \
  --alt-udp 443 \
  --hop-limit 1 \
  --max-peers 4096 \
  --max-peer-kbps 2048 \
  --metrics-bind 127.0.0.1:9108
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
```

Enable and verify:

```bash
sudo systemctl daemon-reload
sudo systemctl enable --now hermjoll-relay
sudo journalctl -u hermjoll-relay -f
```

---

## 6. Anti-Abuse, Observability & Future Metering

- **Amplification & flood protection (`SPEC-NET-IP` §7.3):**
  - Stateless `HandshakeCookie` on unknown UDP sources (zero session allocation before return-routability proof).
  - Strict `hop_limit == 1` enforcement (drop `hop_limit == 0` immediately to prevent relay loops).
  - Per-`NodeId` and per-`/24` (IPv4) / `/56` (IPv6) token-bucket rate limits (`--max-peer-kbps`) so no single client can exhaust monthly egress.
- **Lightweight observability:** Bind metrics strictly to `127.0.0.1:9108` (inspect via SSH tunnel `ssh -L 9108:127.0.0.1:9108 ...`), tracking active peer sessions, `EndpointObserve` / `PunchCoordinate` rate, relayed Mbps, dropped `hop_limit == 0` packets, and rate-limited drops.
- **Future micropayment evolution:** Once `R4-04`/`R7-06` `EnergyCredit` (`μJ`) vouchers are wired into WAN relays, Domain-operated or community Hetzner relays can optionally advertise signed `PriceQuote(BandwidthBlock)` offers to offset hosting costs automatically while continuing zero-fee peering inside shared `Domain`s.
