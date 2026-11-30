using HeroesWatch.Web.Accounts;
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
        Expect(store.GetReputation(member.Id) is { LocalPoints: 0, TotalPoints: 0, FollowedHandle: null, Stars: 2, IsFounder: false },
            "A new account starts with two reputation stars, zero local points and no external source.");
        CheckStarProgression();
        CheckPermanentProfileHandles(store);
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
        Expect(store.GetReputation(member.Id) is { LocalPoints: 0, TotalPoints: null, Forum: null, Stars: 2 } unknown &&
            unknown.FollowedHandle == SavedHandle, "The local starting rank appears while the unknown forum total waits.");

        var newcomer = AddMember(store, "newcomer@example.test");
        Expect(store.SetNickname(newcomer.Id, "Fresh Lookout", true) == NicknameResult.Saved &&
            store.GetSavedCommunityProfile(newcomer.Id) == "Fresh Lookout" &&
            store.GetReputation(newcomer.Id).FollowedHandle == "Fresh Lookout" &&
            store.FindMember(newcomer.Id)?.CommunityHandle is null,
            "One-step opt-in can use the new nickname as a private source without proving ownership.");

        CheckAwards(store, member.Id);
        await CheckRefreshesAsync(store, member.Id, clock);

        var restarted = new AccountStore(directory, clock);
        restarted.Initialize();
        var retained = restarted.GetReputation(member.Id);
        Expect(retained is { LocalPoints: -2, TotalPoints: -7, FollowedHandle: SavedHandle } &&
            retained.Forum is { QualityPoints: -5, RedStars: 2 },
            "Local events, follow state, signed points and stars survive an app restart.");

        // The same public name in lower case and decomposed Unicode still denotes the same source.
        restarted.SaveCommunityProfile(member.Id, "e\u0301claireur");
        restarted.Initialize();
        var sameSource = restarted.GetReputation(member.Id);
        Expect(sameSource.Forum is { QualityPoints: -5, RedStars: 2 } &&
            sameSource.Forum.CapturedAt == retained.Forum!.CapturedAt &&
            sameSource.Stars == retained.Stars && sameSource.NextRefreshAt == retained.NextRefreshAt &&
            restarted.TryBeginReputationRefresh(member.Id) is null,
            "Saving the same forum name with different casing or Unicode composition retains its stars, timestamp and cooldown.");

        restarted.SaveCommunityProfile(member.Id, "Replacement Scout");
        Expect(restarted.GetReputation(member.Id) is { FollowedHandle: "Replacement Scout", Forum: null, TotalPoints: null, Stars: 0 },
            "Replacing the selected shortcut starts the new source without borrowing its predecessor's snapshot.");
        Expect(restarted.TryBeginReputationRefresh(member.Id) is null,
            "Switching profile does not evade the existing account refresh cooldown.");
        Expect(restarted.SetReputationFollow(member.Id, null) && restarted.SetReputationFollow(member.Id, null),
            "Withdrawal is safe to repeat.");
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
        Expect(store.SetNickname(second.Id, "HarbourGuide") == NicknameResult.Saved, "The old display name can be reused.");
        Expect(store.GetPublicProfileByHandle("HarbourGuide") == renamed &&
            store.GetPublicProfileForMember(second.Id) == (secondGenerated with { DisplayName = "HarbourGuide" }),
            "Reusing a display name retains the second member's safe URL and cannot take over the original.");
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

    private static void CheckStarProgression()
    {
        (int? ForumStars, long LocalPoints, int ExpectedStars)[] cases =
        [
            (null, -1, 1), (null, 0, 2), (null, 1, 3), (null, 3, 5),
            (null, long.MaxValue, 5), (null, long.MinValue, 0),
            (0, 0, 0), (0, 1, 1), (1, 0, 1), (4, 0, 4), (4, 1, 5),
            (8, 0, 8), (8, long.MaxValue, 8), (8, -1, 7), (8, long.MinValue, 0),
            (117, 0, 116), (int.MaxValue, long.MaxValue, 116)
        ];
        foreach (var (forumStars, localPoints, expectedStars) in cases)
        {
            var reading = forumStars is int count
                ? new ForumReputationSnapshot(SavedHandle, 12, count, DateTimeOffset.UnixEpoch)
                : null;
            var reputation = new MemberReputation(localPoints, reading?.Handle, reading, null, null);
            Expect(reputation.Stars == expectedStars && reputation.Forum?.RedStars == forumStars,
                $"With {forumStars?.ToString() ?? "no"} forum stars and {localPoints} local QP, expect {expectedStars} stars.");
        }
    }

    private static void CheckAwards(AccountStore store, string memberId)
    {
        var grant = new ReputationAward("fixture.grant", MemberEmail, 4, "Reviewed fixture map");
        var penalty = new ReputationAward("fixture.penalty", MemberEmail, -6, "Corrected fixture award");
        Expect(store.AwardReputation([grant, grant, penalty]) == 2,
            "Identical duplicate events within the same batch count once.");
        Expect(store.AwardReputation([grant, penalty]) == 0 &&
            store.GetReputation(memberId) is { LocalPoints: -2, TotalPoints: null, Stars: 0 },
            "Replaying the award batch preserves signed local reputation while the forum reading is pending.");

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
        store.FinishReputationRefresh(first, new(SavedHandle, 0, 0));
        var zero = store.GetReputation(memberId);
        Expect(store.GetSavedCommunityProfile(memberId) == SavedHandle &&
            zero is { TotalPoints: -2, Forum: { QualityPoints: 0, RedStars: 0 } },
            "A spelling-only save preserves the in-flight read; a genuine zero combines with local points.");

        clock.Advance(TimeSpan.FromHours(24) - TimeSpan.FromSeconds(1));
        Expect(store.TryBeginReputationRefresh(memberId) is null, "A successful refresh waits one day.");
        clock.Advance(TimeSpan.FromSeconds(1));
        var contenders = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ =>
            Task.Run(() => store.TryBeginReputationRefresh(memberId))));
        var active = contenders.OfType<ReputationRefreshLease>().ToArray();
        Expect(active.Length == 1, "Only one request may refresh the same member concurrently.");
        store.FinishReputationRefresh(active[0], null);
        var failed = store.GetReputation(memberId);
        Expect(failed.LastFailureAt is not null && failed.Forum == zero.Forum && failed.TotalPoints == -2 && failed.Stars == 0,
            "A lost public response keeps the complete last good snapshot and combined total.");
        var retry = failed.NextRefreshAt ??
            throw new InvalidOperationException("A failed refresh should expose a retry time.");
        Expect(retry - clock.GetUtcNow() >= TimeSpan.FromHours(1), "A failed refresh waits at least one hour.");
        clock.Advance(retry - clock.GetUtcNow() - TimeSpan.FromSeconds(1));
        Expect(store.TryBeginReputationRefresh(memberId) is null, "The failed refresh cooldown is enforced.");
        clock.Advance(TimeSpan.FromSeconds(1));

        var next = RequireLease(store, memberId);
        store.FinishReputationRefresh(active[0], new(SavedHandle, 99, 9));
        Expect(store.GetReputation(memberId).Forum == zero.Forum, "An older request cannot replace a current snapshot.");
        store.FinishReputationRefresh(next, new("Different Forum Profile", 99, 9));
        var refused = store.GetReputation(memberId);
        Expect(refused.Forum == zero.Forum, "Reputation for another forum handle cannot replace the good snapshot.");
        clock.Advance(refused.NextRefreshAt!.Value - clock.GetUtcNow());

        var replacement = RequireLease(store, memberId);
        store.FinishReputationRefresh(replacement, new(SavedHandle, -5, 2));
        Expect(store.GetReputation(memberId) is { TotalPoints: -7, Forum: { QualityPoints: -5, RedStars: 2 } },
            "The next valid reply replaces both prior public values and allows signed combined totals.");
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
