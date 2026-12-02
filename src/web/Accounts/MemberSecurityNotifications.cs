using System.Data.Common;

namespace HeroesWatch.Web.Accounts;

internal sealed record ProviderLinkNotice(string EventId, string Provider, string Recipient, string Lease, int Attempts)
{
    public override string ToString() => nameof(ProviderLinkNotice);
}

public sealed partial class AccountStore
{
    private void EnqueueProviderLinked(DbConnection connection, DbTransaction transaction, string memberId, string provider)
    {
        var now = clock.GetUtcNow().ToUnixTimeSeconds();
        using var insert = Command(connection, transaction, """
            INSERT INTO member_security_notifications (event_id, member_id, provider, created_at, next_attempt_at)
            VALUES (@event, @member, @provider, @now, @now);
            """, ("@event", Guid.NewGuid().ToString("N")), ("@member", memberId), ("@provider", provider), ("@now", now));
        insert.ExecuteNonQuery();
    }

    internal ProviderLinkNotice? ClaimProviderLinkNotice()
    {
        var now = clock.GetUtcNow().ToUnixTimeSeconds();
        using var connection = Open();
        // Read before starting a write transaction so an idle worker does not compete with sign-in writers.
        using var find = Command(connection, null, """
            SELECT event_id FROM member_security_notifications
            WHERE next_attempt_at <= @now AND (lease_until IS NULL OR lease_until <= @now)
            ORDER BY next_attempt_at, created_at, event_id LIMIT 1;
            """, ("@now", now));
        if (find.ExecuteScalar() is not string eventId)
            return null;

        var lease = Guid.NewGuid().ToString("N");
        using var transaction = BeginWrite(connection);
        using var claim = Command(connection, transaction, """
            UPDATE member_security_notifications
            SET lease_token = @lease, lease_until = @until
            WHERE event_id = @event AND next_attempt_at <= @now AND (lease_until IS NULL OR lease_until <= @now)
            RETURNING provider, (SELECT email FROM members WHERE id = member_security_notifications.member_id), attempts;
            """, ("@lease", lease), ("@until", now + 120), ("@event", eventId), ("@now", now));
        ProviderLinkNotice? notice;
        using (var row = claim.ExecuteReader())
            notice = row.Read() ? new(eventId, row.GetString(0), row.GetString(1), lease, row.GetInt32(2)) : null;
        transaction.Commit();
        return notice;
    }

    internal void FinishProviderLinkNotice(ProviderLinkNotice notice, bool accepted)
    {
        using var connection = Open();
        using var transaction = BeginWrite(connection);
        if (accepted)
        {
            // The member's existing provider binding makes the event a one-time insert.
            using var remove = Command(connection, transaction, """
                DELETE FROM member_security_notifications WHERE event_id = @event AND lease_token = @lease;
                """, ("@event", notice.EventId), ("@lease", notice.Lease));
            remove.ExecuteNonQuery();
        }
        else
        {
            const int maxExponent = 6;
            var attempts = Math.Min(notice.Attempts, maxExponent);
            var delay = Math.Min(60 << attempts, 3600);
            var next = clock.GetUtcNow().ToUnixTimeSeconds() + delay;
            using var retry = Command(connection, transaction, """
                UPDATE member_security_notifications
                SET attempts = @attempts, next_attempt_at = @next, lease_token = NULL, lease_until = NULL
                WHERE event_id = @event AND lease_token = @lease;
                """, ("@attempts", Math.Min(attempts + 1, maxExponent)), ("@next", next),
                ("@event", notice.EventId), ("@lease", notice.Lease));
            retry.ExecuteNonQuery();
        }
        transaction.Commit();
    }
}

internal sealed class MemberSecurityNotificationWorker(AccountStore store, SignInMail mail, TimeProvider clock,
    ILogger<MemberSecurityNotificationWorker> logger) : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);

    internal async Task<bool> DeliverNextAsync(CancellationToken stoppingToken)
    {
        stoppingToken.ThrowIfCancellationRequested();
        if (!mail.IsConfigured || store.ClaimProviderLinkNotice() is not { } notice)
            return false;

        var accepted = false;
        try
        {
            accepted = await mail.TrySendProviderLinkedAsync(notice.Recipient, notice.Provider, notice.EventId, stoppingToken);
        }
        finally
        {
            store.FinishProviderLinkNotice(notice, accepted);
        }
        return true;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    if (await DeliverNextAsync(stoppingToken))
                        continue;
                }
                catch (Exception error) when (error is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
                {
                    logger.LogWarning("A member security notification could not be processed ({ErrorType}).", error.GetType().Name);
                }
                await Task.Delay(PollInterval, clock, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
