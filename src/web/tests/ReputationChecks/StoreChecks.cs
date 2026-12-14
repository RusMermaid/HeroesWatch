using HeroesWatch.Web.Accounts;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using static HeroesWatch.ReputationChecks.Program;

namespace HeroesWatch.ReputationChecks;

internal static class StoreChecks
{
    private const string MemberEmail = "Scout@example.test";
    private const string SavedHandle = "Éclaireur";

    public static async Task RunAsync(string directory)
    {
        var clock = new FixtureClock();
        var store = new AccountStore(directory, clock);
        store.Initialize();
        var member = AddMember(store, MemberEmail);
        Expect(store.GetReputation(member.Id) is { LocalPoints: 0, NewsReputation: 0, FollowedHandle: null, Forum: null, HasFounderBadge: false, Status: MemberStatus.Member },
            "A new account has zero News Reputation and no forum observation.");
        CheckPermanentProfileHandles(store);
        CheckApprovedFollows(store);
        Expect(!store.SetReputationFollow(member.Id, "Unselected Profile"),
            "The member must select their existing shortcut or approved profile before following.");

        store.SaveCommunityProfile(member.Id, SavedHandle);
        Expect(store.GetReputation(member.Id).FollowedHandle is null, "Saving a private bookmark does no network work by itself.");
        Expect(store.SetNickname(member.Id, "Evening Scout", true, "Other Saved Handle") ==
            NicknameResult.InvalidCommunityHandle, "Stale consent to a different shortcut is refused.");
        Expect(store.FindMember(member.Id)?.Nickname is null, "Stale consent cannot set the nickname.");
        Expect(store.SetNickname(member.Id, "Evening Scout", true, SavedHandle) == NicknameResult.Saved,
            "One save can choose a nickname and follow an explicitly selected shortcut.");
        Expect(store.FindMember(member.Id) is { Nickname: "Evening Scout", CommunityHandle: null },
            "Public reputation never verifies the forum identity.");
        Expect(store.GetSavedCommunityProfile(member.Id) == SavedHandle, "The chosen shortcut stays private.");
        Expect(store.GetReputation(member.Id) is { LocalPoints: 0, NewsReputation: 0, Forum: null } unknown &&
            unknown.FollowedHandle == SavedHandle, "A pending forum reading is distinct from zero News Reputation.");

        var newcomer = AddMember(store, "newcomer@example.test");
        Expect(store.SetNickname(newcomer.Id, "Fresh Lookout", true) == NicknameResult.Saved &&
            store.GetSavedCommunityProfile(newcomer.Id) == "Fresh Lookout" &&
            store.GetReputation(newcomer.Id).FollowedHandle == "Fresh Lookout" &&
            store.FindMember(newcomer.Id)?.CommunityHandle is null,
            "One-step opt-in can use the new nickname as a private source without proving ownership.");

        var otherTab = AddMember(store, "other-tab@example.test");
        store.SaveCommunityProfile(otherTab.Id, SavedHandle);
        Expect(store.SetReputationFollow(otherTab.Id, SavedHandle), "The second tab chose a forum source.");
        var firstRead = store.TryBeginReputationRefresh(otherTab.Id)!;
        store.FinishReputationRefresh(firstRead, new(SavedHandle, 4, 3, IsAuthenticated: true));
        var afterSelection = store.GetReputation(otherTab.Id);
        Expect(afterSelection.Forum?.QualityPoints == 4 &&
               store.SetNickname(otherTab.Id, "Older Tab", false) == NicknameResult.Saved &&
               store.GetReputation(otherTab.Id) == afterSelection,
               "An older unchecked nickname form cannot erase a newly selected source or score.");

        CheckAwards(store, member.Id);
        await CheckRefreshesAsync(store, member.Id, clock);
        await CheckPausedUpdatesAsync(Path.Combine(directory, "paused-updates"));

        // A v3 account database already contains the forum cache, aliases and award ledger.
        using (var previous = new SqliteConnection(new SqliteConnectionStringBuilder
               { DataSource = Path.Combine(directory, "accounts.sqlite3") }.ToString()))
        {
            previous.Open();
            using var version = previous.CreateCommand();
            version.CommandText = """
                DROP TABLE member_security_notifications;
                DROP TABLE member_sessions;
                DROP TABLE member_forum_public_privacy;
                DROP TABLE email_daily_admission;
                DROP INDEX email_issuance_by_requester;
                DROP INDEX email_challenges_by_expiry;
                ALTER TABLE email_issuance DROP COLUMN requester_key;
                ALTER TABLE email_issuance DROP COLUMN admission_tier;
                ALTER TABLE member_forum_reputation DROP COLUMN updates_paused;
                ALTER TABLE member_forum_reputation DROP COLUMN authenticated_source;
                DROP TABLE member_statuses;
                PRAGMA user_version = 3;
                """;
            version.ExecuteNonQuery();
        }
        var restarted = new AccountStore(directory, clock);
        restarted.Initialize();
        Expect(restarted.GetPublicProfileForMember(member.Id) is { Status: MemberStatus.Member, HasFounderBadge: false },
            "Upgrading an existing member defaults to Member without assigning any special status.");
        var retained = restarted.GetReputation(member.Id);
        Expect(retained is { LocalPoints: -2, NewsReputation: 0, FollowedHandle: SavedHandle } &&
            retained.Forum is { QualityPoints: -5, RedStars: 2 },
            "Local events, follow state, signed points and stars survive an app restart.");

        // The same public name in lower case and decomposed Unicode still denotes the same source.
        restarted.SaveCommunityProfile(member.Id, "e\u0301claireur");
        restarted.Initialize();
        var sameSource = restarted.GetReputation(member.Id);
        Expect(sameSource.Forum is { QualityPoints: -5, RedStars: 2 } &&
            sameSource.Forum.CapturedAt == retained.Forum!.CapturedAt &&
            sameSource.NewsReputation == 0 && sameSource.NextRefreshAt == retained.NextRefreshAt &&
            restarted.TryBeginReputationRefresh(member.Id) is null,
            "Saving the same forum name with different casing or Unicode composition retains its stars, timestamp and cooldown.");

        restarted.SaveCommunityProfile(member.Id, "Replacement Scout");
        Expect(restarted.GetReputation(member.Id) is { FollowedHandle: null, Forum: null, NewsReputation: 0, HasFollowDecision: true },
            "Replacing a followed shortcut withdraws the old source and requires explicit consent to check the new handle.");
        Expect(restarted.SetReputationFollow(member.Id, "Replacement Scout"), "The new shortcut can be deliberately followed.");
        Expect(restarted.TryBeginReputationRefresh(member.Id) is null,
            "Switching profile does not evade the existing account refresh cooldown.");
        clock.Advance(TimeSpan.FromDays(1));
        Expect(restarted.TryBeginReputationRefresh(member.Id, SavedHandle, verifiedOnly: false) is null &&
            restarted.TryBeginReputationRefresh(member.Id, "Replacement Scout", verifiedOnly: true) is null &&
            restarted.TryBeginReputationRefresh(member.Id, "Replacement Scout", verifiedOnly: false) is not null,
            "Only a deliberate private request for the current source can obtain its refresh lease.");
        Expect(restarted.SetReputationFollow(member.Id, null) && restarted.SetReputationFollow(member.Id, null),
            "Withdrawal is safe to repeat.");
    }

