#!/usr/bin/env bash
set -euo pipefail
set +x

# Fail-closed rolling deployment script for headless Hermjoll.FlipRelay on Hetzner Cloud.
# All secrets, tokens, and target metadata are read from environment variables only
# (never passed on process command lines, never logged, and never traced with set -x).

umask 077

TMP_DIR=""
PINHOLE_MARKER=""

close_firewall_pinhole() {
  if [[ -z "${PINHOLE_MARKER}" || ! -f "${PINHOLE_MARKER}" ]]; then
    return 0
  fi

  local py_rc=0
  python3 - "${PINHOLE_MARKER}" <<'PY' || py_rc=$?
import ipaddress
import json
import os
import re
import sys
import urllib.error
import urllib.parse
import urllib.request

TEST_API_BASE_RE = re.compile(r"^http://127\.0\.0\.1:[0-9]{1,5}(?:/[A-Za-z0-9._/-]*)?$")


def validate_test_api_base(raw: str) -> str:
    if not TEST_API_BASE_RE.fullmatch(raw):
        raise SystemExit("ERROR: Invalid HERMJOLL_TEST_HCLOUD_API_BASE during cleanup.")
    try:
        parsed = urllib.parse.urlparse(raw)
        port = parsed.port
    except ValueError:
        raise SystemExit("ERROR: Invalid HERMJOLL_TEST_HCLOUD_API_BASE port during cleanup.") from None
    if (
        parsed.scheme != "http"
        or parsed.hostname != "127.0.0.1"
        or port is None
        or not (1 <= port <= 65535)
        or parsed.netloc != f"127.0.0.1:{port}"
        or parsed.username is not None
        or parsed.password is not None
        or parsed.query
        or parsed.fragment
        or parsed.params
    ):
        raise SystemExit("ERROR: Invalid HERMJOLL_TEST_HCLOUD_API_BASE during cleanup.")
    return raw.rstrip("/")


def normalize_rule_for_set_rules(rule: dict) -> dict:
    direction = rule.get("direction")
    protocol = rule.get("protocol")
    out = {
        "direction": direction,
        "protocol": protocol,
    }
    if direction == "in":
        out["source_ips"] = list(rule.get("source_ips") or [])
    elif direction == "out":
        out["destination_ips"] = list(rule.get("destination_ips") or [])
    if protocol in ("tcp", "udp") and rule.get("port") is not None:
        out["port"] = str(rule["port"])
    if rule.get("description") is not None:
        out["description"] = str(rule["description"])
    return out


marker_path = sys.argv[1]
with open(marker_path, "r", encoding="utf-8") as fh:
    state = json.load(fh)

fw_id = str(state["firewall_id"])
runner_ip = str(ipaddress.IPv4Address(state["runner_ip"]))
tag = str(state["tag"])
token = os.environ.get("HCLOUD_TOKEN", "").strip()
if not token:
    raise SystemExit("ERROR: HCLOUD_TOKEN missing during firewall pinhole cleanup.")

test_api_base = os.environ.get("HERMJOLL_TEST_HCLOUD_API_BASE", "").strip()
if test_api_base:
    api_base = validate_test_api_base(test_api_base)
else:
    api_base = "https://api.hetzner.cloud/v1"


def hcloud_request(method: str, path: str, payload=None):
    url = f"{api_base}{path}"
    data = None
    headers = {
        "Authorization": f"Bearer {token}",
        "Accept": "application/json",
    }
    if payload is not None:
        data = json.dumps(payload).encode("utf-8")
        headers["Content-Type"] = "application/json"
    req = urllib.request.Request(url, data=data, headers=headers, method=method)
    try:
        with urllib.request.urlopen(req, timeout=20) as resp:
            status = resp.getcode()
            body = resp.read().decode("utf-8")
            if status < 200 or status >= 300:
                raise SystemExit(f"ERROR: Hetzner API {method} {path} returned HTTP {status}.")
            return json.loads(body) if body.strip() else {}
    except urllib.error.HTTPError as exc:
        raise SystemExit(f"ERROR: Hetzner API {method} {path} failed with HTTP {exc.code}.") from None
    except urllib.error.URLError as exc:
        raise SystemExit(f"ERROR: Hetzner API {method} {path} network error: {exc.reason}.") from None


current = hcloud_request("GET", f"/firewalls/{fw_id}")
firewall = current.get("firewall")
if not isinstance(firewall, dict) or not isinstance(firewall.get("rules"), list):
    raise SystemExit("ERROR: Unexpected Hetzner API response while fetching firewall rules for cleanup.")

rules = firewall["rules"]
expected_source = [f"{runner_ip}/32"]


def is_our_pinhole(rule) -> bool:
    if not isinstance(rule, dict):
        return False
    return (
        rule.get("direction") == "in"
        and rule.get("protocol") == "tcp"
        and str(rule.get("port")) == "22"
        and rule.get("source_ips") == expected_source
        and rule.get("description") == tag
    )


cleaned = [normalize_rule_for_set_rules(rule) for rule in rules if not is_our_pinhole(rule)]
removed = len(rules) - len(cleaned)
if removed > 0:
    res = hcloud_request("POST", f"/firewalls/{fw_id}/actions/set_rules", {"rules": cleaned})
    for action in res.get("actions") or []:
        if isinstance(action, dict) and action.get("status") == "error":
            raise SystemExit("ERROR: Hetzner firewall set_rules action reported error during cleanup.")
    print(f"Removed ephemeral Hetzner firewall pinhole from firewall {fw_id} (tag={tag}, removed={removed}).")
else:
    print(f"Ephemeral Hetzner firewall pinhole already absent from firewall {fw_id} (tag={tag}).")
PY

  if [[ ${py_rc} -ne 0 ]]; then
    return "${py_rc}"
  fi

  rm -f "${PINHOLE_MARKER}"
}

