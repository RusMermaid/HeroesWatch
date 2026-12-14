"""Exercise membership and provider entry points against the published application."""

import argparse
import json
import os
import sqlite3
import subprocess
import tempfile
from concurrent.futures import ThreadPoolExecutor
from contextlib import closing
from copy import copy
from dataclasses import dataclass
from email.utils import parsedate_to_datetime
from http.cookiejar import CookieJar
from http.cookies import SimpleCookie
from pathlib import Path
from unicodedata import normalize
from urllib.error import HTTPError
from urllib.parse import parse_qs, unquote, urlencode, urljoin, urlsplit
from urllib.request import HTTPCookieProcessor, HTTPRedirectHandler, Request, build_opener

from game_navigation import NavigationPage, expect, site_url
from smtp_fixture import smtp_fixture


EMAIL = "reader@example.test"
OTHER_EMAIL = "Reader@example.test"
THIRD_EMAIL = "campaigner@example.test"
COMMUNITY_HANDLE = "FixtureForumMember"
LATE_COMMUNITY_HANDLE = "LateFixtureForumMember"
EMAIL_SHAPED_HANDLE = "forum-handle@example.test"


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


def expect_private_address_absent(response, address):
    for element in response.page.elements:
        fields = [element.text, *(unquote(value) for value in element.attrs.values() if value)]
        if any(address.casefold() in value.casefold() for value in fields):
            raise AssertionError("A private fixture address appeared in the rendered page.")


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


def import_community_roster(published, work, data_directory, entries, *, added=None):
    roster = work / "fixture-community.json"
    roster.write_text(json.dumps(entries), encoding="utf-8")
    result = subprocess.run(
        ["dotnet", "HeroesWatch.Web.dll", "accounts", "import-community", "--input", str(roster)],
        cwd=published,
        env=os.environ | {"Accounts__DataDirectory": str(data_directory)},
        capture_output=True, text=True, timeout=20,
    )
    if added is None:
        expect(result.returncode, 1, "conflicting roster import is rejected")
    else:
        result.check_returncode()
        expect(result.stdout.split()[:2], ["Added", str(added)], "community roster import count")


def load_community_fixture(published, work, data_directory):
    entries = [
        {"email": EMAIL, "handle": COMMUNITY_HANDLE},
        {"email": THIRD_EMAIL, "handle": EMAIL_SHAPED_HANDLE},
    ]
    for added in (2, 0):
        import_community_roster(published, work, data_directory, entries, added=added)
    import_community_roster(published, work, data_directory, [
        {"email": OTHER_EMAIL, "handle": "OtherFixtureMember"},
        {"email": "conflict@example.test", "handle": COMMUNITY_HANDLE},
    ])
    hold_fixture_forum_reads(data_directory)


def hold_fixture_forum_reads(data_directory):
    # Keep synthetic usernames off the real forum. ReputationChecks uses an in-process HTTP fixture for reads.
    with closing(sqlite3.connect(data_directory / "accounts.sqlite3")) as fixture_db:
        fixture_db.executescript("""
            CREATE TRIGGER hold_fixture_forum_reads AFTER INSERT ON member_forum_reputation
            BEGIN
                UPDATE member_forum_reputation SET next_attempt_at = 4102444800 WHERE member_id = NEW.member_id;
            END;
        """)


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
    from http.cookiejar import DefaultCookiePolicy

    browser = BrowserSession(base)
    # The fixture serves HTTP on loopback. Model the production HTTPS cookie jar for these local requests.
    browser.cookies.set_policy(DefaultCookiePolicy(secure_protocols=("https", "http")))
    previous = None
    for provider, host in (("Google", "accounts.google.com"), ("Yandex", "oauth.yandex.com")):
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
        active = [cookie for cookie in browser.cookies if cookie.name.startswith(".AspNetCore.Correlation.")]
        expect(len(active), 1, f"{provider} retains just the current framework correlation cookie")
        expect(active[0].name != previous and active[0].secure and active[0].path == "/", True,
               f"{provider} rotates the secure browser correlation cookie")
        previous = active[0].name
        expect_cookie_lifetime(response, lambda name: name == previous, 300, f"{provider} correlation cookie")
        expect_cookie_lifetime(response, lambda name: name == "HeroesWatch.Dev.Flow", 300,
                               f"{provider} sign-in proof cookie")


