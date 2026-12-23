"""Check links and article markup in published Heroes Watch pages."""

import argparse
import gzip
import hashlib
import os
import re
import subprocess
import tempfile
import time
from base64 import urlsafe_b64encode
from contextlib import contextmanager
from dataclasses import dataclass, field
from html.parser import HTMLParser
from pathlib import Path
from urllib.error import HTTPError
from urllib.parse import urljoin, urlsplit
from urllib.request import Request, urlopen


ARTICLE = "/articles/day-of-reckoning-gameplay-showcase"
DRAGONS = "/articles/olden-era-mega-dragons-update-0-82-24"
GOG_SALE = "/articles/might-and-magic-gog-winter-sale-2026"
STEAM_SALE = "/articles/might-and-magic-steam-winter-sale-2026"
# Expected publication order, day and installment numbers, independent of the catalog.
STORIES = {
    DRAGONS: ("2026-12-23", (8,)),
    GOG_SALE: ("2026-12-23", (1, 2, 3, 4, 5)),
    STEAM_SALE: ("2026-12-23", (3, 5, 6, 7, 8)),
    ARTICLE: ("2026-11-29", (3,)),
}
GAMES = dict(zip(
    ("Heroes I", "Heroes II", "Heroes III", "Heroes IV", "Heroes V", "Heroes VI",
     "Heroes VII", "Olden Era"),
    (f"/heroes/{number}" for number in range(1, 9)),
    strict=True,
))
EDITORIAL = {
    "Latest": "/", "News": "/news", "Reviews": "/reviews", "Features": "/features",
    "Guides": "/guides", "Downloads": "/downloads",
}
UTILITY = {
    "About the Watch": "/about", "Contact Us": "/contact", "Other Platforms": "/platforms",
    "Donations": "/donations", "Login": "/login",
}
MEDIA = {
    "Might & Magic": "/media/might-and-magic", "Books": "/media/books",
    "Board Games": "/media/board-games", "Expansions": "/media/expansions",
}
CONCEPTS = {
    "Realms": "/lore/realms", "Worlds": "/lore/worlds", "Factions": "/lore/factions",
    "Heroes": "/lore/heroes", "Creatures": "/lore/creatures", "Artifacts": "/lore/artifacts",
}
BOARDS = {
    "General discussion": "/boards/general", "Strategy & tactics": "/boards/strategy",
    "Fan projects": "/boards/fan-projects",
}
LINK_GROUPS = (
    (".utility-nav", UTILITY),
    (".editorial-nav", EDITORIAL),
    ("#installments", GAMES | MEDIA),
    ("#concepts", {"Worlds & Lore": "/lore"} | CONCEPTS | {"Browse boards": "/boards"} | BOARDS),
)
VIDEOS = {
    "eWg-Seertzc": "https://www.youtube.com/watch?v=eWg-Seertzc",
    "7ShiZQzdN3g": "https://www.youtube.com/shorts/7ShiZQzdN3g",
}
COMPARISON_VIDEO = "https://www.youtube.com/watch?v=f2ynoEuoWD0"
SHOWCASE_ANNOUNCEMENT = "https://www.celestialheavens.com/forum/topic/17431?p=396558#p396558"


def expect(actual, expected, location):
    if actual != expected:
        raise AssertionError(f"{location}: expected {expected!r}, got {actual!r}")


@dataclass
class Element:
    tag: str
    attrs: dict
    parent: "Element | None" = None
    parts: list = field(default_factory=list)

    @property
    def text(self):
        return " ".join("".join(self.parts).split())

    def matches(self, selector):
        if selector.startswith("."):
            return selector[1:] in self.attrs.get("class", "").split()
        if selector.startswith("#"):
            return selector[1:] == self.attrs.get("id")
        return self.tag == selector

    def inside(self, selector):
        ancestor = self.parent
        while ancestor:
            if ancestor.matches(selector):
                return True
            ancestor = ancestor.parent
        return False


class NavigationPage(HTMLParser):
    void = set("area base br col embed hr img input link meta param source track wbr".split())

    def __init__(self, html):
        super().__init__()
        self.stack = []
        self.elements = []
        self.feed(html)
        self.close()

    def handle_starttag(self, tag, attrs):
        element = Element(tag, dict(attrs), self.stack[-1] if self.stack else None)
        self.elements.append(element)
        if tag not in self.void:
            self.stack.append(element)

    def handle_data(self, data):
        if self.stack and self.stack[-1].tag not in ("script", "style"):
            for element in self.stack:
                element.parts.append(data)

    def handle_endtag(self, tag):
        for index in range(len(self.stack) - 1, -1, -1):
            if self.stack[index].tag == tag:
                del self.stack[index:]
                break

    def select(self, selector, inside=None):
        return [element for element in self.elements if element.matches(selector)
                and (inside is None or element.inside(inside))]

    def hrefs(self, region):
        return [link.attrs.get("href") for link in self.select("a", inside=region)]


