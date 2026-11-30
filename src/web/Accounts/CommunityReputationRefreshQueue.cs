using System.Threading.Channels;

namespace HeroesWatch.Web.Accounts;

public sealed class CommunityReputationRefreshQueue(AccountStore store, CommunityReputationReader reader,
    TimeProvider clock, ILogger<CommunityReputationRefreshQueue> logger) : BackgroundService
{
    private readonly Lock gate = new();
    private readonly Dictionary<string, TaskCompletionSource> pending = new(StringComparer.Ordinal);
    private readonly Channel<string> members = Channel.CreateBounded<string>(new BoundedChannelOptions(32)
    {
        SingleReader = true
    });

    internal void QueueIfDue(string memberId, MemberReputation current)
    {
        if (!AccountStore.CanImportForumReputation(current.FollowedHandle) || current.NextRefreshAt > clock.GetUtcNow())
            return;

        lock (gate)
        {
            if (!pending.ContainsKey(memberId) && members.Writer.TryWrite(memberId))
                pending.Add(memberId, new(TaskCreationOptions.RunContinuationsAsynchronously));
        }
    }

    internal Task WaitForPendingAsync(string memberId)
    {
        lock (gate)
            return pending.TryGetValue(memberId, out var completion) ? completion.Task : Task.CompletedTask;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var memberId in members.Reader.ReadAllAsync(stoppingToken))
            {
                try
                {
                    stoppingToken.ThrowIfCancellationRequested();
                    await RefreshAsync(memberId, stoppingToken);
                }
                catch (Exception error) when (error is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
                {
                    logger.LogWarning("A community reputation refresh failed ({ErrorType}).", error.GetType().Name);
                }
                finally
                {
                    lock (gate)
                    {
                        if (pending.Remove(memberId, out var completion))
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
        }
    }

    private async Task RefreshAsync(string memberId, CancellationToken cancellationToken)
    {
        // Recheck eligibility when processing starts. A disconnect while queued prevents any network request.
        if (store.TryBeginReputationRefresh(memberId) is not { } lease)
            return;

        PublicForumReputation? reading = null;
        try
        {
            if (AccountStore.CanImportForumReputation(lease.Handle))
                reading = await reader.ReadAsync(lease.Handle, cancellationToken);
        }
        finally
        {
            store.FinishReputationRefresh(lease, reading);
        }
    }
}
