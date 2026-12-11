namespace Studiofed.Web.Services;

public sealed class EmailBackgroundService(
    IEmailQueue emailQueue,
    IEmailSender emailSender,
    ILogger<EmailBackgroundService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var message in emailQueue.DequeueAsync(stoppingToken))
        {
            using var span = Telemetry.StudiofedTelemetry.Source.StartActivity("email send");
            try
            {
                await emailSender.SendAsync(message, stoppingToken);
            }
            catch (Exception ex)
            {
                Telemetry.StudiofedTelemetry.Fail(span, ex);
                logger.LogError(ex, "Failed to send email to {Recipient} with subject {Subject}", message.To, message.Subject);
            }
        }
    }
}