def expect_nickname_in_navigation(browser, nickname):
    for path in ("/", "/news", "/account"):
        response = browser.request(path)
        expect(response.status, 200, path)
        links = response.page.select(".member-link", inside=".utility-nav")
        expect(len(links), 1, f"{path} a single account destination")
        link = links[0]
        expect(link.parent.matches(".utility-nav"), True, f"{path} direct profile link")
        expect(link.attrs.get("aria-label", link.text), nickname, f"{path} accessible account link name")
        expect(link.text, nickname, f"{path} profile link contains only the nickname")
        href = link.attrs["href"]
        if nickname == "Choose nickname":
            expect(href, "/account", f"{path} choose a nickname in private settings")
        else:
            expect(href.startswith("/u/hero/"), True, f"{path} named profile is public")
            if path == "/account":
                expect(href in response.page.hrefs("#main-content"), True, "settings link to the same public profile")
        labels = [element.text for element in response.page.select(".utility-nickname", inside=".utility-nav")]
        expect(labels, [nickname], f"{path} visible account nickname")
        expect(response.page.select(".reputation-star", inside=".utility-nav"), [], f"{path} reputation is in the profile")
        expect("/login" in response.page.hrefs(".utility-nav"), False, f"{path} signed-in Login link")


def forum_profiles(response, *, private_shortcut=False):
    destinations = []
    for link in response.page.select("a", inside="#main-content"):
        destination = urlsplit(link.attrs.get("href", ""))
        if (destination.hostname, destination.path) != ("heroescommunity.com", "/member.php3"):
            continue
        query = parse_qs(destination.query)
        if query.get("action") == ["viewprofile"]:
            destinations.extend(query.get("UserName", []))
    if private_shortcut:
        labels = response.page.select("a", inside=".forum-verified")
    else:
        labels = response.page.select(".account-verified-community")
    handles = [label.text for label in labels]
    for handle in handles:
        expect(destinations.count(handle), 1, "a displayed forum identity has one direct external link")
    return handles


def check_reputation_award_cli(browser, published, work, data_directory):
    fixture = work / "fixture-awards.json"

    def award(entries, expected_status=0):
        fixture.write_text(json.dumps(entries), encoding="utf-8")
        result = subprocess.run(
            ["dotnet", "HeroesWatch.Web.dll", "accounts", "award-reputation", "--input", str(fixture)],
            cwd=published, env=os.environ | {"Accounts__DataDirectory": str(data_directory)},
            capture_output=True, timeout=20,
        )
        expect(result.returncode, expected_status, "local reputation operator command")

    def check_ledger(expected):
        with closing(sqlite3.connect(data_directory / "accounts.sqlite3")) as db:
            total, = db.execute("""
                SELECT COALESCE(SUM(a.points), 0) FROM members m
                LEFT JOIN reputation_awards a ON a.member_id = m.id WHERE m.email = ?
                """, (OTHER_EMAIL,)).fetchone()
        expect(total, expected, "legacy award ledger")
        account = browser.request("/account")
        expect(account.status, 200, "account reputation readback")
        expect([el.text for el in account.page.select(".news-reputation-value", inside="#news-reputation")],
               ["0"], "legacy awards never award News Reputation")

    initial = {"eventId": "fixture-grant", "email": OTHER_EMAIL, "points": 5, "reason": "Fixture review"}
    penalty = {"eventId": "fixture-penalty", "email": OTHER_EMAIL, "points": -8, "reason": "Fixture correction"}
    check_ledger(0)
    award([initial])
    check_ledger(5)
    award([initial])
    check_ledger(5)
    award([{**initial, "points": 7}], expected_status=1)
    check_ledger(5)
    award([penalty])
    check_ledger(-3)


def choose_distinct_nicknames(other, third):
    browsers = (other, third)
    inputs = ("NightFalcon", "ＮＩＧＨＴＦＡＬＣＯＮ")

    def submit(browser, nickname):
        return browser.submit("/account", "SaveNickname", {"Nickname": nickname})

    with ThreadPoolExecutor(max_workers=2) as pool:
        requests = [pool.submit(submit, browser, nickname) for browser, nickname in zip(browsers, inputs)]
        results = [request.result() for request in requests]
    expect(sorted(reply.status for reply in results), [200, 302], "only one equivalent nickname is accepted")

    names = []
    for browser, nickname, reply in zip(browsers, inputs, results):
        if reply.status == 302:
            redirects_to(reply, "/account", "choose unique nickname")
            names.append(nickname)
        else:
            alternate = "Лунныи\u0306Ястреб"
            redirects_to(submit(browser, alternate), "/account", "choose an alternate Unicode nickname")
            names.append(normalize("NFC", alternate))
    for browser, nickname in zip(browsers, names):
        expect_nickname_in_navigation(browser, nickname)
    return names[0]


