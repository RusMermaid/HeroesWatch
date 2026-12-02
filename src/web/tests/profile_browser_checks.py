"""Exercise public and signed-in hero profiles with disposable member data."""

import sqlite3
from contextlib import closing
from pathlib import Path
from tempfile import TemporaryDirectory
from time import time

from playwright.sync_api import expect

from account_access import hold_fixture_forum_reads, import_community_roster
from game_navigation import site_url
from smtp_fixture import smtp_fixture


DJ_PROFILE = "/u/hero/Dj"
DJ_FORUM_PROFILE = "https://heroescommunity.com/member.php3?action=viewprofile&UserName=Dj"


def sign_in(page, base_url, mail, address):
    page.goto(base_url + "/login")
    page.get_by_label("Email address").fill(address)
    page.get_by_role("button", name="Send sign-in code").click()
    page.get_by_label("Sign-in code").fill(mail.read_code(address))
    page.get_by_role("button", name="Sign in", exact=True).click()
    expect(page).to_have_url(base_url + "/account")


def check_profile_rows(page, base_url, path, *, linked, owner):
    page.goto(base_url + path, wait_until="domcontentloaded")
    main = page.locator("#main-content")
    about = main.locator("#hero-profile-about")
    forum = about.locator("#forum-reputation")
    news = about.locator("#news-reputation")
    expect(forum).to_be_visible()
    expect(news).to_be_visible()
    expect(news).to_contain_text("News Reputation")
    expect(news.locator(".news-reputation-value")).to_have_text("0")
    expect(news.locator(".reputation-star")).to_have_count(0)
    expect(main.locator("details, form")).to_have_count(0)
    expect(main.locator("#member-status")).to_have_text("Founder" if linked else "Member")
    expect(main.locator("#founder-badge")).to_have_count(0)
    settings = main.get_by_role("link", name="Account settings")
    expect(settings).to_have_count(1 if owner else 0)
    if owner:
        expect(settings).to_have_attribute("href", "/account")

    expect(forum).to_contain_text("Heroes Community")
    if linked:
        forum_link = forum.get_by_role("link", name="Heroes Community profile for Dj")
        expect(forum_link).to_have_attribute("href", DJ_FORUM_PROFILE)
        expect(forum.locator(".forum-reputation-points")).to_have_text("4 QP")
        expect(forum.locator(".sr-only")).to_contain_text("3 purple stars")
        expect(forum.locator(".reputation-stars")).to_have_attribute("aria-hidden", "true")
        stars = forum.locator(".reputation-star")
        expect(stars).to_have_count(3)
        for star in stars.all():
            expect(star).to_be_visible()
            expect(star).to_have_css("background-color", "rgb(94, 50, 127)")
    else:
        expect(forum).to_contain_text("Not linked")
        expect(forum.locator("a, .forum-reputation-points, .reputation-star")).to_have_count(0)

    fits = page.evaluate("""async () => {
        await document.fonts.ready;
        const root = document.documentElement;
        const article = document.querySelector('#main-content').getBoundingClientRect();
        const rows = [...document.querySelectorAll('#hero-profile-about .reputation-row')];
        return root.scrollWidth <= root.clientWidth && rows.every(row => {
            const box = row.getBoundingClientRect();
            return box.width > 0 && box.left >= article.left && box.right <= article.right;
        });
    }""")
    assert fits, f"{path} reputation overflows at {page.viewport_size['width']}px"


def check_profiles(browser, args):
    assert args.base_url is None, "Profile fixtures must use the published local app"
    published = Path(args.published).resolve()
    dj_email = "browser-dj@example.test"
    with TemporaryDirectory(prefix="heroeswatch-browser-profiles-") as folder:
        work = Path(folder)
        data = work / "accounts"
        import_community_roster(published, work, data, [{"email": dj_email, "handle": "Dj"}], added=1)
        hold_fixture_forum_reads(data)
        with smtp_fixture(work) as (mail, environment):
            development = {"ASPNETCORE_ENVIRONMENT": "Development", "DOTNET_ENVIRONMENT": "Development"}
            with site_url(args, extra_environment=environment | development, data_directory=data) as base_url:
                dj = browser.new_page(java_script_enabled=False)
                member = browser.new_page(java_script_enabled=False)
                guest = browser.new_page(java_script_enabled=False)
                try:
                    sign_in(dj, base_url, mail, dj_email)
                    sign_in(member, base_url, mail, "browser-unlinked@example.test")
                    member.get_by_label("Heroes Watch nickname").fill("Browser Scout")
                    member.locator('input[type="checkbox"][name="FollowNicknameReputation"]').uncheck()
                    member.get_by_role("button", name="Save nickname").click()
                    expect(member.get_by_role("link", name="Browser Scout")).to_have_attribute(
                        "href", "/u/hero/Browser-Scout")
                    with closing(sqlite3.connect(data / "accounts.sqlite3")) as fixture_db, fixture_db:
                        updated = fixture_db.execute("""
                            UPDATE member_forum_reputation
                            SET quality_points = 4, red_stars = 3, captured_at = ?, authenticated_source = 1
                            WHERE followed_handle = 'Dj' AND member_id = (
                                SELECT claimed_member_id FROM community_roster WHERE email = ?
                            )
                            """, (int(time()), dj_email))
                        assert updated.rowcount == 1, "The verified test member did not start following Dj"
                        assigned = fixture_db.execute("""
                            INSERT INTO member_statuses (member_id, status)
                            SELECT claimed_member_id, 'Founder' FROM community_roster
                            WHERE email = ? AND claimed_member_id IS NOT NULL
                            """, (dj_email,))
                        assert assigned.rowcount == 1, "The verified test member has no stable account ID"

                    for width in (320, 390, 1440):
                        for page, path, linked, owner in (
                            (guest, DJ_PROFILE, True, False),
                            (dj, DJ_PROFILE, True, True),
                            (member, "/u/hero/Browser-Scout", False, True),
                        ):
                            page.set_viewport_size({"width": width, "height": 900})
                            check_profile_rows(page, base_url, path, linked=linked, owner=owner)
                    dj.locator("#main-content").get_by_role("link", name="Account settings").click()
                    expect(dj).to_have_url(base_url + "/account")
                    expect(dj.get_by_role("button", name="Disconnect forum reputation")).to_be_visible()
                finally:
                    guest.close()
                    member.close()
                    dj.close()
