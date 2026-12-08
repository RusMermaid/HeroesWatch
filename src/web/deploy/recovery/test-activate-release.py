#!/usr/bin/env python3
"""Exercise release activation with disposable paths, a fake supervisor, and real HTTP."""
import fcntl
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import os
from pathlib import Path
import runpy
import subprocess
import tempfile
from threading import Thread
import unittest


class Interrupted(BaseException):
    """Simulate abrupt loss of the deployment process before ExecStopPost."""


class ReadinessHandler(BaseHTTPRequestHandler):
    def log_message(self, _format, *args):
        pass

    def do_GET(self):
        fixture = self.server.fixture
        self.assert_expected_host()
        status = 404
        if self.server.proxy and not fixture.proxy_available:
            status = 502
        elif self.path == "/healthz":
            status = 200
        elif self.path == fixture.script["PROFILE"]:
            if fixture.profile_redirect:
                self.send_response(302)
                self.send_header("Location", fixture.profile_redirect)
                self.end_headers()
                return
            status = 503 if fixture.bad_revision == fixture.running.name else 200
        elif self.path == "/u/hero/New-Handle":
            status = 200
        self.send_response(status)
        self.end_headers()

    def assert_expected_host(self):
        if self.headers.get("Host") != "heroeswatch.net":
            raise ValueError("Readiness request must target the website host.")