def check_email_and_roster(base, mail, published, work, data):
    reader = BrowserSession(base)
    issued = reader.submit("/login", "SendCode", {"Email": "reader@EXAMPLE.TEST"})
    redirects_to(issued, "/login", "email code request")
    expect_cookie_lifetime(issued, lambda name: name == "HeroesWatch.Dev.Flow", 300, "email proof cookie")
    expect_private_address_absent(reader.request("/login"), EMAIL)
    code = mail.read_code(EMAIL)
    wrong_code = "00000000" if code != "00000000" else "00000001"
    wrong = reader.submit("/login", "Verify", {"Code": wrong_code})
    expect(wrong.status, 200, "wrong code returns to the same form")
    expect_private_address_absent(wrong, EMAIL)

    expect(any(header.startswith("HeroesWatch.Dev.Flow=") for header in wrong.set_cookies),
           False, "wrong code does not extend the proof cookie")
    redirects_to(reader.request("/account"), "/login", "wrong code never authenticates")
    stale_browser = BrowserSession(base, reader.cookies)
    pending_page = stale_browser.request("/login")
    stale_token = next(field.attrs["value"] for field in pending_page.page.select("input", inside="form")
                       if field.attrs.get("name") == "__RequestVerificationToken")


    other = BrowserSession(base)
    # A guest may carry a proposed public handle into settings. Only an explicit member POST saves it.
    name = "Harbour Scout"
    suggestion = {"CommunityProfile": "https://heroescommunity.com/member.php3?action=viewprofile&UserName=Harbour%20Scout"}
    expect(other.request("/login?handler=ConnectProfile", suggestion).status, 400, "draft antiforgery protection")
    invalid = other.submit("/login", "ConnectProfile", {"CommunityProfile": EMAIL_SHAPED_HANDLE})
    expect(invalid.status, 200, "invalid draft stays on Login")
    expect_private_address_absent(invalid, EMAIL_SHAPED_HANDLE)
    for action in ("cancel", "continue"):
        proposed = other.submit("/login", "ConnectProfile", suggestion)
        redirects_to(proposed, "/login", "profile proposal returns to sign-in")
        expect(urlsplit(proposed.location).query, "", "no handle in the login URL")
        expect_cookie_lifetime(proposed, lambda key: key == "HeroesWatch.Dev.CommunityDraft", 900, "profile draft")
        expect_private_address_absent(other.request("/login"), name)
        redirects_to(other.request("/account"), "/login", "a profile link never signs in a guest")
        if action == "cancel":
            redirects_to(other.submit("/login", "CancelProfile"), "/login", "discard a profile draft")
            expect(len(other.request("/login").page.select("#CommunityProfile")), 1, "draft cleared")

    redirects_to(other.submit("/login", "SendCode", {"Email": OTHER_EMAIL}), "/login",
                 "second member's email code request")
    other_code = mail.read_code(OTHER_EMAIL)
    if code != other_code:
        expect(other.submit("/login", "Verify", {"Code": code}).status, 200,
               "code from a different browser's challenge never authenticates")
    redirects_to(other.submit("/login", "Verify", {"Code": other_code}), "/account",
                 "second member signs in")
    other_account = other.request("/account")
    expect([entry.attrs.get("value") for entry in other_account.page.select("#CommunityProfile")], [name],
           "the decoded draft appears only in the signed-in member's editable field")
    expect(forum_profiles(other_account, private_shortcut=True), [], "a draft is not a saved connection")
    expect(other_account.page.select(".account-reputation-profile"), [], "a draft does not start forum updates")
    expect_private_address_absent(other.request("/account"), name)
    expect(COMMUNITY_HANDLE in main_page_text(other_account), False, "roster entries are private")
    expect("OtherFixtureMember" in main_page_text(other_account), False, "rejected roster import is atomic")
    expect(forum_profiles(other_account), [], "unmatched member has no verified forum profile")
    expect_nickname_in_navigation(other, "Choose nickname")
    expect(other.request("/account?handler=SaveNickname", {"Nickname": "Unwanted"}).status, 400,
           "choosing a nickname requires an antiforgery token")
    for unavailable in (COMMUNITY_HANDLE.lower(), "Look\u200but", "<Lookout>"):
        rejected = other.submit("/account", "SaveNickname", {"Nickname": unavailable})
        expect(rejected.status, 200, "reserved or invalid nickname returns to the chooser")
        expect([error.attrs.get("role") for error in rejected.page.select("#nickname-error")],
               ["alert"], "invalid nickname has an accessible field error")

    suggested = "FreeFixtureShortcut"
    redirects_to(other.submit("/account", "SaveCommunityProfile", {"CommunityProfile": suggested}), "/account",
                 "save a private shortcut before choosing a nickname")
    suggestion_page = other.request("/account")
    expect([element.attrs.get("value") for element in suggestion_page.page.select("#Nickname")],
           [suggested], "an available shortcut can populate the nickname form")
    expect(forum_profiles(suggestion_page), [], "a nickname suggestion does not verify the forum profile")
    expect_nickname_in_navigation(other, "Choose nickname")
    redirects_to(other.submit("/account", "SaveNickname", {"Nickname": suggested}), "/account",
                 "explicitly accept the suggested nickname")
    expect_nickname_in_navigation(other, suggested)

    third = BrowserSession(base)
    redirects_to(third.submit("/login", "SendCode", {"Email": THIRD_EMAIL}), "/login",
                 "third member's email code request")
    third_code = mail.read_code(THIRD_EMAIL)
    redirects_to(third.submit("/login", "Verify", {"Code": third_code}), "/account", "third member signs in")
    third_account = third.request("/account")
    expect(forum_profiles(third_account), [], "an email-shaped private forum handle is not a browser link")
    expect("Verified forum profile linked." in main_page_text(third_account), True,
           "the member keeps the approved link without exposing its address")
    expect_private_address_absent(third_account, EMAIL_SHAPED_HANDLE)
    expect_nickname_in_navigation(third, "Choose nickname")
    other_name = choose_distinct_nicknames(other, third)
    redirects_to(third.submit("/account", "SaveNickname", {"Nickname": THIRD_EMAIL}),
                 "/account", "a private email-shaped nickname can still be saved")
    expect_nickname_in_navigation(third, "My profile")
    expect_private_address_absent(third.request("/account"), THIRD_EMAIL)

    profile = f"https://heroescommunity.com/member.php3?action=viewprofile&UserName={COMMUNITY_HANDLE}"
    redirects_to(other.submit("/account", "SaveCommunityProfile", {"CommunityProfile": profile}),
                 "/account", "save voluntary public profile bookmark")
    bookmarked = other.request("/account")
    expect(forum_profiles(bookmarked, private_shortcut=True), [COMMUNITY_HANDLE], "owner sees their saved bookmark")
    expect(forum_profiles(bookmarked), [], "bookmarking a handle never verifies its ownership")
    expect(bookmarked.page.select(".account-reputation-profile"), [],
           "opening settings never follows a private bookmark")
    expect(other.request("/account?handler=FollowReputation", {"handle": COMMUNITY_HANDLE}).status, 400,
           "connecting a private source requires an antiforgery token")

    signed_in = reader.submit("/login", "Verify", {"Code": code})
    redirects_to(signed_in, "/account", "sign in with verified email")
    expect_member_cookie(signed_in)
    reuse = stale_browser.request("/login?handler=Verify", {"Code": code, "__RequestVerificationToken": stale_token})
    redirects_to(stale_browser.request("/account"), "/login", "used code never authenticates again")
    assert reuse.status in (200, 302), "Consumed code must be handled in the sign-in flow"

    account = reader.request("/account")
    expect(account.status, 200, "member account page")
    expect([title.text for title in account.page.select("h1", inside="#main-content")],
           ["Account settings"], "successful sign-in lands on private account settings")
    expect([link.text for link in account.page.select(".account-reputation-profile")],
           [COMMUNITY_HANDLE], "the recorded roster opt-in selected the approved forum profile")
    expect("no-store" in account.cache_control, True, "private account contents are not cacheable")
    expect_private_address_absent(account, EMAIL)
    expect(forum_profiles(account), [COMMUNITY_HANDLE], "approved forum profile links on first verified sign-in")
    expect(not any("handler=ClaimCommunity" in form.attrs.get("action", "") for form in
                   account.page.select("form", inside="#main-content")), True,
           "approved matching needs no additional form")
    expect_nickname_in_navigation(reader, COMMUNITY_HANDLE)

    import_community_roster(
        published, work, data, [{"email": OTHER_EMAIL, "handle": LATE_COMMUNITY_HANDLE}], added=1,
    )
    updated = other.request("/account")
    expect(forum_profiles(updated), [LATE_COMMUNITY_HANDLE], "late approval links an existing account")
    expect(forum_profiles(updated, private_shortcut=True), [COMMUNITY_HANDLE], "private shortcut stays separate")
    expect_nickname_in_navigation(other, other_name)
    check_reputation_award_cli(other, published, work, data)

    expect(reader.request("/account?handler=Logout", {}).status, 400,
           "sign-out without an antiforgery token is refused")
    expect(reader.request("/account").status, 200, "refused sign-out preserves session")
    redirects_to(reader.submit("/account", "Logout"), "/login", "sign out")
    redirects_to(reader.request("/account"), "/login", "signed-out session loses account access")
    persistent = [cookie for cookie in other.cookies if not cookie.discard]
    assert any(cookie.name.endswith(".Session") for cookie in persistent), (
        "The member cookie must survive closing the browser."
    )
    return persistent, other_name