    private static async Task CheckPausedUpdatesAsync(string directory)
    {
        const string verified = "Étoile";
        const string bookmark = "Private Lookout";
        var clock = new FixtureClock();
        var store = new AccountStore(directory, clock);
        store.Initialize();
        var member = AddMember(store, "paused@example.test");
        var id = member.Id;
        Expect(!store.SetReputationUpdatesPaused(id, true, verified),
            "Pausing cannot create a follow or a reading.");
        store.ImportCommunityRoster([new(member.Email, verified)]);
        store.SaveCommunityProfile(id, bookmark);
        store.FinishReputationRefresh(RequireLease(store, id), new(verified, 4, 3, IsAuthenticated: true));
        var active = store.GetReputation(id);
        var published = store.GetPublicProfileForMember(id);
        Expect(published is { VerifiedForumHandle: verified, ForumReading: { QualityPoints: 4, RedStars: 3 } } &&
            !store.SetReputationUpdatesPaused(id, true, bookmark) &&
            store.SetReputationUpdatesPaused(id, true, "e\u0301TOILE") &&
            store.SetReputationUpdatesPaused(id, true, verified),
            "Pause is bound to the selected source and accepts its equivalent normalized spelling.");
        var paused = active with { UpdatesPaused = true, NextRefreshAt = null };
        Expect(store.GetReputation(id) == paused && store.GetPublicProfileForMember(id) == published &&
            store.SetReputationFollow(id, verified) && store.GetReputation(id) == paused,
            "Repeated pause and same-source selection preserve the approved handle, QP, stars and capture time.");
        Expect(store.SetPublicForumReputationVisibility(id, false) &&
            store.SetReputationUpdatesPaused(id, false, verified) &&
            store.GetReputation(id) == (active with { PublicForumReputationHidden = true }) &&
            store.TryBeginReputationRefresh(id) is null && store.SetReputationUpdatesPaused(id, true, verified),
            "An early resume keeps public withdrawal and the original success cooldown.");

        store = new AccountStore(directory, clock);
        store.Initialize();
        clock.Advance(TimeSpan.FromDays(2));
        Expect(store.GetReputation(id) == (paused with { PublicForumReputationHidden = true }) &&
            store.GetPublicProfileForMember(id) is { VerifiedForumHandle: null, ForumReading: null } &&
            store.GetDueVerifiedReputationFollows(32).Count == 0 &&
            store.TryBeginReputationRefresh(id, verified, verifiedOnly: true) is null &&
            store.TryBeginReputationRefresh(id) is null,
            "After a restart and an expired cooldown, a paused hidden source cannot be checked by either route.");

        using var transport = new FixtureForum(name => FixtureForum.Profile(name, 70, 5));
        using var reader = new CommunityReputationReader(transport, clock);
        using var queue = new CommunityReputationRefreshQueue(store, reader, clock,
            NullLogger<CommunityReputationRefreshQueue>.Instance);
        Expect(!queue.QueueIfDue(id, store.GetReputation(id)) && store.SetReputationUpdatesPaused(id, false, verified) &&
            queue.QueueIfDue(id, store.GetReputation(id)), "Only an explicit resume can enqueue the due reading.");
        queue.QueueDueVerifiedFollows();
        Expect(store.SetReputationUpdatesPaused(id, true, verified), "Pause while both requests wait for the worker.");
        await queue.StartAsync(CancellationToken.None);
        await queue.WaitForPendingAsync(id).WaitAsync(TimeSpan.FromSeconds(5));
        await queue.StopAsync(CancellationToken.None);
        Expect(transport.Calls == 0 && store.GetReputation(id).Forum == active.Forum,
            "Queued manual and scheduled jobs recheck the pause before contacting the forum.");

        Expect(store.SetPublicForumReputationVisibility(id, true) && store.GetPublicProfileForMember(id) == published &&
            store.SetReputationUpdatesPaused(id, false, verified), "Visibility can be restored independently of updates.");
        var lease = RequireLease(store, id);
        var deadline = store.GetReputation(id).NextRefreshAt;
        Expect(store.SetReputationUpdatesPaused(id, true, verified), "An outstanding lease can be paused.");
        store.FinishReputationRefresh(lease, null);
        Expect(store.GetReputation(id) == paused && store.SetReputationUpdatesPaused(id, false, verified),
            "A late failure cannot mark a paused reading as failed.");
        store.FinishReputationRefresh(lease, new(verified, 99, 8, IsAuthenticated: true));
        Expect(store.GetReputation(id) == (active with { NextRefreshAt = deadline }) &&
            store.TryBeginReputationRefresh(id) is null, "Resume cannot revive the old lease or skip its cooldown.");

        clock.Advance(TimeSpan.FromHours(1));
        var retry = RequireLease(store, id);
        Expect(store.SetReputationUpdatesPaused(id, false, verified), "Resuming twice is safe.");
        store.FinishReputationRefresh(retry, null);
        var failed = store.GetReputation(id);
        Expect(failed.LastFailureAt == clock.GetUtcNow() && store.SetReputationUpdatesPaused(id, true, verified) &&
            store.SetReputationUpdatesPaused(id, false, verified) && store.GetReputation(id) == failed,
            "Duplicate resume preserves a fresh lease, and pause retains the resulting retry deadline.");
        Expect(store.SetReputationUpdatesPaused(id, true, verified) && store.SetReputationFollow(id, bookmark) &&
            store.GetReputation(id) is { FollowedHandle: bookmark, UpdatesPaused: false, Forum: null } switched &&
            switched.NextRefreshAt == failed.NextRefreshAt && !store.SetReputationUpdatesPaused(id, true, verified) &&
            store.GetPublicProfileForMember(id) is { VerifiedForumHandle: verified, ForumReading: null },
            "A deliberate switch clears old points without granting a stale form control over the new source.");
        Expect(store.SetReputationUpdatesPaused(id, true, bookmark) &&
            !store.SetReputationUpdatesPaused(id, false, verified), "A stale resume cannot start the private source.");
        store.SaveCommunityProfile(id, null);
        Expect(store.GetReputation(id) is { FollowedHandle: null, UpdatesPaused: false, Forum: null } &&
            store.SetReputationFollow(id, verified) && store.GetReputation(id).NextRefreshAt == failed.NextRefreshAt &&
            store.TryBeginReputationRefresh(id) is null,
            "Removing a paused bookmark cannot transfer its reading or bypass the account cooldown.");

        var unnamed = AddMember(store, "unnamed-pause@example.test");
        store.SaveCommunityProfile(unnamed.Id, bookmark);
        Expect(store.SetReputationFollow(unnamed.Id, bookmark) && store.SetReputationUpdatesPaused(unnamed.Id, true, bookmark) &&
            store.SetNickname(unnamed.Id, "New Scribe", false) == NicknameResult.Saved &&
            store.GetReputation(unnamed.Id) is { FollowedHandle: bookmark, UpdatesPaused: true, Forum: null },
            "An old nickname form cannot remove a paused private source awaiting its first reading.");
    }

