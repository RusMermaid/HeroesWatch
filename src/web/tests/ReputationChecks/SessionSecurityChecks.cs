using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using AngleSharp.Html.Parser;
using HeroesWatch.Web.Accounts;
using HeroesWatch.Web.Pages;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;
using static HeroesWatch.ReputationChecks.Program;

namespace HeroesWatch.ReputationChecks;

internal static class SessionSecurityChecks
{
    private const string Scheme = CookieAuthenticationDefaults.AuthenticationScheme;
    private const string Account = "/account";

    internal static async Task RunAsync(string directory)
    {
        var clock = new FixtureClock();
        var store = new AccountStore(directory, clock);
        store.Initialize();
        var member = AddMember(store, "session-owner@example.test");
        var css = Directory.CreateDirectory(Path.Combine(directory, "wwwroot", "css"));
        await File.WriteAllTextAsync(Path.Combine(css.FullName, "fixture.css"), "body{}");
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(AccountModel).Assembly.GetName().Name,
            ContentRootPath = directory,
            EnvironmentName = "Development"
        });
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<TimeProvider>(clock);
        builder.Services.AddSingleton(store);
        builder.Services.AddSingleton<MemberSession>();
        builder.Services.AddSingleton<EmailRequester>();
        builder.Services.AddSingleton<SignInMail>();
        builder.Services.AddSingleton<ExternalSignIn>();
        builder.Services.AddSingleton<CommunityReputationReader>();
        builder.Services.AddSingleton<CommunityReputationRefreshQueue>();
        builder.Services.AddDataProtection().PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(directory, "keys")));
        builder.Services.AddPublicAssetCompression();
        builder.Services.AddRequestAdmission();
        builder.Services.AddRazorPages();
        builder.Services.AddAuthorization();
        builder.Services.AddAuthentication(Scheme).AddCookie(options =>
        {
            MemberSession.ConfigureCookie(options, development: true);
            options.TimeProvider = clock;
        }).AddHeroesWatchExternalSignIn(builder.Configuration);
        await using var app = builder.Build();
        global::Program.ConfigurePipeline(app);
        app.MapPost("/fixture-session", async (HttpContext context) =>
        {
            await MemberSession.SignInAsync(context, member);
            return Results.NoContent();
        });
        await app.StartAsync();
        using var client = app.GetTestClient();
        client.BaseAddress = new Uri("https://heroeswatch.example.test");
        var options = app.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(Scheme);

        var active = await OpenBrowser();
        var independent = await OpenBrowser();
        var otherContext = active.CopySession();
        await ExpectAccount(otherContext);
        await RequestAdmissionChecks.RunAsync(app, client, () => SignOut(active), path => otherContext.SendAsync(path));
        await ExpectSignedOut(otherContext);
        await ExpectAccount(independent);

        var legacy = new Browser(client, options);
        var legacyIdentity = new ClaimsIdentity(
        [
            new(ClaimTypes.NameIdentifier, member.Id),
            new(ClaimTypes.Email, member.Email),
            new("hw:sid", WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32)))
        ], Scheme);
        var issued = clock.GetUtcNow();
        legacy.SetSession(options.TicketDataFormat.Protect(new AuthenticationTicket(new ClaimsPrincipal(legacyIdentity),
            new AuthenticationProperties
            {
                IssuedUtc = issued,
                ExpiresUtc = issued.AddHours(1),
                IsPersistent = true
            }, Scheme)));
        var unrenewedLegacy = legacy.CopySession();
        await ExpectAccount(legacy);
        Expect(legacy.ReadSession()?.Principal.FindFirst(ClaimTypes.Email) is null,
            "A valid legacy ticket is admitted once and renewed without private claims.");
        await SignOut(legacy);
        await ExpectSignedOut(unrenewedLegacy);

        var idle = await OpenBrowser();
        var regular = await OpenBrowser();
        var absoluteDeadline = clock.GetUtcNow().AddDays(7);
        clock.Advance(TimeSpan.FromHours(23));
        await ExpectAccount(regular);
        clock.Advance(TimeSpan.FromHours(1));
        await ExpectSignedOut(idle);
        await ExpectAccount(regular);
        while (absoluteDeadline - clock.GetUtcNow() > TimeSpan.FromHours(23))
        {
            clock.Advance(TimeSpan.FromHours(23));
            await ExpectAccount(regular);
        }
        Expect(regular.ReadSession()?.Properties.ExpiresUtc == absoluteDeadline,
            "The renewed browser ticket is capped at the original seven-day deadline.");
        clock.Advance(absoluteDeadline - clock.GetUtcNow());
        await ExpectSignedOut(regular);

        async Task<Browser> OpenBrowser()
        {
            var browser = new Browser(client, options);
            using var response = await browser.SendAsync("/fixture-session", []);
            Expect(response.StatusCode == HttpStatusCode.NoContent, "The fixture issued the normal member session.");
            return browser;
        }
    }

    private static async Task ExpectAccount(Browser browser)
    {
        using var response = await browser.SendAsync(Account);
        Expect(response.StatusCode == HttpStatusCode.OK, "The session can access the authenticated Account settings route.");
    }

    private static async Task ExpectSignedOut(Browser browser)
    {
        using var response = await browser.SendAsync(Account);
        Expect(response.StatusCode == HttpStatusCode.Redirect &&
            new Uri(browser.BaseAddress, response.Headers.Location!).AbsolutePath == "/login",
            "The revoked or expired session must return to sign-in.");
    }

    private static async Task SignOut(Browser browser)
    {
        using var account = await browser.SendAsync(Account);
        var page = await new HtmlParser().ParseDocumentAsync(await account.Content.ReadAsStringAsync());
        var form = page.QuerySelector("form[action*='handler=Logout']")!;
        var verification = form.QuerySelector("input[name='__RequestVerificationToken']")!.GetAttribute("value")!;
        using var logout = await browser.SendAsync(form.GetAttribute("action")!, [new("__RequestVerificationToken", verification)]);
        Expect(logout.StatusCode == HttpStatusCode.Redirect, "The normal sign-out form completed.");
    }

    private sealed class Browser(HttpClient client, CookieAuthenticationOptions options)
    {
        private readonly CookieContainer cookies = new();
        private string CookieName => options.Cookie.Name!;
        internal Uri BaseAddress => client.BaseAddress!;

        internal void SetSession(string value) => cookies.Add(BaseAddress, new Cookie(CookieName, value, "/"));

        internal Browser CopySession()
        {
            var browser = new Browser(client, options);
            browser.SetSession(cookies.GetCookies(BaseAddress)[CookieName]!.Value);
            return browser;
        }

        internal AuthenticationTicket? ReadSession() =>
            cookies.GetCookies(BaseAddress)[CookieName]?.Value is { } value ? options.TicketDataFormat.Unprotect(value) : null;

        internal async Task<HttpResponseMessage> SendAsync(string path, KeyValuePair<string, string>[]? fields = null)
        {
            var url = new Uri(BaseAddress, path);
            using var request = new HttpRequestMessage(fields is null ? HttpMethod.Get : HttpMethod.Post, url)
            {
                Content = fields is null ? null : new FormUrlEncodedContent(fields)
            };
            request.Headers.TryAddWithoutValidation("Cookie", cookies.GetCookieHeader(url));
            var response = await client.SendAsync(request);
            if (response.Headers.TryGetValues("Set-Cookie", out var updates))
                foreach (var update in updates)
                    cookies.SetCookies(url, update);
            return response;
        }
    }
}
