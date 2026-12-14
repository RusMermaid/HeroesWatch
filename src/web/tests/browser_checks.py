"""Exercise the published layout, carousel and video controls with Chromium."""

import re
from html import escape

from playwright.sync_api import Error, TimeoutError, expect, sync_playwright

from game_navigation import ARTICLE, BOARDS, LINK_GROUPS, VIDEOS, site_arguments, site_url
from profile_browser_checks import check_login_layout, check_profiles


def open_page(page, url):
    response = page.goto(url, wait_until="domcontentloaded")
    assert response is not None and response.ok, f"Could not load {url}"
    expect(page.locator("#main-content h1")).to_be_visible()


def click_destination(page, link, destination):
    with page.expect_response(
        lambda response: response.url == destination and response.request.is_navigation_request()
    ) as navigation:
        link.click(no_wait_after=True)
    assert navigation.value.ok, f"Could not load {destination}"
    page.wait_for_url(destination, wait_until="domcontentloaded")
    expect(page.locator("#main-content h1")).to_be_visible()


def check_about_layout(browser, base_url):
    page = browser.new_page(java_script_enabled=False)
    try:
        for width in (320, 390, 768, 1440):
            page.set_viewport_size({"width": width, "height": 900})
            open_page(page, base_url + "/")
            nav = page.get_by_role("link", name="About the Watch", exact=True)
            click_destination(page, nav, base_url + "/about")
            expect(page).to_have_title("About the Watch | Heroes Watch")
            expect(page.locator("#main-content h1")).to_have_text("About the Watch")
            expect(page.locator(".watch-about-copy")).to_contain_text("Ur-Mage Klavis Verge")
            expect(page.locator(".watch-about-copy p:last-child")).to_contain_text("an illusion of mine.")
            art = page.get_by_role("img", name=re.compile(r"Ur-Mage Klavis Verge"))
            assert art.evaluate("""async image => {
                await image.decode();
                return image.naturalWidth === 800 && image.naturalHeight === 1131;
            }"""), "About the Watch artwork did not load at its declared dimensions"
            assert page.evaluate("document.documentElement.scrollWidth <= document.documentElement.clientWidth"), (
                f"About the Watch overflows the {width}px viewport"
            )
            copy_box = page.locator(".watch-about-copy").bounding_box()
            art_box = art.bounding_box()
            if width == 1440:
                assert art_box["x"] >= copy_box["x"] + copy_box["width"], "Desktop art should sit beside the copy"
            elif width <= 390:
                assert art_box["y"] >= copy_box["y"] + copy_box["height"], "Mobile art should sit below the copy"
    finally:
        page.close()


def check_masthead(page, image_name):
    art = page.locator(".masthead-art")
    selected = art.evaluate("""async image => {
        await image.decode();
        await document.fonts.ready;
        return new URL(image.currentSrc).pathname;
    }""")
    assert selected == f"/images/{image_name}", f"Unexpected masthead artwork: {selected}"

    def center_x(selector):
        box = page.locator(selector).bounding_box()
        assert box is not None, f"{selector} must be visible"
        return box["x"] + box["width"] / 2

    center = center_x(".masthead")
    for selector in (".site-name", ".brand-crest", ".brand-tagline"):
        assert abs(center_x(selector) - center) <= 2, f"{selector} is off the masthead centreline"


def check_first_visit(browser, base_url):
    for width, density, masthead, poster in (
        (390, 2, "heroes-watch-nightwatch-mobile.webp", "hwwoam-reckoning-768.webp"),
        (768, 1, "heroes-watch-nightwatch-960.webp", "hwwoam-reckoning-768.webp"),
        (1440, 1, "heroes-watch-nightwatch-1440.webp", "hwwoam-reckoning-768.webp"),
        (1440, 2, "heroes-watch-nightwatch.webp", "hwwoam-reckoning.webp"),
    ):
        page = browser.new_page(viewport={"width": width, "height": 900}, device_scale_factor=density)
        try:
            open_page(page, base_url + "/")
            page.wait_for_load_state("load")
            check_masthead(page, masthead)
            assert not page.locator("iframe").count()
            resources = page.evaluate("""() => performance.getEntriesByType('resource').map(e => e.name)""")
            assert sum("/fonts/cinzel-latin.woff2" in url for url in resources) == 1
            assert sum("/images/heroes-watch-nightwatch" in url for url in resources) == 1
            assert all("youtube" not in url for url in resources), "No player traffic before activation"
            if page.locator(f'main .editorial-title a[href="{ARTICLE}"]').count():
                selected = page.locator(".video-launch img").first.evaluate(
                    "img => new URL(img.currentSrc).pathname")
                assert selected == "/images/" + poster, (width, density, selected)
                assert sum("/hwwoam-reckoning" in url and "-thumb" not in url for url in resources) == 1

            open_page(page, base_url + "/news")
            page.wait_for_load_state("load")
            if page.locator(".carousel-slide").count() == 1:
                assert not page.locator('script[src*="/js/navigation.js"]').count()
            assert not page.evaluate("""() => performance.getEntriesByType('resource').some(e =>
                e.name.includes('/images/hwwoam-reckoning') && !e.name.includes('-thumb'))"""), (
                "News should reuse the carousel cover without the large poster"
            )
        finally:
            page.close()


