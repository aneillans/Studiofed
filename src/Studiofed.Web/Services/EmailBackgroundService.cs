namespace Studiofed.Web.Services;

/// <summary>Sends queued emails (<see cref="OutgoingEmails"/>). Every replica does, each taking different ones.</summary>
public sealed class EmailBackgroundService(IServiceScopeFactory scopeFactory, ILogger<EmailBackgroundService> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        do
        {
            try
            {
                using (var scope = scopeFactory.CreateScope())
                {
                    await scope.ServiceProvider.GetRequiredService<OutgoingEmails>().DropExpiredAsync(stoppingToken);
                }

                bool more;
                do
                {
                    using var scope = scopeFactory.CreateScope();
                    more = await scope.ServiceProvider.GetRequiredService<OutgoingEmails>().SendNextAsync(stoppingToken);
                }
                while (more);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                // The database isn't reachable, or similar: try again on the next tick.
                logger.LogError(ex, "Sending queued emails failed");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
