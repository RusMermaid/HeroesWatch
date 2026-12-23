"""Exercise the published layout, carousel and video controls with Chromium."""

import re
from datetime import datetime, timedelta, timezone
from html import escape
from urllib.parse import parse_qs, urlsplit

from playwright.sync_api import Error, TimeoutError, expect, sync_playwright

from game_navigation import ARTICLE, BOARDS, LINK_GROUPS, VIDEOS, site_arguments, site_url
from profile_browser_checks import check_login_layout, check_profiles


DRAGONS_ARTICLE = "/articles/olden-era-mega-dragons-update-0-82-24"
GOG_ARTICLE = "/articles/might-and-magic-gog-winter-sale-2026"
STEAM_ARTICLE = "/articles/might-and-magic-steam-winter-sale-2026"
WINTER_VIDEOS = {DRAGONS_ARTICLE: "4tps3_gTe9Q", GOG_ARTICLE: "EzMVhuAvxfc",
                 STEAM_ARTICLE: "9KG2oKJkxnA"}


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


def carousel_slides(carousel):
    return carousel.locator(".carousel-slides > .carousel-slide[data-slide]")


def carousel_links(carousel):
    return carousel_slides(carousel).locator(".recent-link")


def center_link(carousel):
    return carousel.locator('.carousel-slide[data-position="center"] .recent-link')


def initial_center(count):
    return 1 if count >= 3 else 0


def window_positions(count, center):
    positions = {"center": center}
    if count >= 3:
        positions["top"] = (center - 1) % count
    if count >= 2:
        positions["bottom"] = (center + 1) % count
    return positions


def expect_carousel_window(carousel, center):
    slides = carousel_slides(carousel)
    count = slides.count()
    assert 1 <= count <= 5, "The carousel must contain the most recent five or fewer articles"
    positions = window_positions(count, center)
    expect(carousel.locator(".carousel-slide:visible")).to_have_count(len(positions))
    expect(carousel.locator(".carousel-slide[hidden]")).to_have_count(count - len(positions))
    for position, index in positions.items():
        slide = slides.nth(index)
        expect(slide).to_be_visible()
        expect(slide).to_have_attribute("data-position", position)
        expect(slide.locator(".recent-link")).to_be_visible()
        expect(slide.locator("[data-slide-title]")).to_have_text(re.compile(r"\S"))
    for index in set(range(count)) - set(positions.values()):
        slide = slides.nth(index)
        expect(slide).to_be_hidden()
        assert slide.get_attribute("hidden") is not None, "Inactive slides need the native hidden attribute"
    expect(carousel.locator(
        'button, [role="button"], [data-dot], [data-previous], [data-next], [data-toggle], [data-carousel-controls]'
    )).to_have_count(0)
    expect(carousel.locator(".carousel-heading > *")).to_have_count(1)
    expect(carousel.locator(".carousel-heading > .recent-heading")).to_have_text("Recent articles")


def check_carousel_layout(carousel, center):
    expect_carousel_window(carousel, center)
    geometry = carousel.evaluate("""rail => {
        const bounds = node => {
            const box = node.getBoundingClientRect();
            return {left: box.left, right: box.right, top: box.top, bottom: box.bottom};
        };
        const slides = [...rail.querySelectorAll('.carousel-slide:not([hidden])')];
        const rows = slides.map(slide => ({
            ...bounds(slide.querySelector('.recent-link')), position: slide.dataset.position
        })).sort((a, b) => a.top - b.top);
        return {
            rows, rail: bounds(rail), wordmark: bounds(document.querySelector('.wordmark')),
            masthead: bounds(document.querySelector('.masthead')),
            viewport: document.documentElement.clientWidth,
            scrollWidth: document.documentElement.scrollWidth
        };
    }""")
    rows = geometry["rows"]
    expected_order = [position for position in ("top", "center", "bottom")
                      if position in window_positions(carousel_slides(carousel).count(), center)]
    assert [row["position"] for row in rows] == expected_order, "The visible articles must stack vertically"
    assert geometry["scrollWidth"] <= geometry["viewport"], "The page overflows horizontally"
    for before, after in zip(rows, rows[1:]):
        assert before["bottom"] <= after["top"] + 1, "Article cards overlap"
    for row in rows:
        assert row["left"] >= -1 and row["right"] <= geometry["viewport"] + 1, "Article card overflows"
    rail, wordmark, masthead = (geometry[key] for key in ("rail", "wordmark", "masthead"))
    assert (rail["left"] >= wordmark["right"] - 1 or rail["right"] <= wordmark["left"] + 1
            or rail["top"] >= wordmark["bottom"] - 1 or rail["bottom"] <= wordmark["top"] + 1), (
        "The recent articles overlap the Heroes Watch wordmark"
    )
    assert rail["bottom"] <= masthead["bottom"] + 1, "Recent articles spill below the masthead"