def check_asset_versions(base_url, home):
    links = home.select("link")
    css = next(el.attrs["href"] for el in links if "/css/site.css?v=" in el.attrs.get("href", ""))
    with urlopen(Request(base_url + css, headers={"Accept-Encoding": "gzip"}), timeout=10) as asset:
        expect("immutable" in asset.headers.get("Cache-Control", ""), True, "versioned stylesheet cache")
        expect(asset.headers.get("Content-Encoding"), "gzip", "stylesheet transfer compression")
        stylesheet = gzip.decompress(asset.read()).decode("utf-8")

    # A stale but well-formed 43-character hash must not pin the new content for a year.
    path, version = css.split("?v=")
    stale = ("A" if version[0] != "A" else "B") + version[1:]
    for url in (path, f"{path}?v={stale}"):
        with urlopen(base_url + url, timeout=10) as response:
            expect(response.headers.get("Cache-Control"), "public, max-age=3600", f"{url} can refresh")

    # CSS files do not run through Razor. Keep every checked-in ?v= in sync with its asset.
    resources = {urljoin(css, value) for value in re.findall(r"""url\(\s*["']?([^"')\s]+)""", stylesheet)}
    for url in sorted(resources):
        expect(url.startswith(("/images/", "/fonts/")), True, f"local CSS resource {url}")
        with urlopen(base_url + url, timeout=10) as response:
            digest = hashlib.sha256(response.read()).digest()
            version = urlsafe_b64encode(digest).decode("ascii").rstrip("=")
            expect(url, url.split("?")[0] + "?v=" + version, "stylesheet resource hash")
            expect("immutable" in response.headers.get("Cache-Control", ""), True, f"{url} cache")

    preload = next(el for el in links if el.attrs.get("as") == "font" and el.attrs.get("rel") == "preload")
    expect(preload.attrs["href"] in resources, True, "font preload matches the stylesheet font")
    expect("crossorigin" in preload.attrs, True, "reuse the font preload")
    expect(links[0].attrs["href"], css, "request site stylesheet first")

    uses = home.select("use", inside=".utility-nav")
    expect(len(uses), len(UTILITY), "one icon per utility link")
    for icon in uses:
        expect(bool(re.fullmatch(r"/images/utility\.svg\?v=[\w-]{43}#[\w-]+", icon.attrs["href"])),
               True, "versioned utility sprite with symbol fragment")
    for source in home.select("source", inside=".masthead-scene"):
        for candidate in source.attrs["srcset"].split(","):
            expect("?v=" in candidate.split()[0], True, "versioned masthead source")


def check_feed(page, path, expected):
    links = [href for href in page.hrefs("#main-content") if href and href.startswith("/articles/")]
    expect(links, expected, f"{path} distinct stories in editorial order")
    dates = [el.attrs["datetime"] for el in page.select("time", inside=".editorial-meta")]
    expect(dates, [STORIES[story][0] for story in expected], f"{path} publication dates")
    expect(len(page.select(".editorial-summary", inside="#main-content")), len(expected), f"{path} summaries")
    expect(len(page.select(".editorial-body") + page.select(".illustrated-story")), 0, f"{path} previews only")


def check_story_links(base_url, page, path, games):
    expect(page.hrefs(".editorial-breadcrumb"), ["/", "/news"], f"{path} breadcrumb links")
    expect(page.hrefs(".editorial-meta"), [f"/heroes/{number}" for number in games], f"{path} game links")
    links = page.hrefs(".editorial-feature")
    required = {DRAGONS: {STEAM_SALE}, GOG_SALE: {STEAM_SALE}, STEAM_SALE: {GOG_SALE, DRAGONS}}
    expect(required.get(path, set()).difference(links), set(), f"{path} missing related stories")
    for href in links:
        expect(bool(href), True, f"{path} link destination")
        link = urlsplit(urljoin(path, href))
        if link.netloc or link.scheme:
            continue
        if link.path.startswith("/images/"):
            with urlopen(Request(urljoin(base_url + path, href), method="HEAD"), timeout=10) as image:
                expect(image.status, 200, f"{path} full-sized artwork")
                expect(image.headers.get_content_type().startswith("image/"), True, f"{path} artwork type")
        else:
            expect(link.path in STORIES or link.path in GAMES.values() or link.path in EDITORIAL.values(),
                   True, f"{path} known internal destination {href}")
            if link.fragment:
                target = page
                if link.path != path:
                    with urlopen(base_url + link.path, timeout=10) as response:
                        target = NavigationPage(response.read().decode())
                expect(len(target.select("#" + link.fragment)), 1, f"{path} internal anchor {href}")


