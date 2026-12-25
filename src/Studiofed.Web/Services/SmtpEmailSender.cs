using System.Net;
using System.Net.Mail;
using Studiofed.Web.Options;
using Microsoft.Extensions.Options;

namespace Studiofed.Web.Services;

public sealed class SmtpEmailSender(IOptions<EmailOptions> emailOptions) : IEmailSender
{
    public async Task SendAsync(EmailMessage message, CancellationToken cancellationToken = default)
    {
        var options = emailOptions.Value;
        if (string.IsNullOrWhiteSpace(options.SmtpHost) || string.IsNullOrWhiteSpace(options.FromAddress))
        {
            // It stays queued, and goes once they're set.
            throw new InvalidOperationException("Email is enabled but SMTP host or from address is not configured.");
        }

        if (!MailAddress.TryCreate(options.FromAddress, options.FromDisplayName, out var from))
        {
            // As above: it's not the email that's wrong.
            throw new InvalidOperationException("Email:FromAddress isn't an email address.");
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
            From = from,
            Subject = message.Subject,
            Body = message.BodyText,
            IsBodyHtml = false
        };

        mailMessage.To.Add(new MailAddress(message.To));
        await smtpClient.SendMailAsync(mailMessage, cancellationToken);
    }
}

