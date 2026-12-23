using HeroesWatch.Web.Reading;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace HeroesWatch.Web.Pages;

public sealed class IndexModel : PageModel
{
    public GameVersion? SelectedGame { get; private set; }
    public string Section { get; private set; } = "Latest";
    public IReadOnlyList<EditorialArticle> Articles { get; private set; } = [];
    public string Heading => SelectedGame?.Label ?? Section;

    public string EmptyMessage => SelectedGame is { } game
        ? $"No articles about {game.Label} have been published yet."
        : Section switch
        {
            "Latest" => "No articles have been published yet.",
            "News" => "No news stories have been published yet.",
            _ => $"No {Section.ToLowerInvariant()} have been published yet."
        };

    public IActionResult OnGet([FromRoute] int? version, [FromRoute] string? section, [FromQuery] string? game)
    {
        if (version is { } number)
        {
            SelectedGame = GameVersion.Supported.First(option => option.Number == number);
            Articles = EditorialCatalog.ForGame(SelectedGame.Code);
        }
        else if (section is not null)
        {
            var category = EditorialCatalog.Categories.FirstOrDefault(name =>
                name.Equals(section, StringComparison.OrdinalIgnoreCase));
            if (category is null)
            {
                return NotFound();
            }

            Section = category;
            Articles = EditorialCatalog.ForCategory(category);
        }
        else
        {
            var legacyGame = GameVersion.Supported.FirstOrDefault(option =>
                option.LegacySlug.Equals(game, StringComparison.OrdinalIgnoreCase));
            if (legacyGame is not null)
            {
                return RedirectToPage("/Heroes", new { version = legacyGame.Number });
            }

            Articles = EditorialCatalog.Recent;
        }

        ViewData["Title"] = section is null && version is null ? "Latest Heroes of Might and Magic news" : Heading;
        ViewData["EditorialSection"] = Section;
        ViewData["GameNumber"] = SelectedGame?.Number;
        return Page();
    }
}