cleanup() {
  local rc=$?
  trap - EXIT
  trap '' INT TERM

  if [[ -n "${PINHOLE_MARKER}" && -f "${PINHOLE_MARKER}" ]]; then
    if ! close_firewall_pinhole; then
      echo "ERROR: Failed to remove ephemeral Hetzner Cloud Firewall pinhole!" >&2
      if [[ ${rc} -eq 0 ]]; then
        rc=1
      fi
    fi
  fi

  if [[ -n "${TMP_DIR}" && -d "${TMP_DIR}" ]]; then
    rm -rf "${TMP_DIR}"
  fi

  exit "${rc}"
}

trap 'exit 130' INT
trap 'exit 143' TERM
trap cleanup EXIT

TMP_DIR="$(mktemp -d)"
chmod 700 "${TMP_DIR}"

SSH_KEY_FILE="${TMP_DIR}/id_ed25519"
KNOWN_HOSTS_FILE="${TMP_DIR}/known_hosts"
HOSTS_TSV="${TMP_DIR}/hosts.tsv"
RIDS_FILE="${TMP_DIR}/rids.txt"
PINHOLE_MARKER="${TMP_DIR}/pinhole_active"
PINHOLE_CONFIG="${TMP_DIR}/pinhole_config.json"

# Phase 1: Fail-closed validation of all inputs, secrets, host specs, and artifact presence.
python3 - "${SSH_KEY_FILE}" "${KNOWN_HOSTS_FILE}" "${HOSTS_TSV}" "${RIDS_FILE}" "${PINHOLE_CONFIG}" <<'PY'
import ipaddress
import json
import os
import re
import secrets
import sys
import urllib.parse

ssh_key_path, known_hosts_path, hosts_tsv_path, rids_path, pinhole_cfg_path = sys.argv[1:6]
TEST_API_BASE_RE = re.compile(r"^http://127\.0\.0\.1:[0-9]{1,5}(?:/[A-Za-z0-9._/-]*)?$")


def fail(msg: str) -> None:
    print(f"ERROR: {msg}", file=sys.stderr)
    raise SystemExit(1)


def write_secret_file(path: str, content: str) -> None:
    content = content.replace("\r\n", "\n").replace("\r", "\n")
    if not content.endswith("\n"):
        content += "\n"
    fd = os.open(path, os.O_WRONLY | os.O_CREAT | os.O_TRUNC, 0o600)
    try:
        with os.fdopen(fd, "w", encoding="utf-8") as fh:
            fh.write(content)
    except Exception:
        try:
            os.close(fd)
        except OSError:
            pass
        raise
    os.chmod(path, 0o600)


