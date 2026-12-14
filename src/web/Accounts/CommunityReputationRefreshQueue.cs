using System.Data.Common;
using System.Threading.Channels;

namespace HeroesWatch.Web.Accounts;

public sealed class CommunityReputationRefreshQueue(AccountStore store, CommunityReputationReader reader,
    TimeProvider clock, ILogger<CommunityReputationRefreshQueue> logger) : BackgroundService
{
    private const int Capacity = 32;
    private sealed record RefreshRequest(string MemberId, string Handle, bool VerifiedOnly);

    private readonly Lock gate = new();
    private readonly Dictionary<RefreshRequest, TaskCompletionSource> pending = [];
    private readonly Channel<RefreshRequest> members = Channel.CreateBounded<RefreshRequest>(new BoundedChannelOptions(Capacity)
    {
        SingleReader = true
    });

    internal bool QueueIfDue(string memberId, MemberReputation current) =>
        !current.UpdatesPaused && current.FollowedHandle is { } handle && AccountStore.CanImportForumReputation(handle) &&
        (current.NextRefreshAt is not { } next || next <= clock.GetUtcNow()) &&
        TryQueue(new(memberId, handle, VerifiedOnly: false));

    internal void QueueDueVerifiedFollows()
    {
        // Older private follows do not record whether the member selected them or an old GET started them.
        // Only a roster-verified follow can be refreshed automatically.
        foreach (var (memberId, handle) in store.GetDueVerifiedReputationFollows(Capacity))
            TryQueue(new(memberId, handle, VerifiedOnly: true));
    }

    private bool TryQueue(RefreshRequest request)
    {
        lock (gate)
        {
            if (pending.ContainsKey(request))
                return true;
            if (!members.Writer.TryWrite(request))
                return false;
            pending.Add(request, new(TaskCreationOptions.RunContinuationsAsynchronously));
            return true;
        }
    }

    internal Task WaitForPendingAsync(string memberId)
    {
        lock (gate)
            return Task.WhenAll(pending.Where(item => item.Key.MemberId == memberId).Select(item => item.Value.Task));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var scheduler = ScheduleVerifiedFollowsAsync(stoppingToken);
        try
        {
            await foreach (var request in members.Reader.ReadAllAsync(stoppingToken))
            {
                try
                {
                    stoppingToken.ThrowIfCancellationRequested();
                    await RefreshAsync(request, stoppingToken);
                }
                catch (Exception error) when (error is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
                {
                    logger.LogWarning("A community reputation refresh failed ({ErrorType}).", error.GetType().Name);
                }
                finally
                {
                    lock (gate)
                    {
                        if (pending.Remove(request, out var completion))
                            completion.TrySetResult();
                    }
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            lock (gate)
            {
                members.Writer.TryComplete();
                foreach (var completion in pending.Values)
                    completion.TrySetResult();
                pending.Clear();
            }
            await scheduler;
        }
    }

    private async Task ScheduleVerifiedFollowsAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(5), clock);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    QueueDueVerifiedFollows();
                }
                catch (DbException error)
                {
                    logger.LogWarning("Could not schedule community reputation checks ({ErrorType}).", error.GetType().Name);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async Task RefreshAsync(RefreshRequest request, CancellationToken cancellationToken)
    {
        // Recheck the stored pause, source and cooldown after the wait in the queue.
        if (store.TryBeginReputationRefresh(request.MemberId, request.Handle, request.VerifiedOnly) is not { } lease)
            return;

        PublicForumReputation? reading = null;
        try
        {
            reading = await reader.ReadAsync(lease.Handle, cancellationToken);
        }
        finally
        {
            store.FinishReputationRefresh(lease, reading);
        }
    }
}