    private static void CheckApprovedFollows(AccountStore store)
    {
        var optedOut = AddMember(store, "previously-paused@example.test");
        Expect(store.SetReputationFollow(optedOut.Id, null), "The fixture records a prior disconnect.");
        store.ImportCommunityRoster([new(optedOut.Email, "Roster Guide")]);
        Expect(store.FindMember(optedOut.Id)?.CommunityHandle == "Roster Guide" &&
            store.GetReputation(optedOut.Id) is { FollowedHandle: null, HasFollowDecision: true } &&
            store.GetDueVerifiedReputationFollows(32).All(candidate => candidate.MemberId != optedOut.Id) &&
            store.TryBeginReputationRefresh(optedOut.Id, "Roster Guide", verifiedOnly: true) is null,
            "Roster consent can link the identity without overriding a prior follow decision.");

        const string approvedEmail = "roster-guide@example.test";
        const string approvedHandle = "Roster Scribe";
        store.ImportCommunityRoster([new(approvedEmail, approvedHandle)]);
        var approved = AddMember(store, approvedEmail);
        Expect(store.GetReputation(approved.Id).FollowedHandle == approvedHandle &&
            store.GetDueVerifiedReputationFollows(32).Contains((approved.Id, approvedHandle)),
            "A verified email matching earlier roster consent starts an eligible follow at signup.");
    }

