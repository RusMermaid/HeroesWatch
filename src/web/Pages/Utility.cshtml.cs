using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace HeroesWatch.Web.Pages;

public sealed class UtilityModel : PageModel
{
    public static IReadOnlyList<UtilityDestination> Navigation { get; } =
    [
        new("about", "About Us", Page: "/About"),
        new("contact", "Contact Us", "Contact details for Heroes Watch are pending."),
        new("platforms", "Other Platforms", "Official Heroes Watch social profiles are pending."),
        new("donations", "Donations", "Donation setup is pending."),
        new("login", "Login", Page: "/Login"),
        new("messenger", "Messenger", "Site messaging is planned for a future release.", Note: "(planned)")
    ];

    public UtilityDestination Destination { get; private set; } = null!;

    public IActionResult OnGet([FromRoute] string utility)
    {
        var destination = Navigation.FirstOrDefault(entry => entry.Description is not null && entry.MatchesUtility(utility));
        if (destination is null)
        {
            return NotFound();
        }

        Destination = destination;
        return Page();
    }

    public sealed record UtilityDestination(
        string Slug, string Title, string? Description = null, string Page = "/Utility", string? Note = null)
    {
        public bool MatchesUtility(string? slug) =>
            Page == "/Utility" && string.Equals(Slug, slug, StringComparison.OrdinalIgnoreCase);
    }
}