def check_layout_and_links(browser, base_url):
    page = browser.new_page(viewport={"width": 1440, "height": 900})
    open_page(page, base_url + "/")
    check_masthead(page, "heroes-watch-nightwatch-1440.webp")

    rails = [page.locator(selector).bounding_box()
             for selector in ("#installments", "#main-content", "#concepts")]
    assert all(rails), "Desktop columns are visible"
    left, main, right = rails
    assert left["x"] + left["width"] <= main["x"], "Installments should be left of the article"
    assert main["x"] + main["width"] <= right["x"], "Concepts should be right of the article"
    expect(page.locator(".wordmark")).to_contain_text("Heroes Watch")
    expect(page.locator(".wordmark")).not_to_contain_text("Hello")
    carousel = page.locator("[data-carousel]")
    expect(carousel.locator(".carousel-slide:visible")).to_have_count(1)
    if carousel.locator(".carousel-slide").count() == 1:
        expect(carousel.locator("[data-carousel-controls]")).to_be_hidden()

    for scope, destinations in LINK_GROUPS:
        for path in destinations.values():
            if path == "/":
                continue
            open_page(page, base_url + "/")
            click_destination(page, page.locator(f'{scope} a[href="{path}"]'), base_url + path)

    open_page(page, base_url + "/boards")
    for path in BOARDS.values():
        click_destination(page, page.locator(f'.board-directory a[href="{path}"]'), base_url + path)
        click_destination(page, page.locator('#concepts a[href="/boards"]'), base_url + "/boards")

    click_destination(page, page.locator(".wordmark"), base_url + "/")
    click_destination(page, page.locator(".editorial-nav a[href='/']"), base_url + "/")
    recent_link = carousel.locator(".carousel-slide:visible a")
    click_destination(page, recent_link, base_url + recent_link.get_attribute("href"))
    navigation_script = page.locator('script[src*="/js/navigation.js"]').get_attribute("src")
    page.close()

    mobile = browser.new_page(viewport={"width": 320, "height": 844}, is_mobile=True, has_touch=True)
    for width in (320, 390):
        mobile.set_viewport_size({"width": width, "height": 844})
        open_page(mobile, base_url + "/")
        check_masthead(mobile, "heroes-watch-nightwatch-mobile.webp")
        viewport_width, content_width = mobile.evaluate("""async () => {
            await document.fonts.ready;
            const root = document.documentElement;
            return [root.clientWidth, root.scrollWidth];
        }""")
        assert viewport_width == width, f"Layout viewport should be {width}px, got {viewport_width}px"
        assert content_width <= viewport_width, f"{width}px mobile page overflows to {content_width}px"
    for rail, path in (("installments", "/heroes/8"), ("concepts", "/lore/artifacts")):
        open_page(mobile, base_url + "/")
        mobile.locator(f'nav.mobile-jumps a[href="#{rail}"]').click()
        expect(mobile).to_have_url(base_url + "/#" + rail)
        click_destination(mobile, mobile.locator(f'#{rail} a[href="{path}"]'), base_url + path)
    mobile.close()
    return navigation_script