def check_navigation(base_url):
    def visit(path, heading=None, notice=False):
        with urlopen(base_url + path, timeout=10) as response:
            expect(response.status, 200, path)
            page = NavigationPage(response.read().decode("utf-8"))

        expect([el.attrs.get("href") for el in page.select(".wordmark")], ["/"],
               f"{path} home masthead")
        expect(len(page.select("h1", inside="#main-content")), 1, f"{path} main heading count")
        if heading is not None:
            expect(page.select("h1", inside="#main-content")[0].text, heading, f"{path} main heading")
        if notice:
            expect("Under construction" in [el.text for el in page.select("h2", inside="#main-content")],
                   True, f"{path} construction notice")
        return page

    home = visit("/")
    check_asset_versions(base_url, home)
    check_feed(home, "/", list(STORIES))
    expect(home.hrefs(".lead-story"), [next(iter(STORIES))], "home lead opens the latest story")
    titles = {}
    recent = home.hrefs(".carousel-slide")
    expect(len(recent), len(home.select(".carousel-slide")), "one destination per slide")
    expect(recent, list(STORIES)[:5], "latest five or fewer published articles in order")
    thumbnail = None
    if any(link.attrs.get("href") == ARTICLE for link in home.select(".recent-link")):
        thumbnail = next(image.attrs["src"] for image in home.select(".recent-image")
                         if image.attrs.get("src", "").split("?")[0] == "/images/hwwoam-reckoning-thumb.webp")
        full_poster = Request(base_url + "/images/hwwoam-reckoning.webp", method="HEAD")
        with urlopen(full_poster, timeout=10) as poster, urlopen(base_url + thumbnail, timeout=10) as cover:
            expect(cover.headers.get_content_type(), "image/webp", "recent article thumbnail type")
            expect(len(cover.read()) < int(poster.headers["Content-Length"]), True, "compact showcase thumbnail")

    icons = [link.attrs["href"] for link in home.select("link") if link.attrs.get("rel") == "icon"]
    expect(len(icons), 1, "site icon link")
    with urlopen(base_url + icons[0], timeout=10) as response:
        expect(response.headers.get_content_type().startswith("image/"), True, "site icon media type")
        expect(response.read(4), bytes.fromhex("00 00 01 00"), "ICO file header")

    for region, destinations in LINK_GROUPS:
        links = [(el.text, el.attrs.get("href")) for el in home.select("a", inside=region)]
        expect(links, list(destinations.items()), f"{region} links")

    emblems = home.select(".nav-emblem")
    expect(len(emblems), 18, "rail emblem count")
    for index, emblem in enumerate(emblems):
        expect(emblem.matches(f".emblem-{index}"), True, f"rail emblem {index}")
        expect(emblem.attrs.get("aria-hidden"), "true", f"rail emblem {index} aria-hidden")

    for regions in GAMES, MEDIA, CONCEPTS, BOARDS, EDITORIAL, UTILITY:
        for heading, path in regions.items():
            if path == "/":
                continue
            notice = regions is BOARDS or (regions is UTILITY and path not in ("/about", "/login"))
            page = visit(path, None if path == "/login" else heading, notice)
            current = [el for el in page.select("a")
                       if el.attrs.get("href") == path and el.attrs.get("aria-current") == "page"]
            expect(bool(current), True, f"{path} current marquee, section, or rail link")
            if path == "/login":
                links = [el.attrs["href"].split("?")[0] for el in page.select("link")]
                expect(links[:3], ["/css/site.css", "/css/accounts.css", "/fonts/cinzel-latin.woff2"],
                       "request both blocking stylesheets before the font")
            if regions is GAMES:
                number = int(path.rsplit("/", 1)[1])
                check_feed(page, path, [story for story, (_, games) in STORIES.items() if number in games])
            elif regions is EDITORIAL:
                check_feed(page, path, list(STORIES) if path == "/news" else [])
                if path == "/news":
                    titles = {el.attrs["href"]: el.text for el in page.select("a", inside=".editorial-item-title")}
                    expect(list(titles), list(STORIES), "all news stories have linked headlines")
                    expect([el.attrs["aria-label"] for el in home.select(".recent-link")],
                           [titles[story] for story in recent], "news headlines match carousel labels")
            if thumbnail and path in ("/news", "/heroes/3"):
                expect(thumbnail in [el.attrs["src"] for el in page.select(".editorial-thumb")],
                       True, f"{path} reuses the masthead thumbnail")

    directory = visit("/boards", "Discussion boards", notice=True)
    expect(directory.hrefs(".board-directory"), list(BOARDS.values()), "board directory")
    with urlopen(base_url + "/?game=olden-era", timeout=10) as response:
        expect(response.url, base_url + "/heroes/8", "Olden Era legacy URL")
    visit("/lore", "Worlds & Lore")
    for missing in ("/heroes/9", "/articles/unknown", "/boards/unknown", "/lore/unknown",
                    "/media/unknown", "/messenger", "/unknown"):
        try:
            with urlopen(base_url + missing, timeout=10):
                raise AssertionError(f"{missing}: expected a 404")
        except HTTPError as error:
            expect(error.code, 404, missing)
            error.close()

    details = {}
    for path, (published, games) in STORIES.items():
        page = visit(path, titles[path])
        expect(len(page.select(".editorial-feature")), 1, f"{path} full published article")
        expect([el.attrs["datetime"] for el in page.select("time", inside=".editorial-meta")],
               [published], f"{path} publication date")
        check_story_links(base_url, page, path, games)
        details[path] = page

    article = details[ARTICLE]
    article_links = article.hrefs(".editorial-feature")
    expect(COMPARISON_VIDEO in article_links, True, "earlier footage linked from the article")
    expect(SHOWCASE_ANNOUNCEMENT in article_links, True, "official announcement linked from the article")
    body = " ".join(el.text for el in article.select(".editorial-body"))
    expect("gameplay faq" in body.casefold(), True, "team gameplay FAQ credited in the article")
    expect(any("reddit.com/" in (href or "") for href in article_links), False,
           "FAQ credit is plain text")
    launch_links = {el.attrs["data-video-id"]: el.attrs["href"]
                    for el in article.select(".video-launch", inside=".editorial-feature")}
    expect(launch_links, VIDEOS, "video launch links and IDs")
    expect(len(article.select(".video-launch", inside=".editorial-feature")), 2, "video launch count")
    expect([el.attrs["href"] for el in article.select(".video-external", inside=".editorial-feature")],
           list(VIDEOS.values()), "external video fallbacks")
    for poster in article.select("img", inside=".video-launch"):
        expect("?v=" in poster.attrs["src"], True, "versioned video poster")
    expect(len(article.select("iframe", inside=".editorial-feature")), 0, "load players on demand")
    expect(len(article.select(".editorial-video--short", inside=".editorial-feature")), 1,
           "one portrait video")
    fullscreen_controls = [el for el in article.select("button", inside=".editorial-video")
                           if "data-video-fullscreen" in el.attrs]
    expect(len(fullscreen_controls), 2, "one fullscreen button for each video")
    expect(all("hidden" in el.attrs for el in fullscreen_controls), True,
           "fullscreen buttons wait for browser enhancement")


