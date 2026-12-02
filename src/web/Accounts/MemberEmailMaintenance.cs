using System.Data.Common;

namespace HeroesWatch.Web.Accounts;

internal sealed class MemberEmailMaintenance(AccountStore accounts, TimeProvider clock,
    ILogger<MemberEmailMaintenance> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(5), clock);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                accounts.SweepExpiredEmailData();
            }
            catch (DbException)
            {
                logger.LogWarning("Could not remove expired email-code records. Cleanup will retry.");
            }

            var counts = accounts.TakeEmailAdmissionDenials();
            if (counts is { Global: > 0 } or { Reserved: > 0 })
            {
                logger.LogWarning("Email-code service limits reached. Global denials {GlobalDenials}, reservation denials {ReservationDenials}.",
                    counts.Global, counts.Reserved);
            }
            if (counts.Local > 0)
            {
                logger.LogInformation("Email-code requester or recipient limit denials {LocalDenials}.", counts.Local);
            }
        }
    }
}