    private static void CheckPermanentProfileHandles(AccountStore store)
    {
        var original = AddMember(store, "public-owner@example.test");
        var second = AddMember(store, "public-peer@example.test");
        var generated = store.GetPublicProfileForMember(original.Id) ?? throw new InvalidOperationException("Missing profile.");
        Expect(generated.Handle != original.Id && !generated.DisplayName.Contains('@') &&
            store.GetPublicProfileByHandle(generated.Handle) == generated,
            "A new account has a distinct public identifier before it chooses a nickname.");
        Expect(store.SetNickname(original.Id, "HarbourGuide") == NicknameResult.Saved &&
            store.SetNickname(original.Id, "MeadowGuide") == NicknameResult.Saved, "The owner can rename the profile.");
        var renamed = store.GetPublicProfileByHandle("harbourguide");
        Expect(renamed is { Handle: "MeadowGuide" } && store.GetPublicProfileByHandle(generated.Handle) == renamed,
            "The generated URL and old vanity spelling resolve to the new canonical name.");
        var secondGenerated = store.GetPublicProfileForMember(second.Id)!;
        Expect(store.SetNickname(second.Id, "HarbourGuide") == NicknameResult.ReservedPublicAddress,
            "A previously owned public name cannot become another member's display name.");
        Expect(store.GetPublicProfileByHandle("HarbourGuide") == renamed &&
            store.GetPublicProfileForMember(second.Id) == secondGenerated,
            "Refusing the reserved name preserves both profiles and the original owner's permanent URL.");
        Expect(store.SetNickname(original.Id, "lookout@example.test") == NicknameResult.Saved &&
            store.GetPublicProfileForMember(original.Id) == generated && store.GetPublicProfileByHandle("lookout@example.test") is null,
            "An email-shaped nickname cannot leak through public names, handles or aliases.");

        var late = AddMember(store, "late-approval@example.test");
        var initial = store.GetPublicProfileForMember(late.Id)!;
        store.ImportCommunityRoster([new(late.Email, "Map Scribe")]);
        Expect(store.GetPublicProfileForMember(late.Id) is { Handle: "Map-Scribe", DisplayName: "Map Scribe" } promoted &&
            store.GetPublicProfileByHandle(initial.Handle) == promoted,
            "Late approved roster naming promotes the profile and preserves its original URL.");
    }