artifacts_dir = os.environ.get("ARTIFACTS_DIR", "").strip()
if not artifacts_dir:
    fail("ARTIFACTS_DIR must be set and non-empty.")
if not os.path.isdir(artifacts_dir):
    fail(f"ARTIFACTS_DIR does not exist or is not a directory: {artifacts_dir}")

ssh_private_key = os.environ.get("RELAY_SSH_PRIVATE_KEY", "")
if not ssh_private_key.strip():
    fail("RELAY_SSH_PRIVATE_KEY must be set and non-empty.")

ssh_known_hosts = os.environ.get("RELAY_SSH_KNOWN_HOSTS", "")
known_host_lines = [
    line for line in ssh_known_hosts.splitlines() if line.strip() and not line.lstrip().startswith("#")
]
if not known_host_lines:
    fail("RELAY_SSH_KNOWN_HOSTS must be set and contain at least one host key entry.")

raw_hosts_json = os.environ.get("RELAY_HOSTS_JSON", "").strip()
if not raw_hosts_json:
    fail("RELAY_HOSTS_JSON must be set and non-empty.")

# Validate optional test API base override unconditionally (fail closed on SSRF/exfiltration attempts).
test_api_base = os.environ.get("HERMJOLL_TEST_HCLOUD_API_BASE", "").strip()
if test_api_base:
    if not TEST_API_BASE_RE.fullmatch(test_api_base):
        fail("HERMJOLL_TEST_HCLOUD_API_BASE must strictly be an http://127.0.0.1:<port> loopback URL.")
    try:
        parsed = urllib.parse.urlparse(test_api_base)
        port = parsed.port
    except ValueError:
        fail("HERMJOLL_TEST_HCLOUD_API_BASE contains an invalid port.")
    if (
        parsed.scheme != "http"
        or parsed.hostname != "127.0.0.1"
        or port is None
        or not (1 <= port <= 65535)
        or parsed.netloc != f"127.0.0.1:{port}"
        or parsed.username is not None
        or parsed.password is not None
        or parsed.query
        or parsed.fragment
        or parsed.params
    ):
        fail("HERMJOLL_TEST_HCLOUD_API_BASE must strictly be an http://127.0.0.1:<port> loopback URL.")
    test_api_base = test_api_base.rstrip("/")

# Validate optional HCLOUD_FIREWALL_ID unconditionally when non-empty.
hcloud_firewall_id = os.environ.get("HCLOUD_FIREWALL_ID", "").strip()
if hcloud_firewall_id and not re.fullmatch(r"[0-9]+", hcloud_firewall_id):
    fail("HCLOUD_FIREWALL_ID must contain digits only.")

hcloud_token = os.environ.get("HCLOUD_TOKEN", "").strip()
skip_pinhole_raw = os.environ.get("SKIP_FIREWALL_PINHOLE", "").strip().lower()
if skip_pinhole_raw not in ("", "true", "false"):
    fail("SKIP_FIREWALL_PINHOLE must be 'true', 'false', or empty.")
skip_pinhole = skip_pinhole_raw == "true"

run_id_tag = os.environ.get("GITHUB_RUN_ID_TAG", "").strip()
if run_id_tag:
    if not re.fullmatch(r"[A-Za-z0-9._-]{1,40}", run_id_tag):
        fail("GITHUB_RUN_ID_TAG contains invalid characters.")
else:
    run_id_tag = f"local-{os.getpid()}-{secrets.token_hex(4)}"

target_host = os.environ.get("TARGET_HOST", "").strip()
if target_host:
    if target_host.startswith("-") or not re.fullmatch(r"[A-Za-z0-9._:-]{1,253}", target_host):
        fail("TARGET_HOST contains invalid characters or starts with '-'.")

try:
    hosts_raw = json.loads(raw_hosts_json)
except json.JSONDecodeError as exc:
    fail(f"RELAY_HOSTS_JSON is not valid JSON: {exc.msg}.")

if not isinstance(hosts_raw, list) or len(hosts_raw) == 0:
    fail("RELAY_HOSTS_JSON must be a non-empty JSON array of host objects.")

