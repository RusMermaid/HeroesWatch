using HeroesWatch.Web.Accounts;
using static HeroesWatch.ReputationChecks.Program;

namespace HeroesWatch.ReputationChecks;

internal static class StoreChecks
{
    private const string MemberEmail = "Scout@example.test";
    private const string SavedHandle = "Silver Scout";

    public static async Task RunAsync(string directory)
    {
        var clock = new FixtureClock();
        var store = new AccountStore(directory, clock);
        store.Initialize();
        var member = AddMember(store, MemberEmail);
        Expect(store.GetReputation(member.Id) is { LocalPoints: 0, TotalPoints: 0, FollowedHandle: null },
            "A new account has zero local points and no external source.");
        Expect(!store.SetReputationFollow(member.Id, "Unselected Profile"),
            "The member must select their existing shortcut or approved profile before following.");

        store.SaveCommunityProfile(member.Id, SavedHandle);
        Expect(store.GetReputation(member.Id).FollowedHandle is null, "A private bookmark is not consent.");
        Expect(store.SetNickname(member.Id, "Evening Scout", true, "Other Saved Handle") ==
            NicknameResult.InvalidCommunityHandle, "Stale consent to a different shortcut is refused.");
        Expect(store.FindMember(member.Id)?.Nickname is null, "Stale consent cannot set the nickname.");
        Expect(store.SetNickname(member.Id, "Evening Scout", true, SavedHandle) == NicknameResult.Saved,
            "One save can choose a nickname and follow an explicitly selected shortcut.");
        Expect(store.FindMember(member.Id) is { Nickname: "Evening Scout", CommunityHandle: null },
            "Public reputation never verifies the forum identity.");
        Expect(store.GetSavedCommunityProfile(member.Id) == SavedHandle, "The chosen shortcut stays private.");
        Expect(store.GetReputation(member.Id) is { LocalPoints: 0, TotalPoints: null, Forum: null } unknown &&
            unknown.FollowedHandle == SavedHandle, "Unknown forum points cannot be added as a real zero.");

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

        restarted.SaveCommunityProfile(member.Id, "Replacement Scout");
        Expect(restarted.GetReputation(member.Id) is { FollowedHandle: null, Forum: null, TotalPoints: -2 },
            "Replacing the followed private shortcut withdraws the old source and its snapshot.");
        Expect(restarted.SetReputationFollow(member.Id, "Replacement Scout") &&
            restarted.GetReputation(member.Id).TotalPoints is null,
            "Explicitly following a replacement begins without a snapshot.");
        Expect(restarted.TryBeginReputationRefresh(member.Id) is null,
            "Switching profile does not evade the existing account refresh cooldown.");
        Expect(restarted.SetReputationFollow(member.Id, null) && restarted.SetReputationFollow(member.Id, null),
            "Withdrawal is safe to repeat.");
    }

    private static void CheckAwards(AccountStore store, string memberId)
    {
        var grant = new ReputationAward("fixture.grant", MemberEmail, 4, "Reviewed fixture map");
        var penalty = new ReputationAward("fixture.penalty", MemberEmail, -6, "Corrected fixture award");
        Expect(store.AwardReputation([grant, grant, penalty]) == 2,
            "Identical duplicate events within the same batch count once.");
        Expect(store.AwardReputation([grant, penalty]) == 0 &&
            store.GetReputation(memberId) is { LocalPoints: -2, TotalPoints: null },
            "Replaying the award batch does not add points and penalties remain signed.");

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
        store.FinishReputationRefresh(first, new(SavedHandle, 0, 0));
        var zero = store.GetReputation(memberId);
        Expect(zero is { TotalPoints: -2, Forum: { QualityPoints: 0, RedStars: 0 } },
            "An observed zero is a legitimate snapshot and combines with local points.");

        clock.Advance(TimeSpan.FromHours(24) - TimeSpan.FromSeconds(1));
        Expect(store.TryBeginReputationRefresh(memberId) is null, "A successful refresh waits one day.");
        clock.Advance(TimeSpan.FromSeconds(1));
        var contenders = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ =>
            Task.Run(() => store.TryBeginReputationRefresh(memberId))));
        var active = contenders.OfType<ReputationRefreshLease>().ToArray();
        Expect(active.Length == 1, "Only one request may refresh the same member concurrently.");
        store.FinishReputationRefresh(active[0], null);
        var failed = store.GetReputation(memberId);
        Expect(failed.LastFailureAt is not null && failed.Forum == zero.Forum && failed.TotalPoints == -2,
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
