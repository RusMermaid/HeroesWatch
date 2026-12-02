using System.Security.Claims;
using System.Text;
using HeroesWatch.Web.Accounts;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.FileProviders;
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
            var state = Directory.GetFiles(Path.Combine(directory, "handoffs"), "*.state").Single();
            var bytes = await File.ReadAllBytesAsync(state);
            Expect(!Path.GetFileName(state).Contains(providerReference, StringComparison.Ordinal) &&
                bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(Subject)) == -1 &&
                bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(Email)) == -1,
                "The server record has a hashed name and contains no plaintext private identity.");
            if (!OperatingSystem.IsWindows())
                Expect(File.GetUnixFileMode(state) == (UnixFileMode.UserRead | UnixFileMode.UserWrite),
                    "A private handoff file is owned and readable by the service account only.");
        }

        using (var restarted = new SignInHandoffs(directory, DataProtectionProvider.Create(keys), clock))
        {
            Expect(restarted.Read<ExternalIdentity>(SignInHandoffs.Provider, providerReference) == identity,
                "A fresh process can recover an unexpired proof from the same protected state and key ring.");
            var claims = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
                restarted.Read<ExternalIdentity>(SignInHandoffs.Provider, providerReference, consume: true))));
            Expect(claims.Count(candidate => candidate == identity) == 1,
                "Concurrent completions consume one server-side provider proof once.");
        }

        var store = new AccountStore(directory, clock);
        using var session = new MemberSession(provider, new FixtureEnvironment(), store, clock);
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
