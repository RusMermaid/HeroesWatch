"""Rootless loopback checks for the Ubuntu nginx site, using a synthetic origin."""

import http.client
import re
import socket
import subprocess
import tempfile
import threading
import time
from concurrent.futures import ThreadPoolExecutor
from contextlib import closing, contextmanager
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

WEB = Path(__file__).resolve().parents[1]
LOCAL = "127.0.0.1"
MARKER = "synthetic-private-value"


class Origin(BaseHTTPRequestHandler):
    admitted = threading.Semaphore(0)
    release = threading.Event()

    def do_GET(self):
        if self.path == "/account?hold":
            self.admitted.release()
            self.release.wait(10)
        self.rfile.read(int(self.headers.get("Content-Length", 0)))
        forwarded = self.headers.get("X-Forwarded-For") == LOCAL and self.headers.get("X-Forwarded-Proto") == "https"
        unsolicited = any(header in self.headers for header in ("Forwarded", "X-Real-IP", "X-Forwarded-Host"))
        if self.path == "/origin-busy":
            self.send_response(429)
            self.send_header("Retry-After", "7")
        else:
            self.send_response(200 if forwarded and not unsolicited else 400)
        self.send_header("Cache-Control", "public, max-age=3600")
        self.send_header("Referrer-Policy", "same-origin")
        self.end_headers()
        if self.command != "HEAD":
            self.wfile.write(self.path.encode())

    do_HEAD = do_POST = do_PUT = do_GET

    def log_message(self, *args):
        pass


@contextmanager
def nginx(directory, origin):
    # Reserve distinct ephemeral loopback ports while adapting only the deployment paths.
    with socket.socket() as http, socket.socket() as site:
        http.bind((LOCAL, 0))
        site.bind((LOCAL, 0))
        clear, edge = http.getsockname()[1], site.getsockname()[1]
        config = (WEB / "deploy/nginx.conf").read_text()
        config = config.replace("listen [::]:80 default_server;", "")
        config = config.replace("listen 80 ", f"listen {LOCAL}:{clear} ")
        config = config.replace(f"{LOCAL}:18081", f"{LOCAL}:{edge}")
        config = config.replace(f"{LOCAL}:5080", f"{LOCAL}:{origin}")
        config = config.replace("/var/log/nginx/heroeswatch", str(directory))
        config = config.replace("/var/lib/heroeswatch-acme", str(directory))
        config = config.replace("/var/lib/heroeswatch-search", str(directory / "verification"))
        assert set(re.findall(r"\blisten\s+(\S+?)[;\s]", config)) == {f"{LOCAL}:{clear}", f"{LOCAL}:{edge}"}
        assert re.findall(r"\bproxy_pass\s+(\S+);", config) == [f"http://{LOCAL}:{origin}"]
        (directory / "nginx.conf").write_text("""
            daemon off;
            master_process off;
            pid nginx.pid;
            error_log stderr crit;
            events { worker_connections 256; }
            http {
                access_log off;
                client_body_temp_path body;
                proxy_temp_path proxy;
                fastcgi_temp_path fastcgi;
                scgi_temp_path scgi;
                uwsgi_temp_path uwsgi;
        """ + config + "\n}\n")
        command = ["nginx", "-p", f"{directory}/", "-e", "stderr", "-c", "nginx.conf"]
        subprocess.run(command + ["-t"], check=True)
    with subprocess.Popen(command) as process:
        try:
            for _ in range(100):
                if process.poll() is not None:
                    raise RuntimeError("nginx exited during startup")
                try:
                    socket.create_connection((LOCAL, edge), timeout=1).close()
                    break
                except ConnectionRefusedError:
                    time.sleep(0.02)
            else:
                raise TimeoutError("nginx did not start")
            yield clear, edge
        finally:
            process.terminate()
            process.wait(timeout=5)


def check_policy(headers):
    policy = headers["Content-Security-Policy"]
    assert {rule.strip() for rule in policy.split(";")} == {
        "default-src 'self'", "base-uri 'self'", "object-src 'none'", "script-src 'self'",
        "style-src 'self'", "frame-ancestors 'self'", "frame-src https://www.youtube-nocookie.com",
    }, policy
    assert headers["Content-Security-Policy-Report-Only"] == (
        "form-action 'self' https://accounts.google.com https://oauth.yandex.com"
    )


