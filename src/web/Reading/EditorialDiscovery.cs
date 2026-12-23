using System.Globalization;
using System.Xml.Linq;
using HeroesWatch.Web.Pages;

namespace HeroesWatch.Web.Reading;

internal static class EditorialDiscovery
{
    internal const string Origin = "https://heroeswatch.net";
    internal const string SiteName = "Heroes Watch";

    // The catalog is static. Resolve both the head tags and the sitemap from this public allowlist.
    // No request host, account fields or query strings can become part of a discovery document.
    private static readonly Dictionary<string, Publication> Pages =
        PublishedPages().ToDictionary(page => page.Path, StringComparer.OrdinalIgnoreCase);

    internal static Publication? ForView(string? page, object? model)
    {
        var path = (page, model) switch
        {
            ("/Index", _) => "/",
            ("/About", _) => "/about",
            ("/Lore", _) => "/lore",
            ("/Heroes", IndexModel { SelectedGame: { } game }) => $"/heroes/{game.Number}",
            ("/EditorialSection", IndexModel list) => SectionPath(list.Section),
            ("/Article", ArticleModel { Article: { } story }) => ArticlePath(story),
            _ => null
        };
        return path is null ? null : Pages.GetValueOrDefault(path);
    }

    private static string SectionPath(string section) => "/" + section.ToLowerInvariant();
    private static string ArticlePath(EditorialArticle story) => "/articles/" + story.Slug;

    private static IEnumerable<Publication> PublishedPages()
    {
        yield return new("/", SiteName,
            "Read the latest Heroes of Might and Magic news from Heroes Watch, covering the games, fan expansions and the wider Might and Magic series.");
        yield return new("/about", "About the Watch",
            "Ur-Mage Klavis Verge introduces the Heroes Watch guild and tells how three mages set out to keep track of the Might and Magic universe.",
            "/images/about-the-watch-klavis-verge.webp", "Ur-Mage Klavis Verge in purple robes with a glowing staff.");
        yield return new("/lore", "Worlds & Lore",
            "Explore the Heroes Watch guide to the worlds, factions, heroes, creatures and artifacts of Heroes of Might and Magic.",
            "/images/hwwoam-atlas.webp", "An illustrated atlas of a fantasy coastline, islands and mountains.");

        foreach (var category in EditorialCatalog.Categories)
        {
            if (EditorialCatalog.ForCategory(category).Count > 0)
                yield return new(SectionPath(category), category,
                    $"Browse Heroes of Might and Magic {category.ToLowerInvariant()} from Heroes Watch, listed by publication date across all games.");
        }

        foreach (var game in GameVersion.Supported)
        {
            if (EditorialCatalog.ForGame(game.Code).Count > 0)
                yield return new($"/heroes/{game.Number}", game.Label,
                    $"Find Heroes Watch articles about {game.Label} in the Heroes of Might and Magic series, starting with the latest story.");
        }

        foreach (var story in EditorialCatalog.Recent)
            yield return new(ArticlePath(story), story.Title, story.SearchDescription ?? story.Summary,
                story.Image, story.ImageAlt, story);
    }

    internal static void MapEditorialDiscovery(this WebApplication app)
    {
        const string robots = $"User-agent: *\nAllow: /\nSitemap: {Origin}/sitemap.xml\n";
        string[] methods = [HttpMethods.Get, HttpMethods.Head];
        app.MapMethods("/sitemap.xml", methods, (TimeProvider clock) =>
            Results.Text(Sitemap(DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime)), "application/xml"));
        app.MapMethods("/robots.txt", methods, () => Results.Text(robots, "text/plain"));
    }

    private static string Sitemap(DateOnly today)
    {
        XNamespace ns = "http://www.sitemaps.org/schemas/sitemap/0.9";
        XNamespace news = "http://www.google.com/schemas/sitemap-news/0.9";
        XNamespace image = "http://www.google.com/schemas/sitemap-image/1.1";
        var root = new XElement(ns + "urlset",
            new XAttribute(XNamespace.Xmlns + "news", news),
            new XAttribute(XNamespace.Xmlns + "image", image));

        foreach (var page in Pages.Values)
        {
            var url = new XElement(ns + "url", new XElement(ns + "loc", page.Url));
            root.Add(url);
            if (page.Article is not { } article)
                continue;

            url.Add(new XElement(image + "image", new XElement(image + "loc", page.ImageUrl)));
            // The catalog records calendar days. Only the news extension expires at UTC midnight.
            if (article.Category == "News" && today.DayNumber - article.PublishedOn.DayNumber is 0 or 1)
            {
                url.Add(new XElement(news + "news",
                    new XElement(news + "publication",
                        new XElement(news + "name", SiteName),
                        new XElement(news + "language", "en")),
                    new XElement(news + "publication_date", page.Published),
                    new XElement(news + "title", page.Title)));
            }
        }
        return root.ToString();
    }

    internal sealed record Publication(
        string Path, string Title, string Description,
        string Image = "/images/heroes-watch-nightwatch-mobile.webp",
        string ImageAlt = "A lookout surveys the moonlit valley and harbour of Heroes Watch.",
        EditorialArticle? Article = null)
    {
        internal string Url => Origin + Path;
        internal string ImageUrl => Origin + Image;
        internal string? Published => Article?.PublishedOn.ToString("O", CultureInfo.InvariantCulture);

        internal object? StructuredData()
        {
            if (Path == "/")
                return new Dictionary<string, object>
                {
                    ["@context"] = "https://schema.org",
                    ["@type"] = "WebSite",
                    ["name"] = SiteName,
                    ["url"] = Url,
                    ["description"] = Description,
                    ["inLanguage"] = "en"
                };

            if (Article is null)
                return null;

            var publisher = new Dictionary<string, object>
            {
                ["@type"] = "Organization", ["name"] = SiteName, ["url"] = Origin + "/about"
            };
            var story = new Dictionary<string, object?>
            {
                ["@type"] = Article.Category == "News" ? "NewsArticle" : "Article",
                ["headline"] = Title,
                ["mainEntityOfPage"] = Url,
                ["url"] = Url,
                ["image"] = ImageUrl,
                ["description"] = Description,
                ["datePublished"] = Published,
                ["articleSection"] = Article.Category,
                ["author"] = publisher,
                ["publisher"] = publisher,
                ["inLanguage"] = "en"
            };
            var breadcrumbs = new Dictionary<string, object>
            {
                ["@type"] = "BreadcrumbList",
                ["itemListElement"] = new[]
                {
                    Crumb(1, "Home", Origin + "/"),
                    Crumb(2, Article.Category, Origin + SectionPath(Article.Category)),
                    Crumb(3, Title, Url)
                }
            };
            return new Dictionary<string, object>
            {
                ["@context"] = "https://schema.org",
                ["@graph"] = new object[] { story, breadcrumbs }
            };
        }

        private static Dictionary<string, object> Crumb(int position, string name, string url) => new()
        {
            ["@type"] = "ListItem", ["position"] = position, ["name"] = name, ["item"] = url
        };
    }
}
