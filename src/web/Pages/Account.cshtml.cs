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
public sealed class AccountModel(AccountStore store, ExternalSignIn external, MemberSession session,
    CommunityReputationRefreshQueue reputationRefresh, SignInMail mail, EmailRequester requester) : PageModel
{
    public string? CurrentNickname { get; private set; }
    public string? DisplayNickname => LocalNickname.FromForumHandle(CurrentNickname)?.Display;
    public string? PublicHandle { get; private set; }
    public string? SuggestedNickname { get; private set; }
    public string? NicknameError { get; private set; }
    [BindProperty] public string? Nickname { get; set; }
    [BindProperty] public bool FollowNicknameReputation { get; set; }
    [BindProperty] public string? NicknameForumSource { get; set; }
    public string? CommunityHandle { get; private set; }
    public string? PendingCommunityHandle { get; private set; }
    public string? SavedCommunityHandle { get; private set; }
    [BindProperty] public string? CommunityProfile { get; set; }
    public IReadOnlyList<string> LinkedProviders { get; private set; } = [];
    public bool GoogleEnabled => external.Find("Google") is not null;
    public bool YandexEnabled => external.Find("Yandex") is not null;
    public bool LinkMailEnabled => mail.IsConfigured;
    public string? PendingLinkProvider { get; private set; }
    public string? Message { get; private set; }
    public MemberReputation Reputation { get; private set; } = null!;
    public IReadOnlyList<string> ReputationSources { get; private set; } = [];
    public string? NicknameReputationSource => Reputation.FollowedHandle ?? ReputationSources.FirstOrDefault();
    public bool ShowNicknameFollow => CurrentNickname is null &&
        (AccountStore.CanImportForumReputation(Reputation.FollowedHandle) || (!Reputation.HasFollowDecision &&
            CommunityHandle is null && (NicknameReputationSource is not null || SavedCommunityHandle is null)));

    public async Task<IActionResult> OnGetAsync(string? status)
    {
        if (CurrentMember() is not { } member)
        {
            return await SignOutMemberAsync();
        }
        LoadAccount(member);
        FollowNicknameReputation = ShowNicknameFollow && Reputation.FollowedHandle is not null;
        CommunityProfile = AccountStore.CanImportForumReputation(SavedCommunityHandle) ? SavedCommunityHandle : null;
        Nickname = DisplayNickname ?? SuggestedNickname;
        var notice = TempData[MemberSession.NoticeKey] as string;
        Message = notice switch
        {
            "provider-linked" when LinkedProviders.Count > 0 => "Your sign-in provider is linked.",
            "nickname-saved" when CurrentNickname is not null => "Your nickname was saved.",
            "community-linked" when CommunityHandle is not null => "Your Heroes Community profile is linked.",
            "shortcut-saved" when SavedCommunityHandle is not null => "Your private forum link was saved.",
            "shortcut-cleared" when SavedCommunityHandle is null => "Your private forum link was cleared.",
            "shortcut-changed-follow-stopped" when Reputation.FollowedHandle is null =>
                "Your private shortcut was updated. Its previous reputation source is disconnected.",
            "reputation-followed" when Reputation.FollowedHandle is not null => "The selected forum reputation is connected.",
            "reputation-stopped" when Reputation.FollowedHandle is null => "Forum reputation is disconnected.",
            "reputation-check-queued" => "A forum reputation check is queued.",
            "reputation-check-unavailable" => "A new forum reputation check is unavailable right now.",
            "forum-reputation-hidden" => "Your Heroes Community link and reputation are hidden from your public profile.",
            "forum-reputation-visible" => "Your verified Heroes Community link can now appear on your public profile.",
            _ => status switch
            {
                "link-code-invalid" => "The confirmation code is incorrect or has expired.",
                "link-code-expired" => "This link confirmation expired. Request a new code to continue.",
                "link-code-unavailable" => "A confirmation code is unavailable. Wait a minute and try again.",
                "provider-conflict" => "This provider could not be linked to your account.",
                "provider-error" => "The provider could not complete this request. Start again from your account.",
                "community-unavailable" => "There is no pending forum link for this account.",
                "reputation-unavailable" => "Choose a current profile or save its forum username first.",
                _ => null
            }
        };
        return Page();
    }

    public async Task<IActionResult> OnPostLinkProviderAsync(string? provider, CancellationToken cancellationToken)
    {
        if (CurrentMember() is not { } member)
            return await SignOutMemberAsync();
        if (external.Find(provider) is not { } available || store.GetLinkedProviders(member.Id).Contains(available.Scheme))
            return LinkSettings("provider-error");
        if (session.PendingProviderLink(HttpContext) is not null)
            return LinkSettings();
        var sent = await session.SendProviderLinkCodeAsync(HttpContext, member, available.Scheme,
            requester.Start(HttpContext), mail, cancellationToken);
        return LinkSettings(sent ? null : "link-code-unavailable");
    }

    public async Task<IActionResult> OnPostConfirmProviderLinkAsync(string? linkCode)
    {
        if (CurrentMember() is null)
            return await SignOutMemberAsync();
        var grant = session.ConfirmProviderLink(HttpContext, linkCode?.Trim(), out var pending);
        if (pending is null || external.Find(pending.Provider) is not { } provider)
            return LinkSettings("link-code-expired");
        if (grant is null)
            return LinkSettings("link-code-invalid");
        return session.ChallengeProvider(HttpContext, provider, link: true, grant: grant, proofDeadline: pending.ExpiresAt);
    }

    public IActionResult OnPostCancelProviderLink()
    {
        session.CancelProviderLink(HttpContext);
        return LinkSettings();
    }

    private IActionResult LinkSettings(string? status = null) =>
        RedirectToPage("/Account", null, new { status }, "sign-in-methods-heading");

    public async Task<IActionResult> OnPostSaveNicknameAsync()
    {
        if (CurrentMember() is not { } member)
        {
            return await SignOutMemberAsync();
        }
        bool? followChoice = ModelState.ContainsKey(nameof(FollowNicknameReputation)) ? FollowNicknameReputation : null;
        var result = store.SetNickname(member.Id, Nickname, followChoice, NicknameForumSource);
        if (result == NicknameResult.MemberNotFound)
        {
            return await SignOutMemberAsync();
        }
        if (result == NicknameResult.Saved)
        {
            if (followChoice is true)
                reputationRefresh.QueueIfDue(member.Id, store.GetReputation(member.Id));
            TempData[MemberSession.NoticeKey] = "nickname-saved";
            return RedirectToPage("/Account");
        }

        LoadAccount(member);
        CommunityProfile = AccountStore.CanImportForumReputation(SavedCommunityHandle) ? SavedCommunityHandle : null;
        if (result == NicknameResult.InvalidCommunityHandle)
        {
            ModelState.Remove(nameof(FollowNicknameReputation));
            FollowNicknameReputation = false;
        }
        if (Nickname is not null && LocalNickname.FromForumHandle(Nickname) is null)
        {
            ModelState.Remove(nameof(Nickname));
            Nickname = null;
        }
        NicknameError = result switch
        {
            NicknameResult.Taken => "That nickname is already in use. Choose another.",
            NicknameResult.ReservedPublicAddress => "That nickname would use a profile address reserved for another account. Choose another nickname.",
            NicknameResult.InvalidCommunityHandle => "The forum source changed or cannot be followed. Check the profile choice again, or save your nickname alone.",
            _ => "Enter a nickname of up to 64 visible characters. Leave out angle brackets."
        };
        return Page();
    }

    // Legacy invitations still require the member's consent. New opt-in roster matches link in the store.
    public async Task<IActionResult> OnPostClaimCommunityAsync()
    {
        if (CurrentMember() is not { } member)
        {
            return await SignOutMemberAsync();
        }
        if (store.ClaimCommunityMigration(member.Id))
        {
            TempData[MemberSession.NoticeKey] = "community-linked";
            return RedirectToPage("/Account");
        }
        return RedirectToPage("/Account", new { status = "community-unavailable" });
    }

    public Task<IActionResult> OnPostLogoutAsync() => SignOutMemberAsync();

    public async Task<IActionResult> OnPostFollowReputationAsync(string? handle)
    {
        if (CurrentMember() is not { } member)
        {
            return await SignOutMemberAsync();
        }
        if (!string.IsNullOrWhiteSpace(handle) && store.SetReputationFollow(member.Id, handle))
        {
            reputationRefresh.QueueIfDue(member.Id, store.GetReputation(member.Id));
            TempData[MemberSession.NoticeKey] = "reputation-followed";
            return RedirectToPage("/Account", null, null, "reputation");
        }
        return RedirectToPage("/Account", null, new { status = "reputation-unavailable" }, "reputation");
    }

    public async Task<IActionResult> OnPostRefreshReputationAsync()
    {
        if (CurrentMember() is not { } member)
            return await SignOutMemberAsync();
        var queued = reputationRefresh.QueueIfDue(member.Id, store.GetReputation(member.Id));
        TempData[MemberSession.NoticeKey] = queued ? "reputation-check-queued" : "reputation-check-unavailable";
        return RedirectToPage("/Account", null, null, "reputation");
    }

    public async Task<IActionResult> OnPostStopReputationAsync()
    {
        if (CurrentMember() is not { } member)
        {
            return await SignOutMemberAsync();
        }
        store.SetReputationFollow(member.Id, null);
        TempData[MemberSession.NoticeKey] = "reputation-stopped";
        return RedirectToPage("/Account", null, null, "reputation");
    }

    public async Task<IActionResult> OnPostSetForumReputationVisibilityAsync(bool? visible)
    {
        if (CurrentMember() is not { } member)
            return await SignOutMemberAsync();
        if (!ModelState.IsValid || visible is not { } publish)
            return BadRequest();
        if (!store.SetPublicForumReputationVisibility(member.Id, publish))
            return await SignOutMemberAsync();

        TempData[MemberSession.NoticeKey] = publish ? "forum-reputation-visible" : "forum-reputation-hidden";
        return RedirectToPage("/Account", null, null, "reputation");
    }

    public async Task<IActionResult> OnPostSaveCommunityProfileAsync()
    {
        if (CurrentMember() is not { } member)
        {
            return await SignOutMemberAsync();
        }
        if (!TryReadCommunityHandle(CommunityProfile, out var handle))
        {
            ModelState.Remove(nameof(CommunityProfile));
            CommunityProfile = null;
            LoadAccount(member);
            FollowNicknameReputation = ShowNicknameFollow && Reputation.FollowedHandle is not null;
            Nickname = DisplayNickname ?? SuggestedNickname;
            Message = "Enter a forum username of up to 64 characters or its Heroes Community profile link.";
            return Page();
        }
        var previousSource = store.GetReputation(member.Id).FollowedHandle;
        store.SaveCommunityProfile(member.Id, handle);
        var stopped = previousSource is not null && store.GetReputation(member.Id).FollowedHandle is null;
        TempData[MemberSession.NoticeKey] = stopped ? "shortcut-changed-follow-stopped" :
            handle is null ? "shortcut-cleared" : "shortcut-saved";
        return RedirectToPage("/Account", null, null, "reputation");
    }

    private void LoadAccount(Member member)
    {
        PendingLinkProvider = session.PendingProviderLink(HttpContext)?.Provider;
        CurrentNickname = member.Nickname;
        PublicHandle = member.PublicHandle;
        CommunityHandle = member.CommunityHandle;
        PendingCommunityHandle = CommunityHandle is null ? store.FindCommunityMigration(member.Id)?.Handle : null;
        SavedCommunityHandle = store.GetSavedCommunityProfile(member.Id);
        SuggestedNickname = CurrentNickname is null && CommunityHandle is null
            ? store.SuggestAvailableNickname(member.Id, SavedCommunityHandle)
            : null;
        LinkedProviders = store.GetLinkedProviders(member.Id);
        Reputation = MemberSession.CurrentReputation(HttpContext, store, member);
        ReputationSources = new[] { CommunityHandle, SavedCommunityHandle }.OfType<string>()
            .Where(AccountStore.CanImportForumReputation)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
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

    private Member? CurrentMember() => MemberSession.CurrentMember(HttpContext, store);

    private async Task<IActionResult> SignOutMemberAsync()
    {
        MemberSession.RevokeCurrent(HttpContext);
        session.CancelProviderLink(HttpContext);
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
