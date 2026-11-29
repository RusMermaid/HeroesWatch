"""Exercise membership and provider entry points against the published application."""

import argparse
import json
import os
import subprocess
import tempfile
from copy import copy
from dataclasses import dataclass
from email.utils import parsedate_to_datetime
from http.cookiejar import CookieJar
from http.cookies import SimpleCookie
from pathlib import Path
from urllib.error import HTTPError
from urllib.parse import parse_qs, urlencode, urljoin, urlsplit
from urllib.request import HTTPCookieProcessor, HTTPRedirectHandler, Request, build_opener

from game_navigation import NavigationPage, expect, site_url
from smtp_fixture import smtp_fixture


EMAIL = "reader@example.test"
OTHER_EMAIL = "Reader@example.test"
COMMUNITY_HANDLE = "FixtureForumMember"


class NoRedirect(HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        return None


@dataclass
class WebResponse:
    status: int
    location: str | None
    page: NavigationPage
    cache_control: str
    date: str
    set_cookies: tuple[str, ...]


class BrowserSession:
    def __init__(self, base, cookies=()):
        self.base = base
        self.cookies = CookieJar()
        for cookie in cookies:
            self.cookies.set_cookie(copy(cookie))
        self.opener = build_opener(HTTPCookieProcessor(self.cookies), NoRedirect())

    def request(self, path, fields=None):
        content = None if fields is None else urlencode(fields).encode("utf-8")
        try:
            response = self.opener.open(Request(urljoin(self.base, path), data=content), timeout=15)
        except HTTPError as error:
            response = error
        with response:
            return WebResponse(response.code, response.headers.get("Location"),
                               NavigationPage(response.read().decode("utf-8")),
                               response.headers.get("Cache-Control", ""),
                               response.headers.get("Date", ""),
                               tuple(response.headers.get_all("Set-Cookie", ())))

    def submit(self, path, handler, fields=None):
        response = self.request(path)
        expect(response.status, 200, f"open the {handler} form")
        actions = [
            form.attrs["action"] for form in response.page.select("form", inside="#main-content")
            if parse_qs(urlsplit(form.attrs.get("action", "")).query).get("handler") == [handler]
        ]
        expect(bool(actions), True, f"{handler} form action")
        tokens = response.page.select("input", inside="form")
        token = next(field.attrs["value"] for field in tokens
                     if field.attrs.get("name") == "__RequestVerificationToken")
        return self.request(actions[0], {"__RequestVerificationToken": token, **(fields or {})})


def redirects_to(response, path, description):
    expect(response.status, 302, description)
    expect(urlsplit(response.location or "").path.lower(), path, description)


def main_page_text(response):
    return next(element.text for element in response.page.select("#main-content"))


def expect_cookie_lifetime(response, matches_name, seconds, description):
    cookies = [cookie for header in response.set_cookies for name, cookie in SimpleCookie(header).items()
               if matches_name(name)]
    expect(len(cookies), 1, description)
    cookie = cookies[0]
    expect(bool(cookie["httponly"]), True, description + " HttpOnly flag")
    if cookie["max-age"]:
        remaining = int(cookie["max-age"])
    else:
        assert cookie["expires"] and response.date, f"{description} needs a dated expiry"
        expiry = parsedate_to_datetime(cookie["expires"])
        issued = parsedate_to_datetime(response.date)
        remaining = (expiry - issued).total_seconds()
    assert seconds - 3 <= remaining <= seconds + 1, f"{description} expires after {remaining} seconds"


def expect_member_cookie(response):
    expect_cookie_lifetime(response, lambda name: name.endswith(".Session"), 86_400,
                           "persistent member session")


def load_community_fixture(published, work, data_directory):
    roster = work / "fixture-community.json"
    roster.write_text(json.dumps([{"email": EMAIL, "handle": COMMUNITY_HANDLE}]), encoding="utf-8")
    command = ["dotnet", "HeroesWatch.Web.dll", "accounts", "import-community", "--input", str(roster)]
    environment = os.environ | {"Accounts__DataDirectory": str(data_directory)}
    for count in (1, 0):
        result = subprocess.run(command, cwd=published, env=environment,
                                capture_output=True, text=True, check=True, timeout=20)
        expect(result.stdout.split()[:2], ["Added", str(count)], "idempotent roster import")
    roster.write_text(json.dumps([
        {"email": OTHER_EMAIL, "handle": "OtherFixtureMember"},
        {"email": "conflict@example.test", "handle": COMMUNITY_HANDLE},
    ]), encoding="utf-8")
    rejected = subprocess.run(command, cwd=published, env=environment, capture_output=True, timeout=20)
    expect(rejected.returncode, 1, "conflicting roster import is rejected")


def check_signed_out_pages(base):
    browser = BrowserSession(base)
    redirects_to(browser.request("/account"), "/login", "signed-out account page")
    login = browser.request("/login")
    expect(login.status, 200, "sign-in page")
    expect(len(login.page.select("h1", inside="#main-content")), 1, "one sign-in heading")
    content = main_page_text(login).casefold()
    for method in ("google", "yandex", "email", "heroes community"):
        expect(method in content, True, f"{method} is described on Login")
    active_forms = [urlsplit(form.attrs.get("action", "")).query
                    for form in login.page.select("form", inside="#main-content")]
    expect(not any("handler=Provider" in query or "handler=SendCode" in query
                   for query in active_forms), True, "unconfigured login methods are inactive")


def check_provider_entry(base):
    for provider, host in (("Google", "accounts.google.com"), ("Yandex", "oauth.yandex.com")):
        browser = BrowserSession(base)
        response = browser.submit("/login", "Provider", {"provider": provider})
        expect(response.status, 302, f"{provider} starts delegated sign-in")
        target = urlsplit(response.location or "")
        expect(target.scheme, "https", f"{provider} sign-in uses its secure endpoint")
        expect(target.netloc, host, f"{provider} official endpoint")
        query = parse_qs(target.query)
        expect(query.get("response_type"), ["code"], f"{provider} authorization code flow")
        expect(query.get("code_challenge_method"), ["S256"], f"{provider} PKCE")
        expect(bool(query.get("code_challenge")), True, f"{provider} PKCE challenge")
        expect(bool(query.get("state")), True, f"{provider} callback state")
        expect(query.get("redirect_uri"), [f"{base}/signin-{provider.lower()}"],
               f"{provider} application callback")
        expect_cookie_lifetime(response, lambda name: name.startswith(".AspNetCore.Correlation."), 300,
                               f"{provider} correlation cookie")
        expect_cookie_lifetime(response, lambda name: name == "HeroesWatch.Dev.Flow", 300,
                               f"{provider} sign-in proof cookie")


def check_email_and_roster(base, mail):
    reader = BrowserSession(base)
    issued = reader.submit("/login", "SendCode", {"Email": "reader@EXAMPLE.TEST"})
    redirects_to(issued, "/login", "email code request")
    expect_cookie_lifetime(issued, lambda name: name == "HeroesWatch.Dev.Flow", 300, "email proof cookie")
    code = mail.read_code(EMAIL)
    wrong_code = "00000000" if code != "00000000" else "00000001"
    wrong = reader.submit("/login", "Verify", {"Code": wrong_code})
    expect(wrong.status, 200, "wrong code returns to the same form")
    expect(any(header.startswith("HeroesWatch.Dev.Flow=") for header in wrong.set_cookies),
           False, "wrong code does not extend the proof cookie")
    redirects_to(reader.request("/account"), "/login", "wrong code never authenticates")
    stale_browser = BrowserSession(base, reader.cookies)

    other = BrowserSession(base)
    redirects_to(other.submit("/login", "SendCode", {"Email": OTHER_EMAIL}), "/login",
                 "second member's email code request")
    other_code = mail.read_code(OTHER_EMAIL)
    if code != other_code:
        expect(other.submit("/login", "Verify", {"Code": code}).status, 200,
               "code from a different browser's challenge never authenticates")
    redirects_to(other.submit("/login", "Verify", {"Code": other_code}), "/account",
                 "second member signs in")
    other_account = other.request("/account")
    expect(COMMUNITY_HANDLE in main_page_text(other_account), False, "roster entries are private")
    expect("OtherFixtureMember" in main_page_text(other_account), False, "rejected roster import is atomic")
    profile = f"https://heroescommunity.com/member.php3?action=viewprofile&UserName={COMMUNITY_HANDLE}"
    redirects_to(other.submit("/account", "SaveCommunityProfile", {"CommunityProfile": profile}),
                 "/account", "save voluntary public profile bookmark")
    bookmarked = other.request("/account")
    expect(any(f"UserName={COMMUNITY_HANDLE}" in href for href in bookmarked.page.hrefs("#main-content") if href),
           True, "owner sees their saved bookmark")
    expect(any("handler=ClaimCommunity" in form.attrs.get("action", "") for form in
               bookmarked.page.select("form", inside="#main-content")), False,
           "bookmarking the same handle never grants a forum transfer")

    signed_in = reader.submit("/login", "Verify", {"Code": code})
    redirects_to(signed_in, "/account", "sign in with verified email")
    expect_member_cookie(signed_in)
    reuse = stale_browser.submit("/login", "Verify", {"Code": code})
    redirects_to(stale_browser.request("/account"), "/login", "used code never authenticates again")
    assert reuse.status in (200, 302), "Consumed code must be handled in the sign-in flow"

    account = reader.request("/account")
    expect(account.status, 200, "member account page")
    expect_member_cookie(account)
    expect("no-store" in account.cache_control, True, "private account contents are not cacheable")
    expect(EMAIL in main_page_text(account).casefold(), True, "account displays own email")
    expect([a.attrs.get("href") for a in account.page.select("a", inside=".utility-nav") if a.text == "Account"],
           ["/account"], "signed-in utility navigation points to Account")
    expect(COMMUNITY_HANDLE in main_page_text(account), True, "matching verified member sees private roster entry")
    expect(not any(COMMUNITY_HANDLE in href for href in account.page.hrefs("#main-content") if href),
           True, "roster profile is only linked after member consent")
    expect(reader.request("/account?handler=ClaimCommunity", {}).status, 400,
           "claim requires an antiforgery token")
    redirects_to(reader.submit("/account", "ClaimCommunity"), "/account", "claim forum profile")
    linked = reader.request("/account")
    expect(any(f"UserName={COMMUNITY_HANDLE}" in href for href in linked.page.hrefs("#main-content") if href),
           True, "member sees the claimed forum profile link")

    expect(reader.request("/account?handler=Logout", {}).status, 400,
           "sign-out without an antiforgery token is refused")
    expect(reader.request("/account").status, 200, "refused sign-out preserves session")
    redirects_to(reader.submit("/account", "Logout"), "/login", "sign out")
    redirects_to(reader.request("/account"), "/login", "signed-out session loses account access")
    persistent = [cookie for cookie in other.cookies if not cookie.discard]
    assert any(cookie.name.endswith(".Session") for cookie in persistent), (
        "The member cookie must survive closing the browser."
    )
    return persistent


def run(published):
    args = argparse.Namespace(base_url=None, published=published)
    with site_url(args) as base:
        check_signed_out_pages(base)

    fake_oauth = {
        f"Authentication__{name}__{key}": "fixture-app-client"
        for name in ("Google", "Yandex") for key in ("ClientId", "ClientSecret")
    }
    with tempfile.TemporaryDirectory() as work_path, smtp_fixture(Path(work_path)) as (mail, mail_environment):
        work = Path(work_path)
        data = work / "member-data"
        load_community_fixture(published, work, data)
        test_environment = {
            "DOTNET_ENVIRONMENT": "Development", "ASPNETCORE_ENVIRONMENT": "Development",
            **fake_oauth, **mail_environment,
        }
        with site_url(args, extra_environment=test_environment, data_directory=data) as base:
            check_provider_entry(base)
            other_session = check_email_and_roster(base, mail)
        with site_url(args, extra_environment=test_environment, data_directory=data) as base:
            retained = BrowserSession(base, other_session).request("/account")
            expect(retained.status, 200, "member session survives a process restart")
            expect_member_cookie(retained)
            expect(OTHER_EMAIL in main_page_text(retained), True, "member persists across processes")
            expect(COMMUNITY_HANDLE in main_page_text(retained), True, "bookmark persists across processes")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("published", type=Path, help="dotnet publish output directory")
    run(parser.parse_args().published.resolve())
    print("Verified delegated sign-in entry points, email ownership, logout, and forum profile claims.")
