using System.Net;
using System.Net.Mail;
using Studiofed.Web.Options;
using Microsoft.Extensions.Options;

namespace Studiofed.Web.Services;

public sealed class SmtpEmailSender(IOptions<EmailOptions> emailOptions, ILogger<SmtpEmailSender> logger) : IEmailSender
{
    public async Task SendAsync(EmailMessage message, CancellationToken cancellationToken = default)
    {
        var options = emailOptions.Value;
        if (!options.Enabled)
        {
            logger.LogDebug("Email disabled; skipping send to {Recipient} for {Subject}", message.To, message.Subject);
            return;
        }

        if (string.IsNullOrWhiteSpace(options.SmtpHost) || string.IsNullOrWhiteSpace(options.FromAddress))
        {
            logger.LogWarning("Email is enabled but SMTP host or from address is not configured.");
            return;
        }

        using var smtpClient = new SmtpClient(options.SmtpHost, options.SmtpPort)
        {
            EnableSsl = options.UseSsl,
            DeliveryMethod = SmtpDeliveryMethod.Network
        };

        if (!string.IsNullOrWhiteSpace(options.SmtpUsername))
        {
            smtpClient.Credentials = new NetworkCredential(options.SmtpUsername, options.SmtpPassword ?? string.Empty);
        }

        using var mailMessage = new MailMessage
        {
            From = string.IsNullOrWhiteSpace(options.FromDisplayName)
                ? new MailAddress(options.FromAddress)
                : new MailAddress(options.FromAddress, options.FromDisplayName),
            Subject = message.Subject,
            Body = message.BodyText,
            IsBodyHtml = false
        };

        mailMessage.To.Add(new MailAddress(message.To));
        await smtpClient.SendMailAsync(mailMessage, cancellationToken);
    }
}