def check_carousel_titles(browser, base_url):
    for width in (320, 390, 929, 960, 1440):
        mobile = width <= 390
        page = browser.new_page(viewport={"width": width, "height": 900}, reduced_motion="reduce",
                                is_mobile=mobile, has_touch=mobile)
        try:
            open_page(page, base_url + "/")
            page.evaluate("document.fonts.ready")
            assert page.evaluate("document.documentElement.clientWidth") == width
            carousel = page.locator("[data-carousel]")
            count = carousel_slides(carousel).count()
            starting_center = initial_center(count)
            steam = carousel.locator(f'.recent-link[href="{STEAM_ARTICLE}"] [data-slide-title]')
            if steam.count():
                expect(steam).to_have_text(re.compile(r"€9\.96"))
            for step in range(count):
                check_carousel_layout(carousel, (starting_center + step) % count)
                clipped = carousel.evaluate("""rail => {
                    const issues = [];
                    const withinWidth = (outer, inner) =>
                        inner.left >= outer.left - 1 && inner.right <= outer.right + 1;
                    const withinHeight = (outer, inner) =>
                        inner.top >= outer.top - 1 && inner.bottom <= outer.bottom + 1;
                    for (const slide of rail.querySelectorAll('.carousel-slide:not([hidden])')) {
                        const card = slide.querySelector('.recent-link');
                        const copy = card.querySelector('.recent-copy');
                        const image = card.querySelector('.recent-image').getBoundingClientRect();
                        for (const selector of ['[data-slide-title]', '.recent-label']) {
                            const line = copy.querySelector(selector);
                            const range = document.createRange();
                            range.selectNodeContents(line);
                            const fragments = [...range.getClientRects()].filter(rect => rect.width > 0);
                            const textBoxes = [line, copy, card].map(element => element.getBoundingClientRect());
                            // A tight line-height can have visible glyphs outside its line box.
                            // Also check vertical containment wherever CSS actually clips them.
                            const clippingBoxes = [line, copy].filter(element =>
                                getComputedStyle(element).overflowY !== 'visible'
                            ).map(element => element.getBoundingClientRect());
                            clippingBoxes.push(card.getBoundingClientRect());
                            if (!fragments.length || fragments.some(fragment =>
                                Math.abs(fragment.top - fragments[0].top) > 1 ||
                                fragment.left < image.right - 1 ||
                                textBoxes.some(box => !withinWidth(box, fragment)) ||
                                clippingBoxes.some(box => !withinHeight(box, fragment)))) {
                                issues.push({
                                    position: slide.dataset.position, text: line.textContent.trim(),
                                    fragments: fragments.map(rect => [rect.left, rect.top, rect.right, rect.bottom])
                                });
                            }
                        }
                    }
                    return issues;
                }""")
                assert not clipped, f"{width}px carousel text wraps or clips: {clipped}"
                if step + 1 < count:
                    center_link(carousel).press("ArrowDown")
        finally:
            page.close()


def cover_sources(page, selector, link_selector, image_selector):
    return page.locator(selector).evaluate_all("""(items, selectors) => Object.fromEntries(items.map(item => [
        item.querySelector(selectors.link).getAttribute('href'),
        item.querySelector(selectors.image).getAttribute('src')
    ]))""", {"link": link_selector, "image": image_selector})


