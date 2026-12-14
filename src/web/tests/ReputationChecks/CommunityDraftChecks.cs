using System.Security.Claims;
using HeroesWatch.Web.Accounts;
using Microsoft.AspNetCore.DataProtection;
using static HeroesWatch.ReputationChecks.Program;

namespace HeroesWatch.ReputationChecks;

internal static class CommunityDraftChecks
{
    private const string Cookie = "__Host-HeroesWatch.CommunityDraft=";
    private const string Profile = "https://heroescommunity.com/member.php3?action=viewprofile&UserName=";

    internal static void Run()
    {
        Expect(CommunityProfileDraft.ReadDraftHandle("  Azure Sail  ") == "Azure Sail" &&
            CommunityProfileDraft.ReadDraftHandle(Profile + "Azure%20Sail") == "Azure Sail" &&
            CommunityProfileDraft.ReadDraftHandle(Profile.Replace("https:", "http:") + "Azure+Sail") == "Azure Sail",
            "A draft retains only the trimmed forum username from a name or exact member profile link.");
        foreach (var invalid in new string?[]
        {
            null, "", " ", new('x', 65), new string(' ', 512) + "x", "a@example.test", "a＠example.test", "a\u202eb",
            "<b>name</b>", "a#b", Profile + "a%40example.test", Profile + "%0a", Profile + "abc#fragment",
            Profile + "abc&UserName=second", Profile + "abc&extra=1", Profile.Replace("viewprofile", "edit") + "abc",
            Profile.Replace("heroescommunity.com", "heroescommunity.com.example.test") + "abc",
            Profile.Replace("member.php3", "other/../member.php3") + "abc"
        })
            Expect(CommunityProfileDraft.ReadDraftHandle(invalid) is null,
                "Empty, unsafe, oversized or non-member submissions cannot become a guest draft.");

        var root = Directory.CreateTempSubdirectory("heroeswatch-draft-checks-");
        try
        {
            CheckBrowser(root.FullName);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static void CheckBrowser(string root)
    {
        var clock = new FixtureClock();
        var provider = new EphemeralDataProtectionProvider();
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = root, EnvironmentName = "Production" });
        builder.Configuration.Sources.Clear();
        builder.Services.AddSingleton<IDataProtectionProvider>(provider);
        using var app = builder.Build();
        using var session = new MemberSession(provider, app.Environment, new AccountStore(root, clock), clock);
        HttpContext Request(string? cookie = null, bool signedIn = false)
        {
            var context = new DefaultHttpContext { RequestServices = app.Services };
            context.Request.Scheme = "https";
            if (cookie is not null)
                context.Request.Headers.Cookie = cookie;
            if (signedIn)
                context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "fixture")], "fixture"));
            return context;
        }

        var guest = Request();
        session.ClearCommunityDraft(guest);
        Expect(guest.Response.Headers.SetCookie.Count == 0 && !session.TrySaveCommunityDraft(guest, "invalid@example.test") &&
            session.TrySaveCommunityDraft(guest, Profile + "Azure%20Sail"), "Only a valid guest draft writes a cookie.");
        var header = guest.Response.Headers.SetCookie.Single()!;
        Expect(header.StartsWith(Cookie, StringComparison.Ordinal) && !header.Contains("Azure", StringComparison.Ordinal) &&
            new[] { "httponly", "samesite=lax", "secure", "max-age=900", "path=/" }.All(flag =>
                header.Contains(flag, StringComparison.OrdinalIgnoreCase)), "A protected host-only cookie expires in fifteen minutes.");
        var draft = header.Split(';')[0];
        var pending = Request(draft);
        Expect(session.HasCommunityDraft(pending) && session.TakeCommunityDraft(pending) is null &&
            pending.Response.Headers.SetCookie.Count == 0, "A guest sees only the presence of the draft, without extending its deadline.");
        Expect(!session.TrySaveCommunityDraft(Request(signedIn: true), "Other") &&
            !session.TrySaveCommunityDraft(Request("__Host-HeroesWatch.Flow=g.pending"), "Other") &&
            !session.TrySaveCommunityDraft(Request("__Host-HeroesWatch.Flow=pending"), "Other"),
            "A signed-in session or active provider or email flow cannot create a draft.");
        var account = Request(draft, signedIn: true);
        Expect(session.TakeCommunityDraft(account) == "Azure Sail" &&
            account.Response.Headers.SetCookie.Single()!.StartsWith(Cookie + ";", StringComparison.Ordinal) &&
            !File.Exists(Path.Combine(root, "accounts.sqlite3")), "An authenticated read discards the cookie without accessing member storage.");
        Expect(!session.HasCommunityDraft(Request(Cookie + "tampered")) &&
            !session.HasCommunityDraft(Request(Cookie + new string('x', 513))), "Malformed and oversized cookies are ignored.");
        clock.Advance(TimeSpan.FromMinutes(15));
        Expect(session.TakeCommunityDraft(Request(draft, signedIn: true)) is null, "A retained cookie expires at its absolute deadline.");
    }
}
