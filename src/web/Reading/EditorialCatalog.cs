namespace HeroesWatch.Web.Reading;

public sealed record EditorialVideo(string Id, string Title, string? Poster = null, bool IsShort = false,
    string? Duration = null, IReadOnlyList<(int Width, string Path)>? PosterSizes = null);

public sealed record EditorialLink(string Label, string Url);

public sealed record EditorialParagraph(string Text, EditorialLink? Link = null, string Continuation = "");

public sealed record EditorialArticle(
    string Slug,
    string Title,
    string Category,
    DateOnly PublishedOn,
    string Summary,
    string Image,
    string ImageAlt,
    IReadOnlyList<string> GameCodes,
    IReadOnlyList<EditorialParagraph> Paragraphs,
    string SourceLabel,
    string SourceUrl,
    IReadOnlyList<EditorialVideo>? Videos = null,
    string? Thumbnail = null,
    string? ShortTitle = null,
    string? Kicker = null,
    string? BodyPartial = null,
    int ImageWidth = 1280,
    int ImageHeight = 720,
    string? SmallImage = null,
    string? SearchDescription = null);

public static partial class EditorialCatalog
{
    public static IReadOnlyList<string> Categories { get; } =
        ["News", "Reviews", "Features", "Guides", "Downloads"];

    public static IReadOnlyList<EditorialArticle> Recent { get; } =
        Entries.OrderByDescending(article => article.PublishedOn).ToArray();

    public static IReadOnlyList<EditorialArticle> ForCategory(string category) =>
        Recent.Where(article => article.Category.Equals(category, StringComparison.OrdinalIgnoreCase)).ToArray();

    public static IReadOnlyList<EditorialArticle> ForGame(string code) =>
        Recent.Where(article => article.GameCodes.Contains(code, StringComparer.OrdinalIgnoreCase)).ToArray();

    public static EditorialArticle? Find(string slug) =>
        Recent.FirstOrDefault(article => article.Slug.Equals(slug, StringComparison.OrdinalIgnoreCase));
}