def check_videos(browser, base_url, use_live_provider):
    page = browser.new_page()
    errors = []
    page.on("pageerror", lambda error: errors.append(str(error)))
    if not use_live_provider:
        page.route("https://www.youtube-nocookie.com/embed/**",
                   lambda route: route.fulfill(body="Local player fixture", content_type="text/plain"))
    open_page(page, base_url + "/")
    click_destination(page, page.locator(f'main a[href="{ARTICLE}"]').first, base_url + ARTICLE)
    feature = page.locator(".editorial-feature")
    expect(feature.locator("iframe")).to_have_count(0)
    expect(feature.locator(".editorial-video")).to_have_count(2)
    expect(feature.locator(".editorial-video--short")).to_have_count(1)
    for index, (video_id, watch_url) in enumerate(VIDEOS.items()):
        figure = feature.locator(".editorial-video").nth(index)
        launch = figure.locator(f'.video-launch[data-video-id="{video_id}"]')
        launch.scroll_into_view_if_needed()
        expect(launch).to_have_attribute("href", watch_url)
        expect(launch).to_have_accessible_name(re.compile(r"^Play .+"))
        expect(launch.locator("img")).to_have_js_property("complete", True)
        assert launch.locator("img").evaluate("(image) => image.naturalWidth > 0")
        viewport = figure.locator(".video-viewport")
        size = viewport.bounding_box()
        assert size is not None and (size["height"] > size["width"]) == (index == 1)

        player_url = f"https://www.youtube-nocookie.com/embed/{video_id}"
        with page.expect_request(lambda request: request.url.startswith(player_url), timeout=12000) as request:
            if index == 0:
                launch.click()
            else:
                launch.press("Enter")
        iframe = viewport.locator("iframe.web-player")
        expect(iframe).to_have_attribute("src", re.compile(rf"^{re.escape(player_url)}(?:\?|$)"))
        expect(iframe).to_have_attribute("title", re.compile(r".+"))
        expect(figure.locator(".video-external")).to_have_attribute("href", watch_url)
        expect(figure.locator(".video-external")).to_be_visible()
        assert page.evaluate("document.fullscreenElement === null"), "Inline play should remain inline"

        if use_live_provider:
            response = request.value.response()
            status = f"HTTP {response.status}" if response else "request failed before a response"
            try:
                frame = iframe.content_frame.locator("body")
                provider_status = frame.evaluate(
                    "() => window.ytInitialPlayerResponse?.playabilityStatus?.status ?? null",
                    timeout=4000,
                )
                if provider_status:
                    status += f", player status {provider_status}"
            except (Error, TimeoutError):
                pass
            print(f"YouTube embed {video_id}: {status}.")

    check_video_fullscreen(page, base_url)
    assert not errors, f"Browser script errors: {errors}"
    page.close()


def check_video_fullscreen(page, base_url):
    open_page(page, base_url + ARTICLE)
    assert page.evaluate("document.fullscreenEnabled"), "Chromium should support native fullscreen"

    for index, (video_id, watch_url) in enumerate(VIDEOS.items()):
        figure = page.locator(".editorial-feature .editorial-video").nth(index)
        button = figure.locator("button[data-video-fullscreen]")
        viewport = figure.locator(".video-viewport")
        frame = viewport.locator("iframe.web-player")
        player_url = f"https://www.youtube-nocookie.com/embed/{video_id}"

        expect(button).to_have_accessible_name(re.compile(r"^Play full screen(?: .+)?$"))
        expect(frame).to_have_count(0)
        with page.expect_request(lambda request: request.url.startswith(player_url), timeout=12000):
            button.click()
        page.wait_for_function(
            "viewport => document.fullscreenElement === viewport",
            arg=viewport.element_handle(),
        )
        expect(frame).to_have_attribute("src", re.compile(rf"^{re.escape(player_url)}(?:\?|$)"))
        first_frame = frame.element_handle()

        page.evaluate("document.exitFullscreen()")
        page.wait_for_function("document.fullscreenElement === null")
        expect(figure.locator(".video-external")).to_have_attribute("href", watch_url)
        expect(figure.locator(".video-external")).to_be_visible()

        expect(button).to_have_accessible_name(re.compile(r"^Full screen(?: .+)?$"))
        button.click()
        page.wait_for_function(
            "viewport => document.fullscreenElement === viewport",
            arg=viewport.element_handle(),
        )
        expect(frame).to_have_count(1)
        same_frame = frame.evaluate("(current, previous) => current === previous", first_frame)
        assert same_frame, f"{video_id} fullscreen should reuse the active iframe"
        page.evaluate("document.exitFullscreen()")
        page.wait_for_function("document.fullscreenElement === null")