def check_first_visit(browser, base_url):
    for width, density, masthead, poster in (
        (390, 2, "heroes-watch-nightwatch-mobile.webp", "hwwoam-reckoning-768.webp"),
        (768, 1, "heroes-watch-nightwatch-960.webp", "hwwoam-reckoning-768.webp"),
        (1440, 1, "heroes-watch-nightwatch-1440.webp", "hwwoam-reckoning-768.webp"),
        (1440, 2, "heroes-watch-nightwatch.webp", "hwwoam-reckoning.webp"),
    ):
        page = browser.new_page(viewport={"width": width, "height": 900}, device_scale_factor=density,
                                reduced_motion="reduce")
        try:
            open_page(page, base_url + "/")
            page.wait_for_load_state("load")
            check_masthead(page, masthead)
            assert not page.locator("iframe").count()
            resources = page.evaluate("""() => performance.getEntriesByType('resource').map(e => e.name)""")
            assert sum("/fonts/cinzel-latin.woff2" in url for url in resources) == 1
            assert sum("/images/heroes-watch-nightwatch" in url for url in resources) == 1
            assert all("youtube" not in url for url in resources), "No player traffic before activation"
            carousel = page.locator("[data-carousel]")
            covers = cover_sources(page, ".carousel-slide", ".recent-link", ".recent-image")
            assert len(covers) == carousel_slides(carousel).count(), "Every recent article needs its own link"
            assert all(path.startswith("/articles/") and source for path, source in covers.items())
            check_carousel_layout(carousel, initial_center(len(covers)))
            for image in carousel.locator(".carousel-slide:visible .recent-image").all():
                image.scroll_into_view_if_needed()
                assert image.evaluate("""async img => {
                    await img.decode();
                    return img.naturalWidth > 0 && img.naturalHeight > 0;
                }"""), "Recent article thumbnail failed to load"

            open_page(page, base_url + "/news")
            page.wait_for_load_state("load")
            if page.locator(".carousel-slide").count() == 1:
                assert not page.locator('script[src*="/js/navigation.js"]').count()
            listing = cover_sources(page, ".editorial-item", ".editorial-item-title a", ".editorial-thumb")
            for path in covers.keys() & listing.keys():
                assert covers[path] == listing[path], f"{path} should reuse its masthead thumbnail"
            assert not page.evaluate("""() => performance.getEntriesByType('resource').some(e =>
                e.name.includes('/images/hwwoam-reckoning') && !e.name.includes('-thumb'))"""), (
                "News should reuse the carousel cover without the large poster"
            )
            open_page(page, base_url + ARTICLE)
            page.wait_for_load_state("load")
            selected = page.locator('.video-launch[data-video-id="eWg-Seertzc"] img').evaluate("""async img => {
                await img.decode();
                return new URL(img.currentSrc).pathname;
            }""")
            assert selected == "/images/" + poster, (width, density, selected)
            assert not page.locator("iframe").count(), "Article players should still load on demand"
            assert not page.evaluate("""() => performance.getEntriesByType('resource').some(e =>
                e.name.includes('youtube'))"""), "Article should make no player requests before activation"
        finally:
            page.close()


def check_layout_and_links(browser, base_url):
    page = browser.new_page(viewport={"width": 1440, "height": 900}, reduced_motion="reduce")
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
    count = carousel_slides(carousel).count()
    center = initial_center(count)
    check_carousel_layout(carousel, center)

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
    navigation_script = page.locator('script[src*="/js/navigation.js"]').get_attribute("src")
    stylesheet = page.locator('link[href*="/css/site.css"]').get_attribute("href")
    recent_paths = [link.get_attribute("href") for link in carousel_links(carousel).all()]
    for path in recent_paths:
        open_page(page, base_url + "/")
        recent_link = carousel.locator(f'.recent-link[href="{path}"]')
        for _ in range(count - 1):
            if recent_link.is_visible():
                break
            center_link(carousel).press("ArrowDown")
        click_destination(page, recent_link, base_url + path)
    page.close()

    mobile = browser.new_page(viewport={"width": 320, "height": 844}, is_mobile=True, has_touch=True,
                              reduced_motion="reduce")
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
        mobile_carousel = mobile.locator("[data-carousel]")
        check_carousel_layout(mobile_carousel, center)
    for rail, path in (("installments", "/heroes/8"), ("concepts", "/lore/artifacts")):
        open_page(mobile, base_url + "/")
        mobile.locator(f'nav.mobile-jumps a[href="#{rail}"]').click()
        expect(mobile).to_have_url(base_url + "/#" + rail)
        click_destination(mobile, mobile.locator(f'#{rail} a[href="{path}"]'), base_url + path)
    mobile.close()
    no_script = browser.new_page(java_script_enabled=False)
    open_page(no_script, base_url + "/")
    static_carousel = no_script.locator("[data-carousel]")
    expect_carousel_window(static_carousel, center)
    no_script.close()
    return navigation_script, stylesheet


def check_videos(browser, base_url, use_live_provider):
    page = browser.new_page()
    errors = []
    page.on("pageerror", lambda error: errors.append(str(error)))
    if not use_live_provider:
        page.route("https://www.youtube-nocookie.com/embed/**",
                   lambda route: route.fulfill(body="Local player fixture", content_type="text/plain"))
    open_page(page, base_url + ARTICLE)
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


