#!/usr/bin/env python3
"""Offline verification & negative-control test harness for tooling/scripts/deploy-relay-hetzner.sh."""

from __future__ import annotations

import hashlib
import http.server
import json
import os
import pathlib
import subprocess
import tempfile
import threading
import unittest

ROOT = pathlib.Path(__file__).resolve().parents[2]
SCRIPT_PATH = ROOT / "tooling" / "scripts" / "deploy-relay-hetzner.sh"

# Synthetic test fixtures only (never real keys or credentials).
TEST_DUMMY_SSH_KEY = "TEST-FIXTURE-SYNTHETIC-SSH-PRIVATE-KEY-NOT-REAL\nLINE2-FIXTURE"
TEST_DUMMY_KNOWN_HOSTS = (
    "relay-us-w.hermjoll.example ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAITestFixtureKeyUsWest000000000000000000000\n"
    "relay-eu.hermjoll.example ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAITestFixtureKeyEu0000000000000000000000000\n"
)
TEST_DUMMY_HCLOUD_TOKEN = "test-fixture-synthetic-hcloud-token-not-real"
TEST_RUNNER_IP = "198.51.100.42"


def to_hetzner_get_wire_rule(rule: dict) -> dict:
    """Represent a firewall rule in Hetzner's GET /firewalls/{id} wire format (with nulls & empty opposite IPs)."""
    direction = rule["direction"]
    protocol = rule["protocol"]
    return {
        "direction": direction,
        "protocol": protocol,
        "port": rule.get("port") if protocol in ("tcp", "udp") else None,
        "source_ips": list(rule.get("source_ips") or []) if direction == "in" else [],
        "destination_ips": list(rule.get("destination_ips") or []) if direction == "out" else [],
        "description": rule.get("description", None),
    }


def validate_hetzner_set_rules_payload(rules: object) -> str | None:
    """Strictly validate POST /actions/set_rules rules schema (rejects nulls and opposite-direction IP arrays)."""
    if not isinstance(rules, list):
        return "rules must be a list"
    for idx, rule in enumerate(rules):
        if not isinstance(rule, dict):
            return f"rules[{idx}] must be an object"
        direction = rule.get("direction")
        protocol = rule.get("protocol")
        if direction not in ("in", "out"):
            return f"rules[{idx}].direction invalid"
        if protocol not in ("tcp", "udp", "icmp", "esp", "gre"):
            return f"rules[{idx}].protocol invalid"
        if direction == "in":
            if "destination_ips" in rule:
                return f"rules[{idx}].destination_ips forbidden on inbound rule"
            if not isinstance(rule.get("source_ips"), list) or len(rule["source_ips"]) == 0:
                return f"rules[{idx}].source_ips required on inbound rule"
        else:
            if "source_ips" in rule:
                return f"rules[{idx}].source_ips forbidden on outbound rule"
            if not isinstance(rule.get("destination_ips"), list) or len(rule["destination_ips"]) == 0:
                return f"rules[{idx}].destination_ips required on outbound rule"
        if "port" in rule:
            if rule["port"] is None or protocol not in ("tcp", "udp"):
                return f"rules[{idx}].port invalid or null for protocol={protocol}"
        elif protocol in ("tcp", "udp"):
            return f"rules[{idx}].port required for protocol={protocol}"
        if "description" in rule and rule["description"] is None:
            return f"rules[{idx}].description must not be null"
    return None


class MockHetznerState:
    def __init__(
        self,
        initial_rules: list[dict],
        expected_token: str = TEST_DUMMY_HCLOUD_TOKEN,
        concurrent_rule_on_second_get: dict | None = None,
        open_set_rules_mode: str = "ok",
        close_set_rules_mode: str = "ok",
    ) -> None:
        self.lock = threading.Lock()
        self.rules: list[dict] = [to_hetzner_get_wire_rule(r) for r in initial_rules]
        self.expected_token = expected_token
        self.concurrent_rule_on_second_get = (
            to_hetzner_get_wire_rule(concurrent_rule_on_second_get)
            if concurrent_rule_on_second_get is not None
            else None
        )
        self.open_set_rules_mode = open_set_rules_mode
        self.close_set_rules_mode = close_set_rules_mode
        self.get_calls: int = 0
        self.set_rules_calls: list[list[dict]] = []
        self.auth_headers_seen: list[str | None] = []