def listening_url(server, log):
    deadline = time.monotonic() + 30
    while server.poll() is None and time.monotonic() < deadline:
        output = log.read_text(encoding="utf-8", errors="replace")
        match = re.search(r"Now listening on:\s+(http://127\.0\.0\.1:\d+)", output)
        if match:
            return match.group(1)
        time.sleep(0.1)
    raise RuntimeError(f"Kestrel failed to start:\n{log.read_text(encoding='utf-8', errors='replace')}")


@contextmanager
def site_url(args, *, extra_environment=None, data_directory=None):
    if args.base_url:
        yield args.base_url.rstrip("/")
        return
    with tempfile.TemporaryDirectory() as temp:
        log = Path(temp) / "kestrel.log"
        environment = {
            name: value for name, value in os.environ.items()
            if name.upper() not in {"DOTNET_ENVIRONMENT", "ASPNETCORE_ENVIRONMENT"}
            and not name.casefold().replace("__", ":").startswith(("accounts:", "authentication:"))
        }
        environment["ASPNETCORE_ENVIRONMENT"] = "Development"
        if extra_environment:
            environment.update(extra_environment)
        environment["Accounts__DataDirectory"] = str(data_directory or Path(temp) / "accounts")
        with log.open("wb") as output:
            server = subprocess.Popen(
                ["dotnet", "HeroesWatch.Web.dll", "--urls", "http://127.0.0.1:0",
                 "--Logging:LogLevel:Microsoft.Hosting.Lifetime=Information"],
                cwd=Path(args.published).resolve(), env=environment, stdout=output, stderr=subprocess.STDOUT,
            )
            try:
                yield listening_url(server, log)
            finally:
                server.terminate()
                try:
                    server.wait(timeout=5)
                except subprocess.TimeoutExpired:
                    server.kill()
                    server.wait()


def site_arguments(description):
    parser = argparse.ArgumentParser(description=description)
    target = parser.add_mutually_exclusive_group(required=True)
    target.add_argument("published", nargs="?", help="dotnet publish output directory")
    target.add_argument("--base-url", help="existing site to test, e.g. https://heroeswatch.net")
    return parser


if __name__ == "__main__":
    from search_discovery import check_search_discovery

    args = site_arguments(__doc__).parse_args()
    with site_url(args) as base_url:
        check_navigation(base_url)
        check_search_discovery(base_url, args.published)
    print("Verified navigation, article archives, search metadata, sitemap and robots.txt.")
