using System.Net;
using AngleSharp.Dom;
using HeroesWatch.Web.Accounts;
using Microsoft.Data.Sqlite;
using static HeroesWatch.ReputationChecks.Program;

namespace HeroesWatch.ReputationChecks;

internal static partial class AccountChecks
{
    private static async Task CheckAnonymousReadingAsync(AccountStore store, TestBrowser outsider, Member member,
        FixtureForum transport, CommunityReputationRefreshQueue queue)
    {
        var profile = store.GetPublicProfileForMember(member.Id) ?? throw new InvalidOperationException("Missing profile.");
        var before = transport.Calls;
        var rendered = await outsider.PageAsync("/u/hero/" + Uri.EscapeDataString(profile.Handle));
        await queue.WaitForPendingAsync(member.Id).WaitAsync(TimeSpan.FromSeconds(10));
        ExpectPublicPage(rendered, profile.DisplayName);
        var source = store.GetReputation(member.Id).FollowedHandle ?? throw new InvalidOperationException("Missing fixture shortcut.");
        var html = rendered.DocumentElement!.OuterHtml;
        Expect(!html.Contains(member.Email, StringComparison.OrdinalIgnoreCase) && !html.Contains(source, StringComparison.Ordinal),
            "A guest cannot recover the verified email or private bookmark from public HTML or metadata.");
        Expect(transport.Calls == before, "Reading a public profile with overdue forum data must not make a forum request.");
    }

