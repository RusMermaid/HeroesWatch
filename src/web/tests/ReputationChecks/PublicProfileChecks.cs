using System.Net;
using AngleSharp.Dom;
using HeroesWatch.Web.Accounts;
using static HeroesWatch.ReputationChecks.Program;

namespace HeroesWatch.ReputationChecks;

internal static partial class AccountChecks
{
    private static async Task CheckAnonymousReadingAsync(AccountStore store, TestBrowser outsider, Member member,
        FixtureForum transport, CommunityReputationRefreshQueue queue, int expectedReputation)
    {
        var profile = store.GetPublicProfileForMember(member.Id) ?? throw new InvalidOperationException("Missing profile.");
        var before = transport.Calls;
        var rendered = await outsider.PageAsync("/u/hero/" + Uri.EscapeDataString(profile.Handle));
        await queue.WaitForPendingAsync(member.Id).WaitAsync(TimeSpan.FromSeconds(10));
        ExpectPublicPage(rendered, profile.DisplayName, expectedReputation);
        var source = store.GetReputation(member.Id).FollowedHandle ?? throw new InvalidOperationException("Missing fixture shortcut.");
        var html = rendered.DocumentElement!.OuterHtml;
        Expect(!html.Contains(member.Email, StringComparison.OrdinalIgnoreCase) && !html.Contains(source, StringComparison.Ordinal),
            "A guest cannot recover the verified email or private bookmark from public HTML or metadata.");
        Expect(transport.Calls == before, "Reading a public profile with overdue forum data must not make a forum request.");
    }

    private static async Task CheckPublicPagesAsync(AccountStore store, TestBrowser outsider, TestBrowser owner,
        TestBrowser other, Member founder, Member verified, FixtureForum transport)
    {
        var before = transport.Calls;
        var newcomer = AddMember(store, "generated-profile@example.test");
        var generated = store.GetPublicProfileForMember(newcomer.Id) ?? throw new InvalidOperationException("Missing generated URL.");
        var generatedUrl = "/u/hero/" + Uri.EscapeDataString(generated.Handle);
        store.SaveCommunityProfile(newcomer.Id, "Private Bookmark Only");
        ExpectPublicPage(await outsider.PageAsync(generatedUrl), generated.DisplayName, 2);
        Expect(store.GetReputation(newcomer.Id).FollowedHandle is null,
            "Anonymous visits cannot opt a member in to a forum source.");

        Expect(store.SetNickname(founder.Id, "RusMermaid") == NicknameResult.Saved, "The founder can choose her public name.");
        const string founderUrl = "/u/hero/RusMermaid";
        ExpectPublicPage(await outsider.PageAsync(founderUrl), "RusMermaid", 117);
        ExpectPublicPage(await other.PageAsync(founderUrl), "RusMermaid", 117);
        var owned = await owner.PageAsync(founderUrl);
        ExpectPublicPage(owned, "RusMermaid", 117, isOwner: true);
        Expect(owned.QuerySelector(".utility-nav > a.member-link")?.GetAttribute("href") == founderUrl,
            "The signed-in founder's menu links straight to her own public page.");
        var otherPublic = store.GetPublicProfileForMember(verified.Id) ?? throw new InvalidOperationException("Missing approved profile.");
        ExpectPublicPage(await outsider.PageAsync("/u/hero/" + Uri.EscapeDataString(otherPublic.Handle)), otherPublic.DisplayName, 4);
        Expect(transport.Calls == before, "Public ranking and ownership lookups never request a forum profile.");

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
        ExpectPublicPage(punctuation, printedName, 2);
        Expect(punctuation.QuerySelector("h1")?.InnerHtml == "Harbour &amp; Cove/Scout" &&
            store.GetPublicProfileByHandle(printedName) is null, "A punctuated name is HTML-encoded and keeps a safe URL.");
        using var missing = await outsider.GetAsync("/u/hero/unknown-fixture-hero");
        Expect(missing.StatusCode == HttpStatusCode.NotFound, "An unknown public hero is a real 404.");
    }

    private static void ExpectPublicPage(IDocument page, string name, int reputation, bool isOwner = false)
    {
        var main = page.QuerySelector("#main-content") ?? throw new InvalidOperationException("Missing profile content.");
        Expect(main.QuerySelector("h1")?.TextContent.Trim() == name &&
            main.QuerySelector("#reputation-heading")?.TextContent.Trim() == "Reputation" &&
            main.QuerySelector(".hero-profile-reputation-count")?.TextContent.Trim() == reputation.ToString() &&
            main.QuerySelectorAll(".reputation-star").Length == 1 &&
            main.QuerySelector(".reputation-star")!.Closest("[aria-hidden=true]") is not null,
            "A public hero has a visible name, Reputation number and one decorative star.");
        var settings = main.QuerySelectorAll("a[href='/account']");
        Expect(settings.Length == (isOwner ? 1 : 0) && (!isOwner || settings[0].TextContent.Trim() == "Account settings"),
            "Only the owner has a separate account settings link on the public page.");
        var text = string.Concat(RankText(main).Where(c => !char.IsWhiteSpace(c)));
        var expected = string.Concat(name.Where(c => !char.IsWhiteSpace(c))) + $"Reputation{reputation}★";
        Expect(text == expected + (isOwner ? "Accountsettings" : "") && main.QuerySelector("form,button,input") is null,
            "The public profile contains only its public identity, score, and the owner's settings link when applicable.");
    }
}