def carousel_fixture(navigation_script):
    slides = "".join(
        f'<article class="carousel-slide" data-slide{"" if index == 1 else " hidden"}>'
        f'<a href="/fixture/article-{index}">Fixture article {index}</a></article>'
        for index in range(1, 6)
    )
    dots = "".join(
        f'<button type="button" data-dot="{index - 1}">Article {index}</button>'
        for index in range(1, 6)
    )
    return f"""<!doctype html>
<html lang="en">
<head>
<meta charset="utf-8">
<title>Carousel behavior fixture</title>
<script src="{escape(navigation_script, quote=True)}" defer></script>
</head>
<body>
<section data-carousel style="width: 400px; margin: 40px">
{slides}
<div data-carousel-controls hidden>
<button type="button" data-toggle>Pause</button>
<button type="button" data-previous>Previous</button>
<button type="button" data-next>Next</button>
{dots}
</div>
<p data-carousel-status aria-live="polite"></p>
</section>
</body>
</html>"""


def check_carousel(browser, base_url, navigation_script):
    page = browser.new_page()
    fixture_url = base_url + "/__carousel-fixture"
    page.route(fixture_url, lambda route: route.fulfill(
        body=carousel_fixture(navigation_script), content_type="text/html"))
    page.clock.install()
    page.goto(fixture_url, wait_until="domcontentloaded")

    carousel = page.locator("[data-carousel]")
    status = carousel.locator("[data-carousel-status]")
    expect(carousel.locator("[data-carousel-controls]")).to_be_visible()

    def visible_article(index):
        expect(carousel.locator(".carousel-slide:visible")).to_have_text(f"Fixture article {index}")
        expect(carousel.locator("[data-dot][aria-current='true']")).to_have_text(f"Article {index}")

    visible_article(1)
    page.clock.fast_forward(9000)
    visible_article(2)
    expect(status).to_be_empty()
    carousel.hover()
    page.clock.fast_forward(9000)
    visible_article(2)
    page.mouse.move(700, 500)

    toggle = carousel.locator("[data-toggle]")
    toggle.click()
    page.mouse.move(700, 500)
    page.clock.fast_forward(9000)
    visible_article(2)
    toggle.click()
    page.mouse.move(700, 500)
    page.clock.fast_forward(9000)
    visible_article(3)

    next_button = carousel.locator("[data-next]")
    next_button.focus()
    next_button.press("ArrowRight")
    visible_article(4)
    expect(status).to_contain_text("Fixture article 4")
    page.clock.fast_forward(9000)
    visible_article(4)
    carousel.locator("[data-dot]").first.click()
    visible_article(1)
    carousel.locator("[data-previous]").click()
    visible_article(5)
    page.close()

    reduced = browser.new_page(reduced_motion="reduce")
    reduced.route(fixture_url, lambda route: route.fulfill(
        body=carousel_fixture(navigation_script), content_type="text/html"))
    reduced.clock.install()
    reduced.goto(fixture_url, wait_until="domcontentloaded")
    current = reduced.locator(".carousel-slide:visible")
    reduced.clock.fast_forward(9000)
    expect(current).to_have_text("Fixture article 1")
    reduced.locator("[data-next]").click()
    expect(current).to_have_text("Fixture article 2")
    reduced.clock.fast_forward(9000)
    expect(current).to_have_text("Fixture article 2")
    reduced.close()


if __name__ == "__main__":
    parser = site_arguments(__doc__)
    parser.add_argument("--channel", help="Use an installed Chromium channel, for example chrome")
    args = parser.parse_args()
    with sync_playwright() as playwright:
        browser = playwright.chromium.launch(channel=args.channel)
        with site_url(args) as base_url:
            check_first_visit(browser, base_url)
            script = check_layout_and_links(browser, base_url)
            if args.base_url:
                check_login_layout(browser, base_url)
            check_about_layout(browser, base_url)
            check_carousel(browser, base_url, script)
            check_videos(browser, base_url, use_live_provider=args.base_url is not None)
        if args.base_url is None:
            check_profiles(browser, args)
            print("Chromium verified public and signed-in hero profiles on mobile and desktop.")
        browser.close()
    print("Chromium verified navigation, the carousel, and inline and fullscreen playback controls.")
