using HeroesWatch.Web.Accounts;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace HeroesWatch.Web.Pages;

[AllowAnonymous]
[ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
public sealed class LoginModel(AccountStore store, SignInMail mail, ExternalSignIn external, MemberSession session,
    EmailRequester requester) : PageModel
{
    [BindProperty] public string? Email { get; set; }
    [BindProperty] public string? Code { get; set; }
    [BindProperty] public bool ConfirmLink { get; set; }

    [BindProperty, FromForm] public string? CommunityProfile { get; set; }
    public bool CanDraftCommunityProfile => session.CanDraftCommunityProfile(HttpContext);
    public bool HasCommunityDraft { get; private set; }

    public bool EmailEnabled => mail.IsConfigured;
    public bool GoogleEnabled => external.Find("Google") is not null;
    public bool YandexEnabled => external.Find("Yandex") is not null;
    public bool AwaitingCode { get; private set; }
    public bool HasProviderEmail { get; private set; }
    public string? PendingProvider { get; private set; }
    public string? Message { get; private set; }

    public IActionResult OnGet(string? error)
    {
        if (User.Identity?.IsAuthenticated == true)
        {
            return RedirectToPage("/Account", new { status = error == "external" ? "provider-error" : null });
        }
        if (EmailEnabled)
            requester.Start(HttpContext);
        var message = error == "external" ? "The provider could not complete sign-in. Please try again." : null;
        return Show(session.ReadFlow(HttpContext), message);
    }

    public IActionResult OnPostConnectProfile()
    {
        if (User.Identity?.IsAuthenticated == true)
            return RedirectToPage("/Account");
        if (!CanDraftCommunityProfile)
            return RedirectToPage("/Login");
        if (session.TrySaveCommunityDraft(HttpContext, CommunityProfile))
            return RedirectToPage("/Login");

        return Show(null, "Enter a Heroes Community username or member profile link.");
    }

    public IActionResult OnPostCancelProfile()
    {
        if (User.Identity?.IsAuthenticated == true)
            return RedirectToPage("/Account");
        if (CanDraftCommunityProfile)
            session.ClearCommunityDraft(HttpContext);
        return RedirectToPage("/Login");
    }

    public Task<IActionResult> OnPostSendCodeAsync(CancellationToken cancellationToken) =>
        IssueCodeAsync(mail.TrySendCodeAsync, cancellationToken);

    internal async Task<IActionResult> IssueCodeAsync(Func<string, string, CancellationToken, Task<bool>> submit,
        CancellationToken cancellationToken)
    {
        if (User.Identity?.IsAuthenticated == true)
        {
            return RedirectToPage("/Account");
        }
        var flow = session.ReadFlow(HttpContext);
        if (!EmailEnabled)
        {
            return Show(flow, "Email sign-in is currently unavailable.");
        }
        if (flow?.Token is not null)
        {
            return Show(flow, "Enter the code already requested, or start again to request a new one.");
        }
        if (ConfirmLink && flow?.Subject is null)
        {
            return Show(null, "The provider sign-in expired. Please start again.");
        }
        if (flow?.Subject is not null && !ConfirmLink)
        {
            return Show(flow, "Confirm that you want to link this provider to your verified email address.");
        }
        var address = AccountStore.NormalizeEmail(flow?.Subject is not null && flow.Email is not null ? flow.Email : Email);
        if (address is null)
        {
            return Show(flow, "Enter a valid email address.");
        }
        if (session.RecentlyRequested(HttpContext))
        {
            return Show(flow, "Please wait a minute before requesting another code.");
        }
        var challenge = store.StartEmailChallenge(address, requester.Start(HttpContext),
            pendingDeadline: flow?.Subject is null ? null : flow.ExpiresAt,
            returningMemberId: requester.ReturningMemberId(HttpContext));
        if (challenge is null)
        {
            return Show(flow, "A new code is unavailable right now. Please wait before trying again.");
        }
        // Only an explicitly confirmed provider proof can accompany this mailbox challenge.
        var next = new AccountFlow(Provider: flow?.Subject is null ? null : flow.Provider,
            Subject: flow?.Subject, Email: challenge.Email, Token: challenge.Token);
        var published = false;
        try
        {
            using var reservation = session.PrepareFlow(HttpContext, next, challenge.ExpiresAt, flow);
            if (reservation is null)
                return Show(flow, "A new code is unavailable right now. Please try again later.");
            session.MarkRequest(HttpContext);
            if (!await submit(challenge.Email, challenge.Code, cancellationToken))
                return Show(flow, "We could not send a code. Please try again later.");

            published = reservation.Publish();
            return published ? RedirectToPage("/Login") : Show(null, "This sign-in expired. Please start again.");
        }
        finally
        {
            if (!published)
                store.CancelEmailChallenge(challenge.Token);
        }
    }

    public async Task<IActionResult> OnPostVerifyAsync()
    {
        if (User.Identity?.IsAuthenticated == true)
        {
            return RedirectToPage("/Account");
        }
        var flow = session.ReadFlow(HttpContext);
        if (flow?.Token is null)
        {
            return Show(null, "Request a fresh code in this browser to continue.");
        }
        var code = Code?.Trim();
        if (code is not { Length: 8 } || !code.All(char.IsAsciiDigit))
        {
            return Show(flow, "Enter the eight digits from the email.");
        }
        ExternalLoginResult? binding = null;
        Member? member;
        if (flow.Subject is not null)
        {
            if (flow.Provider is null || flow.Email is null)
                return ProviderFailure();
            binding = store.CompleteExternalMailboxSignIn(flow.Token, code, flow.Email, flow.Provider, flow.Subject);
            member = binding?.Member;
        }
        else
        {
            member = store.ConsumeEmailChallenge(flow.Token, code);
        }
        if (member is null || AccountStore.NormalizeEmail(member.Email) != AccountStore.NormalizeEmail(flow.Email))
        {
            return Show(flow, "This code is incorrect or has expired. You can request a new code.");
        }

        string? status = null;
        if (binding is not null)
        {
            if (binding.Status == ExternalLoginStatus.Linked)
            {
                TempData[MemberSession.NoticeKey] = "provider-linked";
            }
            else
            {
                status = "provider-conflict";
            }
        }
        session.ClearFlow(HttpContext);
        await MemberSession.SignInAsync(HttpContext, member);
        return AfterSignIn(status);
    }

    public IActionResult OnPostProvider(string? provider)
    {
        if (User.Identity?.IsAuthenticated == true)
        {
            return RedirectToPage("/Account");
        }
        if (external.Find(provider) is not { } available)
        {
            return Show(session.ReadFlow(HttpContext), "This sign-in provider is currently unavailable.");
        }
        return session.ChallengeProvider(HttpContext, available, link: false);
    }

    public async Task<IActionResult> OnGetExternalCompleteAsync()
    {
        var result = await HttpContext.AuthenticateAsync(ExternalSignIn.CookieScheme);
        using var admitted = ExternalSignIn.TakeIdentity(result, session, out var identity);
        var flow = identity is null ? null : session.MatchChallenge(HttpContext, identity, result.Properties);
        await HttpContext.SignOutAsync(ExternalSignIn.CookieScheme);
        if (identity is null || flow is null || result.Properties is null || !session.ConsumeFlow(HttpContext, flow))
        {
            return ProviderFailure();
        }

        if (MemberSession.IsLink(result.Properties))
        {
            if (!MemberSession.IsLinkOwner(User, result.Properties) || flow.LinkGrant is not { } grant ||
                MemberSession.MemberId(User) is not { } localId || MemberSession.SessionId(User) is not { } sessionId)
            {
                return ProviderFailure();
            }
            var linked = store.LinkExternalForSession(localId, sessionId, grant, identity.Provider, identity.Subject);
            if (linked.Status == ExternalLoginStatus.Linked)
            {
                TempData[MemberSession.NoticeKey] = "provider-linked";
                return RedirectToPage("/Account");
            }
            return RedirectToPage("/Account", new { status = "provider-conflict" });
        }
        if (User.Identity?.IsAuthenticated == true)
        {
            return ProviderFailure();
        }

        var signIn = store.SignInExternal(identity.Provider, identity.Subject, identity.Email, identity.EmailIsAuthoritative);
        if (signIn.Status == ExternalLoginStatus.SignedIn && signIn.Member is not null)
        {
            await MemberSession.SignInAsync(HttpContext, signIn.Member);
            return AfterSignIn();
        }
        if (signIn.Status == ExternalLoginStatus.EmailProofRequired)
        {
            var pending = new AccountFlow(Provider: identity.Provider, Subject: identity.Subject,
                Email: AccountStore.NormalizeEmail(identity.Email));
            return session.SaveFlow(HttpContext, pending, flow.ExpiresAt, admittedProvider: admitted)
                ? RedirectToPage("/Login") : ProviderFailure();
        }
        return ProviderFailure();
    }

    private IActionResult AfterSignIn(string? status = null) =>
        RedirectToPage("/Account", null, new { status },
            session.HasCommunityDraft(HttpContext) ? "forum-profile" : null);

    public async Task<IActionResult> OnPostResetAsync()
    {
        session.ClearCommunityDraft(HttpContext);
        CancelPendingCode();
        session.ClearFlow(HttpContext);
        await HttpContext.SignOutAsync(ExternalSignIn.CookieScheme);
        return RedirectToPage(User.Identity?.IsAuthenticated == true ? "/Account" : "/Login");
    }

    private void CancelPendingCode()
    {
        if (session.ReadFlow(HttpContext)?.Token is string token)
        {
            store.CancelEmailChallenge(token);
        }
    }

    private IActionResult ProviderFailure() => User.Identity?.IsAuthenticated == true
        ? RedirectToPage("/Account", new { status = "provider-error" })
        : RedirectToPage("/Login", new { error = "external" });

    private PageResult Show(AccountFlow? flow, string? message = null)
    {
        AwaitingCode = flow?.Token is not null;
        HasProviderEmail = flow?.Subject is not null && flow.Email is not null;
        PendingProvider = flow?.Subject is null ? null : flow.Provider;
        // Input tag helpers also consult ModelState. Private identifiers belong only to the incoming form.
        Email = null;
        Code = null;
        CommunityProfile = null;
        ModelState.Remove(nameof(CommunityProfile));
        HasCommunityDraft = CanDraftCommunityProfile && session.HasCommunityDraft(HttpContext);
        ModelState.Remove(nameof(Email));
        ModelState.Remove(nameof(Code));
        Message = message;
        return Page();
    }
}