    private static async Task CheckPublicPagesAsync(AccountStore store, TestBrowser outsider, TestBrowser owner,
        TestBrowser other, TestBrowser djBrowser, Member founder, Member verified, Member dj,
        FixtureForum transport, FixtureClock clock, string directory)
    {
        var before = transport.Calls;
        var newcomer = AddMember(store, "generated-profile@example.test");
        var generated = store.GetPublicProfileForMember(newcomer.Id) ?? throw new InvalidOperationException("Missing generated URL.");
        var generatedUrl = "/u/hero/" + Uri.EscapeDataString(generated.Handle);
        store.SaveCommunityProfile(newcomer.Id, "Private Bookmark Only");
        ExpectPublicPage(await outsider.PageAsync(generatedUrl), generated.DisplayName);
        Expect(store.GetReputation(newcomer.Id).FollowedHandle is null,
            "Anonymous visits cannot opt a member in to a forum source.");

        var privateName = AddMember(store, "private-forum-name@example.test");
        const string emailLike = "neverpublish＠example.test";
        store.ImportCommunityRoster([new(privateName.Email, emailLike)]);
        var safe = store.GetPublicProfileForMember(privateName.Id)!;
        var safePage = await outsider.PageAsync("/u/hero/" + safe.Handle);
        ExpectPublicPage(safePage, safe.DisplayName);
        Expect(!safePage.DocumentElement!.OuterHtml.Contains("neverpublish", StringComparison.Ordinal),
            "An approved but email-shaped forum name cannot appear in a public link, name, or attribute.");

        Expect(store.SetNickname(founder.Id, "RusMermaid") == NicknameResult.Saved, "The founder can choose her public name.");
        const string founderUrl = "/u/hero/RusMermaid";
        ExpectPublicPage(await outsider.PageAsync(founderUrl), "RusMermaid", status: "Founder", founderBadge: true);
        ExpectPublicPage(await other.PageAsync(founderUrl), "RusMermaid", status: "Founder", founderBadge: true);
        var owned = await owner.PageAsync(founderUrl);
        ExpectPublicPage(owned, "RusMermaid", status: "Founder", founderBadge: true, isOwner: true);
        Expect(owned.QuerySelector(".utility-nav > a.member-link")?.GetAttribute("href") == founderUrl,
            "The signed-in founder's menu links straight to her own public page.");
        Expect(!owned.DocumentElement!.OuterHtml.Contains("Approved Captain", StringComparison.Ordinal),
            "The founder's unverified shortcut stays private even on her own public profile.");
        var otherPublic = store.GetPublicProfileForMember(verified.Id) ?? throw new InvalidOperationException("Missing approved profile.");
        var otherUrl = "/u/hero/" + Uri.EscapeDataString(otherPublic.Handle);
        ExpectPublicPage(await outsider.PageAsync(otherUrl), otherPublic.DisplayName, "Approved Captain", 4, 4);
        ExpectPublicPage(await other.PageAsync(otherUrl), otherPublic.DisplayName, "Approved Captain", 4, 4, isOwner: true);
        ExpectPublicPage(await djBrowser.PageAsync(otherUrl), otherPublic.DisplayName, "Approved Captain", 4, 4);
        await CheckSourceRowsAsync(store, outsider, owner, djBrowser, founder, dj, clock, directory);
        Expect(transport.Calls == before, "Public ranking and ownership lookups never request a forum profile.");

        Expect(store.SetNickname(newcomer.Id, "Founder") == NicknameResult.Saved,
            "Status names are tested independently of a member's chosen nickname.");
        const string namesakeUrl = "/u/hero/Founder";
        ExpectPublicPage(await outsider.PageAsync(namesakeUrl), "Founder");
        AssignFixtureStatuses(directory, (newcomer.Id, MemberStatus.CoFounder));
        ExpectPublicPage(await outsider.PageAsync(namesakeUrl), "Founder", status: "Co-founder");
        AssignFixtureStatuses(directory, (newcomer.Id, MemberStatus.Moderator));
        ExpectPublicPage(await outsider.PageAsync(namesakeUrl), "Founder", status: "Moderator");
        AssignFixtureStatuses(directory, (newcomer.Id, MemberStatus.Member));

        Expect(store.SetNickname(newcomer.Id, "Étoile du Nord") == NicknameResult.Saved, "A member may choose a Unicode nickname.");
        var renamed = store.GetPublicProfileForMember(newcomer.Id) ?? throw new InvalidOperationException("Missing named URL.");
        Expect(renamed.Handle == "Étoile-du-Nord", "Safe Unicode nicknames have readable public URLs.");
        using (var alias = await outsider.GetAsync(generatedUrl))
        {
            Expect(alias.StatusCode == HttpStatusCode.Redirect && alias.Headers.Location is { } location &&
                Uri.UnescapeDataString(new Uri(outsider.BaseAddress, location).AbsolutePath) == "/u/hero/" + renamed.Handle,
                "A previously shared URL redirects to the same member's current address.");
        }
        const string printedName = "Harbour & Cove/Scout";
        Expect(store.SetNickname(newcomer.Id, printedName) == NicknameResult.Saved, "A display name may contain punctuation.");
        var punctuation = await outsider.PageAsync(generatedUrl);
        ExpectPublicPage(punctuation, printedName);
        Expect(punctuation.QuerySelector("h1")?.InnerHtml == "Harbour &amp; Cove/Scout" &&
            store.GetPublicProfileByHandle(printedName) is null, "A punctuated name is HTML-encoded and keeps a safe URL.");
        CheckPublicAddressReservations(store, directory);
        using var missing = await outsider.GetAsync("/u/hero/unknown-fixture-hero");
        Expect(missing.StatusCode == HttpStatusCode.NotFound, "An unknown public hero is a real 404.");
    }