def start_mock_hcloud_server(state: MockHetznerState) -> tuple[http.server.ThreadingHTTPServer, threading.Thread, str]:
    class Handler(http.server.BaseHTTPRequestHandler):
        def log_message(self, format: str, *args) -> None:  # noqa: A002
            return

        def _check_auth(self) -> bool:
            auth = self.headers.get("Authorization")
            with state.lock:
                state.auth_headers_seen.append(auth)
            if auth != f"Bearer {state.expected_token}":
                self.send_response(401)
                self.end_headers()
                self.wfile.write(b'{"error":{"code":"unauthorized"}}')
                return False
            return True

        def do_GET(self) -> None:  # noqa: N802
            if not self._check_auth():
                return
            if self.path == "/v1/firewalls/123456":
                with state.lock:
                    state.get_calls += 1
                    if state.get_calls == 2 and state.concurrent_rule_on_second_get is not None:
                        state.rules.append(dict(state.concurrent_rule_on_second_get))
                    payload = {"firewall": {"id": 123456, "name": "hermjoll-flip-relay", "rules": state.rules}}
                body = json.dumps(payload).encode("utf-8")
                self.send_response(200)
                self.send_header("Content-Type", "application/json")
                self.send_header("Content-Length", str(len(body)))
                self.end_headers()
                self.wfile.write(body)
                return
            self.send_response(404)
            self.end_headers()

        def do_POST(self) -> None:  # noqa: N802
            if not self._check_auth():
                return
            if self.path == "/v1/firewalls/123456/actions/set_rules":
                length = int(self.headers.get("Content-Length", "0"))
                raw = self.rfile.read(length)
                data = json.loads(raw.decode("utf-8"))
                new_rules = data.get("rules")
                schema_err = validate_hetzner_set_rules_payload(new_rules)
                if schema_err is not None:
                    err_body = json.dumps({"error": {"code": "invalid_input", "message": schema_err}}).encode("utf-8")
                    self.send_response(422)
                    self.send_header("Content-Type", "application/json")
                    self.send_header("Content-Length", str(len(err_body)))
                    self.end_headers()
                    self.wfile.write(err_body)
                    return

                with state.lock:
                    call_idx = len(state.set_rules_calls)
                    mode = state.open_set_rules_mode if call_idx == 0 else state.close_set_rules_mode
                    state.set_rules_calls.append([dict(r) for r in new_rules])
                    if mode == "http_500":
                        self.send_response(500)
                        self.end_headers()
                        self.wfile.write(b'{"error":{"code":"server_error"}}')
                        return
                    state.rules = [to_hetzner_get_wire_rule(r) for r in new_rules]

                if mode == "partial_action_error":
                    actions = [
                        {"id": 1, "command": "set_firewall_rules", "status": "success"},
                        {"id": 2, "command": "set_firewall_rules", "status": "error"},
                    ]
                elif mode == "action_error":
                    actions = [{"id": 2, "command": "set_firewall_rules", "status": "error"}]
                else:
                    actions = [{"id": 1, "command": "set_firewall_rules", "status": "success"}]

                body = json.dumps({"actions": actions}).encode("utf-8")
                self.send_response(201)
                self.send_header("Content-Type", "application/json")
                self.send_header("Content-Length", str(len(body)))
                self.end_headers()
                self.wfile.write(body)
                return
            self.send_response(404)
            self.end_headers()

    server = http.server.ThreadingHTTPServer(("127.0.0.1", 0), Handler)
    port = server.server_address[1]
    thread = threading.Thread(target=server.serve_forever, daemon=True)
    thread.start()
    return server, thread, f"http://127.0.0.1:{port}/v1"


MOCK_SHIM_SCRIPT = """#!/usr/bin/env python3
import json
import os
import stat
import sys

tool = os.path.basename(sys.argv[0])
args = sys.argv[1:]
log_path = os.environ["MOCK_CALL_LOG"]

# Drain stdin just like real OpenSSH ssh does unless -n / </dev/null is used!
stdin_data = sys.stdin.read()

key_file = None
known_hosts_file = None
i = 0
while i < len(args):
    if args[i] == "-i" and i + 1 < len(args):
        key_file = args[i + 1]
        i += 2
        continue
    if args[i] == "-o" and i + 1 < len(args):
        opt = args[i + 1]
        if opt.startswith("UserKnownHostsFile="):
            known_hosts_file = opt.split("=", 1)[1]
        i += 2
        continue
    i += 1

key_mode = None
known_hosts_mode = None
tmp_dir = None
tmp_dir_mode = None
key_has_trailing_nl = None
key_has_cr = None
known_hosts_has_cr = None
if key_file and os.path.exists(key_file):
    key_mode = oct(stat.S_IMODE(os.stat(key_file).st_mode))
    tmp_dir = os.path.dirname(key_file)
    tmp_dir_mode = oct(stat.S_IMODE(os.stat(tmp_dir).st_mode))
    raw_key = open(key_file, "rb").read()
    key_has_trailing_nl = raw_key.endswith(b"\\n")
    key_has_cr = b"\\r" in raw_key
if known_hosts_file and os.path.exists(known_hosts_file):
    known_hosts_mode = oct(stat.S_IMODE(os.stat(known_hosts_file).st_mode))
    raw_kh = open(known_hosts_file, "rb").read()
    known_hosts_has_cr = b"\\r" in raw_kh

entry = {
    "tool": tool,
    "args": args,
    "stdin_data": stdin_data,
    "key_file": key_file,
    "key_mode": key_mode,
    "key_has_trailing_nl": key_has_trailing_nl,
    "key_has_cr": key_has_cr,
    "known_hosts_file": known_hosts_file,
    "known_hosts_mode": known_hosts_mode,
    "known_hosts_has_cr": known_hosts_has_cr,
    "tmp_dir": tmp_dir,
    "tmp_dir_mode": tmp_dir_mode,
}
with open(log_path, "a", encoding="utf-8") as fh:
    fh.write(json.dumps(entry) + "\\n")

fail_mode = os.environ.get("MOCK_FAIL_MODE", "")
if tool == "scp":
    if fail_mode == "scp_fail":
        print("mock scp connection failure", file=sys.stderr)
        sys.exit(255)
    sys.exit(0)

if tool == "ssh":
    cmd = args[-1] if args else ""
    target = args[-2] if len(args) >= 2 else ""
    if "hermjoll-relay-install" in cmd:
        if fail_mode == "install_fail_first" and "relay-us-w" in target:
            print("ERROR: Health check failed; rolling back to previous binary", file=sys.stderr)
            sys.exit(1)
        if fail_mode == "install_fail_any":
            print("ERROR: Health check failed; rolling back to previous binary", file=sys.stderr)
            sys.exit(1)
        if fail_mode == "install_missing_deploy_ok":
            print("restarted without ok marker")
            sys.exit(0)
        print("Hermjoll.FlipRelay: OK")
        print("DEPLOY_OK: hermjoll-relay healthy")
        sys.exit(0)
    sys.exit(0)

sys.exit(2)
"""


