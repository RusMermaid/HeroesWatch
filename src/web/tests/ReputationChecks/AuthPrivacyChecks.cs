using System.Security.Claims;
using System.Text;
using HeroesWatch.Web.Accounts;
using HeroesWatch.Web.Pages;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using static HeroesWatch.ReputationChecks.Program;

namespace HeroesWatch.ReputationChecks;

internal static class AuthPrivacyChecks
{
    private const string Email = "private-fixture@example.test";
    private const string Subject = "synthetic-private-provider-subject";

    internal static async Task RunAsync(string directory)
    {
        var keys = Directory.CreateDirectory(Path.Combine(directory, "keys"));
        var provider = DataProtectionProvider.Create(keys);
        var clock = new FixtureClock();
        var expires = clock.GetUtcNow() + SignInLifetime.Duration;
        var identity = new ExternalIdentity("Google", Subject, Email, true);
        string providerReference;
        using (var first = new SignInHandoffs(directory, provider, clock))
        {
            providerReference = first.Save(SignInHandoffs.Provider, identity, expires)!;
            Expect(providerReference is { Length: 80 } && providerReference.All(char.IsAsciiHexDigit),
                "The external proof exposes only a deadline and random reference.");
            Expect(first.Read<ExternalIdentity>(SignInHandoffs.Flow, providerReference) is null,
                "A provider handoff cannot be used as a mailbox or challenge flow.");
            var state = Directory.GetFiles(Path.Combine(directory, "handoffs", "continuations"), "*.state").Single();
            var bytes = await File.ReadAllBytesAsync(state);
            Expect(!Path.GetFileName(state).Contains(providerReference, StringComparison.Ordinal) &&
                bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(Subject)) == -1 &&
                bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(Email)) == -1,
                "The server record has a hashed name and contains no plaintext private identity.");
            if (!OperatingSystem.IsWindows())
                Expect(File.GetUnixFileMode(state) == (UnixFileMode.UserRead | UnixFileMode.UserWrite),
                    "A private handoff file is owned and readable by the service account only.");
            // The immediately preceding release stored this identical purpose-bound payload in the flat directory.
            File.Move(state, Path.Combine(directory, "handoffs", Path.GetFileName(state)));
        }

        using (var restarted = new SignInHandoffs(directory, DataProtectionProvider.Create(keys), clock))
        {
            Expect(restarted.Read<ExternalIdentity>(SignInHandoffs.Provider, providerReference) == identity,
                "A fresh process can recover a pre-upgrade proof within its original deadline and key ring.");
            var claims = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
                restarted.Read<ExternalIdentity>(SignInHandoffs.Provider, providerReference, consume: true))));
            Expect(claims.Count(candidate => candidate == identity) == 1,
                "Concurrent completions consume one server-side provider proof once.");
        }

        var store = new AccountStore(directory, clock);
        using var session = new MemberSession(provider, new FixtureEnvironment(), store, clock);
        using (var oldStore = new SignInHandoffs(directory, provider, clock))
        {
            var oldFlow = new AccountFlow(Nonce: "pre-upgrade-nonce", Provider: "Google");
            var oldKey = oldStore.Save(SignInHandoffs.ProviderStart, oldFlow, expires);
            var oldRequest = Request("s." + oldKey);
            var oldState = new AuthenticationProperties { IssuedUtc = clock.GetUtcNow(), ExpiresUtc = expires };
            oldState.Items["hw:flow"] = oldFlow.Nonce;
            var oldExternal = session.StoreExternal(oldRequest, identity, oldState);
            using var oldProof = session.TakeExternal(oldExternal, out _);
            Expect(oldProof is not null && session.MatchChallenge(oldRequest, identity, oldState) is { } matched &&
                session.ConsumeFlow(oldRequest, matched) && session.MatchChallenge(oldRequest, identity, oldState) is null,
                "A still-valid callback from before the rollout uses its original one-time challenge.");
        }
        var original = Request();
        Expect(session.SaveFlow(original, new AccountFlow(Provider: "Google", Subject: Subject, Email: Email), expires),
            "The pending synthetic provider flow can be created.");
        var reference = FlowCookie(original);
        var tab = Request(reference);
        var restored = session.ReadFlow(tab);
        Expect(restored is { Email: Email, Subject: Subject } && restored.ExpiresAt == expires,
            "The browser reference resolves to the original private provider and absolute deadline on the server.");

        var confirmed = new AccountFlow(Provider: "Google", Subject: Subject, Email: Email, Token: "fixture-mailbox-proof");
        Expect(session.SaveFlow(tab, confirmed, expires, restored), "A confirmed proof rotates to a fresh reference.");
        Expect(!session.SaveFlow(Request(reference), confirmed, expires, restored),
            "An old browser copy cannot issue a second pending provider link.");
        var fresh = FlowCookie(tab);
        var resetting = Request(fresh);
        Expect(session.ReadFlow(resetting)?.Token == "fixture-mailbox-proof", "A normal mailbox confirmation can resume.");
        session.ClearFlow(resetting);
        Expect(session.ReadFlow(Request(fresh)) is null, "Reset invalidates every browser copy of the same handoff.");

        var pending = Request();
        Expect(session.SaveFlow(pending, confirmed, expires), "The expiry fixture is created.");
        clock.Advance(SignInLifetime.Duration);
        Expect(session.ReadFlow(Request(FlowCookie(pending))) is null,
            "The exact five-minute boundary expires the proof even if the browser retains its cookie.");
        CheckLegacySession();
        await CheckAdmissionAsync(Path.Combine(directory, "admission"), provider);

        if (!OperatingSystem.IsWindows())
        {
            var unsafeRoot = Path.Combine(directory, "permissive");
            var unsafeDir = Directory.CreateDirectory(Path.Combine(unsafeRoot, "handoffs"));
            File.SetUnixFileMode(unsafeDir.FullName, UnixFileMode.UserRead | UnixFileMode.UserWrite |
                UnixFileMode.UserExecute | UnixFileMode.GroupRead);
            try
            {
                using var invalid = new SignInHandoffs(unsafeRoot, provider, clock);
            }
            catch (InvalidOperationException)
            {
                return;
            }
            throw new InvalidOperationException("A pre-existing shared handoff directory must be rejected.");
        }
    }

    private static async Task CheckAdmissionAsync(string directory, IDataProtectionProvider protection)
    {
        var clock = new FixtureClock();
        var store = new AccountStore(directory, clock);
        store.Initialize();
        var state = new SignInHandoffs(directory, protection, clock, startCapacity: 2, continuationCapacity: 1);
        using var session = new MemberSession(new FixtureEnvironment(), store, clock, state);
        var google = new ExternalProvider("Google", "Google", "/signin-google");
        var first = Request();
        var firstChallenge = (ChallengeResult)session.ChallengeProvider(first, google, link: false);
        var guestCookie = FlowCookie(first);
        var other = Request(guestCookie);
        var yandex = new ExternalProvider("Yandex", "Yandex", "/signin-yandex");
        Expect(session.ChallengeProvider(other, yandex, link: false) is ChallengeResult &&
            !Directory.EnumerateFiles(Path.Combine(directory, "handoffs"), "*.state*", SearchOption.AllDirectories).Any(),
            "Independent Google and Yandex starts consume no server handoff capacity.");
        var verified = new ExternalIdentity("Google", Subject, Email, false);
        Expect(FlowCookie(other) != guestCookie &&
            session.MatchChallenge(Request(FlowCookie(other)), verified, firstChallenge.Properties) is null &&
            session.MatchChallenge(Request(), verified, firstChallenge.Properties) is null &&
            session.MatchChallenge(Request(guestCookie), verified with { Provider = "Yandex" }, firstChallenge.Properties) is null,
            "Guest state requires its original provider and the browser's current matching nonce.");
        var started = session.MatchChallenge(Request(guestCookie), verified, firstChallenge.Properties)!;
        var external = session.StoreExternal(Request(guestCookie), verified, firstChallenge.Properties);
        Expect(external is not null, "A verified callback fits the independent protected handoff pool.");
        string firstKey;
        using (var admitted = session.TakeExternal(external, out var identity))
        {
            Expect(admitted is not null && identity?.Subject == Subject &&
                session.TakeExternal(external, out _) is null, "A claimed callback is single use.");
            var callback = Request(guestCookie);
            Expect(session.ConsumeFlow(callback, started) && !session.ConsumeFlow(Request(guestCookie), started),
                "Only one completion can consume the verified guest's nonce.");
            Expect(session.SaveFlow(callback, new AccountFlow(Provider: "Google", Subject: Subject, Email: Email),
                started.ExpiresAt, admittedProvider: admitted), "Mailbox proof inherits an already-admitted callback slot.");
            firstKey = FlowCookie(callback);
        }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Accounts:Mail:Host"] = "127.0.0.1", ["Accounts:Mail:FromAddress"] = "sender@example.test",
            ["Accounts:Mail:Username"] = "fixture", ["Accounts:Mail:Password"] = "fixture"
        }).Build();
        var mail = new SignInMail(configuration, NullLogger<SignInMail>.Instance);
        LoginModel Page(DefaultHttpContext context) => new(store, mail, new ExternalSignIn(configuration), session, new EmailRequester(protection, new FixtureEnvironment(), clock))
        {
            PageContext = new PageContext { HttpContext = context },
            Url = new UrlHelper(new ActionContext { HttpContext = context, RouteData = new() }),
            Email = "other-mailbox@example.test", ConfirmLink = context.Request.Headers.ContainsKey("Cookie")
        };

        var declined = Page(Request());
        await declined.IssueCodeAsync((_, _, _) => throw new InvalidOperationException("Mail sent without an admitted handoff."),
            CancellationToken.None);
        Expect(declined.Message?.Contains("unavailable", StringComparison.Ordinal) == true,
            "Unrelated mailbox issuance fails before SMTP when the protected pool itself is full.");

        var confirmation = Request(firstKey);
        var failed = Page(confirmation);
        var tries = 0;
        await failed.IssueCodeAsync((_, _, _) =>
        {
            tries++;
            Expect(session.ReadFlow(Request(firstKey)) is null, "The previous proof cannot be used in parallel while sending.");
            // The prior proof is held exclusively while the replacement is already on disk.
            Expect(Directory.EnumerateFiles(Path.Combine(directory, "handoffs", "continuations"), "*.state").Count() == 2,
                "The replacement mailbox receipt is on disk before SMTP submission.");
            return Task.FromResult(false);
        }, CancellationToken.None);
        Expect(tries == 1 && session.ReadFlow(Request(firstKey)) is { Subject: Subject, Token: null } &&
            !confirmation.Response.Headers.SetCookie.Any(h => h!.StartsWith("__Host-HeroesWatch.Flow=", StringComparison.Ordinal)),
            "An SMTP failure restores the prior verified proof and never publishes an unusable receipt.");

        clock.Advance(TimeSpan.FromSeconds(61));
        var retry = Request(firstKey);
        string? code = null;
        await Page(retry).IssueCodeAsync((recipient, issuedCode, _) =>
        {
            Expect(recipient == Email && session.ReadFlow(Request(firstKey)) is null,
                "A retry submits the intended recipient only after claiming the old proof.");
            code = issuedCode;
            return Task.FromResult(true);
        }, CancellationToken.None);
        var key = FlowCookie(retry);
        var usable = session.ReadFlow(Request(key));
        Expect(usable is { Subject: Subject, Token: not null } && usable.ExpiresAt == started.ExpiresAt &&
            session.ReadFlow(Request(firstKey)) is null, "Successful mail delivery publishes one receipt with the original deadline.");

        var anotherBrowser = Request();
        var nextChallenge = (ChallengeResult)session.ChallengeProvider(anotherBrowser, google, link: false);
        Expect(Directory.GetFiles(Path.Combine(directory, "handoffs", "starts"), "*.state").Length == 1,
            "Another guest can start while the continuation pool is full, with just the original verified nonce recorded.");
        Expect(store.ConsumeEmailChallenge(usable!.Token!, code!)?.Email == Email &&
            store.ConsumeEmailChallenge(usable.Token!, code!) is null,
            "The previously delivered code remains usable exactly once during other guests' provider challenges.");

        using (var inFlight = session.PrepareFlow(Request(key), usable with { Token = "fixture-next-code" }, usable.ExpiresAt, usable))
        {
            Expect(inFlight is not null, "Reserve a synthetic replacement to test an intentional reset.");
            session.ClearFlow(Request(key));
            Expect(!inFlight!.Publish(), "A reset during submission revokes the claimed source.");
        }
        Expect(session.ReadFlow(Request(key)) is null, "A failed submission cannot undo an explicit reset.");
        Expect(session.StoreExternal(Request(guestCookie), verified, firstChallenge.Properties) is null &&
            !Directory.EnumerateFiles(Path.Combine(directory, "handoffs", "continuations"), "*.state").Any(),
            "Even with room in both pools, replaying a verified callback cannot issue a second identity proof.");
        var nextCookie = FlowCookie(anotherBrowser);
        var nextExternal = session.StoreExternal(Request(nextCookie), verified, nextChallenge.Properties);
        session.ClearFlow(Request(nextCookie));
        using var copiedProof = session.TakeExternal(nextExternal, out _);
        Expect(copiedProof is not null && session.MatchChallenge(Request(nextCookie), verified, nextChallenge.Properties) is { } cancelled &&
            !session.ConsumeFlow(Request(nextCookie), cancelled),
            "Explicit reset revokes a verified guest even if a browser restores both older cookies.");
        clock.Advance(started.ExpiresAt - clock.GetUtcNow() - TimeSpan.FromTicks(1));
        Expect(session.MatchChallenge(Request(guestCookie), verified, firstChallenge.Properties) is not null,
            "The original guest binding is current immediately before its deadline.");
        clock.Advance(TimeSpan.FromTicks(1));
        Expect(session.MatchChallenge(Request(guestCookie), verified, firstChallenge.Properties) is null,
            "The same guest binding expires at its exact original five-minute deadline.");
    }

    private static DefaultHttpContext Request(string? reference = null)
    {
        var context = new DefaultHttpContext();
        context.Request.Scheme = "https";
        if (reference is not null)
            context.Request.Headers.Cookie = "__Host-HeroesWatch.Flow=" + reference;
        return context;
    }

    private static string FlowCookie(HttpContext context) =>
        context.Response.Headers.SetCookie.Last(header => header!.StartsWith("__Host-HeroesWatch.Flow=", StringComparison.Ordinal))!
            .Split(';')[0].Split('=', 2)[1];

    private static void CheckLegacySession()
    {
        const string scheme = CookieAuthenticationDefaults.AuthenticationScheme;
        const string localId = "000000000000000000000000000abc12";
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
            [new(ClaimTypes.NameIdentifier, localId), new(ClaimTypes.Name, Email), new(ClaimTypes.Email, Email),
             new("hw:sid", "synthetic-local-session")], scheme));
        var validation = new CookieValidatePrincipalContext(Request(),
            new AuthenticationScheme(scheme, null, typeof(CookieAuthenticationHandler)),
            new CookieAuthenticationOptions(), new AuthenticationTicket(principal, scheme));
        MemberSession.MinimizeSessionClaims(validation);
        Expect(validation.ShouldRenew && validation.Principal is { } compact &&
            compact.FindFirstValue(ClaimTypes.NameIdentifier) == localId &&
            compact.FindFirstValue("hw:sid") == "synthetic-local-session" &&
            compact.Claims.Count() == 2 && !compact.Claims.Any(c => c.Value == Email),
            "A pre-upgrade session keeps its member and link-owner binding and renews without the old email copies.");
    }

    private sealed class FixtureEnvironment : IWebHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Production";
        public string ApplicationName { get; set; } = "AuthPrivacyFixture";
        public string ContentRootPath { get; set; } = "";
        public string WebRootPath { get; set; } = "";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
    }
}