def check_winter_videos(browser, base_url):
    page = browser.new_page(reduced_motion="reduce")
    errors = []
    page.on("pageerror", lambda error: errors.append(str(error)))
    page.route("https://www.youtube-nocookie.com/embed/**",
               lambda route: route.fulfill(body="Local player fixture", content_type="text/plain"))
    try:
        for path, video_id in WINTER_VIDEOS.items():
            open_page(page, base_url + path)
            feature = page.locator(".editorial-feature")
            expect(feature.locator("iframe")).to_have_count(0)
            expect(feature.locator(".editorial-video")).to_have_count(1)
            video = feature.locator(".editorial-video")
            launch = video.locator(f'.video-launch[data-video-id="{video_id}"]')
            watch_url = f"https://www.youtube.com/watch?v={video_id}"
            fallback = video.locator(".video-external")
            expect(launch).to_have_attribute("href", watch_url)
            expect(launch).to_have_accessible_name(re.compile(r"^Play .+"))
            expect(fallback).to_have_attribute("href", watch_url)
            expect(fallback).to_be_visible()
            player_url = f"https://www.youtube-nocookie.com/embed/{video_id}"
            with page.expect_request(lambda request: request.url.startswith(player_url)):
                launch.click()
            player = video.locator(".video-viewport iframe.web-player")
            expect(player).to_have_attribute("src", re.compile(rf"^{re.escape(player_url)}(?:\?|$)"))
            expect(player).to_have_attribute("title", re.compile(r"\S"))
            expect(fallback).to_be_visible()
            expect(fallback).to_have_attribute("href", watch_url)
        assert not errors, f"Browser script errors: {errors}"
    finally:
        page.close()


def check_article_width(page, article, width):
    assert page.evaluate("document.documentElement.clientWidth") == width
    assert page.evaluate("document.documentElement.scrollWidth") <= width, (
        f"The {width}px article page overflows horizontally"
    )
    overflow = article.evaluate("""story => {
        const bounds = node => node.getBoundingClientRect();
        const fits = (outer, inner) => inner.left >= outer.left - 1 && inner.right <= outer.right + 1;
        const issues = [];
        if (!fits(bounds(document.querySelector('#main-content')), bounds(story))) {
            issues.push('article frame');
        }
        for (const node of story.querySelectorAll(
                '.editorial-title, .illustrated-story, .price-table tr, .story-figure img')) {
            if (!node.getClientRects().length) continue;
            if (!fits(bounds(story), bounds(node))) {
                issues.push(node.textContent.trim().slice(0, 60) || node.alt);
            }
        }
        for (const cell of story.querySelectorAll('.price-table :is(th, td)')) {
            if (!cell.getClientRects().length) continue;
            const text = document.createRange();
            text.selectNodeContents(cell);
            if ([...text.getClientRects()].some(rect => !fits(bounds(cell), rect))) {
                issues.push(cell.textContent.trim());
            }
        }
        return issues;
    }""")
    assert not overflow, f"The {width}px article clips these items: {overflow}"


def check_sale_tables(article, path):
    count, pattern = (
        (12, r"https://store\.steampowered\.com/app/\d+/")
        if path == STEAM_ARTICLE else
        (13, r"https://www\.gog\.com/en/game/[a-z0-9_]+")
    )
    rows = article.locator(".price-table tbody tr")
    expect(rows).to_have_count(count)
    links = article.locator(".price-table a")
    expect(links).to_have_count(count)
    hrefs = links.evaluate_all("links => links.map(link => link.getAttribute('href'))")
    assert len(set(hrefs)) == count, "Storefront destinations must be distinct"
    assert all(re.fullmatch(pattern, href or "") for href in hrefs), f"Invalid storefront links: {hrefs}"
    for row in rows.all():
        expect(row).to_be_visible()
        expect(row.locator("th a")).to_be_visible()
        expect(row.locator("td")).to_have_text([
            re.compile(r"€\d+\.\d{2}"), re.compile(r"\d+%"), re.compile(r"€\d+\.\d{2}")
        ])


