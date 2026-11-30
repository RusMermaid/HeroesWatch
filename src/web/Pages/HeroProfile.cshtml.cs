using HeroesWatch.Web.Accounts;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace HeroesWatch.Web.Pages;

public sealed class HeroProfileModel(AccountStore accounts) : PageModel
{
    public PublicHeroProfile Profile { get; private set; } = null!;
    public bool CanEdit { get; private set; }

    public IActionResult OnGet(string handle)
    {
        Response.Headers.CacheControl = "no-store";
        if (accounts.GetPublicProfileByHandle(handle) is not { } profile)
            return NotFound();

        if (!string.Equals(profile.Handle, handle, StringComparison.Ordinal))
            return RedirectToPage("/HeroProfile", new { handle = profile.Handle });

        Profile = profile;
        CanEdit = string.Equals(MemberSession.CurrentMember(HttpContext, accounts)?.PublicHandle,
            profile.Handle, StringComparison.Ordinal);
        return Page();
    }
}
