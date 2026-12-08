#!/usr/bin/env python3
"""Exercise the production apt recovery helper without invoking any host commands."""

import fcntl
import importlib.machinery
import importlib.util
import os
import shlex
import socket
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch
from urllib.parse import urlsplit


HELPER = Path(__file__).resolve().parents[1] / "deploy" / "recovery" / "update-recovery"
loader = importlib.machinery.SourceFileLoader("update_recovery_helper", str(HELPER))
spec = importlib.util.spec_from_loader(loader.name, loader)
recovery = importlib.util.module_from_spec(spec)
sys.modules[loader.name] = recovery
loader.exec_module(recovery)

INVOCATION = "73cdc56b06c048929d16e0f7093a8f07"
NEXT_INVOCATION = "75de9f4484eb4e2a8914a4d26dd60b65"
CLUSTER = "postgresql@16-heroeswatch_members.service"
POSTGRES = "postgresql.service"
WEB = "heroeswatch.service"
NGINX = "nginx.service"
VPN = "x-ui.service"
MOBILE = "heroes-mobileconfig.service"
NGINX_UPSTREAM = "http://127.0.0.1:18081"
PROFILE = NGINX_UPSTREAM + "/u/hero/Dj"


def state(active="active", enabled="enabled", job="", can_start=True, sub_state=""):
    return recovery.UnitState(active, "loaded", enabled, job, can_start, sub_state)


class AptHook(unittest.TestCase):
    def test_hooks_surround_the_package_job_including_failed_exits(self):
        directives = (HELPER.parent / "apt-daily-upgrade.conf").read_text().splitlines()
        for directive, action in (("ExecStartPre", "snapshot"), ("ExecStopPost", "restore")):
            with self.subTest(directive=directive):
                prefix = directive + "="
                values = [line[len(prefix):] for line in directives if line.startswith(prefix)]
                self.assertEqual(len(values), 1)
                # Each addition is best effort. Never reset the distribution's existing hooks.
                self.assertTrue(values[0].startswith("-"))
                self.assertEqual(shlex.split(values[0])[-2:],
                                 ["/usr/local/libexec/heroeswatch-update-recovery", action])
        self.assertFalse(any(line.startswith("ExecStart=") for line in directives))