def check_story_zoom(page, article, keyboard):
    zooms = article.locator(".story-figure a.story-zoom")
    assert zooms.count() >= 2, "The dragon story should include illustrated stills"
    for zoom in zooms.all():
        zoom.scroll_into_view_if_needed()
        expect(zoom).to_have_accessible_name(re.compile(r"\S"))
        image = zoom.locator("img")
        expect(image).to_be_visible()
        expect(image).to_have_attribute("alt", re.compile(r"\S"))
        assert image.evaluate("""async img => {
            await img.decode();
            return img.naturalWidth > 0 && img.naturalHeight > 0;
        }"""), "An editorial still failed to decode"
        fallback_path = urlsplit(zoom.evaluate("link => link.href")).path
        image_path = urlsplit(image.evaluate("image => image.src")).path
        assert fallback_path == image_path, "Zoom link should open the full-size image"

    zoom = zooms.first
    target = zoom.evaluate("link => link.href")
    if keyboard:
        zoom.press("Enter")
    else:
        zoom.click()
    dialog = page.get_by_role("dialog")
    expect(dialog).to_be_visible()
    expect(dialog).to_have_accessible_name(re.compile(r"\S"))
    assert dialog.evaluate("box => box.contains(document.activeElement)"), "The zoom dialog should receive focus"
    expect(dialog.locator("img")).to_have_attribute("src", target)
    assert dialog.locator("img").evaluate("""async img => {
        await img.decode();
        return img.currentSrc;
    }""") == target
    page.keyboard.press("ArrowRight")
    expect(dialog.locator("img")).to_have_attribute("src", zooms.nth(1).evaluate("a => a.href"))
    page.keyboard.press("ArrowLeft")
    expect(dialog.locator("img")).to_have_attribute("src", target)
    page.keyboard.press("Escape")
    expect(dialog).to_be_hidden()
    expect(zoom).to_be_focused()


def check_dragon_chapters(page, article):
    chapters = article.locator(".story-figure a[data-chapter]")
    assert chapters.count() >= 2, "The dragon story needs timestamped source links"
    video_id = WINTER_VIDEOS[DRAGONS_ARTICLE]
    launch = article.locator(f'.video-launch[data-video-id="{video_id}"]')
    iframe = article.locator(".video-viewport iframe.web-player")
    expect(launch).to_be_visible()
    expect(iframe).to_have_count(0)
    choices = (chapters.first, chapters.last)
    times = [int(chapter.get_attribute("data-chapter")) for chapter in choices]
    assert 0 <= min(times) < max(times), "The two tested chapter links must reference different times"
    article_url = page.url
    first_frame = None
    for chapter, seconds in zip(choices, times, strict=True):
        expect(chapter).to_have_attribute("href", f"https://www.youtube.com/watch?v={video_id}&t={seconds}s")
        player_url = f"https://www.youtube-nocookie.com/embed/{video_id}"
        with page.expect_request(lambda request: request.url.startswith(player_url + "?")) as embed:
            chapter.click()
        expect(page).to_have_url(article_url)
        expect(iframe).to_have_count(1)
        assert parse_qs(urlsplit(embed.value.url).query).get("start") == [str(seconds)]
        if first_frame is None:
            first_frame = iframe.element_handle()
        else:
            assert iframe.evaluate("(current, first) => current === first", first_frame), (
                "A chapter change should reuse the existing inline iframe"
            )
    back = article.get_by_role("button", name="Back to passage")
    expect(back).to_be_visible()
    back.click()
    expect(choices[-1]).to_be_focused()


def check_winter_articles(browser, base_url):
    for width in (320, 1440):
        page = browser.new_page(viewport={"width": width, "height": 900}, reduced_motion="reduce")
        page.context.route("https://www.youtube-nocookie.com/embed/**",
                           lambda route: route.fulfill(body="Local player fixture", content_type="text/plain"))
        page.context.route("https://www.youtube.com/**", lambda route: route.abort())
        try:
            for path in WINTER_VIDEOS:
                open_page(page, base_url + path)
                page.evaluate("document.fonts.ready")
                article = page.locator(".editorial-feature")
                expect(article.locator(".illustrated-story")).to_be_visible()
                if path == DRAGONS_ARTICLE:
                    check_story_zoom(page, article, keyboard=width == 320)
                    check_article_width(page, article, width)
                    check_dragon_chapters(page, article)
                else:
                    check_sale_tables(article, path)
                    check_article_width(page, article, width)
        finally:
            page.close()

    no_script = browser.new_page(java_script_enabled=False)
    try:
        open_page(no_script, base_url + DRAGONS_ARTICLE)
        zoom = no_script.locator(".story-figure a.story-zoom").first
        href = zoom.evaluate("link => link.href")
        with no_script.expect_response(
            lambda response: response.url == href and response.request.is_navigation_request()
        ) as navigation:
            zoom.click(no_wait_after=True)
        assert navigation.value.ok
        assert navigation.value.headers["content-type"].startswith("image/")
        expect(no_script).to_have_url(href)
    finally:
        no_script.close()


