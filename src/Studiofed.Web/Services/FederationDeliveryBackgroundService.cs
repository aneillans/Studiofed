namespace Studiofed.Web.Services;

public sealed class FederationDeliveryBackgroundService(
    IServiceProvider serviceProvider,
    FederationWorkerStatus status,
    ILogger<FederationDeliveryBackgroundService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = serviceProvider.CreateScope();
                var delivery = scope.ServiceProvider.GetRequiredService<IFederationDeliveryService>();
                var delivered = await delivery.DeliverPendingAsync(stoppingToken);
                status.RecordRun(delivered);
                if (delivered > 0)
                {
                    logger.LogInformation("Delivered {DeliveredCount} federated activities.", delivered);
                }
            }
            catch (Exception ex)
            {
                status.RecordError(ex);
                logger.LogError(ex, "Federation delivery worker failed.");
            }

            await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken);
        }
    }
}

