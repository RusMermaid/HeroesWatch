using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace HeroesWatch.Web.Pages;

public sealed class ReferenceModel : PageModel
{
    public ReferenceEntry Entry { get; private set; } = null!;

    public bool IsLore { get; private set; }

    public IActionResult OnGet([FromRoute] string section, [FromRoute] string topic)
    {
        IsLore = string.Equals(section, "lore", StringComparison.OrdinalIgnoreCase);
        var entries = IsLore ? ReferenceCatalog.Concepts : ReferenceCatalog.Media;
        var entry = entries.FirstOrDefault(entry => entry.Matches(topic));
        if (entry is null)
        {
            return NotFound();
        }

        Entry = entry;
        return Page();
    }
}
