using Studiofed.Web.Models;

namespace Studiofed.Web.Services;

/// <summary>A stored report, and links to what it names, for the email about it.</summary>
public sealed record ReportNotice(ModerationReport Report, IReadOnlyList<string> Links);

/// <summary>
/// Writes the emails the server sends. Each is queued with the caller's next save, so it's sent if, and only if, what it's
/// about was saved: queue it before that save.
/// </summary>
public interface IEmailNotificationService
{
    Task QueuePasswordResetAsync(LocalUser user, string resetToken, DateTimeOffset expiresUtc, CancellationToken cancellationToken = default);
    Task QueueRemoteModerationReportAsync(string remoteActorId, IReadOnlyList<ReportNotice> reports, CancellationToken cancellationToken = default);

    /// <summary>The link that confirms a new account's email address.</summary>
    Task QueueEmailConfirmationAsync(string email, string username, string confirmLink, CancellationToken cancellationToken = default);

    /// <summary>The link that confirms an account's new address, sent to that address.</summary>
    Task QueueEmailChangeAsync(string newEmail, string username, string confirmLink, CancellationToken cancellationToken = default);

    /// <summary>Tells an account's current address that it's being changed.</summary>
    Task QueueEmailChangeNoticeAsync(string currentEmail, string username, string newEmail, CancellationToken cancellationToken = default);

    /// <summary>Tells admins an application is waiting for review (or the applicant has answered a question).</summary>
    Task QueueSignUpForReviewAsync(SignUp signUp, bool answered, string reviewLink, CancellationToken cancellationToken = default);

    Task QueueSignUpApprovedAsync(string email, string username, string signInLink, CancellationToken cancellationToken = default);

    Task QueueSignUpRejectedAsync(string email, string username, string? message, CancellationToken cancellationToken = default);

    /// <summary>An admin's question about an application, with the link to answer it.</summary>
    Task QueueSignUpQuestionAsync(string email, string username, string message, string replyLink, CancellationToken cancellationToken = default);

    /// <summary>Tells an account that a policy changed (the terms of service, as on Mastodon).</summary>
    Task QueuePolicyChangeAsync(string email, string username, string title, DateOnly? effectiveDate, string? changelog, string pageLink, CancellationToken cancellationToken = default);
}

