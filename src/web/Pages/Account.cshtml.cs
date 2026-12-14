using HeroesWatch.Web.Accounts;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace HeroesWatch.Web.Pages;

[Authorize]
[ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
public sealed class AccountModel(AccountStore store, ExternalSignIn external, MemberSession session,
    CommunityReputationRefreshQueue reputationRefresh, SignInMail mail, EmailRequester requester, TimeProvider clock) : PageModel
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
    [BindProperty, FromForm] public string? CommunityProfile { get; set; }
    public bool HasCommunityDraft { get; private set; }
    public string? CommunityError { get; private set; }
    public bool RemovingShortcutClearsScore => Reputation.Forum is not null &&
        AccountStore.CompareForumHandles(Reputation.FollowedHandle, CommunityHandle) != 0 &&
        AccountStore.CompareForumHandles(Reputation.FollowedHandle, SavedCommunityHandle) == 0;
    public bool CanRefreshReputation => !Reputation.UpdatesPaused && Reputation.FollowedHandle is not null &&
        (Reputation.NextRefreshAt is not { } next || next <= clock.GetUtcNow());
    public IReadOnlyList<string> LinkedProviders { get; private set; } = [];
    public bool GoogleEnabled => external.Find("Google") is not null;
    public bool YandexEnabled => external.Find("Yandex") is not null;
    public bool LinkMailEnabled => mail.IsConfigured;
    public string? PendingLinkProvider { get; private set; }
    public string? Message { get; private set; }
    public MemberReputation Reputation { get; private set; } = null!;
    public IReadOnlyList<string> ReputationSources { get; private set; } = [];
    public string? NicknameReputationSource => Reputation.FollowedHandle ?? ReputationSources.FirstOrDefault();
    public bool ShowNicknameFollow => CurrentNickname is null && !Reputation.HasFollowDecision &&
        CommunityHandle is null && (NicknameReputationSource is not null || SavedCommunityHandle is null);

    public async Task<IActionResult> OnGetAsync(string? status)
    {
        if (CurrentMember() is not { } member)
        {
            return await SignOutMemberAsync();
        }
        LoadAccount(member);
        var draft = session.TakeCommunityDraft(HttpContext);
        HasCommunityDraft = draft is not null;
        CommunityProfile = draft ?? (AccountStore.CanImportForumReputation(SavedCommunityHandle) ? SavedCommunityHandle : null);
        Nickname = DisplayNickname ?? SuggestedNickname;
        var notice = TempData[MemberSession.NoticeKey] as string;
        Message = notice switch
        {
            "provider-linked" when LinkedProviders.Count > 0 => "Sign-in method linked.",
            "nickname-saved" when CurrentNickname is not null => "Nickname saved.",
            "community-linked" when CommunityHandle is not null => "Heroes Community profile linked.",
            "shortcut-saved" when SavedCommunityHandle is not null => "Private forum profile saved.",
            "shortcut-cleared" when SavedCommunityHandle is null => "Shortcut removed.",
            "reputation-followed" when Reputation.FollowedHandle is not null => "Reputation source saved.",
            "reputation-check-queued" => "Checking forum reputation…",
            "reputation-check-unavailable" => "Try refreshing later.",
            "forum-reputation-hidden" => "Forum profile hidden.",
            "forum-reputation-visible" => "Forum profile visible.",
            _ => status switch
            {
                "link-code-invalid" => "The confirmation code is incorrect or has expired.",
                "link-code-expired" => "This link confirmation expired. Request a new code to continue.",
                "link-code-unavailable" => "A confirmation code is unavailable. Wait a minute and try again.",
                "provider-conflict" => "This provider could not be linked to your account.",
                "provider-error" => "The provider could not complete this request. Start again from your account.",
                "community-unavailable" => "There is no pending forum link for this account.",
                "reputation-unavailable" => "Check your forum profile and try again.",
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
            NicknameResult.ReservedPublicAddress => "That profile address is taken. Choose another nickname.",
            NicknameResult.InvalidCommunityHandle => "Check the forum name or save your nickname without it.",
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
            return RedirectToPage("/Account", null, null, "forum-profile");
        }
        return RedirectToPage("/Account", null, new { status = "reputation-unavailable" }, "forum-profile");
    }

    public async Task<IActionResult> OnPostRefreshReputationAsync()
    {
        if (CurrentMember() is not { } member)
            return await SignOutMemberAsync();
        var queued = reputationRefresh.QueueIfDue(member.Id, store.GetReputation(member.Id));
        TempData[MemberSession.NoticeKey] = queued ? "reputation-check-queued" : "reputation-check-unavailable";
        return RedirectToPage("/Account", null, null, "forum-profile");
    }

    public Task<IActionResult> OnPostPauseReputationAsync([FromForm] string? handle) =>
        SetForumUpdatesAsync(handle, paused: true);

    public Task<IActionResult> OnPostResumeReputationAsync([FromForm] string? handle) =>
        SetForumUpdatesAsync(handle, paused: false);

    private async Task<IActionResult> SetForumUpdatesAsync(string? handle, bool paused)
    {
        if (CurrentMember() is not { } member)
            return await SignOutMemberAsync();
        if (handle is null || !store.SetReputationUpdatesPaused(member.Id, paused, handle))
            return RedirectToPage("/Account", null, new { status = "reputation-unavailable" }, "forum-profile");

        if (!paused)
            reputationRefresh.QueueIfDue(member.Id, store.GetReputation(member.Id));
        return RedirectToPage("/Account", null, null, "forum-profile");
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
        return RedirectToPage("/Account", null, null, "forum-profile");
    }

    public async Task<IActionResult> OnPostSaveCommunityProfileAsync()
    {
        if (CurrentMember() is not { } member)
            return await SignOutMemberAsync();
        if (CommunityProfileDraft.ReadDraftHandle(CommunityProfile) is not { } handle)
        {
            ModelState.Remove(nameof(CommunityProfile));
            CommunityProfile = null;
            LoadAccount(member);
            Nickname = DisplayNickname ?? SuggestedNickname;
            CommunityError = "Enter a Heroes Community username or member profile link.";
            return Page();
        }

        session.ClearCommunityDraft(HttpContext);
        store.SaveCommunityProfile(member.Id, handle);
        TempData[MemberSession.NoticeKey] = "shortcut-saved";
        return RedirectToPage("/Account", null, null, "forum-profile");
    }

    public async Task<IActionResult> OnPostRemoveCommunityProfileAsync()
    {
        if (CurrentMember() is not { } member)
            return await SignOutMemberAsync();
        session.ClearCommunityDraft(HttpContext);
        store.SaveCommunityProfile(member.Id, null);
        TempData[MemberSession.NoticeKey] = "shortcut-cleared";
        return RedirectToPage("/Account", null, null, "forum-profile");
    }

    private void LoadAccount(Member member)
    {
        PendingLinkProvider = session.PendingProviderLink(HttpContext)?.Provider;
        CurrentNickname = member.Nickname;
        PublicHandle = member.PublicHandle;
        CommunityHandle = member.CommunityHandle;
        var connections = store.GetAccountConnections(member.Id);
        PendingCommunityHandle = CommunityHandle is null ? connections.PendingInvitation : null;
        SavedCommunityHandle = connections.PrivateShortcut;
        SuggestedNickname = CurrentNickname is null && CommunityHandle is null
            ? store.SuggestAvailableNickname(member.Id, SavedCommunityHandle)
            : null;
        LinkedProviders = connections.LinkedProviders;
        Reputation = MemberSession.CurrentReputation(HttpContext, store, member);
        ReputationSources = new[] { CommunityHandle, SavedCommunityHandle }.OfType<string>()
            .Where(AccountStore.CanImportForumReputation)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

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
        session.ClearCommunityDraft(HttpContext);
        await HttpContext.SignOutAsync(ExternalSignIn.CookieScheme);
        await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        return RedirectToPage("/Login");
    }
}