def carousel_fixture(navigation_script, stylesheet, count):
    positions = {index: position for position, index in window_positions(count, initial_center(count)).items()}
    slides = []
    for index in range(count):
        state = f'data-position="{positions[index]}"' if index in positions else "hidden"
        slides.append(f"""<div class="carousel-slide" data-slide {state}>
            <a class="recent-link" href="/__carousel-fixture/article-{index + 1}">
                <img class="recent-image" width="320" height="180" alt=""
                     src="data:image/gif;base64,R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7">
                <span class="recent-copy">
                    <span class="recent-label">Fixture</span>
                    <strong class="recent-title" data-slide-title>Fixture article {index + 1}</strong>
                </span>
            </a>
        </div>""")
    status = ('<span class="sr-only" data-carousel-status role="status" aria-atomic="true"></span>'
              if count > 1 else "")
    return f"""<!doctype html>
<html lang="en">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>Carousel behavior fixture</title>
<link rel="stylesheet" href="{escape(stylesheet, quote=True)}">
<script src="{escape(navigation_script, quote=True)}" defer></script>
</head>
<body>
<button type="button" id="outside">Outside</button>
<section class="recent-stories" aria-label="Recent articles" data-carousel
         style="width: min(360px, calc(100% - 24px)); margin: 20px auto">
    <div class="carousel-heading"><span class="recent-heading">Recent articles</span></div>
    <div class="carousel-slides">{"".join(slides)}</div>
    {status}
</section>
<div style="height: 1500px"></div>
</body>
</html>"""


def open_carousel_fixture(page, base_url, navigation_script, stylesheet, count, timer=False):
    fixture_url = base_url + "/__carousel-fixture"
    page.route(fixture_url, lambda route: route.fulfill(
        body=carousel_fixture(navigation_script, stylesheet, count), content_type="text/html"))
    page.route(fixture_url + "/article-*", lambda route: route.fulfill(
        body="Fixture article", content_type="text/plain"))
    if timer:
        now = datetime.now(timezone.utc)
        page.clock.install(time=now)
        page.clock.pause_at(now + timedelta(seconds=1))
    page.goto(fixture_url, wait_until="load")
    carousel = page.locator("[data-carousel]")
    expect_carousel_window(carousel, initial_center(count))
    if count > 1:
        expect(carousel.get_by_role("status")).to_have_attribute("data-carousel-status", "")
    return carousel, fixture_url


def check_carousel_sizes(browser, base_url, navigation_script, stylesheet):
    for count in (1, 2, 3, 4):
        page = browser.new_page(reduced_motion="reduce")
        try:
            carousel, _ = open_carousel_fixture(page, base_url, navigation_script, stylesheet, count)
            center = initial_center(count)
            if count == 1:
                continue
            for _ in range(count):
                center_link(carousel).press("ArrowDown")
                center = (center + 1) % count
                expect_carousel_window(carousel, center)
            center_link(carousel).press("ArrowUp")
            expect_carousel_window(carousel, (center - 1) % count)
        finally:
            page.close()


def set_fixture_visibility(page, hidden):
    page.evaluate("""hidden => {
        Object.defineProperty(document, 'hidden', { value: hidden, configurable: true });
        Object.defineProperty(document, 'visibilityState', {
            value: hidden ? 'hidden' : 'visible', configurable: true
        });
        document.dispatchEvent(new Event('visibilitychange'));
    }""", hidden)