class ReleaseActivationChecks(unittest.TestCase):
    previous = "a" * 40
    candidate = "b" * 40

    def setUp(self):
        previous_umask = os.umask(0o077)
        self.addCleanup(os.umask, previous_umask)
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.base = Path(temporary.name) / "site"
        self.base.mkdir()
        (self.base / "releases").mkdir()
        self.proc = Path(temporary.name) / "proc"
        (self.proc / "42").mkdir(parents=True)
        self.hold = Path(temporary.name) / "hold"
        self.apt_state = "inactive"
        self.manager_state = "running"
        self.dependency_state = "active"
        self.website_job = ""
        self.website_result = "success"
        self.deferred_recovery = False
        self.guard_state = "active"
        self.proxy_available = True
        self.drop_proxy_after_restart = False
        self.bad_revision = None
        self.profile_redirect = None
        self.fail_candidate_start = False
        self.fail_fallback_start = False
        self.interrupt_candidate = False
        self.restart_count = 0
        self.running = self.install(self.previous)
        self.new_release = self.install(self.candidate)
        (self.base / "current").symlink_to(self.running)
        (self.proc / "42" / "cwd").symlink_to(self.running)
        module = runpy.run_path(str(Path(__file__).with_name("activate-release")))
        self.script = module["main"].__globals__
        self.script.update({
            "BASE": self.base,
            "PROC": self.proc,
            "MAINTENANCE": (self.hold,),
            "OWNER": os.geteuid(),
            "GROUP": os.getegid(),
            "READY_TIMEOUT": 0.2,
            "LOCK_WAIT": 0.1,
            "WEB_URL": self.serve(proxy=False),
            "PROXY_URL": self.serve(proxy=True),
            "run": self.run_command,
        })
        self.real_run = module["run"]

    def install(self, revision):
        path = self.base / "releases" / revision[:12]
        path.mkdir()
        self.write_assembly(path, revision)
        return path

    @staticmethod
    def write_assembly(path, revision):
        version = b"1.0.0+" + revision.encode("ascii")
        (path / "HeroesWatch.Web.dll").write_bytes(b"\x01\x00" + bytes([len(version)]) + version + b"\x00\x00")

    def serve(self, proxy):
        server = ThreadingHTTPServer(("127.0.0.1", 0), ReadinessHandler)
        server.proxy = proxy
        server.fixture = self
        thread = Thread(target=server.serve_forever, kwargs={"poll_interval": 0.02}, daemon=True)
        thread.start()
        self.addCleanup(server.server_close)
        self.addCleanup(server.shutdown)
        return f"http://127.0.0.1:{server.server_port}"

    def run_command(self, command, *args, timeout=5):
        if command != self.script["SYSTEMCTL"]:
            return self.real_run(command, *args, timeout=timeout)
        if args[0] == "is-system-running":
            return subprocess.CompletedProcess(args, 0, self.manager_state + "\n")
        if args[0] == "show":
            unit = args[-1]
            if unit == self.script["APT"]:
                result = {"ActiveState": self.apt_state}
            elif unit == self.script["BOOT_GUARD"]:
                result = {"ActiveState": self.guard_state}
            elif unit == "test-database.service":
                result = {"LoadState": "loaded", "ActiveState": self.dependency_state, "Job": ""}
            else:
                self.assertEqual(unit, self.script["WEB"])
                result = {
                    "LoadState": "loaded",
                    "UnitFileState": "enabled",
                    "DynamicUser": "yes",
                    "ProtectSystem": "strict",
                    "StateDirectory": "heroeswatch",
                    "ReadWritePaths": "",
                    "RootDirectory": "",
                    "RootImage": "",
                    "WorkingDirectory": self.base / "current",
                    "ExecStart": f"argv[]=/usr/bin/dotnet {self.base / 'current' / self.script['DLL']} ;",
                    "ActiveState": ("active" if self.running else
                                    ("failed" if self.website_result == "exit-code" else "inactive")),
                    "SubState": "running" if self.running else "dead",
                    "MainPID": "42" if self.running else "0",
                    "Job": self.website_job,
                    "Result": self.website_result,
                    "Wants": "test-database.service",
                }
            return subprocess.CompletedProcess(args, 0, "\n".join(f"{key}={value}" for key, value in result.items()))

        self.assertEqual(args[:2], ("--no-block", "--job-mode=fail"))
        if args[2:] == ("start", self.script["RECONCILE"]):
            self.deferred_recovery = True
            return subprocess.CompletedProcess(args, 0, "")
        self.assertIn(args[2], ("restart", "try-restart", "start"))
        self.assertEqual(args[3], self.script["WEB"])
        self.assertEqual(self.dependency_state, "active")
        if args[2] == "try-restart" and not self.running:
            return subprocess.CompletedProcess(args, 0, "")
        self.restart_count += 1
        self.running = self.script["current_target"]()
        self.website_result = "success"
        cwd = self.proc / "42" / "cwd"
        cwd.unlink()
        cwd.symlink_to(self.running)
        if ((self.fail_candidate_start and self.running == self.new_release)
                or (self.fail_fallback_start and self.running.name == self.previous[:12])):
            self.running = None
            self.website_result = "exit-code"
        if self.drop_proxy_after_restart:
            self.proxy_available = False
        if self.interrupt_candidate and self.running == self.new_release:
            raise Interrupted
        return subprocess.CompletedProcess(args, 0, "")

    def activate(self):
        self.script["main"]([self.candidate])

    def assert_release(self, revision, pending, restarts):
        self.assertEqual(self.script["current_target"]().name, revision[:12])
        self.assertEqual(self.script["pending_path"]().exists(), pending)
        self.assertEqual(self.restart_count, restarts)

    def test_successful_activation_and_idempotent_repeat(self):
        self.activate()
        self.activate()
        self.assert_release(self.candidate, pending=False, restarts=1)
        self.assertTrue((self.base / "releases" / self.previous[:12]).is_dir())

    def test_database_backed_readiness_failure_restores_previous_release(self):
        self.bad_revision = self.candidate[:12]
        with self.assertRaisesRegex(self.script["ReleaseError"], "failed website or member readiness"):
            self.activate()
        self.assert_release(self.previous, pending=False, restarts=2)

    def test_candidate_startup_failure_restores_previous_release(self):
        self.fail_candidate_start = True
        with self.assertRaisesRegex(self.script["ReleaseError"], "failed website or member readiness"):
            self.activate()
        self.assert_release(self.previous, pending=False, restarts=2)

    def test_exact_commit_is_required_even_with_matching_prefix(self):
        self.write_assembly(self.new_release, self.candidate[:12] + "c" * 28)
        with self.assertRaisesRegex(self.script["ReleaseError"], "Embedded commit"):
            self.activate()
        self.assert_release(self.previous, pending=False, restarts=0)

    def test_world_writable_and_symlinked_release_files_are_rejected(self):
        path = self.new_release / "unexpected"
        path.touch()
        path.chmod(0o666)
        with self.assertRaisesRegex(self.script["ReleaseError"], "Unsafe release path"):
            self.activate()
        path.unlink()
        path.symlink_to(self.hold)
        with self.assertRaisesRegex(self.script["ReleaseError"], "Unsafe release path"):
            self.activate()
        self.assert_release(self.previous, pending=False, restarts=0)

    def test_holds_apt_unready_guard_and_stopped_website_block_activation(self):
        self.hold.symlink_to(self.base / "missing-marker")
        with self.assertRaisesRegex(self.script["ReleaseError"], "maintenance hold"):
            self.activate()
        self.hold.unlink()
        self.apt_state = "activating"
        with self.assertRaisesRegex(self.script["ReleaseError"], "Unattended apt"):
            self.activate()
        self.apt_state = "inactive"
        self.guard_state = "inactive"
        with self.assertRaisesRegex(self.script["ReleaseError"], "boot recovery guard"):
            self.activate()
        self.guard_state = "active"
        self.running = None
        with self.assertRaisesRegex(self.script["ReleaseError"], "current website is stopped"):
            self.activate()
        self.assert_release(self.previous, pending=False, restarts=0)

    def test_lock_contention_blocks_another_activation(self):
        with (self.base / ".recovery.lock").open("w") as lock:
            fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
            with self.assertRaisesRegex(self.script["ReleaseError"], "operation holds the lock"):
                self.activate()
        self.assert_release(self.previous, pending=False, restarts=0)

    def test_interrupted_activation_is_recoverable_by_its_own_service(self):
        self.interrupt_candidate = True
        with self.assertRaises(Interrupted):
            self.activate()
        self.assert_release(self.candidate, pending=True, restarts=1)
        self.script["main"](["--recover", "c" * 40])
        self.assert_release(self.candidate, pending=True, restarts=1)
        self.script["main"](["--recover", self.candidate])
        self.script["main"](["--recover", self.candidate])
        self.assert_release(self.previous, pending=False, restarts=2)

    def test_interruption_before_switch_does_not_restart_a_ready_fallback(self):
        self.script["write_pending"](self.previous, self.candidate)
        self.script["main"](["--recover", self.candidate])
        self.assert_release(self.previous, pending=False, restarts=0)

    def test_boot_recovery_repairs_pointer_without_starting_web(self):
        self.interrupt_candidate = True
        with self.assertRaises(Interrupted):
            self.activate()
        self.running = None
        self.hold.touch()
        self.script["main"](["--recover-before-start"])
        self.assert_release(self.previous, pending=False, restarts=1)

    def test_recovery_under_hold_restores_pointer_without_restarting(self):
        self.interrupt_candidate = True
        with self.assertRaises(Interrupted):
            self.activate()
        self.hold.touch()
        with self.assertRaisesRegex(self.script["ReleaseError"], "restart deferred"):
            self.script["main"](["--recover", self.candidate])
        self.assert_release(self.previous, pending=True, restarts=1)
        self.hold.unlink()
        self.script["main"](["--recover", self.candidate])
        self.assert_release(self.previous, pending=False, restarts=2)

    def test_profile_readiness_follows_one_same_site_alias(self):
        self.profile_redirect = "/u/hero/New-Handle"
        self.activate()
        self.assert_release(self.candidate, pending=False, restarts=1)

    def test_profile_readiness_rejects_external_or_non_profile_redirect(self):
        for target in ("https://example.invalid/u/hero/New-Handle", "/privacy",
                       "/u/hero/a%2Fb", "/u/hero/%2e%2e", "/u/hero/New-Handle?private=1"):
            self.profile_redirect = target
            with self.assertRaisesRegex(self.script["ReleaseError"], "failed its baseline readiness"):
                self.activate()
        self.assert_release(self.previous, pending=False, restarts=0)

    def interrupt_during_apt(self):
        self.interrupt_candidate = True
        with self.assertRaises(Interrupted):
            self.activate()
        self.apt_state = "activating"
        self.script["main"](["--recover", self.candidate])
        self.assertTrue(self.deferred_recovery)
        self.assert_release(self.previous, pending=True, restarts=1)
        self.assertEqual(self.running, self.new_release)
        self.apt_state = "inactive"

    def test_reconciles_the_serving_candidate_after_apt(self):
        self.interrupt_during_apt()
        self.script["main"](["--reconcile"])
        self.assert_release(self.previous, pending=False, restarts=2)
        self.assertEqual(self.running.name, self.previous[:12])

    def test_apt_reconciliation_respects_stop_and_hold(self):
        self.interrupt_during_apt()
        self.hold.touch()
        with self.assertRaisesRegex(self.script["ReleaseError"], "restart deferred"):
            self.script["main"](["--reconcile"])
        self.assert_release(self.previous, pending=True, restarts=1)
        self.hold.unlink()
        self.running = None
        self.script["main"](["--reconcile"])
        self.assert_release(self.previous, pending=False, restarts=1)
        self.assertIsNone(self.running)

    def test_apt_reconciliation_starts_fallback_when_candidate_failed(self):
        self.interrupt_during_apt()
        self.running = None
        self.website_result = "exit-code"
        self.script["main"](["--reconcile"])
        self.assert_release(self.previous, pending=False, restarts=2)
        self.assertEqual(self.running.name, self.previous[:12])

    def test_apt_reconciliation_retains_the_journal_when_fallback_fails(self):
        self.interrupt_during_apt()
        self.running = None
        self.website_result = "exit-code"
        self.fail_fallback_start = True
        with self.assertRaisesRegex(self.script["ReleaseError"], "did not pass startup or readiness"):
            self.script["main"](["--reconcile"])
        self.assert_release(self.previous, pending=True, restarts=2)

    def test_apt_reconciliation_does_not_replace_a_pending_stop_job(self):
        self.interrupt_during_apt()
        self.website_job = "1234"
        with self.assertRaisesRegex(self.script["ReleaseError"], "job did not settle"):
            self.script["main"](["--reconcile"])
        self.assert_release(self.previous, pending=True, restarts=1)

    def test_shutdown_or_stopped_dependency_blocks_activation(self):
        self.manager_state = "stopping"
        with self.assertRaisesRegex(self.script["ReleaseError"], "shutdown is active"):
            self.activate()
        self.manager_state = "running"
        self.dependency_state = "inactive"
        with self.assertRaisesRegex(self.script["ReleaseError"], "requires available dependencies"):
            self.activate()
        self.assert_release(self.previous, pending=False, restarts=0)

    def test_nginx_only_failure_is_reported_without_another_restart(self):
        self.drop_proxy_after_restart = True
        with self.assertRaisesRegex(self.script["ReleaseError"], "nginx profile check failed"):
            self.activate()
        self.assert_release(self.candidate, pending=False, restarts=1)


if __name__ == "__main__":
    unittest.main()
