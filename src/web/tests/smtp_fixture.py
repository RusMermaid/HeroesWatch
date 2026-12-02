"""Authenticated SMTP capture on loopback with an ephemeral TLS certificate."""

import base64
import email
import os
import re
import socketserver
import ssl
import subprocess
import threading
from contextlib import contextmanager
from email import policy
from queue import Queue


SMTP_USER = b"heroeswatch-fixture"
SMTP_PASSWORD = b"loopback-test-only"
SMTP_SENDER = "login@example.test"
NOTICE_SUBJECT = "A sign-in method was added to your Heroes Watch account"


class SmtpConnection(socketserver.BaseRequestHandler):
    def handle(self):
        connection = self.request
        connection.settimeout(10)
        stream = connection.makefile("rwb", buffering=0)
        encrypted = authenticated = False
        recipient = None
        try:
            stream.write(b"220 localhost Heroes Watch test mail\r\n")
            while line := stream.readline():
                command, _, value = line.rstrip(b"\r\n").partition(b" ")
                command = command.upper()
                if command in (b"EHLO", b"HELO"):
                    capability = b"AUTH LOGIN" if encrypted else b"STARTTLS"
                    stream.write(b"250-localhost\r\n250 " + capability + b"\r\n")
                elif command == b"STARTTLS" and not encrypted:
                    stream.write(b"220 Begin TLS\r\n")
                    stream.close()
                    connection = self.server.tls.wrap_socket(connection, server_side=True)
                    stream = connection.makefile("rwb", buffering=0)
                    encrypted = True
                elif command == b"AUTH" and encrypted:
                    method, _, username = value.partition(b" ")
                    assert method.upper() == b"LOGIN"
                    if not username:
                        stream.write(b"334 VXNlcm5hbWU6\r\n")
                        username = stream.readline()
                    assert base64.b64decode(username) == SMTP_USER
                    stream.write(b"334 UGFzc3dvcmQ6\r\n")
                    assert base64.b64decode(stream.readline()) == SMTP_PASSWORD
                    authenticated = True
                    stream.write(b"235 Authenticated\r\n")
                elif command == b"MAIL" and authenticated:
                    assert value.decode("ascii").casefold().split(" ", 1)[0] == f"from:<{SMTP_SENDER}>"
                    stream.write(b"250 Sender accepted\r\n")
                elif command == b"RCPT" and authenticated:
                    address = value.split(b" ", 1)[0]
                    assert address.upper().startswith(b"TO:<") and address.endswith(b">")
                    recipient = address[4:-1].decode("ascii")
                    assert recipient.endswith("@example.test")
                    stream.write(b"250 Recipient accepted\r\n")
                elif command == b"DATA" and recipient is not None:
                    stream.write(b"354 Send message\r\n")
                    body = bytearray()
                    while (data := stream.readline()) and data != b".\r\n":
                        body.extend(data[1:] if data.startswith(b"..") else data)
                    message = email.message_from_bytes(body, policy=policy.default)
                    text_part = message.get_body(preferencelist=("plain",))
                    assert text_part is not None
                    text = text_part.get_content()
                    if str(message["Subject"]) == NOTICE_SUBJECT:
                        accepted = self.server.capture_notice(recipient, str(message["Message-ID"]), text)
                        status = b"250 Captured\r\n" if accepted else b"451 Fixture notice retry\r\n"
                    else:
                        self.server.capture_code(recipient, text)
                        status = b"250 Captured\r\n"
                    recipient = None
                    stream.write(status)
                elif command == b"RSET":
                    recipient = None
                    stream.write(b"250 Reset\r\n")
                elif command == b"QUIT":
                    stream.write(b"221 Goodbye\r\n")
                    break
                else:
                    raise AssertionError(f"Unexpected fixture SMTP command: {command!r}")
        except Exception as error:
            self.server.codes.put(error)
        finally:
            stream.close()
            connection.close()


class SmtpServer(socketserver.ThreadingTCPServer):
    daemon_threads = True

    def __init__(self, tls, mirrors, refuse_notice_once):
        self.tls = tls
        self.codes = Queue()
        self.notices = Queue()
        self.mirrors = mirrors
        self.refuse_notice_once = refuse_notice_once
        self.notice_lock = threading.Lock()
        super().__init__(("127.0.0.1", 0), SmtpConnection)

    def capture_code(self, recipient, text):
        assert re.search(r"expires in (?:5|five) minutes", text, re.IGNORECASE), (
            "Sign-in email must state its five-minute expiry."
        )
        hits = re.findall(r"\b[0-9]{8}\b", text)
        assert len(hits) == 1
        if recipient in self.mirrors:
            # The in-process ASP.NET fixture reads only its own disposable mailbox.
            path = self.mirrors[recipient]
            path.write_text(hits[0], encoding="ascii")
            path.chmod(0o600)
        else:
            self.codes.put((recipient, hits[0]))

    def capture_notice(self, recipient, message_id, text):
        with self.notice_lock:
            accepted = recipient != self.refuse_notice_once
            if not accepted:
                self.refuse_notice_once = None
        self.notices.put((recipient, message_id, text, accepted))
        return accepted

    def read_notice(self, expected_recipient):
        recipient, message_id, text, accepted = self.notices.get(timeout=13)
        assert recipient == expected_recipient
        return message_id, text, accepted

    def read_code(self, expected_recipient):
        result = self.codes.get(timeout=10)
        if isinstance(result, Exception):
            raise AssertionError("The test SMTP exchange failed.") from result
        recipient, code = result
        assert recipient == expected_recipient
        return code


@contextmanager
def smtp_fixture(directory, *, mirrors=None, refuse_notice_once=None):
    certificate = directory / "smtp-cert.pem"
    key = directory / "smtp-key.pem"
    subprocess.run([
        "openssl", "req", "-x509", "-newkey", "rsa:2048", "-sha256", "-days", "1",
        "-nodes", "-subj", "/CN=127.0.0.1", "-addext", "subjectAltName=IP:127.0.0.1",
        "-keyout", str(key), "-out", str(certificate),
    ], check=True, capture_output=True, timeout=10)
    os.chmod(key, 0o600)
    tls = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    tls.load_cert_chain(certificate, key)
    with SmtpServer(tls, mirrors or {}, refuse_notice_once) as server:
        thread = threading.Thread(target=server.serve_forever, daemon=True)
        thread.start()
        try:
            yield server, {
                "SSL_CERT_FILE": str(certificate),
                "Accounts__Mail__Host": "127.0.0.1",
                "Accounts__Mail__Port": str(server.server_address[1]),
                "Accounts__Mail__FromAddress": SMTP_SENDER,
                "Accounts__Mail__Username": SMTP_USER.decode("ascii"),
                "Accounts__Mail__Password": SMTP_PASSWORD.decode("ascii"),
            }
        finally:
            server.shutdown()
            thread.join()
