using HeroesWatch.Web.Accounts;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace HeroesWatch.Web.Pages;

[AllowAnonymous]
[ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
public sealed class LoginModel(AccountStore store, SignInMail mail, ExternalSignIn external, MemberSession session) : PageModel
{
    [BindProperty] public string? Email { get; set; }
    [BindProperty] public string? Code { get; set; }
    [BindProperty] public bool ConfirmLink { get; set; }

    public bool EmailEnabled => mail.IsConfigured;
    public bool GoogleEnabled => external.Find("Google") is not null;
    public bool YandexEnabled => external.Find("Yandex") is not null;
    public bool AwaitingCode { get; private set; }
    public string? PendingEmail { get; private set; }
    public string? PendingProvider { get; private set; }
    public string? Message { get; private set; }

    public IActionResult OnGet(string? error)
    {
        if (User.Identity?.IsAuthenticated == true)
        {
            return RedirectToPage("/Account", new { status = error == "external" ? "provider-error" : null });
        }
        var message = error == "external" ? "The provider could not complete sign-in. Please try again." : null;
        return Show(session.ReadFlow(HttpContext), message);
    }

    public async Task<IActionResult> OnPostSendCodeAsync(CancellationToken cancellationToken)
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
        var challenge = store.StartEmailChallenge(address, flow?.Subject is null ? null : flow.ExpiresAt);
        if (challenge is null)
        {
            return Show(flow, "A new code is unavailable right now. Please wait before trying again.");
        }
        session.MarkRequest(HttpContext);

        bool sent;
        try
        {
            sent = await mail.TrySendCodeAsync(challenge.Email, challenge.Code, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            store.CancelEmailChallenge(challenge.Token);
            throw;
        }
        if (!sent)
        {
            store.CancelEmailChallenge(challenge.Token);
            return Show(flow, "We could not send a code. Please try again later.");
        }

        // Only an explicitly confirmed provider proof can accompany this mailbox challenge.
        var next = new AccountFlow(Provider: flow?.Subject is null ? null : flow.Provider,
            Subject: flow?.Subject, Email: challenge.Email, Token: challenge.Token);
        if (!session.SaveFlow(HttpContext, next, challenge.ExpiresAt))
        {
            store.CancelEmailChallenge(challenge.Token);
            return Show(null, "This sign-in expired. Please start again.");
        }
        return RedirectToPage("/Login");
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
        // Never echo a submitted one-time code back through Razor's input tag helper.
        ModelState.Remove(nameof(Code));
        Code = null;
        if (code is not { Length: 8 } || !code.All(char.IsAsciiDigit))
        {
            return Show(flow, "Enter the eight digits from the email.");
        }
        var member = store.ConsumeEmailChallenge(flow.Token, code);
        if (member is null || AccountStore.NormalizeEmail(member.Email) != AccountStore.NormalizeEmail(flow.Email))
        {
            return Show(flow, "This code is incorrect or has expired. You can request a new code.");
        }

        string? status = null;
        if (flow.Provider is not null && flow.Subject is not null)
        {
            var link = store.SignInExternal(flow.Provider, flow.Subject, member.Email,
                emailIsTrusted: false, currentMemberId: member.Id);
            if (link.Status == ExternalLoginStatus.Linked)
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
        return RedirectToPage("/Account", new { status });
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
        CancelPendingCode();
        return session.ChallengeProvider(HttpContext, available, link: false);
    }

    public async Task<IActionResult> OnGetExternalCompleteAsync()
    {
        var result = await HttpContext.AuthenticateAsync(ExternalSignIn.CookieScheme);
        var identity = ExternalSignIn.ReadIdentity(result);
        var flow = session.ReadFlow(HttpContext);
        await HttpContext.SignOutAsync(ExternalSignIn.CookieScheme);
        if (identity is null || flow is null || result.Properties is null || !MemberSession.MatchesChallenge(flow, identity, result.Properties))
        {
            return ProviderFailure();
        }

        session.ClearFlow(HttpContext);
        if (MemberSession.IsLink(result.Properties))
        {
            if (!MemberSession.IsLinkOwner(User, result.Properties))
            {
                return ProviderFailure();
            }
            var linked = store.SignInExternal(identity.Provider, identity.Subject, identity.Email,
                identity.EmailIsAuthoritative, MemberSession.MemberId(User));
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
            return RedirectToPage("/Account");
        }
        if (signIn.Status == ExternalLoginStatus.EmailProofRequired)
        {
            var pending = new AccountFlow(Provider: identity.Provider, Subject: identity.Subject,
                Email: AccountStore.NormalizeEmail(identity.Email));
            return session.SaveFlow(HttpContext, pending, flow.ExpiresAt) ? RedirectToPage("/Login") : ProviderFailure();
        }
        return ProviderFailure();
    }

    public async Task<IActionResult> OnPostResetAsync()
    {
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
        PendingEmail = flow?.Email;
        PendingProvider = flow?.Subject is null ? null : flow.Provider;
        Message = message;
        return Page();
    }
}
