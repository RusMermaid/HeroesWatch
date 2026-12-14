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
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder
               { DataSource = Path.Combine(directory, "accounts.sqlite3") }.ToString()))
        {
            db.Open();
            using var existing = db.CreateCommand();
            existing.CommandText = "DELETE FROM member_forum_reputation WHERE member_id = $id;";
            existing.Parameters.AddWithValue("$id", verified.Id);
            Expect(existing.ExecuteNonQuery() == 1, "Model a previously claimed roster link with no follow decision.");
        }
        store.SaveCommunityProfile(verified.Id, "Unverified Captain Shortcut");
        var founder = AddMember(store, "founder@example.test");
        var dj = AddMember(store, "dj-founder@example.test");
        store.SaveCommunityProfile(founder.Id, rosterHandle);
        store = new AccountStore(directory, clock, founderMemberId: founder.Id);
        Expect(store.GetPublicProfileForMember(dj.Id) is { Status: MemberStatus.Member, HasFounderBadge: false } &&
            store.GetPublicProfileForMember(founder.Id) is { Status: MemberStatus.Member, HasFounderBadge: true },
            "Every account starts as Member. A nickname or configured numeric badge cannot assign status.");
        AssignFixtureStatuses(directory, (founder.Id, MemberStatus.Founder), (dj.Id, MemberStatus.Founder));
        store.AwardReputation([new("web-appearance", member.Email, 2, "Fixture review")]);

        var unavailable = false;
        var readStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var transport = new FixtureForum(profile =>
            unavailable ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) :
                FixtureForum.Profile(profile, profile == rosterHandle ? 4 : 12, profile == handle ? 3 : profile == rosterHandle ? 4 : 2),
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
        builder.Services.AddSingleton<EmailRequester>();
        builder.Services.AddSingleton<SignInMail>();
        builder.Services.AddSingleton<ExternalSignIn>();
        builder.Services.AddDataProtection().PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(directory, "keys")));
        builder.Services.AddRazorPages();
        builder.Services.AddAuthorization();
        builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
            .AddCookie(options =>
            {
                MemberSession.ConfigureCookie(options, development: true);
                options.TimeProvider = clock;
            });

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
            profile.Title?.StartsWith("Account settings", StringComparison.Ordinal) == true,
            "The signed-in landing page identifies the personal profile and its reputation.");
        await PostAccountFormAsync(browser, "SaveCommunityProfile", [new("CommunityProfile", handle)]);
        var shortcutOnly = await browser.SettledAccountAsync(queue);
        Expect(shortcutOnly.QuerySelector(".account-reputation-profile") is null &&
            store.GetReputation(member.Id) is { FollowedHandle: null, HasFollowDecision: false } && transport.Calls == 0,
            "Saving a private shortcut and opening Account settings do not subscribe to it or fetch it.");
        using (var csrf = await browser.PostAsync("/account?handler=FollowReputation", [new("handle", handle)]))
            Expect(csrf.StatusCode == HttpStatusCode.BadRequest, "The consent action requires an antiforgery token.");
        Expect(store.GetReputation(member.Id).FollowedHandle is null && transport.Calls == 0,
            "An unconfirmed request leaves the private shortcut untouched.");
        try
        {
            await PostAccountFormAsync(browser, "FollowReputation", [new("handle", handle)]);
            var fastProfile = await browser.PageAsync("/account").WaitAsync(TimeSpan.FromSeconds(3));
            await readStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            ExpectSettings(fastProfile);
            Expect(fastProfile.QuerySelector("#reputation-forum .forum-reputation-points") is null,
                "Account settings return before an unavailable first reading without supplying false forum points.");
        }
        finally
        {
            allowRead.TrySetResult();
        }
        var bookmarked = await browser.SettledAccountAsync(queue);
        Expect(transport.Calls == 1 && bookmarked.QuerySelector(".account-reputation-profile")?.TextContent.Trim() == handle &&
            bookmarked.QuerySelector(".account-verified-community, #forum-reputation-visibility") is null,
            "A selected private source refreshes in the background and has no public visibility control.");

        await PostAccountFormAsync(browser, "SaveNickname", [new("Nickname", "Fixture Lookout")]);
        var followed = await browser.PageAsync("/account");
        Expect(transport.Calls == 1 && followed.QuerySelector(".account-reputation-profile") is not null &&
            followed.QuerySelector(".account-verified-community") is null,
            "Saving a nickname preserves the followed source and uses the cached reading.");
        ExpectSettings(followed);
        ExpectReading(followed.QuerySelector("#reputation-forum"), 12, 3);

        var publicPage = await browser.PageAsync("/");
        Expect(publicPage.QuerySelector(".account-reputation") is null &&
            !publicPage.Body!.TextContent.Contains(handle, StringComparison.Ordinal),
            "The public pages do not expose the saved reputation source or its account panel.");
        clock.Advance(TimeSpan.FromHours(24));
        browser = await TestBrowser.SignInAsync(client, member.Id);
        unavailable = true;
        await CheckAnonymousReadingAsync(store, outsider, member, transport, queue);
        await browser.SettledAccountAsync(queue);
        using (var csrf = await browser.PostAsync("/account?handler=RefreshReputation", []))
            Expect(csrf.StatusCode == HttpStatusCode.BadRequest, "The refresh action requires an antiforgery token.");
        Expect(transport.Calls == 1, "Opening Account settings and unconfirmed refresh requests cannot check a due source.");
        await PostAccountFormAsync(browser, "RefreshReputation");
        var stale = await browser.SettledAccountAsync(queue);
        Expect(transport.Calls == 2, "A confirmed refresh was attempted once.");
        ExpectReading(stale.QuerySelector("#reputation-forum"), 12, 3);
        ExpectSettings(stale);

        await PostAccountFormAsync(browser, "PauseReputation");
        var stopped = await browser.PageAsync("/account");
        Expect(stopped.QuerySelector(".account-reputation-profile")?.TextContent.Trim() == handle &&
            stopped.QuerySelector("form[action*='handler=ResumeReputation'] button")?.TextContent.Trim() == "Resume updates" &&
            stopped.QuerySelector("form[action*='handler=RefreshReputation'], form[action*='handler=PauseReputation']") is null &&
            store.GetReputation(member.Id) is { LocalPoints: 2, UpdatesPaused: true },
            "Stopping updates leaves the private reading and local points intact.");
        ExpectReading(stopped.QuerySelector("#reputation-forum"), 12, 3);
        using (var csrf = await browser.PostAsync("/account?handler=ResumeReputation", [new("handle", handle)]))
            Expect(csrf.StatusCode == HttpStatusCode.BadRequest, "Resuming requires antiforgery protection.");
        await PostAccountFormAsync(browser, "ResumeReputation", [new("handle", "Someone Else")]);
        Expect(store.GetReputation(member.Id).UpdatesPaused, "A stale resume form cannot change a different source.");

        clock.Advance(TimeSpan.FromDays(1));
        browser = await TestBrowser.SignInAsync(client, member.Id);
        var restarted = new AccountStore(directory, clock, founderMemberId: founder.Id);
        restarted.Initialize();
        Expect(restarted.GetReputation(member.Id) is { FollowedHandle: handle, HasFollowDecision: true, UpdatesPaused: true, Forum.RedStars: 3 },
            "Restarting the application cannot resume a paused source.");
        ExpectSettings(await browser.PageAsync("/account"));
        Expect(transport.Calls == 2, "Later visits honour the pause even when the source would be due.");
        var approvedBrowser = await TestBrowser.SignInAsync(client, verified.Id);
        await approvedBrowser.SettledAccountAsync(queue);
        Expect(transport.Calls == 2 &&
            store.GetReputation(verified.Id) is { FollowedHandle: null, HasFollowDecision: false },
            "Opening settings for an old verified roster link leaves the follow decision untouched.");
        queue.QueueDueVerifiedFollows();
        var noReading = await approvedBrowser.SettledAccountAsync(queue);
        Expect(transport.Calls == 3 && store.GetReputation(verified.Id).FollowedHandle == rosterHandle &&
            noReading.QuerySelector(".account-reputation-profile")?.TextContent.Trim() == rosterHandle &&
            noReading.QuerySelector("#reputation-forum .forum-reputation-status")?.TextContent.Trim() == "Unavailable",
            "The scheduler initializes an older roster consent using the verified handle, and a failed read shows as unavailable.");
        ExpectSettings(noReading);

        clock.Advance(TimeSpan.FromDays(1));
        browser = await TestBrowser.SignInAsync(client, member.Id);
        approvedBrowser = await TestBrowser.SignInAsync(client, verified.Id);
        unavailable = false;
        queue.QueueDueVerifiedFollows();
        var approved = await approvedBrowser.SettledAccountAsync(queue);
        Expect(transport.Calls == 4 && approved.QuerySelector(".account-verified-community") is not null &&
            approved.QuerySelector(".account-reputation-profile") is not null,
            "The automatically followed approved source is updated after a later successful reading.");
        await CheckForumVisibilityAsync(store, approvedBrowser, outsider, verified, rosterHandle, transport);
        await PostAccountFormAsync(approvedBrowser, "SaveCommunityProfile", [new("CommunityProfile", "Another Bookmark")]);
        var sameSource = await approvedBrowser.PageAsync("/account");
        Expect(transport.Calls == 4 && sameSource.QuerySelector(".account-reputation-profile")?.TextContent.Trim() == rosterHandle,
            "Changing an unrelated shortcut preserves the followed verified source and cooldown.");
        ExpectSettings(sameSource);
        store.SaveCommunityProfile(verified.Id, rosterHandle.ToLowerInvariant());
        store.SaveCommunityProfile(verified.Id, null);
        Expect(store.GetReputation(verified.Id) is { FollowedHandle: rosterHandle, Forum.RedStars: 4 },
            "Removing a shortcut with an equivalent spelling preserves the independently approved source.");

        var founderBrowser = await TestBrowser.SignInAsync(client, founder.Id);
        unavailable = true;
        await PostAccountFormAsync(founderBrowser, "FollowReputation", [new("handle", rosterHandle)]);
        var founderPending = await founderBrowser.SettledAccountAsync(queue);
        ExpectSettings(founderPending, founderBadge: true);
        Expect(founderPending.QuerySelector("#reputation-forum .forum-reputation-status")?.TextContent.Trim() == "Unavailable",
            "A founder badge cannot manufacture a missing source reading.");

        unavailable = false;
        clock.Advance(TimeSpan.FromHours(2));
        var beforePrivateCheck = transport.Calls;
        Expect(store.GetDueVerifiedReputationFollows(32).Count == 0,
            "A due private follow cannot enter automatic polling, even when it uses another account's verified name.");
        await PostAccountFormAsync(founderBrowser, "RefreshReputation");
        var founderRead = await founderBrowser.SettledAccountAsync(queue);
        Expect(transport.Calls == beforePrivateCheck + 1, "An explicit refresh can update the private reading.");
        ExpectSettings(founderRead, founderBadge: true);
        ExpectReading(founderRead.QuerySelector("#reputation-forum"), 4, 4);
        Expect(founderRead.QuerySelector(".account-verified-community") is null,
            "A founder's private reading does not verify the selected identity.");
        ExpectSettings(await approvedBrowser.PageAsync("/account"));
        await PostAccountFormAsync(browser, "ResumeReputation");
        var resumed = await browser.SettledAccountAsync(queue);
        Expect(resumed.QuerySelector(".account-reputation-profile")?.TextContent.Trim() == handle &&
            resumed.QuerySelector("form[action*='handler=PauseReputation']") is not null &&
            !store.GetReputation(member.Id).UpdatesPaused,
            "The member can resume a deliberately paused source.");
        store.ImportCommunityRoster([new(dj.Email, "Dj")]);
        var djBrowser = await TestBrowser.SignInAsync(client, dj.Id);
        await CheckPublicPagesAsync(store, outsider, founderBrowser, approvedBrowser, djBrowser,
            founder, verified, dj, transport, clock, directory);
        await CheckNicknameChoicesAsync(store, client, transport, directory, queue);
        await app.StopAsync();
    }

    private static async Task CheckForumVisibilityAsync(AccountStore store, TestBrowser owner, TestBrowser visitor,
        Member member, string forumHandle, FixtureForum transport)
    {
        const string handler = "SetForumReputationVisibility";
        const string control = "#forum-reputation-visibility button";
        var profile = store.GetPublicProfileForMember(member.Id)
            ?? throw new InvalidOperationException("The verified member needs a public profile.");
        var profilePath = "/u/hero/" + Uri.EscapeDataString(profile.Handle);
        var forumUrl = ForumReputationSnapshot.ProfileUrl(forumHandle);
        var calls = transport.Calls;
        var privateReading = store.GetReputation(member.Id).Forum;
        Expect(privateReading is not null && (await owner.PageAsync("/account")).QuerySelector(control)?.TextContent.Trim() ==
            "Hide from public profile", "An account with an eligible verified source can hide it.");
        using (var missingToken = await owner.PostAsync("/account?handler=" + handler, [new("visible", "false")]))
            Expect(missingToken.StatusCode == HttpStatusCode.BadRequest, "Forum visibility requires an antiforgery token.");

        await PostAccountFormAsync(owner, handler);
        var hiddenPublic = (await visitor.PageAsync(profilePath)).QuerySelector("#forum-reputation")!;
        Expect(hiddenPublic.QuerySelector(".forum-reputation-status")?.TextContent.Trim() == "Not linked" &&
            hiddenPublic.QuerySelector("a, .forum-reputation-points, .reputation-star") is null,
            "The public profile hides the forum identity, score and stars together.");
        var hiddenPrivate = await owner.PageAsync("/account");
        Expect(hiddenPrivate.QuerySelector(control)?.TextContent.Trim() == "Show on public profile" &&
            hiddenPrivate.QuerySelector(".account-reputation-profile")?.GetAttribute("href") == forumUrl,
            "The account keeps the followed profile and lets the owner show it again.");
        ExpectReading(hiddenPrivate.QuerySelector("#reputation-forum"), 4, 4);

        await PostAccountFormAsync(owner, handler);
        var restored = (await visitor.PageAsync(profilePath)).QuerySelector("#forum-reputation")!;
        Expect(restored.QuerySelector("a.forum-reputation-profile")?.GetAttribute("href") == forumUrl,
            "Showing the source restores the direct verified forum member link.");
        ExpectReading(restored, 4, 4);
        Expect(store.GetReputation(member.Id).Forum == privateReading && transport.Calls == calls,
            "Hiding and showing the verified source preserve the cached reading and require no new forum request.");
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
        ExpectSettings(await legacyBrowser.PageAsync("/account"));
        Expect(transport.Calls == initialCalls && store.GetReputation(legacyId).FollowedHandle is null,
            "Opening a legacy local nickname alone never sends it to the forum.");

        var fresh = AddMember(store, "onboarding@example.test");
        var browser = await TestBrowser.SignInAsync(client, fresh.Id);
        var profile = await browser.PageAsync("/account");
        Expect(profile.QuerySelector("input[type=checkbox][name=FollowNicknameReputation]:not([checked])") is not null,
            "The nickname form offers a forum lookup with consent left unselected.");
        await PostAccountFormAsync(browser, "SaveNickname",
            [new("Nickname", "Harbour Lookout"), new("FollowNicknameReputation", "true")]);
        var saved = await browser.SettledAccountAsync(queue);
        Expect(store.GetReputation(fresh.Id).FollowedHandle == "Harbour Lookout" && transport.Calls == initialCalls + 1 &&
            saved.QuerySelector(".account-reputation-profile")?.TextContent.Trim() == "Harbour Lookout",
            "The ordinary nickname form reads the chosen public name with no extra setup.");

        var optedOut = AddMember(store, "local-only@example.test");
        store.SaveCommunityProfile(optedOut.Id, "Saved Lookout");
        var localBrowser = await TestBrowser.SignInAsync(client, optedOut.Id);
        var firstVisit = await localBrowser.SettledAccountAsync(queue);
        Expect(firstVisit.QuerySelector(".account-reputation-profile") is null &&
            firstVisit.QuerySelector("input[type=checkbox][name=FollowNicknameReputation]:not([checked])") is not null &&
            transport.Calls == initialCalls + 1, "A private shortcut remains a bookmark until the member opts in.");
        await PostAccountFormAsync(localBrowser, "SaveNickname",
            [new("Nickname", "Local Lookout"), new("FollowNicknameReputation", "false")]);
        ExpectSettings(await localBrowser.PageAsync("/account"));
        store.SaveCommunityProfile(optedOut.Id, "Replacement Lookout");
        ExpectSettings(await localBrowser.PageAsync("/account"));
        Expect(store.GetReputation(optedOut.Id) is { FollowedHandle: null, HasFollowDecision: true } &&
            transport.Calls == initialCalls + 1,
            "Saving the nickname with the option unchecked never opts in, even after a bookmark is updated.");

        foreach (var (email, alias) in new[]
        {
            ("private-alias@example.test", "mailbox@example.test"),
            ("wide-alias@example.test", "another＠example.test")
        })
        {
            var privateAlias = AddMember(store, email);
            var privateBrowser = await TestBrowser.SignInAsync(client, privateAlias.Id);
            await PostAccountFormAsync(privateBrowser, "SaveNickname", [new("Nickname", alias)]);
            ExpectSettings(await privateBrowser.PageAsync("/account"));
            Expect(store.FindMember(privateAlias.Id)?.Nickname == alias &&
                store.GetReputation(privateAlias.Id).FollowedHandle is null && transport.Calls == initialCalls + 1,
                "An email-shaped nickname remains usable locally and never leaves for a forum lookup.");
        }
    }

    private static void ExpectSettings(IDocument page, bool founderBadge = false)
    {
        ExpectIndependentNews(page);
        ExpectFounderBadge(page, founderBadge);
        Expect(!page.QuerySelectorAll("form").Any(form =>
            (form.GetAttribute("action") ?? "").Contains("Status", StringComparison.OrdinalIgnoreCase)) &&
            !page.QuerySelectorAll("input[name], select[name], textarea[name]").Any(input =>
                input.GetAttribute("name")!.Contains("Status", StringComparison.OrdinalIgnoreCase)),
            "Account settings expose no member-editable status control.");
        Expect(page.QuerySelector("#reputation-forum") is { } forum && forum.Closest("details") is null &&
            page.QuerySelector("#reputation-total, #reputation-rank, #reputation-details") is null,
            "Account settings show the private forum source directly and omit the old combined rank.");
        Expect(page.QuerySelector("#reputation time, #disconnect-hint") is null &&
            !page.Body!.TextContent.Contains("Last read", StringComparison.OrdinalIgnoreCase),
            "Private settings omit timestamp history and the obsolete removal warning.");
        var accountLinks = page.QuerySelectorAll(".utility-nav > .member-link");
        Expect(accountLinks.Length == 1 && accountLinks[0].QuerySelector(".utility-nickname") is not null &&
            accountLinks[0].QuerySelector("a,button,input,select,textarea,summary,[tabindex],[role=link],[role=button]") is null &&
            page.QuerySelector(".utility-nav .reputation-star, .utility-nav .utility-reputation") is null,
            "A member's menu has one plain profile link without a nested control or a reputation count.");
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

        internal Task<TestBrowser> ReauthenticateAsync() =>
            SignInAsync(client, memberId ?? throw new InvalidOperationException("Expected a signed-in fixture member."));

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