NAME_RE = re.compile(r"[A-Za-z0-9._-]{1,64}")
DNS_RE = re.compile(
    r"[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?(?:\.[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?)*"
)
USER_RE = re.compile(r"[a-z_][a-z0-9_-]{0,31}")
VALID_RIDS = {"linux-x64", "linux-arm64"}
VALID_FAMILIES = {"ipv4", "ipv6", "any"}
SHA_LINE_RE = re.compile(r"[0-9a-fA-F]{64} [ *]Hermjoll\.FlipRelay")

validated_hosts = []
for idx, entry in enumerate(hosts_raw):
    if not isinstance(entry, dict):
        fail(f"RELAY_HOSTS_JSON[{idx}] must be a JSON object.")

    name = entry.get("name")
    if not isinstance(name, str) or not NAME_RE.fullmatch(name) or name.startswith("-"):
        fail(f"RELAY_HOSTS_JSON[{idx}].name is invalid.")

    host = entry.get("host")
    if (
        not isinstance(host, str)
        or not (1 <= len(host) <= 253)
        or host.startswith("-")
        or any(ch.isspace() for ch in host)
        or "%" in host
    ):
        fail(f"RELAY_HOSTS_JSON[{idx}].host is invalid.")

    ip_version = None
    try:
        ip_obj = ipaddress.ip_address(host)
        ip_version = ip_obj.version
    except ValueError:
        if not DNS_RE.fullmatch(host):
            fail(f"RELAY_HOSTS_JSON[{idx}].host is not a valid hostname or IP address.")

    port = entry.get("port", 22)
    if not isinstance(port, int) or isinstance(port, bool) or not (1 <= port <= 65535):
        fail(f"RELAY_HOSTS_JSON[{idx}].port must be an integer in 1..65535.")

    user = entry.get("user", "hermjoll-deploy")
    if not isinstance(user, str) or not USER_RE.fullmatch(user):
        fail(f"RELAY_HOSTS_JSON[{idx}].user is invalid.")

    rid = entry.get("rid", "linux-x64")
    if not isinstance(rid, str) or rid not in VALID_RIDS:
        fail(f"RELAY_HOSTS_JSON[{idx}].rid must be one of {sorted(VALID_RIDS)}.")

    address_family = entry.get("address_family", "ipv4")
    if not isinstance(address_family, str) or address_family not in VALID_FAMILIES:
        fail(f"RELAY_HOSTS_JSON[{idx}].address_family must be one of {sorted(VALID_FAMILIES)}.")

    if ip_version == 6 and address_family == "ipv4":
        fail(
            f"RELAY_HOSTS_JSON[{idx}] ({name}) specifies IPv6 literal host with address_family='ipv4'; "
            "set address_family to 'ipv6' or 'any'."
        )
    if ip_version == 4 and address_family == "ipv6":
        fail(
            f"RELAY_HOSTS_JSON[{idx}] ({name}) specifies IPv4 literal host with address_family='ipv6'; "
            "set address_family to 'ipv4' or 'any'."
        )

    validated_hosts.append(
        {
            "name": name,
            "host": host,
            "port": port,
            "user": user,
            "rid": rid,
            "address_family": address_family,
            "is_ipv6": 1 if ip_version == 6 else 0,
        }
    )

if target_host:
    selected = [h for h in validated_hosts if h["name"] == target_host or h["host"] == target_host]
    if not selected:
        available = ", ".join(h["name"] for h in validated_hosts)
        fail(f"TARGET_HOST '{target_host}' matched 0 configured relay hosts (available: {available}).")
else:
    selected = validated_hosts

selected_rids = sorted({h["rid"] for h in selected})
for rid in selected_rids:
    rid_dir = os.path.join(artifacts_dir, rid)
    bin_path = os.path.join(rid_dir, "Hermjoll.FlipRelay")
    sha_path = os.path.join(rid_dir, "Hermjoll.FlipRelay.sha256")
    if not os.path.isfile(bin_path) or os.path.getsize(bin_path) == 0:
        fail(f"Missing or empty relay binary for {rid}: {bin_path}")
    if not os.path.isfile(sha_path):
        fail(f"Missing relay checksum file for {rid}: {sha_path}")
    with open(sha_path, "r", encoding="utf-8") as fh:
        sha_lines = [line.rstrip("\r\n") for line in fh if line.strip()]
    if len(sha_lines) != 1 or not SHA_LINE_RE.fullmatch(sha_lines[0]):
        fail(f"Invalid checksum file format for {rid}: {sha_path}")

