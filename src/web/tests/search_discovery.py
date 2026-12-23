"""Check canonical editorial metadata and discovery documents against rendered Razor pages."""

import json
import sys
from argparse import Namespace
from datetime import date, timedelta, timezone
from email.utils import parsedate_to_datetime
from pathlib import Path
from tempfile import TemporaryDirectory
from urllib.request import Request, urlopen
from xml.etree import ElementTree

from game_navigation import EDITORIAL, GAMES, STORIES, NavigationPage, expect, site_arguments, site_url


ORIGIN = "https://heroeswatch.net"
SITEMAP_NS = "{http://www.sitemaps.org/schemas/sitemap/0.9}"
NEWS_NS = "{http://www.google.com/schemas/sitemap-news/0.9}"
IMAGE_NS = "{http://www.google.com/schemas/sitemap-image/1.1}"


class DiscoveryPage(NavigationPage):
    def handle_data(self, data):
        if self.stack and self.stack[-1].tag == "script":
            self.stack[-1].parts.append(data)
        else:
            super().handle_data(data)

    def metadata(self, key):
        entries = [el.attrs["content"] for el in self.select("meta", inside="head")
                   if el.attrs.get("name", el.attrs.get("property")) == key]
        expect(len(entries), 1, f"one {key} value")
        return entries[0]

    def schema(self):
        return [json.loads("".join(el.parts)) for el in self.select("script", inside="head")
                if el.attrs.get("type") == "application/ld+json"]


def canonicals(page):
    return [el.attrs["href"] for el in page.select("link", inside="head")
            if el.attrs.get("rel") == "canonical"]


def check_excluded(page, path):
    expect(canonicals(page), [], f"{path} canonical omitted")
    names = [el.attrs.get("name", el.attrs.get("property", "")) for el in page.select("meta")]
    expect(any(key == "description" or key.startswith(("og:", "article:", "twitter:")) for key in names),
           False, f"{path} has no social or search descriptions")
    expect([el.attrs["content"] for el in page.select("meta") if el.attrs.get("name") == "robots"],
           ["noindex"], f"{path} is excluded from indexing")
    expect(any(el.attrs.get("type") == "application/ld+json" for el in page.select("script")),
           False, f"{path} has no structured data")


def check_member_privacy(published):
    # Start our own loopback site and mailbox. Never create an account on a supplied base URL.
    from account_access import BrowserSession, redirects_to
    from smtp_fixture import smtp_fixture

    with TemporaryDirectory() as work, smtp_fixture(Path(work)) as (mail, environment):
        with site_url(Namespace(published=published, base_url=None), extra_environment=environment) as base:
            member = BrowserSession(base)
            email = "discovery@example.test"
            redirects_to(member.submit("/login", "SendCode", {"Email": email}), "/login", "fixture email")
            redirects_to(member.submit("/login", "Verify", {"Code": mail.read_code(email)}),
                         "/account", "fixture sign in")
            redirects_to(member.submit("/account", "SaveNickname", {"Nickname": "Discovery Scout"}),
                         "/account", "fixture nickname")
            profile = "/u/hero/Discovery-Scout"
            for browser, path in [(member, "/account"), (member, profile), (BrowserSession(base), profile)]:
                response = browser.request(path)
                expect(response.status, 200, path)
                check_excluded(response.page, path)
            for path in ("/", "/news", "/sitemap.xml", "/robots.txt"):
                with member.opener.open(base + path, timeout=10) as response:
                    head = response.read().decode().split("</head>", 1)[0].casefold()
                    for value in ("discovery scout", "discovery-scout", email, "/u/hero/"):
                        expect(value in head, False, f"{path} has no member data")