class UpdateRecovery(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        base = Path(temp.name)
        self.states = {unit: state() for unit in recovery.UNITS}
        self.started = []
        self.unavailable_urls = set()
        self.unavailable_paths = set()
        self.checked_urls = []
        self.redirects = {}
        self.system_state = "running"
        self.database_ready = True
        self.pending_starts = {}
        self.cluster_job = ""
        self.now = 0

        def start_unit(unit):
            self.started.append(unit)
            self.states[unit] = self.pending_starts.get(unit, state())
            return True

        self.override(subprocess, "Popen", side_effect=AssertionError("unexpected host command"))
        self.override(socket.socket, "connect", side_effect=AssertionError("unexpected network probe"))
        self.override(recovery, "OWNER_UID", os.getuid())
        self.override(recovery, "RUNTIME_DIR", base / "run")
        recovery.RUNTIME_DIR.mkdir(mode=0o700)
        self.override(recovery, "PROMOTION_LOCK", base / ".recovery.lock")
        recovery.PROMOTION_LOCK.touch(mode=0o600)
        self.override(recovery, "OWNER_GID", recovery.PROMOTION_LOCK.stat().st_gid)
        self.override(recovery, "GLOBAL_PAUSE", base / "global.pause")
        self.override(recovery, "MEMBER_PAUSE", base / "members.pause")
        self.override(recovery, "unit_states", side_effect=lambda: self.states.copy())
        self.override(recovery, "start_unit", side_effect=start_unit)
        self.override(recovery, "run_command", side_effect=self.readiness_command)
        self.messages = []
        self.override(recovery, "log", self.messages.append)
        self.override(recovery.time, "monotonic", side_effect=lambda: self.now)
        self.override(recovery.time, "sleep", side_effect=self.advance_clock)

    def advance_clock(self, seconds):
        self.now += seconds

    def readiness_command(self, *args, timeout=3):
        program = Path(args[0]).name
        if program == "systemctl" and args[-1] == "is-system-running":
            code = 0 if self.system_state == "running" else 1
            return subprocess.CompletedProcess(args, code, self.system_state + "\n")
        if program == "systemctl" and args[-2:] == ("list-jobs", CLUSTER):
            return subprocess.CompletedProcess(args, int(self.cluster_job is None), self.cluster_job or "")
        if program == "pg_isready":
            return subprocess.CompletedProcess(args, 0 if self.database_ready else 1, "")
        if program == "curl":
            url = args[-1]
            self.checked_urls.append(url)
            status = "308" if url == "http://127.0.0.1/healthz" else "200"
            if url in self.unavailable_urls or urlsplit(url).path in self.unavailable_paths:
                status = "503"
            status, location = self.redirects.get(url, (status, ""))
            if "%{redirect_url}" in args[args.index("--write-out") + 1]:
                status += "\n" + location
            if urlsplit(url).path.startswith("/u/hero/"):
                self.assertNotIn("--location", args)
                self.assertNotIn("-L", args)
                self.assertIn("Host: heroeswatch.net", args)
            return subprocess.CompletedProcess(args, 0, status)
        if program == "openssl":
            return subprocess.CompletedProcess(args, 0, "")
        self.fail(f"Unexpected command {args!r}")

    def override(self, module, name, *args, **kwargs):
        override = patch.object(module, name, *args, **kwargs)
        self.addCleanup(override.stop)
        return override.start()

    def run_phase(self, phase):
        with (patch.dict(os.environ, INVOCATION_ID=INVOCATION),
              patch.object(sys, "argv", [str(HELPER), phase])):
            return recovery.main()

    def test_healthy_services_are_never_started(self):
        self.assertEqual(self.run_phase("snapshot"), 0)
        self.assertEqual(self.run_phase("restore"), 0)
        self.assertEqual(self.started, [])

    def test_restore_lost_services_in_dependency_order_only_once(self):
        recovery.snapshot(INVOCATION)
        self.states[CLUSTER] = state("inactive")
        self.states[WEB] = state("failed")
        recovery.restore(INVOCATION)
        self.assertEqual(self.started, [CLUSTER, WEB])
        self.states[WEB] = state("inactive")
        recovery.restore(INVOCATION)
        self.assertEqual(self.started, [CLUSTER, WEB])

    def test_persistent_timer_during_boot_recovers_only_already_serving_units(self):
        self.system_state = "starting"
        self.states[MOBILE] = state("inactive")  # Boot had not yet started it.
        self.assertEqual(self.run_phase("snapshot"), 0)
        self.states[NGINX] = state("inactive")
        self.assertEqual(self.run_phase("restore"), 0)
        self.assertEqual(self.started, [NGINX])

    def test_shutdown_preserves_stopped_services(self):
        recovery.snapshot(INVOCATION)
        self.states[VPN] = state("inactive")
        self.system_state = "stopping"
        recovery.restore(INVOCATION)
        self.assertEqual(self.started, [])

    def test_maintenance_hold_preserves_stopped_services(self):
        recovery.snapshot(INVOCATION)
        self.states[WEB] = state("inactive")
        self.states[NGINX] = state("inactive")
        recovery.GLOBAL_PAUSE.touch()
        recovery.restore(INVOCATION)
        self.assertEqual(self.started, [])

    def test_member_maintenance_does_not_block_unrelated_recovery(self):
        recovery.snapshot(INVOCATION)
        for unit in (CLUSTER, POSTGRES, WEB, NGINX):
            self.states[unit] = state("inactive")
        recovery.MEMBER_PAUSE.touch()
        recovery.restore(INVOCATION)
        self.assertEqual(self.started, [NGINX])

    def test_disabled_masked_and_initially_stopped_remain_stopped(self):
        self.states[WEB] = state("inactive")
        self.states[MOBILE] = state(enabled="disabled")
        recovery.snapshot(INVOCATION)
        self.states[MOBILE] = state("inactive")  # Enabled midway, never eligible at capture.
        self.states[VPN] = state("failed", "masked")
        self.states[NGINX] = state("inactive", "disabled")
        recovery.restore(INVOCATION)
        self.assertEqual(self.started, [])

    def test_initially_stopped_cluster_is_not_pulled_in_by_dependents(self):
        self.states[CLUSTER] = state("inactive")
        recovery.snapshot(INVOCATION)
        self.states[WEB] = state("failed")
        self.states[POSTGRES] = state("inactive")
        self.states[MOBILE] = state("inactive")
        recovery.restore(INVOCATION)
        self.assertEqual(self.started, [MOBILE])

    def test_cluster_masked_during_update_does_not_get_pulled_back_by_dependents(self):
        recovery.snapshot(INVOCATION)
        self.states[CLUSTER] = state("failed", "masked")
        self.states[POSTGRES] = state("inactive")
        self.states[WEB] = state("inactive")
        self.states[NGINX] = state("inactive")
        recovery.restore(INVOCATION)
        self.assertEqual(self.started, [NGINX])

    def test_outstanding_job_is_left_to_systemd(self):
        recovery.snapshot(INVOCATION)
        self.states[WEB] = state("inactive", job="42")
        recovery.restore(INVOCATION)
        self.assertEqual(self.started, [])

    def test_missing_and_other_transaction_snapshots_cannot_start_services(self):
        self.states[WEB] = state("inactive")
        recovery.restore(INVOCATION)
        self.states[WEB] = state()
        recovery.snapshot(INVOCATION)
        self.states[WEB] = state("failed")
        recovery.restore(NEXT_INVOCATION)
        self.assertEqual(self.started, [])

    def test_snapshot_for_another_invocation_cannot_be_reused_under_current_name(self):
        recovery.snapshot(INVOCATION)
        path = recovery.RUNTIME_DIR / (INVOCATION + ".json")
        path.rename(recovery.RUNTIME_DIR / (NEXT_INVOCATION + ".json"))
        self.states[WEB] = state("inactive")
        recovery.restore(NEXT_INVOCATION)
        self.assertEqual(self.started, [])

    def test_native_database_restart_backoff_allows_only_previously_serving_site(self):
        # An inactive/dead cluster is recoverable if it was serving before apt.
        # A cluster deliberately stopped before the snapshot must stay stopped.
        cases = (
            ("active", "activating", "auto-restart", False, [WEB]),
            ("active", "activating", "auto-restart-queued", False, [WEB]),
            ("active", "activating", "start-pre", False, []),
            ("active", "activating", "auto-restart", True, []),
            ("inactive", "inactive", "dead", False, []),
        )
        for initial, active, sub_state, held, expected in cases:
            with self.subTest(initial=initial, active=active, sub_state=sub_state, held=held):
                self.started.clear()
                recovery.MEMBER_PAUSE.unlink(missing_ok=True)
                self.states[CLUSTER] = state(initial)
                self.states[WEB] = state()
                recovery.snapshot(INVOCATION)
                self.states[CLUSTER] = state(active, sub_state=sub_state)
                self.states[WEB] = state("inactive")
                if held:
                    recovery.MEMBER_PAUSE.touch()
                recovery.restore(INVOCATION)
                self.assertEqual(self.started, expected)

    def test_site_queues_behind_slow_previously_serving_cluster(self):
        recovery.snapshot(INVOCATION)
        self.states[CLUSTER] = state("inactive")
        self.states[WEB] = state("inactive")
        self.pending_starts[CLUSTER] = state("activating", job="12")
        self.cluster_job = f"12 {CLUSTER} start running"
        self.pending_starts[WEB] = state("inactive", job="13")
        self.database_ready = False
        self.assertIs(recovery.restore(INVOCATION), False)
        self.assertEqual(self.started, [CLUSTER, WEB])
        self.assertIn("member PostgreSQL socket: unavailable", self.messages)
        self.assertIn("mobileconfig loopback: ready", self.messages)

    def test_cluster_can_finish_start_between_state_and_job_observations(self):
        recovery.snapshot(INVOCATION)
        self.states[CLUSTER] = state("activating", job="12")
        self.states[WEB] = state("inactive")

        def finish_cluster_then_observe(*args, **kwargs):
            if args[-2:] == ("list-jobs", CLUSTER):
                self.states[CLUSTER] = state()
            return self.readiness_command(*args, **kwargs)

        self.override(recovery, "run_command", side_effect=finish_cluster_then_observe)
        self.assertIs(recovery.restore(INVOCATION), True)
        self.assertEqual(self.started, [WEB])

    def test_unreadable_pending_job_keeps_dependent_stopped(self):
        recovery.snapshot(INVOCATION)
        self.states[CLUSTER] = state("inactive")
        self.states[WEB] = state("inactive")
        self.pending_starts[CLUSTER] = state("activating", job="12")
        self.cluster_job = None
        self.assertIs(recovery.restore(INVOCATION), False)
        self.assertEqual(self.started, [CLUSTER])

    def test_outstanding_cluster_stop_prevents_dependent_start(self):
        recovery.snapshot(INVOCATION)
        self.states[CLUSTER] = state("active", job="12")
        self.cluster_job = f"12 {CLUSTER} stop waiting"
        self.states[WEB] = state("inactive")
        self.states[POSTGRES] = state("inactive")
        recovery.restore(INVOCATION)
        self.assertEqual(self.started, [])

    def test_active_database_with_failed_probe_allows_down_site_to_start(self):
        recovery.snapshot(INVOCATION)
        self.database_ready = False
        self.states[WEB] = state("inactive")
        self.states[MOBILE] = state("failed")
        self.assertIs(recovery.restore(INVOCATION), False)
        self.assertEqual(self.started, [WEB, MOBILE])
        self.assertIn("member PostgreSQL socket: unavailable", self.messages)
        self.assertIn("mobileconfig loopback: ready", self.messages)

    def test_failed_website_health_check_leaves_healthy_neighbours_serving(self):
        recovery.snapshot(INVOCATION)
        self.unavailable_urls.add("http://127.0.0.1:5080/healthz")
        self.assertIs(recovery.restore(INVOCATION), False)
        self.assertEqual(self.started, [])
        self.assertIn("website loopback: unavailable", self.messages)
        self.assertIn("Xray 8443 certificate handshake: ready", self.messages)

    def test_member_profile_failure_with_healthy_web_process_is_reported(self):
        recovery.snapshot(INVOCATION)
        self.unavailable_paths.add("/u/hero/Dj")
        exit_status = self.run_phase("restore")
        self.assertIn("/u/hero/Dj", [urlsplit(url).path for url in self.checked_urls])
        self.assertEqual(exit_status, 1)
        self.assertIn("website loopback: ready", self.messages)
        self.assertEqual(self.started, [])

    def test_permanent_profile_alias_checks_its_canonical_profile_on_loopback(self):
        probe = recovery.readiness_checks({CLUSTER, WEB, NGINX})["member profile through nginx"]
        canonical_path = "/u/hero/Test-Member"
        canonical = NGINX_UPSTREAM + canonical_path
        for code, location in (("302", canonical), ("301", "https://heroeswatch.net" + canonical_path)):
            with self.subTest(code=code, location=location):
                self.redirects[PROFILE] = (code, location)
                self.checked_urls.clear()
                self.assertTrue(probe())
                self.assertEqual(self.checked_urls, [PROFILE, canonical])
        self.unavailable_urls.add(canonical)
        self.assertFalse(probe())

    def test_profile_alias_rejects_external_or_unrelated_destinations(self):
        probe = recovery.readiness_checks({CLUSTER, WEB, NGINX})["member profile through nginx"]
        for location in ("https://other.invalid/u/hero/Test-Member",
                         NGINX_UPSTREAM + "/login", "https://heroeswatch.net/about"):
            with self.subTest(location=location):
                self.redirects[PROFILE] = ("302", location)
                self.checked_urls.clear()
                self.assertFalse(probe())
                self.assertEqual(self.checked_urls, [PROFILE])

    def test_busy_website_promotion_lock_prevents_cli_recovery(self):
        recovery.snapshot(INVOCATION)
        self.states[NGINX] = state("inactive")
        with recovery.PROMOTION_LOCK.open("r+b") as holder:
            fcntl.flock(holder, fcntl.LOCK_EX)
            self.assertEqual(self.run_phase("restore"), 1)
        self.assertEqual(self.started, [])
        self.assertTrue(any("lock" in message and "busy" in message for message in self.messages))

    def test_package_failure_still_restores_services(self):
        recovery.snapshot(INVOCATION)
        self.states[NGINX] = state("inactive")
        with patch.dict(os.environ, SERVICE_RESULT="exit-code", EXIT_CODE="exited", EXIT_STATUS="1"):
            recovery.restore(INVOCATION)
        self.assertEqual(self.started, [NGINX])


if __name__ == "__main__":
    unittest.main()