write_secret_file(ssh_key_path, ssh_private_key)
write_secret_file(known_hosts_path, ssh_known_hosts)

with open(hosts_tsv_path, "w", encoding="utf-8") as fh:
    for h in selected:
        fh.write(
            f"{h['name']}\t{h['host']}\t{h['port']}\t{h['user']}\t{h['rid']}\t{h['address_family']}\t{h['is_ipv6']}\n"
        )
os.chmod(hosts_tsv_path, 0o600)

with open(rids_path, "w", encoding="utf-8") as fh:
    for rid in selected_rids:
        fh.write(f"{rid}\n")
os.chmod(rids_path, 0o600)

pinhole_enabled = (not skip_pinhole) and bool(hcloud_token) and bool(hcloud_firewall_id)
with open(pinhole_cfg_path, "w", encoding="utf-8") as fh:
    json.dump(
        {
            "enabled": pinhole_enabled,
            "skip_requested": skip_pinhole,
            "has_token": bool(hcloud_token),
            "firewall_id": hcloud_firewall_id,
            "run_id_tag": run_id_tag,
            "test_api_base": test_api_base,
        },
        fh,
    )
os.chmod(pinhole_cfg_path, 0o600)
print(f"Validated {len(selected)} target relay host(s) across RID(s): {', '.join(selected_rids)}.")
PY

# Phase 2: Verify local SHA-256 checksums for every selected RID before any network/firewall/SSH action.
while IFS= read -r -u 3 rid; do
  [[ -z "${rid}" ]] && continue
  rid_dir="${ARTIFACTS_DIR}/${rid}"
  echo "Verifying local SHA-256 checksum for ${rid}..."
  (cd "${rid_dir}" && sha256sum -c Hermjoll.FlipRelay.sha256 </dev/null 3<&-)
done 3< "${RIDS_FILE}"

# Phase 3: Optional ephemeral Hetzner Cloud Firewall TCP/22 pinhole.
python3 - "${PINHOLE_CONFIG}" "${PINHOLE_MARKER}" <<'PY'
import ipaddress
import json
import os
import sys
import time
import urllib.error
import urllib.request

cfg_path, marker_path = sys.argv[1:3]
with open(cfg_path, "r", encoding="utf-8") as fh:
    cfg = json.load(fh)

if not cfg["enabled"]:
    if cfg["skip_requested"]:
        print("Skipping ephemeral Hetzner Cloud Firewall pinhole (SKIP_FIREWALL_PINHOLE=true).")
    else:
        print("Skipping ephemeral Hetzner Cloud Firewall pinhole (HCLOUD_TOKEN and/or HCLOUD_FIREWALL_ID not configured).")
    raise SystemExit(0)

fw_id = cfg["firewall_id"]
tag = f"gh-deploy-relay-{cfg['run_id_tag']}"
token = os.environ.get("HCLOUD_TOKEN", "").strip()
test_api_base = cfg["test_api_base"]
test_mode = bool(test_api_base)
api_base = test_api_base.rstrip("/") if test_mode else "https://api.hetzner.cloud/v1"


def normalize_rule_for_set_rules(rule: dict) -> dict:
    direction = rule.get("direction")
    protocol = rule.get("protocol")
    out = {
        "direction": direction,
        "protocol": protocol,
    }
    if direction == "in":
        out["source_ips"] = list(rule.get("source_ips") or [])
    elif direction == "out":
        out["destination_ips"] = list(rule.get("destination_ips") or [])
    if protocol in ("tcp", "udp") and rule.get("port") is not None:
        out["port"] = str(rule["port"])
    if rule.get("description") is not None:
        out["description"] = str(rule["description"])
    return out


