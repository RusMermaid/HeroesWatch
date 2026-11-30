using System.Net;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using HeroesWatch.Web.Accounts;
using HeroesWatch.Web.Pages;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Data.Sqlite;
using static HeroesWatch.ReputationChecks.Program;

namespace HeroesWatch.ReputationChecks;

internal static partial class AccountChecks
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
        var founder = AddMember(store, "founder@example.test");
        store.SaveCommunityProfile(founder.Id, rosterHandle);
        store = new AccountStore(directory, clock, founderMemberId: founder.Id);
        store.AwardReputation([new("web-appearance", member.Email, 2, "Fixture review")]);

        var unavailable = false;
        var readStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var transport = new FixtureForum(profile =>
            unavailable ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) :
                FixtureForum.Profile(profile, 12, profile == handle ? 3 : profile == rosterHandle ? 4 : 2),
            async (source, token) =>
            {
                if (source == handle)
                {
                    readStarted.TrySetResult();
                    await allowRead.Task.WaitAsync(token);
                }
            });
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
        builder.Services.AddSingleton<CommunityReputationRefreshQueue>();
        builder.Services.AddHostedService(services => services.GetRequiredService<CommunityReputationRefreshQueue>());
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
        var queue = app.Services.GetRequiredService<CommunityReputationRefreshQueue>();
        using var client = app.GetTestClient();
        client.BaseAddress = new Uri("https://heroeswatch.example.test");

        var outsider = new TestBrowser(client);
        using (var protectedResponse = await outsider.GetAsync("/account"))
            Expect(protectedResponse.StatusCode == HttpStatusCode.Redirect,
                "A signed-out visitor cannot read the private account.");
        var visitorPage = await outsider.PageAsync("/");
        Expect(visitorPage.QuerySelector(".utility-nav > a[href='/login']")?.TextContent.Trim() == "Login" &&
            visitorPage.QuerySelector(".utility-nav a[href='/account'], .utility-nav .reputation-star") is null,
            "The signed-out visitor has a direct Login link and no personal reputation.");

        var browser = await TestBrowser.SignInAsync(client, member.Id);
        var profile = await browser.PageAsync("/account");
        Expect(profile.QuerySelector("h1")?.TextContent.Trim() == "Account settings" &&
            profile.Title?.StartsWith("Account settings", StringComparison.Ordinal) == true &&
            profile.QuerySelector("#reputation-heading")?.TextContent.Trim() == "Reputation",
            "The signed-in landing page identifies the personal profile and its reputation.");
        using (var csrf = await browser.PostAsync("/account?handler=FollowReputation", [new("handle", handle)]))
            Expect(csrf.StatusCode == HttpStatusCode.BadRequest, "The consent action requires an antiforgery token.");
        await PostAccountFormAsync(browser, "SaveCommunityProfile", [new("CommunityProfile", handle)]);
        try
        {
            var fastProfile = await browser.PageAsync("/account").WaitAsync(TimeSpan.FromSeconds(3));
            await readStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            ExpectRank(fastProfile, 4);
            Expect(fastProfile.QuerySelector("#reputation-total") is null,
                "Account settings return local reputation immediately while the forum response is held.");
        }
        finally
        {
            allowRead.TrySetResult();
        }
        var bookmarked = await browser.SettledAccountAsync(queue);
        Expect(transport.Calls == 1 && bookmarked.QuerySelector(".account-reputation-profile")?.TextContent.Trim() == handle &&
            bookmarked.QuerySelector(".account-verified-community") is null,
            "Visiting the profile reads its saved public shortcut without another click or a verified identity claim.");

        await PostAccountFormAsync(browser, "SaveNickname", [new("Nickname", "Fixture Lookout")]);
        var followed = await browser.PageAsync("/account");
        Expect(transport.Calls == 1 && followed.QuerySelector(".account-reputation-profile") is not null &&
            followed.QuerySelector(".account-verified-community") is null,
            "Saving a nickname preserves the followed source and uses the cached reading.");
        Expect(followed.QuerySelector("#reputation-local")?.TextContent.Trim() == "+2" &&
            followed.QuerySelector("#reputation-forum")?.TextContent.Contains("12") == true &&
            followed.QuerySelector("#reputation-forum .account-forum-stars")?.TextContent.Trim() == "3 red stars" &&
            followed.QuerySelector("#reputation-total")?.TextContent.Trim() == "14",
            "The account displays local points, the independent score and stars, and the combined total.");
        ExpectRank(followed, 5);
        Expect(followed.QuerySelector("details:not([open]) #reputation-forum") is not null,
            "Raw forum reputation is kept in the collapsed source details on a normal profile visit.");

        var publicPage = await browser.PageAsync("/");
        Expect(publicPage.QuerySelector(".account-reputation") is null &&
            !publicPage.Body!.TextContent.Contains(handle, StringComparison.Ordinal),
            "The public pages do not expose the saved reputation source or its account panel.");
        clock.Advance(TimeSpan.FromHours(24));
        unavailable = true;
        await CheckAnonymousReadingAsync(store, outsider, member, transport, queue, expectedReputation: 4);
        var stale = await browser.SettledAccountAsync(queue);
        Expect(transport.Calls == 2 && stale.QuerySelector("#reputation-total")?.TextContent.Trim() == "14",
            "A failed scheduled fetch leaves the last good combined value visible.");
        ExpectRank(stale, 5);

        await PostAccountFormAsync(browser, "StopReputation");
        var stopped = await browser.PageAsync("/account");
        Expect(stopped.QuerySelector(".account-reputation-profile") is null &&
            stopped.QuerySelector("#reputation-local")?.TextContent.Trim() == "+2",
            "Withdrawing consent hides the followed source without changing local points.");

        clock.Advance(TimeSpan.FromDays(1));
        var restarted = new AccountStore(directory, clock, founderMemberId: founder.Id);
        restarted.Initialize();
        Expect(!restarted.TryStartAutomaticReputationFollow(member.Id, handle) &&
            restarted.GetReputation(member.Id).FollowedHandle is null,
            "Restarting the application cannot resume a paused source.");
        ExpectRank(await browser.PageAsync("/account"), 4);
        Expect(transport.Calls == 2, "Later visits honour the pause even when the source would be due.");
        var approvedBrowser = await TestBrowser.SignInAsync(client, verified.Id);
        var noReading = await approvedBrowser.SettledAccountAsync(queue);
        Expect(transport.Calls == 3 && noReading.QuerySelector("#reputation-total") is null &&
            noReading.QuerySelector(".account-reputation-profile")?.TextContent.Trim() == rosterHandle &&
            noReading.QuerySelector("#reputation-forum")?.TextContent.Trim() == "Unavailable",
            "An approved identity is read on the first visit; an initial failure leaves the combined total unknown.");
        ExpectRank(noReading, 2);

        clock.Advance(TimeSpan.FromDays(1));
        unavailable = false;
        var approved = await approvedBrowser.SettledAccountAsync(queue);
        Expect(transport.Calls == 4 && approved.QuerySelector(".account-verified-community") is not null &&
            approved.QuerySelector(".account-reputation-profile") is not null,
            "The automatically followed approved source is updated after a later successful reading.");
        await PostAccountFormAsync(approvedBrowser, "SaveCommunityProfile", [new("CommunityProfile", "Another Bookmark")]);
        var sameSource = await approvedBrowser.PageAsync("/account");
        Expect(transport.Calls == 4 && sameSource.QuerySelector(".account-reputation-profile")?.TextContent.Trim() == rosterHandle,
            "Changing an unrelated shortcut preserves the followed verified source and cooldown.");
        ExpectRank(sameSource, 4);
        store.SaveCommunityProfile(verified.Id, rosterHandle.ToLowerInvariant());
        store.SaveCommunityProfile(verified.Id, null);
        Expect(store.GetReputation(verified.Id) is { FollowedHandle: rosterHandle, Forum.RedStars: 4 },
            "Removing a shortcut with an equivalent spelling preserves the independently approved source.");

        var founderBrowser = await TestBrowser.SignInAsync(client, founder.Id);
        unavailable = true;
        var founderPending = await founderBrowser.SettledAccountAsync(queue);
        ExpectRank(founderPending, 117, founder: true);
        Expect(founderPending.QuerySelector("#reputation-total") is null &&
            founderPending.QuerySelector("#reputation-forum")?.TextContent.Trim() == "Unavailable",
            "Founder stars have no effect on a pending source reading.");

        unavailable = false;
        clock.Advance(TimeSpan.FromHours(2));
        var founderRead = await founderBrowser.SettledAccountAsync(queue);
        ExpectRank(founderRead, 117, founder: true);
        Expect(founderRead.QuerySelector("#reputation-local")?.TextContent.Trim() == "0" &&
            founderRead.QuerySelector("#reputation-forum .account-forum-stars")?.TextContent.Trim() == "4 red stars" &&
            founderRead.QuerySelector("#reputation-total")?.TextContent.Trim() == "12" &&
            founderRead.QuerySelector(".account-verified-community") is null,
            "Founder stars neither manufacture QP nor verify the selected forum identity.");
        ExpectRank(await approvedBrowser.PageAsync("/account"), 4);
        await PostAccountFormAsync(browser, "FollowReputation", [new("handle", handle)]);
        Expect((await browser.PageAsync("/account")).QuerySelector(".account-reputation-profile")?.TextContent.Trim() == handle,
            "The member can resume a deliberately paused source.");
        await browser.SettledAccountAsync(queue);
        await CheckPublicPagesAsync(store, outsider, founderBrowser, approvedBrowser, founder, verified, transport);
        await CheckNicknameChoicesAsync(store, client, transport, directory, queue);
        await app.StopAsync();
    }

    private static async Task CheckNicknameChoicesAsync(AccountStore store, HttpClient client, FixtureForum transport,
        string directory, CommunityReputationRefreshQueue queue)
    {
        var initialCalls = transport.Calls;
        // A rolled-back binary can add a private nickname without creating a public profile row.
        var legacyId = Guid.NewGuid().ToString("N");
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder
               { DataSource = Path.Combine(directory, "accounts.sqlite3") }.ToString()))
        {
            db.Open();
            using var insert = db.CreateCommand();
            insert.CommandText = """
                INSERT INTO members(id, email) VALUES ($id, 'legacy@example.test');
                INSERT INTO member_nicknames(member_id, nickname, nickname_key) VALUES ($id, 'Legacy Scout', 'LEGACY SCOUT');
                """;
            insert.Parameters.AddWithValue("$id", legacyId);
            insert.ExecuteNonQuery();
        }
        store.Initialize();
        Expect(store.GetPublicProfileForMember(legacyId) is { } repaired && repaired.DisplayName != "Legacy Scout" &&
            store.GetPublicProfileByHandle(repaired.Handle) == repaired,
            "Startup backfills a missing URL without disclosing the old private nickname.");
        var legacyBrowser = await TestBrowser.SignInAsync(client, legacyId);
        ExpectRank(await legacyBrowser.PageAsync("/account"), 2);
        Expect(transport.Calls == initialCalls && store.GetReputation(legacyId).FollowedHandle is null,
            "Opening a legacy local nickname alone never sends it to the forum.");

        var fresh = AddMember(store, "onboarding@example.test");
        var browser = await TestBrowser.SignInAsync(client, fresh.Id);
        var profile = await browser.PageAsync("/account");
        Expect(profile.QuerySelector("input[type=checkbox][name=FollowNicknameReputation][checked]") is not null,
            "An eligible new nickname can be used as the initial forum source in the same save.");
        await PostAccountFormAsync(browser, "SaveNickname", [new("Nickname", "Harbour Lookout")]);
        var saved = await browser.SettledAccountAsync(queue);
        Expect(store.GetReputation(fresh.Id).FollowedHandle == "Harbour Lookout" && transport.Calls == initialCalls + 1 &&
            saved.QuerySelector(".account-reputation-profile")?.TextContent.Trim() == "Harbour Lookout",
            "The ordinary nickname form reads the chosen public name with no extra setup.");

        var optedOut = AddMember(store, "local-only@example.test");
        store.SaveCommunityProfile(optedOut.Id, "Saved Lookout");
        var localBrowser = await TestBrowser.SignInAsync(client, optedOut.Id);
        var firstVisit = await localBrowser.SettledAccountAsync(queue);
        Expect(firstVisit.QuerySelector(".account-reputation-profile")?.TextContent.Trim() == "Saved Lookout" &&
            firstVisit.QuerySelector("input[type=checkbox][name=FollowNicknameReputation][checked]") is not null &&
            transport.Calls == initialCalls + 2, "An existing shortcut can be disconnected while choosing the initial nickname.");
        await PostAccountFormAsync(localBrowser, "SaveNickname",
            [new("Nickname", "Local Lookout"), new("FollowNicknameReputation", "false")]);
        ExpectRank(await localBrowser.PageAsync("/account"), 2);
        store.SaveCommunityProfile(optedOut.Id, "Replacement Lookout");
        ExpectRank(await localBrowser.PageAsync("/account"), 2);
        Expect(store.GetReputation(optedOut.Id).FollowedHandle is null && transport.Calls == initialCalls + 2,
            "Unchecking the option disconnects the automatic source and replacing a bookmark cannot reconnect it.");

        foreach (var (email, alias) in new[]
        {
            ("private-alias@example.test", "mailbox@example.test"),
            ("wide-alias@example.test", "another＠example.test")
        })
        {
            var privateAlias = AddMember(store, email);
            var privateBrowser = await TestBrowser.SignInAsync(client, privateAlias.Id);
            await PostAccountFormAsync(privateBrowser, "SaveNickname", [new("Nickname", alias)]);
            ExpectRank(await privateBrowser.PageAsync("/account"), 2);
            Expect(store.FindMember(privateAlias.Id)?.Nickname == alias &&
                store.GetReputation(privateAlias.Id).FollowedHandle is null && transport.Calls == initialCalls + 2,
                "An email-shaped nickname remains usable locally and never leaves for a forum lookup.");
        }
    }

    private static void ExpectRank(IDocument page, int stars, bool founder = false)
    {
        var display = stars.ToString(System.Globalization.CultureInfo.InvariantCulture);
        Expect(page.QuerySelector("#reputation-rank .account-reputation-count")?.TextContent.Trim() == display &&
            page.QuerySelector("#reputation-details")?.TextContent.Contains("Founder", StringComparison.Ordinal) == founder,
            "The profile shows the numeric reputation and explains a founder distinction only in the details.");
        var row = page.QuerySelector("#reputation-rank") ?? throw new InvalidOperationException("Missing reputation row.");
        var icons = row.QuerySelectorAll(".reputation-star");
        Expect(icons.Length == 1 && icons[0].Closest("[aria-hidden=true]") is not null,
            "The profile must contain one decorative reputation icon.");
        var order = string.Concat(RankText(row).Where(c => !char.IsWhiteSpace(c)));
        Expect(order == $"Reputation{display}★", "The profile must present the number before the single star.");
        var accountLinks = page.QuerySelectorAll(".utility-nav > .member-link");
        Expect(accountLinks.Length == 1 && accountLinks[0].QuerySelector(".utility-nickname") is not null &&
            accountLinks[0].QuerySelector("a,button,input,select,textarea,summary,[tabindex],[role=link],[role=button]") is null &&
            page.QuerySelector(".utility-nav .reputation-star, .utility-nav .utility-reputation") is null,
            "A member's menu has one plain profile link without a nested control or a reputation count.");
    }

    // CSS supplies the star's pixels. Include the element itself when checking DOM reading order.
    private static string RankText(INode node) => node switch
    {
        IText text => text.Data,
        IElement element when element.ClassList.Contains("reputation-star") => "★",
        _ => string.Concat(node.ChildNodes.Select(RankText))
    };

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
        foreach (var checkbox in form.QuerySelectorAll("input[type=checkbox][checked][name]:not([disabled])"))
            values[checkbox.GetAttribute("name")!] = checkbox.GetAttribute("value") ?? "on";
        foreach (var pair in fields ?? [])
            values[pair.Key] = pair.Value;
        using var response = await browser.PostAsync(form.GetAttribute("action")!, values);
        Expect(response.StatusCode == HttpStatusCode.Redirect && response.Headers.Location is { } destination &&
            new Uri(browser.BaseAddress, destination).AbsolutePath == "/account",
            $"The {handler} form should redirect to the account after saving.");
    }

    private sealed class TestBrowser(HttpClient client, string? memberId = null)
    {
        private readonly CookieContainer cookies = new();
        internal Uri BaseAddress => client.BaseAddress!;

        internal static async Task<TestBrowser> SignInAsync(HttpClient client, string id)
        {
            var browser = new TestBrowser(client, id);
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

        internal async Task<IDocument> SettledAccountAsync(CommunityReputationRefreshQueue queue)
        {
            await PageAsync("/account");
            await queue.WaitForPendingAsync(memberId ?? throw new InvalidOperationException("Expected a signed-in fixture member."))
                .WaitAsync(TimeSpan.FromSeconds(10));
            return await PageAsync("/account");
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