def check(directory, clear, edge):
    def request(path, method="GET", body=None, *, port=edge, host="heroeswatch.net", status=200, channel=None):
        headers = {"Host": host, "Referer": MARKER, "Forwarded": MARKER, "X-Forwarded-For": MARKER,
                   "X-Real-IP": MARKER, "X-Forwarded-Host": MARKER, "Content-Type": "application/x-www-form-urlencoded"}
        conn = channel or http.client.HTTPConnection(LOCAL, port, timeout=5)
        try:
            conn.request(method, path, body=body, headers=headers)
            response = conn.getresponse()
            data = response.read()
            if status is not None:
                assert response.status == status, (path, response.status, status)
            if port == edge and response.status == 200 and method != "HEAD":
                assert data == path.encode()
            return response
        finally:
            if channel is None:
                conn.close()

    verification = directory / "verification"
    verification.mkdir()
    for name, kind in (("google" + "0" * 16 + ".html", "text/html"), ("1" * 32 + ".txt", "text/plain")):
        path = "/" + name
        request(path, status=404)
        (verification / name).write_text(path)
        assert request(path).headers.get_content_type() == kind
        request(path, "HEAD")
        request(path, "POST", status=405)
    (verification / "unrelated.txt").write_text("Private fixture")
    request("/unrelated.txt")  # The application, not the verification directory, must serve this path.
    challenge = "/.well-known/acme-challenge/sample"
    (directory / challenge[1:]).parent.mkdir(parents=True)
    (directory / challenge[1:]).write_text("test")
    request(challenge, port=clear, host="159.198.39.12")
    legacy = "/?game=olden-era"
    for options in ({"port": clear}, {"host": "www.heroeswatch.net"}):
        redirect = request(legacy, status=308, **options)
        assert redirect.headers["Location"] == "https://heroeswatch.net" + legacy
    request("/", host="unknown.invalid", status=404)
    check_policy(request(legacy).headers)
    request("/healthz", "HEAD")
    request(f"/u/hero/{MARKER}")
    request("/account?handler=SaveCommunityProfile", "POST", b"url=" + b"a" * 512)
    request("/login", "POST", b"x" * 16384)
    request("/login", "POST", b"x" * 16385, status=413)
    assert request("/login", "PUT", status=405).headers["Allow"] == "GET, HEAD, POST"
    assert request("/", "POST", status=405).headers["Allow"] == "GET, HEAD"

    public = WEB / "wwwroot"
    assets = ["/" + path.relative_to(public).as_posix() for path in public.rglob("*") if path.is_file()]
    with ThreadPoolExecutor(6) as pool:
        for response in pool.map(request, assets):
            assert response.headers["Cache-Control"] == "public, max-age=3600"

    origin_busy = request("/origin-busy", status=429).headers
    check_policy(origin_busy)
    assert origin_busy.get_all("Retry-After") == ["7"] and origin_busy["Cache-Control"] == "private, no-store"

    # Twelve active account reads must not consume another client's allowance.
    with ThreadPoolExecutor(12) as pool:
        held = [pool.submit(request, "/account?hold") for _ in range(12)]
        try:
            for _ in held:
                assert Origin.admitted.acquire(timeout=3)
            request("/account")
            request("/account?handler=Logout", "POST")
        finally:
            Origin.release.set()
        for pending in held:
            pending.result()

    # Independent connections, including clients behind the same loopback fallback,
    # must not consume a shared rate budget on first use.
    for _ in range(32):
        request("/login?handler=Provider", "POST")

    # Both connections are already in use. Saturating one class on one socket
    # must leave the other socket and the other classes on this socket usable.
    for path, method, sibling in (
        ("/login", "GET", "/login?handler=ExternalComplete"),
        ("/login?handler=Verify", "POST", "/signin-yandex"),
        ("/login?handler=ExternalComplete", "GET", "/login"),
        ("/login?handler=Provider", "POST", "/signin-google"),
        ("/signin-google?code=" + MARKER, "GET", "/signin-yandex"),
        ("/signin-yandex?code=" + MARKER, "GET", "/login?handler=ExternalComplete"),
    ):
        with (
            closing(http.client.HTTPConnection(LOCAL, edge, timeout=5)) as hot,
            closing(http.client.HTTPConnection(LOCAL, edge, timeout=5)) as other,
        ):
            for channel in (hot, other):
                request("/", channel=channel)
                request(path, method, channel=channel)
            sockets = (hot.sock, other.sock)
            assert all(sockets)
            for i in range(40):
                target = f"/login?handler=unknown{i}" if path.endswith("=Provider") else path
                response = request(target, method, channel=hot, status=None)
                if response.status == 429:
                    break
                assert response.status == 200
            else:
                raise AssertionError("A rapid burst on a reused connection was never limited")
            busy = response.headers
            check_policy(busy)
            assert busy["Retry-After"] == "2" and busy["Cache-Control"] == "private, no-store"
            assert busy["Referrer-Policy"] == "no-referrer"
            request(path, method, channel=other)
            request(sibling, channel=hot)
            assert (hot.sock, other.sock) == sockets

    for path in ("/signin-google", "/signin-yandex", "/login?handler=ExternalComplete"):
        callback = request(path + ("&" if "?" in path else "?") + "code=" + MARKER).headers
        assert callback["Cache-Control"] == "private, no-store" and callback["Referrer-Policy"] == "no-referrer"
        assert callback["X-Frame-Options"] == "SAMEORIGIN" and callback["X-Content-Type-Options"] == "nosniff"
        assert callback["Strict-Transport-Security"]
        check_policy(callback)
    request("/login?handler=Verify", "POST")
    request("/account?handler=ConfirmProviderLink", "POST")
    request("/healthz")
    request("/")


if __name__ == "__main__":
    with (
        tempfile.TemporaryDirectory(prefix="hw-nginx-", dir="/tmp") as root,
        ThreadingHTTPServer((LOCAL, 0), Origin) as server,
    ):
        directory = Path(root)
        threading.Thread(target=server.serve_forever, daemon=True).start()
        try:
            with nginx(directory, server.server_port) as ports:
                check(directory, *ports)
        finally:
            server.shutdown()
        access = (directory / "access.log").read_text()
        failures = (directory / "failures.log").read_text()
        assert MARKER not in access + failures
        routes = {line.split()[2] for line in access.splitlines()}
        assert routes == {"/login", "/account", "/healthz", "/signin-google", "/signin-yandex", "asset", "page"}, routes
        assert " 413 " in failures and " 405 " in failures and " 429 " not in access
        print("Isolated nginx limits, forwarding, routes, headers and logging passed.")
