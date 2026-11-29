using HeroesWatch.Web.Reading;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace HeroesWatch.Web.Pages;

public sealed class ArticleModel : PageModel
{
    public EditorialArticle? Article { get; private set; }

    public IActionResult OnGet([FromRoute] string slug)
    {
        Article = EditorialCatalog.Find(slug);
        if (Article is null)
        {
            return NotFound();
        }

        ViewData["Title"] = Article.Title;
        ViewData["EditorialSection"] = Article.Category;
        return Page();
    }
}
