using System.Net;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using HeroesWatch.Web.Accounts;
using HeroesWatch.Web.Pages;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using static HeroesWatch.ReputationChecks.Program;

namespace HeroesWatch.ReputationChecks;

internal static class AccountChecks
{
    internal static async Task RunAsync(string directory)
    {
        const string handle = "Fixture Ranger";
        const string rosterHandle = "Approved Captain";
        var clock = new FixtureClock();
        var store = new AccountStore(directory, clock);
        store.Initialize();
        var member = AddMember(store, "ranger@example.test");
        store.ImportCommunityRoster([new("captain@example.test", rosterHandle)]);
        var verified = AddMember(store, "captain@example.test");
        store.AwardReputation([new("web-appearance", member.Email, 2, "Fixture review")]);

        var unavailable = false;
        using var transport = new FixtureForum(profile =>
            unavailable ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) :
                FixtureForum.Profile(profile, 12, 2));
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
        builder.Services.AddSingleton(new CommunityReputationReader(transport, clock));
        builder.Services.AddSingleton<MemberSession>();
        builder.Services.AddSingleton<SignInMail>();
        builder.Services.AddSingleton<ExternalSignIn>();
        builder.Services.AddDataProtection().PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(directory, "keys")));
        builder.Services.AddRazorPages();
        builder.Services.AddAuthorization();
        builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
            .AddCookie(options => options.LoginPath = "/login");

        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapRazorPages();
        // The in-memory fixture signs in only the pre-verified test users. No production route is involved.
        app.MapPost("/test/sign-in/{id}", async (HttpContext context, string id) =>
        {
            var owner = store.FindMember(id) ?? throw new InvalidOperationException("Missing fixture member.");
            await MemberSession.SignInAsync(context, owner);
            return Results.NoContent();
        });
        await app.StartAsync();
        using var client = app.GetTestClient();
        client.BaseAddress = new Uri("https://heroeswatch.example.test");

        var outsider = new TestBrowser(client);
        using (var protectedResponse = await outsider.GetAsync("/account"))
            Expect(protectedResponse.StatusCode == HttpStatusCode.Redirect,
                "A signed-out visitor cannot read the private account.");

        var browser = await TestBrowser.SignInAsync(client, member.Id);
        using (var csrf = await browser.PostAsync("/account?handler=FollowReputation", [new("handle", handle)]))
            Expect(csrf.StatusCode == HttpStatusCode.BadRequest, "The consent action requires an antiforgery token.");
        await PostAccountFormAsync(browser, "SaveCommunityProfile", [new("CommunityProfile", handle)]);
        var bookmarked = await browser.PageAsync("/account");
        Expect(transport.Calls == 0 && bookmarked.QuerySelector(".account-verified-community") is null,
            "Saving a private public-profile shortcut requests no data and creates no verified identity.");

        await PostAccountFormAsync(browser, "SaveNickname", [
            new("Nickname", "Fixture Lookout"), new("FollowNicknameReputation", "true"),
        ]);
        var followed = await browser.PageAsync("/account");
        Expect(transport.Calls == 1 && followed.QuerySelector(".account-reputation-profile") is not null &&
            followed.QuerySelector(".account-verified-community") is null,
            "A single confirmed nickname save follows the selected public source without proving ownership.");
        Expect(followed.QuerySelector("#reputation-local")?.TextContent.Trim() == "+2" &&
            followed.QuerySelector("#reputation-forum")?.TextContent.Contains("12") == true &&
            followed.QuerySelector(".account-reputation-stars") is not null &&
            followed.QuerySelector("#reputation-total")?.TextContent.Trim() == "14",
            "The account displays local points, the independent score and stars, and the combined total.");

        var publicPage = await browser.PageAsync("/");
        Expect(publicPage.QuerySelector(".account-reputation") is null &&
            !publicPage.Body!.TextContent.Contains(handle, StringComparison.Ordinal),
            "The public pages do not expose the saved reputation source or its account panel.");
        clock.Advance(TimeSpan.FromHours(24));
        unavailable = true;
        var stale = await browser.PageAsync("/account");
        Expect(transport.Calls == 2 && stale.QuerySelector("#reputation-total")?.TextContent.Trim() == "14",
            "A failed scheduled fetch leaves the last good combined value visible.");

        await PostAccountFormAsync(browser, "StopReputation");
        var stopped = await browser.PageAsync("/account");
        Expect(stopped.QuerySelector(".account-reputation-profile") is null &&
            stopped.QuerySelector("#reputation-local")?.TextContent.Trim() == "+2",
            "Withdrawing consent hides the followed source without changing local points.");

        clock.Advance(TimeSpan.FromDays(1));
        var approvedBrowser = await TestBrowser.SignInAsync(client, verified.Id);
        var beforeConsent = await approvedBrowser.PageAsync("/account");
        Expect(transport.Calls == 2 && beforeConsent.QuerySelector(".account-verified-community") is not null &&
            beforeConsent.QuerySelector(".account-reputation-profile") is null,
            "A verified roster link does not silently opt in to following its public reputation.");
        await PostAccountFormAsync(approvedBrowser, "FollowReputation", [new("handle", rosterHandle)]);
        var noReading = await approvedBrowser.PageAsync("/account");
        Expect(transport.Calls == 3 && noReading.QuerySelector("#reputation-total") is null &&
            noReading.QuerySelector("#reputation-forum")?.TextContent.Trim() == "Unavailable",
            "An initially unavailable score must not display a numeric combined total.");

        clock.Advance(TimeSpan.FromDays(1));
        unavailable = false;
        var approved = await approvedBrowser.PageAsync("/account");
        Expect(transport.Calls == 4 && approved.QuerySelector(".account-verified-community") is not null &&
            approved.QuerySelector(".account-reputation-profile") is not null,
            "The member can separately follow an approved forum profile.");
        await PostAccountFormAsync(approvedBrowser, "SaveCommunityProfile", [new("CommunityProfile", "Another Bookmark")]);
        var sameSource = await approvedBrowser.PageAsync("/account");
        Expect(transport.Calls == 4 && sameSource.QuerySelector(".account-reputation-profile")?.TextContent.Trim() == rosterHandle,
            "Changing an unrelated shortcut preserves the followed verified source and cooldown.");
        await app.StopAsync();
    }

    private static async Task PostAccountFormAsync(
        TestBrowser browser, string handler, IReadOnlyList<KeyValuePair<string, string>>? fields = null)
    {
        var page = await browser.PageAsync("/account");
        var form = page.QuerySelectorAll("form").SingleOrDefault(candidate =>
        {
            var action = candidate.GetAttribute("action");
            return action is not null && QueryHelpers.ParseQuery(new Uri(browser.BaseAddress, action).Query)
                ["handler"].ToString() == handler;
        }) ?? throw new InvalidOperationException($"The account page must render its {handler} form.");
        var values = form.QuerySelectorAll("input[type=hidden][name]").ToDictionary(
            input => input.GetAttribute("name")!, input => input.GetAttribute("value") ?? "");
        foreach (var pair in fields ?? [])
            values[pair.Key] = pair.Value;
        using var response = await browser.PostAsync(form.GetAttribute("action")!, values);
        Expect(response.StatusCode == HttpStatusCode.Redirect && response.Headers.Location is { } destination &&
            new Uri(browser.BaseAddress, destination).AbsolutePath == "/account",
            $"The {handler} form should redirect to the account after saving.");
    }

    private sealed class TestBrowser(HttpClient client)
    {
        private readonly CookieContainer cookies = new();
        internal Uri BaseAddress => client.BaseAddress!;

        internal static async Task<TestBrowser> SignInAsync(HttpClient client, string id)
        {
            var browser = new TestBrowser(client);
            using var response = await browser.PostAsync($"/test/sign-in/{id}", []);
            Expect(response.StatusCode == HttpStatusCode.NoContent, "The isolated fixture should sign in its member.");
            return browser;
        }

        internal async Task<IDocument> PageAsync(string path)
        {
            using var response = await GetAsync(path);
            Expect(response.StatusCode == HttpStatusCode.OK, $"{path} should return its rendered page.");
            return await new HtmlParser().ParseDocumentAsync(await response.Content.ReadAsStringAsync());
        }

        internal Task<HttpResponseMessage> GetAsync(string path) => SendAsync(HttpMethod.Get, path);

        internal Task<HttpResponseMessage> PostAsync(string path, IEnumerable<KeyValuePair<string, string>> fields) =>
            SendAsync(HttpMethod.Post, path, new FormUrlEncodedContent(fields));

        private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, HttpContent? content = null)
        {
            var uri = new Uri(BaseAddress, path);
            using var request = new HttpRequestMessage(method, uri) { Content = content };
            request.Headers.TryAddWithoutValidation("Cookie", cookies.GetCookieHeader(uri));
            var response = await client.SendAsync(request);
            if (response.Headers.TryGetValues("Set-Cookie", out var issued))
            {
                foreach (var cookie in issued)
                    cookies.SetCookies(uri, cookie);
            }
            return response;
        }
    }
}