    private static void CheckAwards(AccountStore store, string memberId)
    {
        var grant = new ReputationAward("fixture.grant", MemberEmail, 4, "Reviewed fixture map");
        var penalty = new ReputationAward("fixture.penalty", MemberEmail, -6, "Corrected fixture award");
        Expect(store.AwardReputation([grant, grant, penalty]) == 2,
            "Identical duplicate events within the same batch count once.");
        Expect(store.AwardReputation([grant, penalty]) == 0 &&
            store.GetReputation(memberId) is { LocalPoints: -2, NewsReputation: 0, Forum: null },
            "Replaying a legacy award batch preserves its signed ledger total without awarding News Reputation.");

        ExpectRejected(() => store.AwardReputation([
            new("fixture.partial", MemberEmail, 9, "First valid row"),
            new("fixture.unknown", "unknown@example.test", 2, "Unknown member"),
        ]));
        ExpectRejected(() => store.AwardReputation([grant with { Points = 3 }]));
        ExpectRejected(() => store.AwardReputation([new("fixture.zero", MemberEmail, 0, "Zero event")]));
        Expect(store.GetReputation(memberId).LocalPoints == -2,
            "Unknown owners, conflicting event IDs and zero events leave earlier points intact.");
    }

    private static async Task CheckRefreshesAsync(AccountStore store, string memberId, FixtureClock clock)
    {
        var first = RequireLease(store, memberId);
        store.SaveCommunityProfile(memberId, "e\u0301claireur");
        store.FinishReputationRefresh(first, new(SavedHandle, 0, 0, IsAuthenticated: true));
        var zero = store.GetReputation(memberId);
        Expect(store.GetSavedCommunityProfile(memberId) == SavedHandle &&
            zero is { NewsReputation: 0, Forum: { QualityPoints: 0, RedStars: 0 } },
            "A spelling-only save preserves the in-flight reading of genuine zero QP and zero stars.");

        clock.Advance(TimeSpan.FromHours(24) - TimeSpan.FromSeconds(1));
        Expect(store.TryBeginReputationRefresh(memberId) is null, "A successful refresh waits one day.");
        clock.Advance(TimeSpan.FromSeconds(1));
        var contenders = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ =>
            Task.Run(() => store.TryBeginReputationRefresh(memberId))));
        var active = contenders.OfType<ReputationRefreshLease>().ToArray();
        Expect(active.Length == 1, "Only one request may refresh the same member concurrently.");
        store.FinishReputationRefresh(active[0], null);
        var failed = store.GetReputation(memberId);
        Expect(failed.LastFailureAt is not null && failed.Forum == zero.Forum && failed.LocalPoints == -2 && failed.NewsReputation == 0,
            "A failed refresh keeps the last good snapshot and the independent ledger.");
        var retry = failed.NextRefreshAt ??
            throw new InvalidOperationException("A failed refresh should expose a retry time.");
        Expect(retry - clock.GetUtcNow() >= TimeSpan.FromHours(1), "A failed refresh waits at least one hour.");
        clock.Advance(retry - clock.GetUtcNow() - TimeSpan.FromSeconds(1));
        Expect(store.TryBeginReputationRefresh(memberId) is null, "The failed refresh cooldown is enforced.");
        clock.Advance(TimeSpan.FromSeconds(1));

        var next = RequireLease(store, memberId);
        store.FinishReputationRefresh(active[0], new(SavedHandle, 99, 9, IsAuthenticated: true));
        Expect(store.GetReputation(memberId).Forum == zero.Forum, "An older request cannot replace a current snapshot.");
        store.FinishReputationRefresh(next, new("Different Forum Profile", 99, 9, IsAuthenticated: true));
        var refused = store.GetReputation(memberId);
        Expect(refused.Forum == zero.Forum, "Reputation for another forum handle cannot replace the good snapshot.");
        clock.Advance(refused.NextRefreshAt!.Value - clock.GetUtcNow());

        var replacement = RequireLease(store, memberId);
        store.FinishReputationRefresh(replacement, new(SavedHandle, -5, 2, IsAuthenticated: true));
        Expect(store.GetReputation(memberId) is { LocalPoints: -2, NewsReputation: 0, Forum: { QualityPoints: -5, RedStars: 2 } },
            "The next valid reply preserves signed QP and the observed star count independently of the ledger.");
    }

    private static ReputationRefreshLease RequireLease(AccountStore store, string memberId) =>
        store.TryBeginReputationRefresh(memberId) ??
        throw new InvalidOperationException("The test member should be eligible for a refresh.");

    private static void ExpectRejected(Action operation)
    {
        try
        {
            operation();
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException)
        {
            return;
        }
        throw new InvalidOperationException("The invalid local reputation batch was accepted.");
    }
}