def check_story(page, url):
    headline = page.select("h1", inside="#main-content")[0].text
    published = page.select("time", inside=".editorial-meta")[0].attrs["datetime"]
    section = page.select("a", inside=".editorial-breadcrumb")[-1]
    byline = page.select(".editorial-meta", inside="#main-content")[0].text
    expect("By Heroes Watch" in byline, True, "visible byline")
    expect(page.metadata("og:title"), headline, "article headline")
    expect(page.metadata("article:published_time"), published, "article date")
    expect(page.metadata("article:section"), section.text, "article section")
    schema, = page.schema()
    expect(schema["@context"], "https://schema.org", "schema vocabulary")
    story, crumbs = schema["@graph"]
    expect(story["@type"], "NewsArticle" if section.text == "News" else "Article", "article type")
    expect(story["headline"], headline, "JSON-LD and visible headline")
    expect(story["articleSection"], section.text, "JSON-LD section")
    expect(story["datePublished"], published, "JSON-LD and visible date")
    expect(story["inLanguage"], "en", "article language")
    expect(story["url"], url, "JSON-LD article URL")
    expect(story["mainEntityOfPage"], url, "JSON-LD canonical")
    expect(story["image"], page.metadata("og:image"), "JSON-LD and social image")
    images = [el for el in page.select("img", inside=".editorial-feature")
              if ORIGIN + el.attrs["src"].split("?")[0] == story["image"]]
    expect(bool(images), True, f"{url} social image appears in the story")
    for key in ("width", "height", "alt"):
        expect(page.metadata("og:image:" + key), images[0].attrs[key], f"{url} social image {key}")
    expect(story["description"], page.metadata("description"), "JSON-LD description")
    expect("articleBody" in story, False, "story text stays in the visible article")
    for role in ("author", "publisher"):
        expect(story[role], {"@type": "Organization", "name": "Heroes Watch", "url": ORIGIN + "/about"}, role)
    expect(crumbs["@type"], "BreadcrumbList", "breadcrumb type")
    expect([(item["position"], item["name"], item["item"]) for item in crumbs["itemListElement"]],
           [(1, "Home", ORIGIN + "/"), (2, section.text, ORIGIN + section.attrs["href"]), (3, headline, url)],
           "breadcrumb order and destinations")


def check_sitemap(base_url, pages, agent=None):
    request = Request(base_url + "/sitemap.xml", headers={"User-Agent": agent} if agent else {})
    with urlopen(request, timeout=10) as response:
        expect(response.status, 200, "sitemap status")
        expect(response.url, request.full_url, "no sitemap redirect")
        expect(response.headers.get_content_type(), "application/xml", "sitemap type")
        served = parsedate_to_datetime(response.headers["Date"]).astimezone(timezone.utc)
        root = ElementTree.fromstring(response.read())

    expect(root.tag, SITEMAP_NS + "urlset", "XML sitemap root")
    nodes = root.findall(SITEMAP_NS + "url")
    urls = [node.findtext(SITEMAP_NS + "loc") for node in nodes]
    expect(len(urls), len(set(urls)), "no duplicate URLs")
    expect(set(urls), {ORIGIN + path for path in pages}, "sitemap contains only published, canonical pages")

    news_paths = set()
    for node, url in zip(nodes, urls, strict=True):
        path = url.removeprefix(ORIGIN)
        page = pages[path]
        images = node.findall(IMAGE_NS + "image")
        expected = [page.metadata("og:image")] if path in STORIES else []
        expect([item.findtext(IMAGE_NS + "loc") for item in images], expected, f"{path} article cover")

        news_items = node.findall(NEWS_NS + "news")
        if not news_items:
            continue
        expect(len(news_items), 1, f"{path} single news entry")
        news_paths.add(path)
        news = news_items[0]
        publication, = news.findall(NEWS_NS + "publication")
        expect(publication.findtext(NEWS_NS + "name"), "Heroes Watch", "news publication")
        expect(publication.findtext(NEWS_NS + "language"), "en", "news language")
        expect(news.findtext(NEWS_NS + "publication_date"), STORIES[path][0], "original publication date")
        expect(news.findtext(NEWS_NS + "title"), page.select("h1", inside="#main-content")[0].text,
               "sitemap uses the visible headline")

    # Kestrel may reuse the preceding second's Date header when a request crosses midnight.
    days = {(served + timedelta(seconds=offset)).date() for offset in (-1, 0, 1)}
    eligible = [{path for path, (published, _) in STORIES.items()
                 if pages[path].metadata("article:section") == "News"
                 and (day - date.fromisoformat(published)).days in (0, 1)} for day in days]
    expect(news_paths in eligible, True, f"{agent or 'reader'} news window on {served.date()}: {news_paths}")


