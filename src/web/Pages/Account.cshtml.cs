using System.Globalization;
using HeroesWatch.Web.Accounts;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.WebUtilities;

namespace HeroesWatch.Web.Pages;

[Authorize]
[ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
public sealed class AccountModel(AccountStore store, ExternalSignIn external, MemberSession session) : PageModel
{
    public string Email { get; private set; } = "";
    public string? CommunityHandle { get; private set; }
    public string? AvailableCommunityHandle { get; private set; }
    public string? SavedCommunityHandle { get; private set; }
    [BindProperty] public string? CommunityProfile { get; set; }
    public IReadOnlyList<string> LinkedProviders { get; private set; } = [];
    public bool GoogleEnabled => external.Find("Google") is not null;
    public bool YandexEnabled => external.Find("Yandex") is not null;
    public string? Message { get; private set; }

    public async Task<IActionResult> OnGetAsync(string? status)
    {
        if (CurrentMember() is not { } member)
        {
            return await SignOutMemberAsync();
        }
        LoadAccount(member);
        CommunityProfile = SavedCommunityHandle;
        var notice = TempData[MemberSession.NoticeKey] as string;
        Message = notice switch
        {
            "provider-linked" when LinkedProviders.Count > 0 => "Your sign-in provider is linked.",
            "community-linked" when CommunityHandle is not null => "Your Heroes Community profile is linked.",
            "shortcut-saved" when SavedCommunityHandle is not null => "Your private forum link was saved.",
            "shortcut-cleared" when SavedCommunityHandle is null => "Your private forum link was cleared.",
            _ => status switch
            {
                "provider-conflict" => "This provider could not be linked to your account.",
                "provider-error" => "The provider could not complete this request. Start again from your account.",
                "community-unavailable" => "There is no available migration for this email address.",
                _ => null
            }
        };
        return Page();
    }

    public async Task<IActionResult> OnPostLinkProviderAsync(string? provider)
    {
        if (CurrentMember() is null)
        {
            return await SignOutMemberAsync();
        }
        if (external.Find(provider) is not { } available)
        {
            return RedirectToPage("/Account", new { status = "provider-error" });
        }
        return session.ChallengeProvider(HttpContext, available, link: true);
    }

    public async Task<IActionResult> OnPostClaimCommunityAsync()
    {
        if (CurrentMember() is not { } member)
        {
            return await SignOutMemberAsync();
        }
        var linked = store.ClaimCommunityMigration(member.Id);
        if (linked)
        {
            TempData[MemberSession.NoticeKey] = "community-linked";
            return RedirectToPage("/Account");
        }
        return RedirectToPage("/Account", new { status = "community-unavailable" });
    }

    public Task<IActionResult> OnPostLogoutAsync() => SignOutMemberAsync();

    public async Task<IActionResult> OnPostSaveCommunityProfileAsync()
    {
        if (CurrentMember() is not { } member)
        {
            return await SignOutMemberAsync();
        }
        if (!TryReadCommunityHandle(CommunityProfile, out var handle))
        {
            LoadAccount(member);
            Message = "Enter a forum username of up to 64 characters or its Heroes Community profile link.";
            return Page();
        }
        store.SaveCommunityProfile(member.Id, handle);
        TempData[MemberSession.NoticeKey] = handle is null ? "shortcut-cleared" : "shortcut-saved";
        return RedirectToPage("/Account");
    }

    private void LoadAccount(Member member)
    {
        Email = member.Email;
        CommunityHandle = member.CommunityHandle;
        AvailableCommunityHandle = CommunityHandle is null ? store.FindCommunityMigration(member.Id)?.Handle : null;
        SavedCommunityHandle = store.GetSavedCommunityProfile(member.Id);
        LinkedProviders = store.GetLinkedProviders(member.Id);
    }

    private static bool TryReadCommunityHandle(string? input, out string? handle)
    {
        handle = null;
        if (input is null)
        {
            return true;
        }
        if (input.Length > 512 || input.Any(IsInvalidProfileCharacter))
        {
            return false;
        }
        var value = input.Trim();
        if (value.Length == 0)
        {
            return true;
        }
        if (Uri.TryCreate(value, UriKind.Absolute, out var url))
        {
            if (url.Scheme is not ("http" or "https") || url.Host != "heroescommunity.com" ||
                !url.IsDefaultPort || url.UserInfo.Length != 0 || url.Fragment.Length != 0 || url.AbsolutePath != "/member.php3")
            {
                return false;
            }
            var fields = QueryHelpers.ParseQuery(url.Query);
            if (fields.Count != 2 || !fields.TryGetValue("action", out var action) || action.Count != 1 ||
                action[0] != "viewprofile" || !fields.TryGetValue("UserName", out var name) || name.Count != 1)
            {
                return false;
            }
            if (name[0] is not { } decodedName || decodedName.Any(IsInvalidProfileCharacter))
            {
                return false;
            }
            value = decodedName.Trim();
        }
        if (value.Length is 0 or > 64 || value.IndexOfAny(['/', '\\', '?']) >= 0)
        {
            return false;
        }
        handle = value;
        return true;
    }

    private static bool IsInvalidProfileCharacter(char value) =>
        char.IsControl(value) || char.GetUnicodeCategory(value) is UnicodeCategory.Format
            or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator;

    private Member? CurrentMember() =>
        MemberSession.MemberId(User) is { } id ? store.FindMember(id) : null;

    private async Task<IActionResult> SignOutMemberAsync()
    {
        if (session.ReadFlow(HttpContext)?.Token is string token)
        {
            store.CancelEmailChallenge(token);
        }
        session.ClearFlow(HttpContext);
        await HttpContext.SignOutAsync(ExternalSignIn.CookieScheme);
        await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        return RedirectToPage("/Login");
    }
}