def check_yandex_email_fallback(base, mail):
    browser = BrowserSession(base)
    login = browser.request("/login")
    expect(login.status, 200, "login with email ready and Yandex ID unconfigured")
    expect("#Email" in login.page.hrefs("#main-content"), True, "Yandex email fallback uses a native link")
    expect([element.attrs.get("name") for element in login.page.select("#Email")],
           ["Email"], "Yandex email shortcut targets the email input")

    address = "yandex-reader@example.test"
    redirects_to(browser.submit("/login", "SendCode", {"Email": address}), "/login",
                 "request fallback email code")
    code = mail.read_code(address)
    redirects_to(browser.submit("/login", "Verify", {"Code": code}), "/account",
                 "complete email fallback without JavaScript")
    expect_nickname_in_navigation(browser, "Choose nickname")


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
            other_session, other_name = check_email_and_roster(base, mail, published, work, data)
        yandex_unconfigured = {key: value for key, value in test_environment.items()
                               if not key.startswith("Authentication__Yandex__")}
        with closing(sqlite3.connect(data / "accounts.sqlite3")) as fixture_db:
            founder_id, = fixture_db.execute("SELECT id FROM members WHERE email = ?", (OTHER_EMAIL,)).fetchone()
            second_founder_id, = fixture_db.execute("SELECT id FROM members WHERE email = ?", (EMAIL,)).fetchone()
            fixture_db.executemany("INSERT INTO member_statuses(member_id, status) VALUES (?, 'Founder')",
                                   [(founder_id,), (second_founder_id,)])
            fixture_db.commit()
        yandex_unconfigured["Reputation__FounderMemberId"] = founder_id
        with site_url(args, extra_environment=yandex_unconfigured, data_directory=data) as base:
            retained = BrowserSession(base, other_session).request("/account")
            expect(retained.status, 200, "member session survives a process restart")
            expect_private_address_absent(retained, OTHER_EMAIL)
            expect(other_name in main_page_text(retained), True, "the same member persists across processes")
            expect(forum_profiles(retained, private_shortcut=True), [COMMUNITY_HANDLE], "bookmark survives restart")
            expect(forum_profiles(retained), [LATE_COMMUNITY_HANDLE], "verified forum link survives restart")
            expect([el.text for el in retained.page.select(".news-reputation-value", inside="#news-reputation")],
                   ["0"], "zero founder News Reputation after restart")
            expect([el.text for el in retained.page.select(".founder-badge-value", inside="#founder-badge")],
                   ["7"], "configured founder distinction")
            expect(len(retained.page.select(".reputation-star", inside="#founder-badge")), 5,
                   "five decorative stars accompany the founder badge")
            expect_nickname_in_navigation(BrowserSession(base, other_session), other_name)
            public_url = retained.page.select(".member-link", inside=".utility-nav")[0].attrs["href"]
            public = BrowserSession(base).request(public_url)
            expect(public.status, 200, "a guest can open the founder profile directly")
            expect([heading.text for heading in public.page.select("h1", inside="#main-content")], [other_name],
                   "public founder name")
            expect([el.text for el in public.page.select(".news-reputation-value", inside="#news-reputation")],
                   ["0"], "public News Reputation stays zero")
            expect([el.text for el in public.page.select(".founder-badge-value", inside="#founder-badge")],
                   ["7"], "public founder distinction")
            expect(len(public.page.select(".reputation-star", inside="#founder-badge")), 5, "five public founder stars")
            expect(OTHER_EMAIL in main_page_text(public), False, "a public profile never exposes the verified email")
            expect([el.text for el in public.page.select("#member-status")], ["Founder"],
                   "the badge holder has the persisted Founder status")
            second_founder = BrowserSession(base).request(f"/u/hero/{COMMUNITY_HANDLE}")
            expect([el.text for el in second_founder.page.select("#member-status")], ["Founder"],
                   "a second independently assigned Founder is displayed after restart")
            expect(second_founder.page.select("#founder-badge"), [],
                   "another Founder does not receive the special numeric badge")
            check_yandex_email_fallback(base, mail)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("published", type=Path, help="dotnet publish output directory")
    run(parser.parse_args().published.resolve())
    print("Verified sign-in, signup nicknames, automatic forum links and logout.")
