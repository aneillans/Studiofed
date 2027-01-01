using System.Globalization;
using System.Text;
using Studiofed.Web.Models;
using Studiofed.Web.Options;
using Microsoft.Extensions.Options;

namespace Studiofed.Web.Services;

public sealed class EmailNotificationService(
    OutgoingEmails outgoing,
    IAdminRecipientResolver adminRecipientResolver,
    IOptions<EmailOptions> emailOptions,
    ILogger<EmailNotificationService> logger,
    IOptions<FederationOptions>? federationOptions = null,
    Branding? branding = null) : IEmailNotificationService
{
    private async Task<string> SiteNameAsync(CancellationToken cancellationToken)
        => branding is null ? Branding.DefaultName : await branding.NameAsync(cancellationToken);

    public async Task QueuePasswordResetAsync(LocalUser user, string resetToken, DateTimeOffset expiresUtc, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(user.Email))
        {
            return;
        }

        var options = emailOptions.Value;
        // Without a configured reset page, the sign-in page at the public address takes the token.
        var resetBase = !string.IsNullOrWhiteSpace(options.PasswordResetBaseUrl) ? options.PasswordResetBaseUrl
            : federationOptions?.Value.PublicBaseUrl is { Length: > 0 } publicUrl ? publicUrl.TrimEnd('/') + "/auth"
            : string.Empty;
        var siteName = await SiteNameAsync(cancellationToken);
        var body = BuildPasswordResetBody(siteName, resetBase, user.Username, resetToken, expiresUtc);
        outgoing.Add(user.Email, $"{siteName} password reset", body, expiresUtc);
    }

    public async Task QueueRemoteModerationReportAsync(string remoteActorId, IReadOnlyList<ReportNotice> reports, CancellationToken cancellationToken = default)
    {
        if (!emailOptions.Value.NotifyAdminsOnRemoteReport)
        {
            return;
        }

        var recipients = await adminRecipientResolver.GetAdminRecipientsAsync(cancellationToken);
        if (recipients.Count == 0)
        {
            logger.LogDebug("Remote report {ReportId} received but no admin recipients are configured.", reports[0].Report.Id);
            return;
        }

        var siteName = await SiteNameAsync(cancellationToken);
        var body = BuildRemoteReportBody(siteName, remoteActorId, reports);
        var subject = $"{siteName} remote moderation report received";
        foreach (var recipient in recipients)
        {
            outgoing.Add(recipient, subject, body);
        }
    }

    public Task QueueEmailConfirmationAsync(string email, string username, string confirmLink, CancellationToken cancellationToken = default)
    {
        return outgoing.AddLatestAsync($"sign-up:{username}", email, "Confirm your email address", $"""
            Hello {username},

            Follow this link to confirm your email address and finish signing up:
            {confirmLink}

            If you didn't sign up, ignore this email; the sign-up is deleted if it isn't confirmed.
            """, cancellationToken: cancellationToken);
    }

    public Task QueueEmailChangeAsync(string newEmail, string username, string confirmLink, CancellationToken cancellationToken = default)
    {
        return outgoing.AddLatestAsync($"email-change:{username}", newEmail, "Confirm your new email address", $"""
            Hello {username},

            Follow this link to use this address for your account:
            {confirmLink}

            The link works for {EmailChanges.LinkLifetime.TotalDays:0} days. Until then your account keeps its old address. If you didn't ask for this, ignore this email.
            """, DateTimeOffset.UtcNow + EmailChanges.LinkLifetime, cancellationToken);
    }

    public Task QueueEmailChangeNoticeAsync(string currentEmail, string username, string newEmail, CancellationToken cancellationToken = default)
    {
        outgoing.Add(currentEmail, "Your email address is being changed", $"""
            Hello {username},

            The email address for your account is being changed to {newEmail}. It changes once the link sent there is opened.

            If this wasn't you, change or reset your password now: that cancels it.
            """);
        return Task.CompletedTask;
    }

    public async Task QueueSignUpForReviewAsync(SignUp signUp, bool answered, string reviewLink, CancellationToken cancellationToken = default)
    {
        var recipients = await adminRecipientResolver.GetAdminRecipientsAsync(cancellationToken);
        var body = new StringBuilder();
        body.AppendLine(answered
            ? $"{signUp.Username} has answered your question about their application."
            : $"{signUp.Username} ({signUp.Email}) has applied for an account.");
        if (!answered && !string.IsNullOrWhiteSpace(signUp.Reason))
        {
            body.AppendLine();
            body.AppendLine("Why they want to join:");
            body.AppendLine(signUp.Reason);
        }

        body.AppendLine();
        body.AppendLine(CultureInfo.InvariantCulture, $"Review it: {reviewLink}");
        foreach (var recipient in recipients)
        {
            outgoing.Add(recipient, answered ? $"{signUp.Username} answered your question" : $"New account to review: {signUp.Username}", body.ToString());
        }
    }

    public Task QueueSignUpApprovedAsync(string email, string username, string signInLink, CancellationToken cancellationToken = default)
    {
        outgoing.Add(email, "Your account is ready", $"""
            Hello {username},

            Your account has been approved. Sign in here:
            {signInLink}
            """);
        return Task.CompletedTask;
    }

    public Task QueueSignUpRejectedAsync(string email, string username, string? message, CancellationToken cancellationToken = default)
    {
        var body = new StringBuilder();
        body.AppendLine(CultureInfo.InvariantCulture, $"Hello {username},");
        body.AppendLine();
        body.AppendLine("Your application for an account wasn't approved.");
        if (!string.IsNullOrWhiteSpace(message))
        {
            body.AppendLine();
            body.AppendLine(message);
        }

        outgoing.Add(email, "About your application", body.ToString());
        return Task.CompletedTask;
    }

    public Task QueueSignUpQuestionAsync(string email, string username, string message, string replyLink, CancellationToken cancellationToken = default)
    {
        outgoing.Add(email, "A question about your application", $"""
            Hello {username},

            Before your account is approved, we'd like to know:

            {message}

            Answer here: {replyLink}
            """);
        return Task.CompletedTask;
    }

    public Task QueuePolicyChangeAsync(string email, string username, string title, DateOnly? effectiveDate, string? changelog, string pageLink, CancellationToken cancellationToken = default)
    {
        var body = new StringBuilder();
        body.AppendLine(CultureInfo.InvariantCulture, $"Hello {username},");
        body.AppendLine();
        body.AppendLine(effectiveDate is { } date
            ? $"We've updated our {title}. The new version applies from {date:d MMMM yyyy}."
            : $"We've updated our {title}.");
        if (!string.IsNullOrWhiteSpace(changelog))
        {
            body.AppendLine();
            body.AppendLine("What's changed:");
            body.AppendLine(changelog);
        }

        body.AppendLine();
        body.AppendLine(CultureInfo.InvariantCulture, $"Read it here: {pageLink}");
        outgoing.Add(email, $"Updates to our {title}", body.ToString(), bulk: true);
        return Task.CompletedTask;
    }

    private static string BuildPasswordResetBody(string siteName, string resetBaseUrl, string username, string resetToken, DateTimeOffset expiresUtc)
    {
        var sb = new StringBuilder();
        sb.AppendLine(CultureInfo.InvariantCulture, $"Hello {username},");
        sb.AppendLine();
        sb.AppendLine(CultureInfo.InvariantCulture, $"A password reset was requested for your {siteName} account.");
        sb.AppendLine(CultureInfo.InvariantCulture, $"This token expires at {expiresUtc:O}.");

        if (!string.IsNullOrWhiteSpace(resetBaseUrl))
        {
            var separator = resetBaseUrl.Contains('?') ? '&' : '?';
            sb.AppendLine(CultureInfo.InvariantCulture, $"Reset link: {resetBaseUrl}{separator}token={Uri.EscapeDataString(resetToken)}");
        }
        else
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"Reset token: {resetToken}");
        }

        sb.AppendLine();
        sb.AppendLine("If you did not request this, you can ignore this email.");
        return sb.ToString();
    }

    private static string BuildRemoteReportBody(string siteName, string remoteActorId, IReadOnlyList<ReportNotice> reports)
    {
        var sb = new StringBuilder();
        sb.AppendLine(CultureInfo.InvariantCulture, $"A remote moderation report was received by your {siteName} instance.");
        sb.AppendLine();
        sb.AppendLine(CultureInfo.InvariantCulture, $"Remote actor: {remoteActorId}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"Reason: {reports[0].Report.Reason}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"Created (UTC): {reports[0].Report.CreatedUtc:O}");
        foreach (var (report, links) in reports)
        {
            sb.AppendLine();
            sb.AppendLine(CultureInfo.InvariantCulture, $"Report ID: {report.Id}");
            sb.AppendLine(CultureInfo.InvariantCulture, $"Target: {report.TargetActorId}");
            foreach (var link in links)
            {
                sb.AppendLine(link);
            }
        }

        return sb.ToString();
    }
}