def check_search_discovery(base_url, published=None):
    def fetch(path, media_type, method="GET"):
        with urlopen(Request(base_url + path, method=method), timeout=10) as response:
            expect(response.status, 200, path)
            expect(response.url, base_url + path, f"no redirect for {path}")
            expect(response.headers.get_content_type(), media_type, path)
            return response.read().decode()

    for path, content_type in (("/robots.txt", "text/plain"), ("/sitemap.xml", "application/xml")):
        expect(fetch(path, content_type, "HEAD"), "", f"{path} HEAD")
    robots = fetch("/robots.txt", "text/plain").splitlines()
    expect(robots, ["User-agent: *", "Allow: /", "Sitemap: " + ORIGIN + "/sitemap.xml"], "robots.txt")

    def read(path):
        return DiscoveryPage(fetch(path, "text/html"))

    pages = {path: read(path) for path in ("/", "/about", "/lore")}
    articles = {href for href in pages["/"].hrefs("#main-content") if href and href.startswith("/articles/")}
    expect(articles, set(STORIES), "all published stories found in home feed")
    for path in sorted(articles):
        pages[path] = read(path)
    for path in (set(EDITORIAL.values()) | set(GAMES.values())) - {"/"}:
        page = read(path)
        if articles.intersection(page.hrefs("#main-content")):
            pages[path] = page
        else:
            check_excluded(page, path)
    for agent in (None, "Googlebot", "bingbot", "YandexBot"):
        check_sitemap(base_url, pages, agent)

    descriptions = set()
    images = set()
    for path, page in pages.items():
        url = ORIGIN + path
        expect(len(page.select("title", inside="head")), 1, f"{path} single title")
        expect(canonicals(page), [url], f"{path} canonical")
        expect(page.metadata("og:url"), url, f"{path} social URL")
        expect(page.metadata("og:site_name"), "Heroes Watch", "public site name")
        expect(page.metadata("og:type"), "article" if path in articles else "website", "Open Graph type")
        expect(page.metadata("twitter:card"), "summary_large_image", "large social card")
        expect("noindex" in page.metadata("robots"), False, f"{path} indexable")
        description = page.metadata("description")
        expect(bool(description.strip()) and description not in descriptions, True, f"{path} unique description")
        descriptions.add(description)
        expect(page.metadata("og:description"), description, "consistent description")
        for field in ("title", "description", "image", "image:alt"):
            expect(page.metadata("twitter:" + field), page.metadata("og:" + field), f"{path} social {field}")
        image = page.metadata("og:image")
        expect(image.startswith(ORIGIN + "/images/") and "?" not in image, True, f"{path} absolute local image")
        images.add(image.removeprefix(ORIGIN))
        if path in articles:
            check_story(page, url)
        elif path == "/":
            website, = page.schema()
            expect((website["@type"], website["name"], website["url"], website["inLanguage"]),
                   ("WebSite", "Heroes Watch", url, "en"), "home site identity")
        else:
            expect(page.schema(), [], f"{path} does not duplicate article markup")
    for image in images:
        with urlopen(Request(base_url + image, method="HEAD"), timeout=10) as response:
            expect(response.status, 200, image)
            expect(response.headers.get_content_type().startswith("image/"), True, image)
    for path in ("/login", "/privacy", "/boards", "/boards/fan-projects", "/contact", "/lore/factions",
                 "/media/books"):
        check_excluded(read(path), path)

    article = sorted(articles)[0]
    for alias, canonical in (("/index", "/"), ("/heroes/03", "/heroes/3"), (article.upper() + "/", article)):
        page = read(alias + "?ref=discovery-fixture")
        expect(canonicals(page), [ORIGIN + canonical], f"{alias} normalized canonical")
        expect(page.metadata("og:url"), ORIGIN + canonical, "tracking query omitted")
        expect("discovery-fixture" in json.dumps(page.schema()), False, "query omitted from structured data")

    # The disposable SMTP fixture trusts its temporary certificate through OpenSSL on Linux.
    if published and sys.platform == "linux":
        check_member_privacy(published)


if __name__ == "__main__":
    args = site_arguments(__doc__).parse_args()
    with site_url(args) as base:
        check_search_discovery(base, args.published)
    print("Verified search metadata, canonical URLs, sitemap and robots.txt.")