def check_carousel_timer(browser, base_url, navigation_script, stylesheet):
    page = browser.new_page()
    try:
        carousel, fixture_url = open_carousel_fixture(page, base_url, navigation_script, stylesheet, 5, timer=True)
        status = carousel.get_by_role("status")
        carousel.evaluate("""rail => {
            const slides = [...rail.querySelectorAll('.carousel-slide')];
            window.carouselVisibleCounts = [];
            new MutationObserver(() => window.carouselVisibleCounts.push(
                slides.filter(slide => !slide.hidden).length
            )).observe(rail, {attributes: true, attributeFilter: ['hidden'], subtree: true});
        }""")
        expect(carousel).to_have_attribute("data-rotation", "playing")
        page.clock.fast_forward(7500)
        expect_carousel_window(carousel, 1)
        page.clock.fast_forward(500)
        expect_carousel_window(carousel, 2)
        expect(status).to_be_empty()
        for center in (3, 4, 0, 1):
            page.clock.fast_forward(8500)
            expect_carousel_window(carousel, center)
            expect(status).to_be_empty()

        outside = page.locator("#outside")
        carousel.hover()
        page.clock.fast_forward(8500)
        expect_carousel_window(carousel, 1)
        expect(carousel).to_have_attribute("data-rotation", "playing")
        outside.hover()
        page.clock.fast_forward(8500)
        expect_carousel_window(carousel, 2)

        outside.focus()
        page.keyboard.press("Tab")
        expect(carousel.locator(".recent-link:focus")).to_have_count(1)
        page.clock.fast_forward(8500)
        expect_carousel_window(carousel, 2)
        expect(carousel).to_have_attribute("data-rotation", "playing")
        outside.focus()
        page.clock.fast_forward(8500)
        expect_carousel_window(carousel, 3)

        set_fixture_visibility(page, True)
        page.clock.fast_forward(8500)
        expect_carousel_window(carousel, 3)
        expect(carousel).to_have_attribute("data-rotation", "playing")
        set_fixture_visibility(page, False)
        page.clock.fast_forward(8500)
        expect_carousel_window(carousel, 4)

        center_link(carousel).press("Space")
        expect(carousel).to_have_attribute("data-rotation", "paused")
        expect(status).to_contain_text(re.compile(r"paused", re.I))
        outside.focus()
        page.clock.fast_forward(8500)
        expect_carousel_window(carousel, 4)
        center_link(carousel).press("Space")
        expect(carousel).to_have_attribute("data-rotation", "playing")
        page.clock.fast_forward(8500)
        expect_carousel_window(carousel, 4)
        outside.focus()
        page.clock.fast_forward(8500)
        expect_carousel_window(carousel, 0)

        top_link = carousel.locator('.carousel-slide[data-position="top"] .recent-link')
        top_link.press("ArrowDown")
        expect_carousel_window(carousel, 1)
        expect(carousel).to_have_attribute("data-rotation", "paused")
        expect(status).to_contain_text("Fixture article 2")
        expect(center_link(carousel)).to_be_focused()
        for key, center in (("ArrowRight", 2), ("ArrowUp", 1), ("ArrowLeft", 0)):
            page.keyboard.press(key)
            expect_carousel_window(carousel, center)
            expect(center_link(carousel)).to_be_focused()
        outside.focus()
        page.clock.fast_forward(17000)
        expect_carousel_window(carousel, 0)
        counts = page.evaluate("window.carouselVisibleCounts")
        assert counts and all(count == 3 for count in counts), (
            f"Expected exactly three visible slides during rotations, got {counts}"
        )
        center_link(carousel).press("Enter")
        expect(page).to_have_url(fixture_url + "/article-1")
    finally:
        page.close()

    reduced = browser.new_page(reduced_motion="reduce")
    try:
        carousel, _ = open_carousel_fixture(reduced, base_url, navigation_script, stylesheet, 5, timer=True)
        expect(carousel).to_have_attribute("data-rotation", "paused")
        reduced.clock.fast_forward(8500)
        expect_carousel_window(carousel, 1)
        center_link(carousel).press("ArrowDown")
        expect_carousel_window(carousel, 2)
        assert carousel.evaluate("rail => rail.getAnimations({subtree: true}).length === 0")
        center_link(carousel).press("Space")
        expect(carousel).to_have_attribute("data-rotation", "playing")
        reduced.locator("#outside").focus()
        reduced.clock.fast_forward(8500)
        expect_carousel_window(carousel, 3)
    finally:
        reduced.close()


def assert_scroll_unchanged(page, before):
    # Native wheel/touch scroll is handled by the browser's compositor. Allow it time
    # to update the scroll position even when the JavaScript handler was synchronous.
    page.wait_for_timeout(200)
    assert page.evaluate("window.scrollY") == before, "Rotating within the rail scrolled the page"