    private static void CheckPublicAddressReservations(AccountStore store, string directory)
    {
        var holder = AddMember(store, "alias-holder@example.test");
        var entrant = AddMember(store, "alias-entrant@example.test");
        var fallback = store.GetPublicProfileForMember(holder.Id)!.Handle;
        string[] names = ["River Lark", "First Brook", "Stone Path", "Blue Heron", "Ash Grove"];
        foreach (var name in names)
        {
            Expect(store.SetNickname(holder.Id, name) == NicknameResult.Saved &&
                store.GetPublicProfileForMember(holder.Id)!.Handle == name.Replace(' ', '-'),
                "The generated address does not consume any of the five custom address reservations.");
        }

        Expect(store.SetNickname(holder.Id, "Marsh Skylark") == NicknameResult.Saved &&
            store.GetPublicProfileForMember(holder.Id) is { Handle: "Ash-Grove", DisplayName: "Marsh Skylark" } &&
            store.GetPublicProfileByHandle("Marsh-Skylark") is null &&
            store.GetPublicProfileByHandle(fallback)?.Handle == "Ash-Grove" &&
            names.All(name => store.GetPublicProfileByHandle(name.Replace(' ', '-'))?.Handle == "Ash-Grove"),
            "After five custom reservations a suitable nickname saves without creating a new address or breaking old URLs.");
        Expect(store.SetNickname(holder.Id, "River Lark") == NicknameResult.Saved &&
            store.GetPublicProfileForMember(holder.Id)?.Handle == "River-Lark",
            "The holder can reuse an old public address at the cap.");
        Expect(store.SetNickname(entrant.Id, "River-Lark") == NicknameResult.ReservedPublicAddress &&
            store.SetNickname(entrant.Id, "First-Brook") == NicknameResult.ReservedPublicAddress &&
            store.SetNickname(entrant.Id, "First－Brook") == NicknameResult.ReservedPublicAddress &&
            store.FindMember(entrant.Id)?.Nickname is null,
            "Active and retired addresses block both exact and compatibility spellings in a new display nickname.");
        store.ImportCommunityRoster([new(entrant.Email, "Blue-Heron")]);
        Expect(store.FindMember(entrant.Id) is { CommunityHandle: "Blue-Heron", Nickname: null },
            "Roster import preserves a verified forum connection without borrowing an existing public address.");

        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory, "accounts.sqlite3"), ForeignKeys = true }.ToString());
        db.Open();
        using var reserve = db.CreateCommand();
        reserve.CommandText = """
            INSERT INTO member_public_handles(handle_key, handle, member_id) VALUES ('OLD-HERO', 'Old-Hero', NULL);
            """;
        reserve.ExecuteNonQuery();
        Expect(store.SetNickname(entrant.Id, "Old Hero") == NicknameResult.ReservedPublicAddress &&
            store.GetPublicProfileByHandle("Old-Hero") is null,
            "A tombstoned address remains unavailable for new nicknames without exposing the deleted owner.");
    }

    private static async Task CheckSourceRowsAsync(AccountStore store, TestBrowser guest, TestBrowser founderBrowser,
        TestBrowser djBrowser, Member founder, Member dj, FixtureClock clock, string directory)
    {
        const string djUrl = "/u/hero/Dj";
        store.AwardReputation([new("legacy-dj", dj.Email, 19, "Historic map review")]);
        ExpectPublicPage(await guest.PageAsync(djUrl), "Dj", "Dj", status: "Founder");
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder
               { DataSource = Path.Combine(directory, "accounts.sqlite3") }.ToString()))
        {
            db.Open();
            using var historical = db.CreateCommand();
            historical.CommandText = """
                UPDATE member_forum_reputation SET quality_points = 4, red_stars = 3, captured_at = $now
                WHERE member_id = $id AND authenticated_source = 0;
                """;
            historical.Parameters.AddWithValue("$now", clock.GetUtcNow().ToUnixTimeSeconds());
            historical.Parameters.AddWithValue("$id", dj.Id);
            Expect(historical.ExecuteNonQuery() == 1, "A historical cache can exist before HTTPS verification.");
        }
        Expect(store.GetReputation(dj.Id).Forum is { QualityPoints: 4, RedStars: 3, IsAuthenticated: false },
            "A cached historical reading remains intact in the member's private settings.");
        ExpectPublicPage(await guest.PageAsync(djUrl), "Dj", "Dj", status: "Founder");
        var disallowed = store.TryBeginReputationRefresh(dj.Id)
            ?? throw new InvalidOperationException("The historical reading needs a new check.");
        store.FinishReputationRefresh(disallowed, new("Dj", 99, 5));
        Expect(store.GetReputation(dj.Id).Forum is { QualityPoints: 4, RedStars: 3, IsAuthenticated: false },
            "An unauthenticated result cannot replace the existing private history.");
        ExpectPublicPage(await guest.PageAsync(djUrl), "Dj", "Dj", status: "Founder");
        clock.Advance(TimeSpan.FromDays(1));
        RecordReading(store, dj, "Dj", 4, 3);
        ExpectPublicPage(await guest.PageAsync(djUrl), "Dj", "Dj", 4, 3, status: "Founder");
        djBrowser = await djBrowser.ReauthenticateAsync();
        ExpectPublicPage(await djBrowser.PageAsync(djUrl), "Dj", "Dj", 4, 3, status: "Founder", isOwner: true);

        clock.Advance(TimeSpan.FromDays(1));
        var failed = store.TryBeginReputationRefresh(dj.Id) ?? throw new InvalidOperationException("Dj must be due.");
        store.FinishReputationRefresh(failed, null);
        ExpectPublicPage(await guest.PageAsync(djUrl), "Dj", "Dj", 4, 3, status: "Founder");

        // A different saved source can have valid private numbers without being this member's verified identity.
        const string privateSource = "Private Moonlit Source";
        store.SaveCommunityProfile(dj.Id, privateSource);
        clock.Advance(TimeSpan.FromDays(1));
        RecordReading(store, dj, privateSource, 81, 9);
        var mismatched = await guest.PageAsync(djUrl);
        ExpectPublicPage(mismatched, "Dj", "Dj", status: "Founder");
        Expect(!mismatched.DocumentElement!.OuterHtml.Contains(privateSource, StringComparison.Ordinal) &&
            !mismatched.DocumentElement.OuterHtml.Contains(Uri.EscapeDataString(privateSource), StringComparison.Ordinal),
            "A pending verified reading never exposes a different followed profile.");
        Expect(store.SetNickname(dj.Id, "Mapmaker") == NicknameResult.Saved, "Dj can rename the public profile.");
        ExpectPublicPage(await guest.PageAsync("/u/hero/Mapmaker"), "Mapmaker", "Dj", status: "Founder");

        const string founderHandle = "Captain & Crew";
        store.ImportCommunityRoster([new(founder.Email, founderHandle)]);
        RecordReading(store, founder, founderHandle, -3, 1);
        ExpectPublicPage(await guest.PageAsync("/u/hero/RusMermaid"), "RusMermaid", founderHandle, -3, 1, status: "Founder", founderBadge: true);
        founderBrowser = await founderBrowser.ReauthenticateAsync();
        ExpectPublicPage(await founderBrowser.PageAsync("/u/hero/RusMermaid"), "RusMermaid",
            founderHandle, -3, 1, status: "Founder", founderBadge: true, isOwner: true);
        clock.Advance(TimeSpan.FromDays(1));
        RecordReading(store, founder, founderHandle, 0, 0);
        ExpectPublicPage(await guest.PageAsync("/u/hero/RusMermaid"), "RusMermaid", founderHandle, 0, 0, status: "Founder", founderBadge: true);
    }

    private static void AssignFixtureStatuses(string directory, params (string MemberId, MemberStatus Status)[] entries)
    {
        // Mirrors the operator's update against the isolated fixture database only.
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory, "accounts.sqlite3"), ForeignKeys = true }.ToString());
        db.Open();
        using var transaction = db.BeginTransaction();
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO member_statuses(member_id, status) VALUES ($id, $status)
            ON CONFLICT(member_id) DO UPDATE SET status=excluded.status;
            """;
        var id = command.Parameters.Add("$id", SqliteType.Text);
        var status = command.Parameters.Add("$status", SqliteType.Text);
        foreach (var entry in entries)
        {
            id.Value = entry.MemberId;
            status.Value = entry.Status.ToString();
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    private static void RecordReading(AccountStore store, Member member, string handle, int points, int stars)
    {
        Expect(store.SetReputationFollow(member.Id, handle), "Fixture source must be eligible.");
        var lease = store.TryBeginReputationRefresh(member.Id) ?? throw new InvalidOperationException("Fixture source must be due.");
        store.FinishReputationRefresh(lease, new(handle, points, stars, IsAuthenticated: true));
    }

    private static void ExpectPublicPage(IDocument page, string name, string? verifiedHandle = null,
        int? points = null, int stars = 0, string status = "Member", bool founderBadge = false, bool isOwner = false)
    {
        var main = page.QuerySelector("#main-content") ?? throw new InvalidOperationException("Missing profile content.");
        Expect(main.QuerySelector("h1")?.TextContent.Trim() == name &&
            main.QuerySelector(".hero-profile-avatar[aria-hidden=true]") is not null,
            "The profile identifies its owner once and its avatar fallback is decorative.");
        var forum = main.QuerySelector("#hero-profile-about #forum-reputation") ?? throw new InvalidOperationException("Missing Heroes Community row.");
        Expect(forum.TextContent.Contains("Heroes Community", StringComparison.Ordinal) &&
            forum.Closest("details, [hidden]") is null, "The forum row is labeled and immediately visible.");
        var forumLinks = forum.QuerySelectorAll("a[href]");
        if (verifiedHandle is null)
        {
            Expect(forumLinks.Length == 0, "An unlinked member does not expose an external member link.");
        }
        else
        {
            var destination = "https://heroescommunity.com/member.php3?action=viewprofile&UserName=" + Uri.EscapeDataString(verifiedHandle);
            Expect(forumLinks.Length == 1 && forumLinks[0].GetAttribute("href") == destination &&
                forumLinks[0].Closest("details, [hidden]") is null,
                $"Heroes Community opens the verified member URL for {verifiedHandle} directly.");
        }
        if (points is int observed)
        {
            ExpectReading(forum, observed, stars);
        }
        else
        {
            var readingStatus = verifiedHandle is null ? "Not linked" : "Unavailable";
            Expect(forum.QuerySelector(".forum-reputation-status")?.TextContent.Trim() == readingStatus &&
                forum.QuerySelector(".forum-reputation-points, .reputation-star") is null,
                $"Missing forum data shows {readingStatus} without invented points or stars.");
        }
        ExpectIndependentNews(main.QuerySelector("#hero-profile-about")!);
        var memberStatus = main.QuerySelector("#member-status");
        Expect(memberStatus?.TextContent.Trim() == status && memberStatus.Closest("details, [hidden]") is null,
            $"The profile shows the assigned member status {status} without any interaction.");
        ExpectFounderBadge(main, founderBadge);
        var settings = main.QuerySelectorAll("a[href='/account']");
        Expect(settings.Length == (isOwner ? 1 : 0) &&
            (!isOwner || settings[0].TextContent.Contains("Settings", StringComparison.OrdinalIgnoreCase)),
            "Only the owner has a direct account settings link.");
        Expect(main.QuerySelectorAll("a[href]").Length == forumLinks.Length + settings.Length &&
            main.QuerySelector("form,button,input,details,textarea,select,#reputation-total,#reputation-rank") is null,
            "Public profiles contain no source-management UI, private readings or a combined score.");
    }

    private static void ExpectReading(IElement? forum, int points, int stars)
    {
        Expect(forum is not null && forum.QuerySelector(".forum-reputation-points")?.TextContent.Trim() == $"{points} QP" &&
            forum.QuerySelectorAll(".reputation-star").Length == stars &&
            forum.QuerySelectorAll(".reputation-star").All(icon => icon.Closest("[aria-hidden=true]") is not null) &&
            forum.TextContent.Contains($"{stars} purple star", StringComparison.OrdinalIgnoreCase),
            $"The raw reading must say {points} QP and render exactly {stars} individual forum stars.");
    }

    private static void ExpectIndependentNews(IParentNode parent)
    {
        var news = parent.QuerySelector("#news-reputation");
        Expect(news is not null && news.TextContent.Contains("News Reputation", StringComparison.Ordinal) &&
            news.QuerySelector(".news-reputation-value")?.TextContent.Trim() == "0" &&
            news.QuerySelector(".reputation-star") is null && news.Closest("details, [hidden], #founder-badge, #forum-reputation") is null,
            "News Reputation is a separate visible zero with no borrowed stars.");
    }

    private static void ExpectFounderBadge(IParentNode parent, bool founder)
    {
        var badge = parent.QuerySelector("#founder-badge");
        if (!founder)
        {
            Expect(badge is null, "Only the configured founder receives the founder badge.");
            return;
        }
        Expect(badge is not null && badge.QuerySelector(".founder-badge-value")?.TextContent.Trim() == "7" &&
            badge.QuerySelectorAll(".reputation-star").Length == 5 && badge.Closest("details, [hidden], #forum-reputation, #news-reputation") is null &&
            badge.GetAttribute("aria-label")?.Contains("Founder badge: 7, 5 purple stars", StringComparison.OrdinalIgnoreCase) == true &&
            !badge.TextContent.Contains("117", StringComparison.Ordinal),
            "The accessible founder distinction displays 7 followed by five purple stars outside both reputation rows.");
        Expect(badge!.QuerySelector(".founder-badge-value, .reputation-star")!.ClassList.Contains("founder-badge-value"),
            "All five badge icons follow its numeric value.");
    }
}