def detect_runner_ipv4() -> str:
    if test_mode:
        override_ip = os.environ.get("HERMJOLL_TEST_RUNNER_IP", "").strip()
        if override_ip:
            try:
                return str(ipaddress.IPv4Address(override_ip))
            except ValueError:
                raise SystemExit("ERROR: HERMJOLL_TEST_RUNNER_IP is not a valid IPv4 address.") from None

    last_err = "unknown error"
    for endpoint in ("https://api.ipify.org", "https://checkip.amazonaws.com"):
        req = urllib.request.Request(endpoint, headers={"User-Agent": "hermjoll-deploy-relay/1"})
        try:
            with urllib.request.urlopen(req, timeout=10) as resp:
                raw = resp.read().decode("utf-8").strip()
                return str(ipaddress.IPv4Address(raw))
        except Exception as exc:
            last_err = f"{endpoint}: {exc}"
    raise SystemExit(f"ERROR: Failed to determine runner public IPv4 address ({last_err}).")


def hcloud_request(method: str, path: str, payload=None):
    url = f"{api_base}{path}"
    data = None
    headers = {
        "Authorization": f"Bearer {token}",
        "Accept": "application/json",
    }
    if payload is not None:
        data = json.dumps(payload).encode("utf-8")
        headers["Content-Type"] = "application/json"
    req = urllib.request.Request(url, data=data, headers=headers, method=method)
    try:
        with urllib.request.urlopen(req, timeout=20) as resp:
            status = resp.getcode()
            body = resp.read().decode("utf-8")
            if status < 200 or status >= 300:
                raise SystemExit(f"ERROR: Hetzner API {method} {path} returned HTTP {status}.")
            return json.loads(body) if body.strip() else {}
    except urllib.error.HTTPError as exc:
        raise SystemExit(f"ERROR: Hetzner API {method} {path} failed with HTTP {exc.code}.") from None
    except urllib.error.URLError as exc:
        raise SystemExit(f"ERROR: Hetzner API {method} {path} network error: {exc.reason}.") from None


def port_covers_22(port_spec) -> bool:
    if port_spec is None:
        return False
    text = str(port_spec).strip().lower()
    if text == "any":
        return True
    if text.isdigit():
        return int(text) == 22
    if "-" in text:
        parts = text.split("-", 1)
        if parts[0].isdigit() and parts[1].isdigit():
            return int(parts[0]) <= 22 <= int(parts[1])
    return False


def rule_allows_runner_ssh(rule, runner_ip_obj: ipaddress.IPv4Address) -> bool:
    if not isinstance(rule, dict):
        return False
    if rule.get("direction") != "in" or rule.get("protocol") != "tcp":
        return False
    if not port_covers_22(rule.get("port")):
        return False
    for cidr in rule.get("source_ips") or []:
        if not isinstance(cidr, str):
            continue
        try:
            net = ipaddress.ip_network(cidr, strict=False)
        except ValueError:
            continue
        if net.version == 4 and runner_ip_obj in net:
            return True
    return False


runner_ip = detect_runner_ipv4()
runner_ip_obj = ipaddress.IPv4Address(runner_ip)

current = hcloud_request("GET", f"/firewalls/{fw_id}")
firewall = current.get("firewall")
if not isinstance(firewall, dict) or not isinstance(firewall.get("rules"), list):
    raise SystemExit("ERROR: Unexpected Hetzner API response while inspecting firewall rules.")

rules = firewall["rules"]
if any(rule_allows_runner_ssh(rule, runner_ip_obj) for rule in rules):
    print(f"Firewall {fw_id} already permits TCP/22 from {runner_ip}; skipping firewall modification.")
    raise SystemExit(0)

pinhole_rule = {
    "direction": "in",
    "protocol": "tcp",
    "port": "22",
    "source_ips": [f"{runner_ip}/32"],
    "description": tag,
}
updated_rules = [normalize_rule_for_set_rules(rule) for rule in rules] + [
    normalize_rule_for_set_rules(pinhole_rule)
]

# Persist marker BEFORE POST set_rules so EXIT cleanup ALWAYS reconciles even on partial errors or timeouts.
fd = os.open(marker_path, os.O_WRONLY | os.O_CREAT | os.O_TRUNC, 0o600)
with os.fdopen(fd, "w", encoding="utf-8") as fh:
    json.dump({"firewall_id": fw_id, "runner_ip": runner_ip, "tag": tag}, fh)