class DeployRelayHetznerTests(unittest.TestCase):
    def setUp(self) -> None:
        self.tmpdir = tempfile.TemporaryDirectory()
        self.root = pathlib.Path(self.tmpdir.name)
        self.artifacts_dir = self.root / "artifacts"
        self.mock_bin_dir = self.root / "mock-bin"
        self.mock_bin_dir.mkdir(parents=True)
        self.call_log = self.root / "calls.jsonl"

        for tool in ("ssh", "scp"):
            shim = self.mock_bin_dir / tool
            shim.write_text(MOCK_SHIM_SCRIPT, encoding="utf-8")
            shim.chmod(0o755)

        for rid in ("linux-x64", "linux-arm64"):
            rid_dir = self.artifacts_dir / rid
            rid_dir.mkdir(parents=True)
            payload = f"synthetic-hermjoll-flip-relay-{rid}-binary-fixture\n".encode("utf-8")
            bin_path = rid_dir / "Hermjoll.FlipRelay"
            bin_path.write_bytes(payload)
            bin_path.chmod(0o755)
            digest = hashlib.sha256(payload).hexdigest()
            (rid_dir / "Hermjoll.FlipRelay.sha256").write_text(f"{digest}  Hermjoll.FlipRelay\n", encoding="utf-8")

    def tearDown(self) -> None:
        self.tmpdir.cleanup()

    def _base_env(self, hosts: list[dict] | str, extra: dict[str, str] | None = None) -> dict[str, str]:
        env = {
            "PATH": f"{self.mock_bin_dir}:{os.environ.get('PATH', '/usr/bin:/bin')}",
            "ARTIFACTS_DIR": str(self.artifacts_dir),
            "RELAY_SSH_PRIVATE_KEY": TEST_DUMMY_SSH_KEY,
            "RELAY_SSH_KNOWN_HOSTS": TEST_DUMMY_KNOWN_HOSTS,
            "RELAY_HOSTS_JSON": hosts if isinstance(hosts, str) else json.dumps(hosts),
            "GITHUB_RUN_ID_TAG": "987654321",
            "MOCK_CALL_LOG": str(self.call_log),
        }
        if extra:
            env.update(extra)
        return env

    def _run_deploy(self, env: dict[str, str]) -> subprocess.CompletedProcess[str]:
        return subprocess.run(
            [str(SCRIPT_PATH)],
            env=env,
            text=True,
            capture_output=True,
            check=False,
        )

    def _read_calls(self) -> list[dict]:
        if not self.call_log.exists():
            return []
        return [json.loads(line) for line in self.call_log.read_text(encoding="utf-8").splitlines() if line.strip()]

    def _assert_no_secrets_leaked(self, proc: subprocess.CompletedProcess[str]) -> None:
        combined = proc.stdout + "\n" + proc.stderr
        self.assertNotIn(TEST_DUMMY_SSH_KEY, combined)
        self.assertNotIn(TEST_DUMMY_HCLOUD_TOKEN, combined)

    def _assert_tmp_dirs_cleaned_and_permissions_strict(self, calls: list[dict]) -> None:
        self.assertGreater(len(calls), 0)
        tmp_dirs = set()
        for call in calls:
            self.assertEqual(call["stdin_data"], "", msg=f"{call['tool']} unexpectedly received stdin data (FD 0 leak)!")
            self.assertEqual(call["key_mode"], "0o600")
            self.assertEqual(call["known_hosts_mode"], "0o600")
            self.assertEqual(call["tmp_dir_mode"], "0o700")
            self.assertTrue(call["key_has_trailing_nl"])
            self.assertFalse(call["key_has_cr"])
            self.assertFalse(call["known_hosts_has_cr"])
            self.assertIn("StrictHostKeyChecking=yes", call["args"])
            self.assertIn("GlobalKnownHostsFile=/dev/null", call["args"])
            self.assertIn("BatchMode=yes", call["args"])
            self.assertIn("IdentitiesOnly=yes", call["args"])
            if call["tool"] == "ssh":
                self.assertIn("-n", call["args"])
            tmp_dirs.add(call["tmp_dir"])
        for tmp_dir in tmp_dirs:
            self.assertFalse(os.path.exists(tmp_dir), f"Temporary key dir was not deleted: {tmp_dir}")

    def test_01_single_and_multi_host_rolling_deploy_success(self) -> None:
        hosts = [
            {
                "name": "relay-us-west",
                "host": "relay-us-w.hermjoll.example",
                "port": 22,
                "user": "hermjoll-deploy",
                "rid": "linux-x64",
            },
            {
                "name": "relay-eu",
                "host": "relay-eu.hermjoll.example",
                "port": 2222,
                "rid": "linux-arm64",
                "address_family": "any",
            },
            {
                "name": "relay-us-east",
                "host": "relay-us-e.hermjoll.example",
                "rid": "linux-x64",
            },
        ]
        proc = self._run_deploy(self._base_env(hosts))
        self.assertEqual(proc.returncode, 0, msg=f"stdout={proc.stdout}\nstderr={proc.stderr}")
        self._assert_no_secrets_leaked(proc)

        calls = self._read_calls()
        # 3 hosts x 3 commands (scp + ssh install + ssh cleanup) — proves stdin was NOT drained!
        self.assertEqual(len(calls), 9)
        self._assert_tmp_dirs_cleaned_and_permissions_strict(calls)

        # Host 1: default ipv4 -> -4, scp + install + staging cleanup
        self.assertEqual(calls[0]["tool"], "scp")
        self.assertIn("-4", calls[0]["args"])
        self.assertIn("-P", calls[0]["args"])
        self.assertIn("22", calls[0]["args"])
        self.assertTrue(calls[0]["args"][-1].endswith("hermjoll-deploy@relay-us-w.hermjoll.example:/var/lib/hermjoll-deploy/staging/"))
        self.assertIn("linux-x64/Hermjoll.FlipRelay", calls[0]["args"][-3])

        self.assertEqual(calls[1]["tool"], "ssh")
        self.assertIn("-4", calls[1]["args"])
        self.assertEqual(calls[1]["args"][-2:], ["hermjoll-deploy@relay-us-w.hermjoll.example", "sudo -n /usr/local/sbin/hermjoll-relay-install"])

        self.assertEqual(calls[2]["tool"], "ssh")
        self.assertIn("rm -f /var/lib/hermjoll-deploy/staging/Hermjoll.FlipRelay", calls[2]["args"][-1])

        # Host 2: custom port 2222, linux-arm64, address_family=any (no -4/-6)
        self.assertEqual(calls[3]["tool"], "scp")
        self.assertNotIn("-4", calls[3]["args"])
        self.assertNotIn("-6", calls[3]["args"])
        self.assertIn("2222", calls[3]["args"])
        self.assertIn("linux-arm64/Hermjoll.FlipRelay", calls[3]["args"][-3])

        self.assertEqual(calls[4]["tool"], "ssh")
        self.assertEqual(calls[4]["args"][-2:], ["hermjoll-deploy@relay-eu.hermjoll.example", "sudo -n /usr/local/sbin/hermjoll-relay-install"])
        self.assertEqual(calls[5]["tool"], "ssh")

        # Host 3: confirms rolling loop reached third host cleanly
        self.assertEqual(calls[6]["tool"], "scp")
        self.assertTrue(calls[6]["args"][-1].endswith("hermjoll-deploy@relay-us-e.hermjoll.example:/var/lib/hermjoll-deploy/staging/"))
        self.assertEqual(calls[7]["tool"], "ssh")
        self.assertEqual(calls[8]["tool"], "ssh")

    def test_02_ipv6_literal_host_brackets_scp_and_uses_dash6(self) -> None:
        hosts = [
            {
                "name": "relay-v6",
                "host": "2001:db8::1",
                "rid": "linux-x64",
                "address_family": "ipv6",
            }
        ]
        proc = self._run_deploy(self._base_env(hosts))
        self.assertEqual(proc.returncode, 0, msg=f"stdout={proc.stdout}\nstderr={proc.stderr}")
        calls = self._read_calls()
        self.assertEqual(len(calls), 3)
        self._assert_tmp_dirs_cleaned_and_permissions_strict(calls)
        self.assertIn("-6", calls[0]["args"])
        self.assertEqual(calls[0]["args"][-1], "hermjoll-deploy@[2001:db8::1]:/var/lib/hermjoll-deploy/staging/")
        self.assertEqual(calls[1]["args"][-2], "hermjoll-deploy@2001:db8::1")

    def test_03_crlf_ssh_secrets_are_normalized_to_lf(self) -> None:
        hosts = [{"name": "relay-us-west", "host": "relay-us-w.hermjoll.example", "rid": "linux-x64"}]
        crlf_key = "TEST-FIXTURE-SYNTHETIC-SSH-PRIVATE-KEY-CRLF\r\nLINE2-CRLF\r\n"
        crlf_known_hosts = TEST_DUMMY_KNOWN_HOSTS.replace("\n", "\r\n")
        proc = self._run_deploy(
            self._base_env(
                hosts,
                {
                    "RELAY_SSH_PRIVATE_KEY": crlf_key,
                    "RELAY_SSH_KNOWN_HOSTS": crlf_known_hosts,
                },
            )
        )
        self.assertEqual(proc.returncode, 0, msg=f"stdout={proc.stdout}\nstderr={proc.stderr}")
        calls = self._read_calls()
        self.assertEqual(len(calls), 3)
        self._assert_tmp_dirs_cleaned_and_permissions_strict(calls)

    def test_04_target_host_filters_by_name_and_host_and_fails_closed_on_unknown(self) -> None:
        hosts = [
            {"name": "relay-us-west", "host": "relay-us-w.hermjoll.example", "rid": "linux-x64"},
            {"name": "relay-eu", "host": "relay-eu.hermjoll.example", "rid": "linux-arm64"},
        ]

        # Match by name
        proc = self._run_deploy(self._base_env(hosts, {"TARGET_HOST": "relay-eu"}))
        self.assertEqual(proc.returncode, 0, msg=proc.stderr)
        calls = self._read_calls()
        self.assertEqual(len(calls), 3)
        self.assertIn("relay-eu.hermjoll.example", " ".join(calls[0]["args"]))

        # Match by hostname
        self.call_log.unlink()
        proc = self._run_deploy(self._base_env(hosts, {"TARGET_HOST": "relay-us-w.hermjoll.example"}))
        self.assertEqual(proc.returncode, 0, msg=proc.stderr)
        calls = self._read_calls()
        self.assertEqual(len(calls), 3)
        self.assertIn("relay-us-w.hermjoll.example", " ".join(calls[0]["args"]))

        # Unknown host fails closed before SSH
        self.call_log.unlink()
        proc = self._run_deploy(self._base_env(hosts, {"TARGET_HOST": "nonexistent-relay"}))
        self.assertNotEqual(proc.returncode, 0)
        self.assertEqual(self._read_calls(), [])

    def test_05_rolling_abort_on_first_host_failure_does_not_touch_second_host(self) -> None:
        hosts = [
            {"name": "relay-us-west", "host": "relay-us-w.hermjoll.example", "rid": "linux-x64"},
            {"name": "relay-eu", "host": "relay-eu.hermjoll.example", "rid": "linux-arm64"},
        ]
        proc = self._run_deploy(self._base_env(hosts, {"MOCK_FAIL_MODE": "install_fail_first"}))
        self.assertNotEqual(proc.returncode, 0)
        calls = self._read_calls()
        self.assertEqual(len(calls), 2)  # scp + failed ssh install on host 1 only
        self._assert_tmp_dirs_cleaned_and_permissions_strict(calls)
        for call in calls:
            self.assertNotIn("relay-eu.hermjoll.example", " ".join(call["args"]))

    def test_06_missing_deploy_ok_marker_fails_closed(self) -> None:
        hosts = [{"name": "relay-us-west", "host": "relay-us-w.hermjoll.example", "rid": "linux-x64"}]
        proc = self._run_deploy(self._base_env(hosts, {"MOCK_FAIL_MODE": "install_missing_deploy_ok"}))
        self.assertNotEqual(proc.returncode, 0)
        self.assertIn("DEPLOY_OK", proc.stderr)
        calls = self._read_calls()
        self._assert_tmp_dirs_cleaned_and_permissions_strict(calls)

    def test_07_ephemeral_firewall_pinhole_normalizes_hetzner_wire_rules_preserves_edits_and_removes_on_exit(self) -> None:
        # Includes realistic Hetzner GET rules: ICMP with port=None & description=None, outbound rule with source_ips=[].
        initial_rules = [
            {"direction": "in", "protocol": "udp", "port": "4318", "source_ips": ["0.0.0.0/0", "::/0"], "description": "FLIP primary"},
            {"direction": "in", "protocol": "icmp", "port": None, "source_ips": ["0.0.0.0/0", "::/0"], "description": None},
            {"direction": "out", "protocol": "udp", "port": "53", "destination_ips": ["0.0.0.0/0"], "description": None},
            {"direction": "in", "protocol": "tcp", "port": "22", "source_ips": ["203.0.113.9/32"], "description": "Admin SSH"},
        ]
        concurrent_manual_rule = {
            "direction": "in",
            "protocol": "udp",
            "port": "443",
            "source_ips": ["0.0.0.0/0", "::/0"],
            "description": "Concurrent manual edit during deploy",
        }
        state = MockHetznerState(initial_rules, concurrent_rule_on_second_get=concurrent_manual_rule)
        server, _, api_base = start_mock_hcloud_server(state)
        try:
            hosts = [{"name": "relay-us-west", "host": "relay-us-w.hermjoll.example", "rid": "linux-x64"}]
            proc = self._run_deploy(
                self._base_env(
                    hosts,
                    {
                        "HCLOUD_TOKEN": TEST_DUMMY_HCLOUD_TOKEN,
                        "HCLOUD_FIREWALL_ID": "123456",
                        "HERMJOLL_TEST_HCLOUD_API_BASE": api_base,
                        "HERMJOLL_TEST_RUNNER_IP": TEST_RUNNER_IP,
                    },
                )
            )
            self.assertEqual(proc.returncode, 0, msg=f"stdout={proc.stdout}\nstderr={proc.stderr}")
            self._assert_no_secrets_leaked(proc)
            calls = self._read_calls()
            self._assert_tmp_dirs_cleaned_and_permissions_strict(calls)

            # Verify 2 GETs (open + close) and 2 schema-valid POST set_rules (open + close)
            self.assertEqual(state.get_calls, 2)
            self.assertEqual(len(state.set_rules_calls), 2)
            self.assertEqual(len(state.set_rules_calls[0]), 5)
            added_rule = state.set_rules_calls[0][4]
            self.assertEqual(added_rule["direction"], "in")
            self.assertEqual(added_rule["protocol"], "tcp")
            self.assertEqual(added_rule["port"], "22")
            self.assertEqual(added_rule["source_ips"], [f"{TEST_RUNNER_IP}/32"])
            self.assertEqual(added_rule["description"], "gh-deploy-relay-987654321")

            # After EXIT trap cleanup, original rules AND concurrent manual edits remain intact while ONLY our pinhole is removed.
            expected_final = [to_hetzner_get_wire_rule(r) for r in (initial_rules + [concurrent_manual_rule])]
            self.assertEqual(state.rules, expected_final)
        finally:
            server.shutdown()
            server.server_close()

    def test_08_ephemeral_firewall_skipped_when_tcp22_already_open(self) -> None:
        rule_sets = [
            (
                "open_0_0_0_0_port_22",
                [{"direction": "in", "protocol": "tcp", "port": "22", "source_ips": ["0.0.0.0/0"], "description": "Open SSH"}],
            ),
            (
                "open_port_range_20_25",
                [{"direction": "in", "protocol": "tcp", "port": "20-25", "source_ips": [f"{TEST_RUNNER_IP}/32"], "description": "Range SSH"}],
            ),
            (
                "open_all_ports",
                [{"direction": "in", "protocol": "tcp", "port": "1-65535", "source_ips": ["0.0.0.0/0"], "description": "All TCP"}],
            ),
        ]
        for label, initial_rules in rule_sets:
            with self.subTest(case=label):
                state = MockHetznerState(initial_rules)
                server, _, api_base = start_mock_hcloud_server(state)
                try:
                    hosts = [{"name": "relay-us-west", "host": "relay-us-w.hermjoll.example", "rid": "linux-x64"}]
                    proc = self._run_deploy(
                        self._base_env(
                            hosts,
                            {
                                "HCLOUD_TOKEN": TEST_DUMMY_HCLOUD_TOKEN,
                                "HCLOUD_FIREWALL_ID": "123456",
                                "HERMJOLL_TEST_HCLOUD_API_BASE": api_base,
                                "HERMJOLL_TEST_RUNNER_IP": TEST_RUNNER_IP,
                            },
                        )
                    )
                    self.assertEqual(proc.returncode, 0, msg=f"stdout={proc.stdout}\nstderr={proc.stderr}")
                    self.assertEqual(state.get_calls, 1)
                    self.assertEqual(len(state.set_rules_calls), 0)
                    self.assertEqual(state.rules, [to_hetzner_get_wire_rule(r) for r in initial_rules])
                finally:
                    server.shutdown()
                    server.server_close()

    def test_09_ephemeral_firewall_cleaned_up_even_when_scp_fails(self) -> None:
        initial_rules = [
            {"direction": "in", "protocol": "tcp", "port": "22", "source_ips": ["203.0.113.9/32"], "description": "Admin SSH"},
        ]
        state = MockHetznerState(initial_rules)
        server, _, api_base = start_mock_hcloud_server(state)
        try:
            hosts = [{"name": "relay-us-west", "host": "relay-us-w.hermjoll.example", "rid": "linux-x64"}]
            proc = self._run_deploy(
                self._base_env(
                    hosts,
                    {
                        "HCLOUD_TOKEN": TEST_DUMMY_HCLOUD_TOKEN,
                        "HCLOUD_FIREWALL_ID": "123456",
                        "HERMJOLL_TEST_HCLOUD_API_BASE": api_base,
                        "HERMJOLL_TEST_RUNNER_IP": TEST_RUNNER_IP,
                        "MOCK_FAIL_MODE": "scp_fail",
                    },
                )
            )
            self.assertNotEqual(proc.returncode, 0)
            self._assert_no_secrets_leaked(proc)
            calls = self._read_calls()
            self._assert_tmp_dirs_cleaned_and_permissions_strict(calls)

            # Even though scp failed, EXIT trap MUST remove the pinhole rule!
            self.assertEqual(state.get_calls, 2)
            self.assertEqual(len(state.set_rules_calls), 2)
            self.assertEqual(state.rules, [to_hetzner_get_wire_rule(r) for r in initial_rules])
        finally:
            server.shutdown()
            server.server_close()

    def test_10_partial_open_action_error_still_triggers_exit_pinhole_cleanup(self) -> None:
        initial_rules = [
            {"direction": "in", "protocol": "tcp", "port": "22", "source_ips": ["203.0.113.9/32"], "description": "Admin SSH"},
        ]
        state = MockHetznerState(initial_rules, open_set_rules_mode="partial_action_error")
        server, _, api_base = start_mock_hcloud_server(state)
        try:
            hosts = [{"name": "relay-us-west", "host": "relay-us-w.hermjoll.example", "rid": "linux-x64"}]
            proc = self._run_deploy(
                self._base_env(
                    hosts,
                    {
                        "HCLOUD_TOKEN": TEST_DUMMY_HCLOUD_TOKEN,
                        "HCLOUD_FIREWALL_ID": "123456",
                        "HERMJOLL_TEST_HCLOUD_API_BASE": api_base,
                        "HERMJOLL_TEST_RUNNER_IP": TEST_RUNNER_IP,
                    },
                )
            )
            self.assertNotEqual(proc.returncode, 0)
            self._assert_no_secrets_leaked(proc)
            # Zero SSH/SCP calls because open failed
            self.assertEqual(self._read_calls(), [])
            # Marker was written BEFORE POST set_rules, so EXIT trap still cleaned up the applied pinhole!
            self.assertEqual(state.get_calls, 2)
            self.assertEqual(len(state.set_rules_calls), 2)
            self.assertEqual(state.rules, [to_hetzner_get_wire_rule(r) for r in initial_rules])
        finally:
            server.shutdown()
            server.server_close()

    def test_11_teardown_pinhole_failure_returns_nonzero_and_reports_error(self) -> None:
        initial_rules = [
            {"direction": "in", "protocol": "tcp", "port": "22", "source_ips": ["203.0.113.9/32"], "description": "Admin SSH"},
        ]
        for close_mode in ("http_500", "action_error"):
            with self.subTest(close_mode=close_mode):
                if self.call_log.exists():
                    self.call_log.unlink()
                state = MockHetznerState(initial_rules, close_set_rules_mode=close_mode)
                server, _, api_base = start_mock_hcloud_server(state)
                try:
                    hosts = [{"name": "relay-us-west", "host": "relay-us-w.hermjoll.example", "rid": "linux-x64"}]
                    proc = self._run_deploy(
                        self._base_env(
                            hosts,
                            {
                                "HCLOUD_TOKEN": TEST_DUMMY_HCLOUD_TOKEN,
                                "HCLOUD_FIREWALL_ID": "123456",
                                "HERMJOLL_TEST_HCLOUD_API_BASE": api_base,
                                "HERMJOLL_TEST_RUNNER_IP": TEST_RUNNER_IP,
                            },
                        )
                    )
                    self.assertNotEqual(proc.returncode, 0, msg="Teardown failure must NOT exit 0!")
                    self.assertIn("Failed to remove ephemeral Hetzner Cloud Firewall pinhole", proc.stderr)
                    self._assert_no_secrets_leaked(proc)
                    calls = self._read_calls()
                    self._assert_tmp_dirs_cleaned_and_permissions_strict(calls)
                finally:
                    server.shutdown()
                    server.server_close()

    def test_12_skip_firewall_pinhole_true_never_calls_hcloud_api(self) -> None:
        initial_rules = [
            {"direction": "in", "protocol": "tcp", "port": "22", "source_ips": ["203.0.113.9/32"], "description": "Admin SSH"},
        ]
        state = MockHetznerState(initial_rules)
        server, _, api_base = start_mock_hcloud_server(state)
        try:
            hosts = [{"name": "relay-us-west", "host": "relay-us-w.hermjoll.example", "rid": "linux-x64"}]
            proc = self._run_deploy(
                self._base_env(
                    hosts,
                    {
                        "HCLOUD_TOKEN": TEST_DUMMY_HCLOUD_TOKEN,
                        "HCLOUD_FIREWALL_ID": "123456",
                        "HERMJOLL_TEST_HCLOUD_API_BASE": api_base,
                        "HERMJOLL_TEST_RUNNER_IP": TEST_RUNNER_IP,
                        "SKIP_FIREWALL_PINHOLE": "true",
                    },
                )
            )
            self.assertEqual(proc.returncode, 0, msg=f"stdout={proc.stdout}\nstderr={proc.stderr}")
            self.assertEqual(state.get_calls, 0)
            self.assertEqual(len(state.set_rules_calls), 0)
        finally:
            server.shutdown()
            server.server_close()

    def test_13_negative_controls_fail_closed_before_ssh_or_firewall(self) -> None:
        initial_rules = [
            {"direction": "in", "protocol": "tcp", "port": "22", "source_ips": ["203.0.113.9/32"], "description": "Admin SSH"},
        ]
        state = MockHetznerState(initial_rules)
        server, _, api_base = start_mock_hcloud_server(state)
        try:
            valid_host = {"name": "relay-us-west", "host": "relay-us-w.hermjoll.example", "rid": "linux-x64"}
            hcloud_extra = {
                "HCLOUD_TOKEN": TEST_DUMMY_HCLOUD_TOKEN,
                "HCLOUD_FIREWALL_ID": "123456",
                "HERMJOLL_TEST_HCLOUD_API_BASE": api_base,
                "HERMJOLL_TEST_RUNNER_IP": TEST_RUNNER_IP,
            }

            cases: list[tuple[str, list[dict] | str, dict[str, str]]] = [
                ("malformed_json", "{not-json", hcloud_extra),
                ("empty_list", [], hcloud_extra),
                ("non_list_json", '{"name":"x"}', hcloud_extra),
                ("host_option_injection", [{**valid_host, "host": "-oProxyCommand=id"}], hcloud_extra),
                ("host_shell_injection", [{**valid_host, "host": "example.com;id"}], hcloud_extra),
                ("user_shell_injection", [{**valid_host, "user": "root;id"}], hcloud_extra),
                ("user_path_traversal", [{**valid_host, "user": "../bad"}], hcloud_extra),
                ("name_leading_dash", [{**valid_host, "name": "-bad"}], hcloud_extra),
                ("invalid_rid", [{**valid_host, "rid": "win-x64"}], hcloud_extra),
                ("port_zero", [{**valid_host, "port": 0}], hcloud_extra),
                ("port_too_large", [{**valid_host, "port": 70000}], hcloud_extra),
                ("port_bool", [{**valid_host, "port": True}], hcloud_extra),
                ("ipv6_with_ipv4_family", [{**valid_host, "host": "2001:db8::1", "address_family": "ipv4"}], hcloud_extra),
                ("missing_ssh_key", [valid_host], {**hcloud_extra, "RELAY_SSH_PRIVATE_KEY": "   "}),
                ("missing_known_hosts", [valid_host], {**hcloud_extra, "RELAY_SSH_KNOWN_HOSTS": "# comment only\n"}),
                ("non_loopback_api_base", [valid_host], {**hcloud_extra, "HERMJOLL_TEST_HCLOUD_API_BASE": "https://evil.example"}),
                ("loopback_userinfo_bypass", [valid_host], {**hcloud_extra, "HERMJOLL_TEST_HCLOUD_API_BASE": "http://127.0.0.1:@evil.example/v1"}),
                ("loopback_dot_host_bypass", [valid_host], {**hcloud_extra, "HERMJOLL_TEST_HCLOUD_API_BASE": "http://127.0.0.1:80.evil.com/v1"}),
                ("loopback_port_overflow", [valid_host], {**hcloud_extra, "HERMJOLL_TEST_HCLOUD_API_BASE": "http://127.0.0.1:99999/v1"}),
                ("loopback_port_zero", [valid_host], {**hcloud_extra, "HERMJOLL_TEST_HCLOUD_API_BASE": "http://127.0.0.1:0/v1"}),
                ("non_numeric_firewall_id", [valid_host], {**hcloud_extra, "HCLOUD_FIREWALL_ID": "12345abc"}),
                ("non_numeric_firewall_id_no_token", [valid_host], {"HCLOUD_FIREWALL_ID": "12345abc"}),
                ("target_host_injection", [valid_host], {**hcloud_extra, "TARGET_HOST": "relay-us-west;id"}),
                ("target_host_leading_dash", [valid_host], {**hcloud_extra, "TARGET_HOST": "-bad"}),
            ]

            for label, hosts_val, extra in cases:
                with self.subTest(case=label):
                    if self.call_log.exists():
                        self.call_log.unlink()
                    proc = self._run_deploy(self._base_env(hosts_val, extra))
                    self.assertNotEqual(proc.returncode, 0, msg=f"Case '{label}' unexpectedly succeeded")
                    self._assert_no_secrets_leaked(proc)
                    self.assertEqual(self._read_calls(), [], msg=f"Case '{label}' invoked ssh/scp")
                    self.assertEqual(state.get_calls, 0, msg=f"Case '{label}' contacted Hetzner API")
                    self.assertEqual(len(state.set_rules_calls), 0, msg=f"Case '{label}' mutated firewall")

            # Corrupt checksum mismatch must fail closed BEFORE firewall or SSH
            with self.subTest(case="corrupt_sha256_mismatch"):
                sha_file = self.artifacts_dir / "linux-x64" / "Hermjoll.FlipRelay.sha256"
                sha_file.write_text("0" * 64 + "  Hermjoll.FlipRelay\n", encoding="utf-8")
                if self.call_log.exists():
                    self.call_log.unlink()
                proc = self._run_deploy(self._base_env([valid_host], hcloud_extra))
                self.assertNotEqual(proc.returncode, 0)
                self.assertEqual(self._read_calls(), [])
                self.assertEqual(state.get_calls, 0)
                self.assertEqual(len(state.set_rules_calls), 0)

            # Tampered checksum filename must fail closed BEFORE firewall or SSH
            with self.subTest(case="tampered_sha256_filename"):
                sha_file = self.artifacts_dir / "linux-x64" / "Hermjoll.FlipRelay.sha256"
                sha_file.write_text("0" * 64 + "  other-file.bin\n", encoding="utf-8")
                if self.call_log.exists():
                    self.call_log.unlink()
                proc = self._run_deploy(self._base_env([valid_host], hcloud_extra))
                self.assertNotEqual(proc.returncode, 0)
                self.assertEqual(self._read_calls(), [])
                self.assertEqual(state.get_calls, 0)
                self.assertEqual(len(state.set_rules_calls), 0)
        finally:
            server.shutdown()
            server.server_close()


if __name__ == "__main__":
    unittest.main(verbosity=2)
