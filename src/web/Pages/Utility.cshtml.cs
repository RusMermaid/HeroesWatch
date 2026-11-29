using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace HeroesWatch.Web.Pages;

public sealed class UtilityModel : PageModel
{
    public static IReadOnlyList<UtilityDestination> Destinations { get; } =
    [
        new("contact", "Contact Us", "Contact details for Heroes Watch are pending."),
        new("platforms", "Other Platforms", "Official Heroes Watch social profiles are pending."),
        new("donations", "Donations", "Donation setup is pending."),
        new("login", "Login", "Account sign-in is pending."),
        new("messenger", "Messenger", "Site messaging is planned for a future release.")
    ];

    public UtilityDestination Destination { get; private set; } = null!;

    public IActionResult OnGet([FromRoute] string utility)
    {
        var destination = Destinations.FirstOrDefault(entry => IsCurrent(entry, utility));
        if (destination is null)
        {
            return NotFound();
        }

        Destination = destination;
        return Page();
    }

    public static bool IsCurrent(UtilityDestination destination, string? slug) =>
        string.Equals(destination.Slug, slug, StringComparison.OrdinalIgnoreCase);

    public sealed record UtilityDestination(string Slug, string Title, string Description);
}