os.chmod(marker_path, 0o600)

res = hcloud_request("POST", f"/firewalls/{fw_id}/actions/set_rules", {"rules": updated_rules})
for action in res.get("actions") or []:
    if isinstance(action, dict) and action.get("status") == "error":
        raise SystemExit("ERROR: Hetzner firewall set_rules action reported error while opening pinhole.")

print(f"Opened ephemeral Hetzner firewall pinhole on firewall {fw_id} for {runner_ip}/32 (tag={tag}).")
if not test_mode:
    time.sleep(3)
PY

# Phase 4: Sequential rolling deploy across validated hosts (abort immediately if any host fails).
deploy_single_host() {
  local name="$1"
  local host="$2"
  local port="$3"
  local user="$4"
  local rid="$5"
  local address_family="$6"
  local is_ipv6="$7"

  local bin_path="${ARTIFACTS_DIR}/${rid}/Hermjoll.FlipRelay"
  local sha_path="${ARTIFACTS_DIR}/${rid}/Hermjoll.FlipRelay.sha256"
  local ssh_dest="${user}@${host}"
  local scp_dest
  if [[ "${is_ipv6}" == "1" ]]; then
    scp_dest="${user}@[${host}]:/var/lib/hermjoll-deploy/staging/"
  else
    scp_dest="${user}@${host}:/var/lib/hermjoll-deploy/staging/"
  fi

  local -a ssh_common=(
    -o BatchMode=yes
    -o StrictHostKeyChecking=yes
    -o GlobalKnownHostsFile=/dev/null
    -o "UserKnownHostsFile=${KNOWN_HOSTS_FILE}"
    -o IdentitiesOnly=yes
    -o ConnectTimeout=15
    -o ServerAliveInterval=10
    -o ServerAliveCountMax=3
    -i "${SSH_KEY_FILE}"
  )
  if [[ "${address_family}" == "ipv4" ]]; then
    ssh_common+=(-4)
  elif [[ "${address_family}" == "ipv6" ]]; then
    ssh_common+=(-6)
  fi

  echo "==> Deploying ${rid} binary to ${name} (${host}:${port}, family=${address_family})..."

  echo "    [1/3] Uploading staged binary and SHA-256 checksum..."
  scp "${ssh_common[@]}" -P "${port}" -- "${bin_path}" "${sha_path}" "${scp_dest}" </dev/null 3<&-

  echo "    [2/3] Running atomic remote install and health check..."
  local install_output=""
  local install_rc=0
  install_output="$(
    ssh "${ssh_common[@]}" -n -p "${port}" -- "${ssh_dest}" \
      "sudo -n /usr/local/sbin/hermjoll-relay-install" </dev/null 3<&- 2>&1
  )" || install_rc=$?

  if [[ -n "${install_output}" ]]; then
    printf '%s\n' "${install_output}"
  fi
  if [[ ${install_rc} -ne 0 ]]; then
    echo "ERROR: Atomic install failed on ${name} (${host}) with exit code ${install_rc}; aborting rollout." >&2
    return "${install_rc}"
  fi
  if ! grep -Fq "DEPLOY_OK" <<< "${install_output}"; then
    echo "ERROR: Remote installer on ${name} (${host}) exited 0 without printing DEPLOY_OK; aborting rollout." >&2
    return 1
  fi

  echo "    [3/3] Cleaning up remote staging files..."
  ssh "${ssh_common[@]}" -n -p "${port}" -- "${ssh_dest}" \
    "rm -f /var/lib/hermjoll-deploy/staging/Hermjoll.FlipRelay /var/lib/hermjoll-deploy/staging/Hermjoll.FlipRelay.sha256" </dev/null 3<&-

  echo "==> Successfully deployed and verified ${name} (${host})."
}

deployed_count=0
while IFS=$'\t' read -r -u 3 name host port user rid address_family is_ipv6; do
  [[ -z "${name}" ]] && continue
  deploy_single_host "${name}" "${host}" "${port}" "${user}" "${rid}" "${address_family}" "${is_ipv6}"
  deployed_count=$((deployed_count + 1))
done 3< "${HOSTS_TSV}"

echo "Deployment complete: ${deployed_count} relay host(s) updated and verified."