def check_carousel_wheel(browser, base_url, navigation_script, stylesheet):
    page = browser.new_page(viewport={"width": 1000, "height": 768})
    try:
        carousel, _ = open_carousel_fixture(page, base_url, navigation_script, stylesheet, 5, timer=True)
        expect(carousel).to_have_attribute("data-rotation", "playing")
        center_link(carousel).hover()
        before = page.evaluate("window.scrollY")
        page.mouse.wheel(0, 140)
        expect_carousel_window(carousel, 2)
        expect(carousel).to_have_attribute("data-rotation", "paused")
        assert_scroll_unchanged(page, before)
        # Accumulated low-amplitude trackpad deltas should make one turn per burst.
        page.clock.fast_forward(450)
        carousel.hover()
        page.mouse.wheel(0, -8)
        expect_carousel_window(carousel, 2)
        # A partial trackpad gesture should move the current article before a turn commits.
        expect(center_link(carousel).locator("..")).to_have_attribute("style", re.compile(r".*translateY.*"))
        for _ in range(7):
            page.mouse.wheel(0, -8)
        expect_carousel_window(carousel, 1)
        assert_scroll_unchanged(page, before)
        page.mouse.move(10, 500)
        page.mouse.wheel(0, 250)
        page.wait_for_timeout(200)
        assert page.evaluate("window.scrollY") > before, "Wheel outside the rail should scroll the page"
        page.clock.fast_forward(17000)
        expect_carousel_window(carousel, 1)
    finally:
        page.close()


def swipe(cdp, x, y, distance):
    cdp.send("Input.dispatchTouchEvent", {"type": "touchStart", "touchPoints": [{"x": x, "y": y}]})
    for step in (1, 2, 3, 4):
        cdp.send("Input.dispatchTouchEvent", {
            "type": "touchMove", "touchPoints": [{"x": x, "y": y + distance * step / 4}]
        })
    cdp.send("Input.dispatchTouchEvent", {"type": "touchEnd", "touchPoints": []})


def check_carousel_touch(browser, base_url, navigation_script, stylesheet):
    page = browser.new_page(viewport={"width": 320, "height": 844}, is_mobile=True, has_touch=True)
    try:
        carousel, fixture_url = open_carousel_fixture(page, base_url, navigation_script, stylesheet, 5, timer=True)
        expect(carousel).to_have_attribute("data-rotation", "playing")
        cdp = page.context.new_cdp_session(page)
        before = page.evaluate("window.scrollY")
        for distance, center in ((-75, 2), (75, 1)):
            box = center_link(carousel).bounding_box()
            swipe(cdp, box["x"] + box["width"] / 2, box["y"] + box["height"] / 2, distance)
            expect_carousel_window(carousel, center)
            expect(page).to_have_url(fixture_url)
            expect(carousel).to_have_attribute("data-rotation", "paused")
            assert_scroll_unchanged(page, before)
            page.wait_for_timeout(350)
        before = page.evaluate("window.scrollY")
        swipe(cdp, 5, 720, -140)
        page.wait_for_timeout(200)
        assert page.evaluate("window.scrollY") > before, "Swipe outside the rail should scroll the page"
        page.clock.fast_forward(17000)
        expect_carousel_window(carousel, 1)
        center_link(carousel).tap()
        expect(page).to_have_url(fixture_url + "/article-2")
    finally:
        page.close()


def check_carousel(browser, base_url, navigation_script, stylesheet):
    check_carousel_sizes(browser, base_url, navigation_script, stylesheet)
    check_carousel_timer(browser, base_url, navigation_script, stylesheet)
    check_carousel_wheel(browser, base_url, navigation_script, stylesheet)
    check_carousel_touch(browser, base_url, navigation_script, stylesheet)


if __name__ == "__main__":
    parser = site_arguments(__doc__)
    parser.add_argument("--channel", help="Use an installed Chromium channel, for example chrome")
    args = parser.parse_args()
    with sync_playwright() as playwright:
        browser = playwright.chromium.launch(channel=args.channel)
        with site_url(args) as base_url:
            check_first_visit(browser, base_url)
            script, stylesheet = check_layout_and_links(browser, base_url)
            check_carousel_titles(browser, base_url)
            if args.base_url:
                check_login_layout(browser, base_url)
            check_about_layout(browser, base_url)
            check_carousel(browser, base_url, script, stylesheet)
            check_videos(browser, base_url, use_live_provider=args.base_url is not None)
            check_winter_videos(browser, base_url)
            check_winter_articles(browser, base_url)
        if args.base_url is None:
            check_profiles(browser, args)
            print("Chromium verified public and signed-in hero profiles on mobile and desktop.")
        browser.close()
    print("Chromium verified navigation, the carousel, and inline and fullscreen playback controls.")
