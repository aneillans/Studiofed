using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Studiofed.Web.Options;

namespace Studiofed.Web.Services;

/// <summary>What the sign-up page needs to know about how registration works here.</summary>
public sealed record RegistrationInfo(
    string Mode,
    bool InvitesEnabled,
    bool RequireReason,
    bool EmailConfirmation,
    string ClosedMessage,
    int MinPasswordLength,
    int MaxReasonLength);

/// <summary><c>AcceptedPolicies</c>: the person agreed to the server rules, privacy policy and terms, which sign-up requires.</summary>
public sealed record NewSignUp(string Username, string Email, string Password, string? InviteCode, string? Reason, bool AcceptedPolicies);

public enum RegisterOutcome
{
    /// <summary>The account exists and the person is signed in.</summary>
    SignedIn,

    /// <summary>A confirmation email is on its way.</summary>
    ConfirmEmail,

    /// <summary>Waiting for an admin to approve the account.</summary>
    PendingApproval
}

public sealed record RegisterResult(bool Success, string? Error, RegisterOutcome Outcome = RegisterOutcome.SignedIn, string? AccessToken = null, AuthUser? User = null)
{
    public static RegisterResult Fail(string error) => new(false, error);
}

/// <summary>The invite a sign-up link carries, as the sign-up page shows it.</summary>
/// <summary>The invite a sign-up link carries, as the sign-up page shows it. <paramref name="NeedsApproval"/>: an admin still reviews the account.</summary>
public sealed record InviteInfo(string Code, string InvitedBy, string InvitedByName, bool AutoFollow, bool NeedsApproval);

/// <summary>An application as the admin review list shows it.</summary>
public sealed record SignUpSummary(
    Guid Id,
    string Username,
    string Email,
    string? Reason,
    string State,
    bool EmailConfirmed,
    bool NeedsApproval,
    string? InvitedBy,
    DateTimeOffset CreatedUtc,
    IReadOnlyList<SignUpMessageView> Messages);

public sealed record SignUpMessageView(bool FromAdmin, string? Author, string Text, DateTimeOffset CreatedUtc);

/// <summary>What an applicant sees from the link in an admin's question.</summary>
public sealed record SignUpThread(string Username, string State, IReadOnlyList<SignUpMessageView> Messages);

/// <summary>
/// Account registration: open, by approval, or closed, with invites, email confirmation and an admin review queue,
/// following Mastodon (modes, invites, confirmation) and Pixelfed's curated onboarding (questions to applicants).
/// A sign-up only becomes a <see cref="LocalUser"/> once its email is confirmed and, if it needs it, it's approved.
/// </summary>
public sealed class Registrations(
    AppDbContext db,
    IUserRepository users,
    IOptions<AuthOptions> authOptions,
    IOptions<RegistrationOptions> registrationOptions,
    IOptions<EmailOptions> emailOptions,
    IEmailNotificationService email,
    PublicUrls urls,
    ILogger<Registrations> logger)
{
    private RegistrationOptions Options => registrationOptions.Value;

    /// <summary>Confirmation only applies when email can be sent; otherwise there'd be no way to finish signing up.</summary>
    public bool ConfirmationRequired => Options.RequireEmailConfirmation && emailOptions.Value.Enabled;

    public bool InvitesEnabled => Options.Invites != InvitePolicy.Off;

    public RegistrationInfo Info() => new(
        Options.Mode switch { RegistrationMode.Open => "open", RegistrationMode.Approval => "approval", _ => "closed" },
        InvitesEnabled,
        Options.RequireReason,
        ConfirmationRequired,
        Options.ClosedMessage,
        authOptions.Value.MinPasswordLength,
        SignUpLimits.MaxReasonLength);

    /// <summary>The invite behind <paramref name="code"/>, or null when it can't be used.</summary>
    public async Task<InviteInfo?> CheckInviteAsync(string? code, CancellationToken cancellationToken = default)
        => await UsableInviteAsync(code, cancellationToken) is { } invite
            ? new InviteInfo(invite.Code, invite.CreatedBy!.Username, invite.CreatedBy.DisplayName, invite.AutoFollow, NeedsApproval(invite))
            : null;

    public async Task<RegisterResult> RegisterAsync(HttpRequest request, NewSignUp form, CancellationToken cancellationToken = default)
    {
        var options = Options;
        Invite? invite = null;
        if (!string.IsNullOrWhiteSpace(form.InviteCode))
        {
            invite = await UsableInviteAsync(form.InviteCode, cancellationToken);
            if (invite is null)
            {
                return RegisterResult.Fail("This invite link is invalid or has expired.");
            }
        }
        else if (options.Mode == RegistrationMode.Closed)
        {
            return RegisterResult.Fail(InvitesEnabled ? "Sign-ups here are by invite only." : "Registration is closed.");
        }

        if (!form.AcceptedPolicies)
        {
            return RegisterResult.Fail("Agree to the server rules and policies to sign up.");
        }

        var username = form.Username.Trim();
        var address = form.Email.Trim().ToLowerInvariant();
        if (UsernameRules.Validate(username) is { } usernameError)
        {
            return RegisterResult.Fail(usernameError);
        }

        if (!LooksLikeEmail(address))
        {
            return RegisterResult.Fail("Enter a valid email address.");
        }

        if (authOptions.Value.RefusePassword(form.Password) is { } passwordError)
        {
            return RegisterResult.Fail(passwordError);
        }

        var needsApproval = NeedsApproval(invite);
        var reason = string.IsNullOrWhiteSpace(form.Reason) ? null : form.Reason.Trim();
        if (needsApproval && options.RequireReason && reason is null)
        {
            return RegisterResult.Fail("Tell us why you'd like to join.");
        }

        if (reason?.Length > SignUpLimits.MaxReasonLength)
        {
            return RegisterResult.Fail($"Keep the reason under {SignUpLimits.MaxReasonLength} characters.");
        }

        if (await TakenAsync(username, address, cancellationToken) is { } taken)
        {
            return RegisterResult.Fail(taken);
        }

        var passwordHash = Passwords.Hash(form.Password);

        // One transaction: if the name turns out to be taken, the invite isn't used up, and the email of whoever took
        // it is left alone.
        await using var transaction = db.Database.IsNpgsql() ? await db.Database.BeginTransactionAsync(cancellationToken) : null;
        if (invite is not null && !await UseInviteAsync(invite, cancellationToken))
        {
            return RegisterResult.Fail("This invite link is invalid or has expired.");
        }

        if (!needsApproval && !ConfirmationRequired)
        {
            var created = await CreateAccountAsync(request, username, address, passwordHash, invite, DateTimeOffset.UtcNow, cancellationToken);
            if (created.Success && transaction is not null)
            {
                await transaction.CommitAsync(cancellationToken);
            }

            return created;
        }

        var signUp = new SignUp
        {
            Username = username,
            NormalizedUsername = username.ToLowerInvariant(),
            Email = address,
            PasswordHash = passwordHash,
            Reason = needsApproval ? reason : null,
            InviteId = invite?.Id,
            NeedsApproval = needsApproval,
            PoliciesAcceptedUtc = DateTimeOffset.UtcNow,
            EmailConfirmedUtc = ConfirmationRequired ? null : DateTimeOffset.UtcNow
        };

        var confirmToken = ConfirmationRequired ? Passwords.NewToken() : null;
        if (confirmToken is not null)
        {
            signUp.ConfirmationTokenHash = Passwords.HashToken(confirmToken);
            signUp.ConfirmationEmailsSent = 1;
            await email.QueueEmailConfirmationAsync(address, username, ConfirmLink(request, confirmToken), cancellationToken);
        }
        else
        {
            await NotifyAdminsAsync(request, signUp, answered: false, cancellationToken);
        }

        db.SignUps.Add(signUp);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            if (transaction is not null)
            {
                await transaction.CommitAsync(cancellationToken);
            }
        }
        catch (DbUpdateException)
        {
            // Someone took the name or address between the check above and now.
            return RegisterResult.Fail("Username or email is already taken.");
        }

        return new RegisterResult(true, null, confirmToken is null ? RegisterOutcome.PendingApproval : RegisterOutcome.ConfirmEmail);
    }

    /// <summary>Confirms the address behind <paramref name="token"/>; creates the account if nothing else is outstanding.</summary>
    public async Task<RegisterResult> ConfirmEmailAsync(HttpRequest request, string? token, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return RegisterResult.Fail("This confirmation link is invalid or has expired.");
        }

        var hash = Passwords.HashToken(token.Trim());
        var signUp = await db.SignUps.Include(x => x.Invite).FirstOrDefaultAsync(x => x.ConfirmationTokenHash == hash, cancellationToken);
        if (signUp is null)
        {
            return RegisterResult.Fail("This confirmation link is invalid or has expired.");
        }

        signUp.EmailConfirmedUtc = DateTimeOffset.UtcNow;
        signUp.ConfirmationTokenHash = null;

        // As Mastodon: if the server has opened registration since, there's nothing left to approve.
        if (Options.Mode == RegistrationMode.Open)
        {
            signUp.NeedsApproval = false;
        }

        if (!signUp.NeedsApproval)
        {
            return await CompleteAsync(request, signUp, cancellationToken);
        }

        await NotifyAdminsAsync(request, signUp, answered: false, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return new RegisterResult(true, null, RegisterOutcome.PendingApproval);
    }

    /// <summary>Sends a new confirmation link to an unconfirmed sign-up, up to the limit. Says nothing about whether one exists.</summary>
    public async Task ResendConfirmationAsync(HttpRequest request, string? address, CancellationToken cancellationToken = default)
    {
        if (!ConfirmationRequired || string.IsNullOrWhiteSpace(address))
        {
            return;
        }

        var lowered = address.Trim().ToLowerInvariant();
        var signUp = await db.SignUps.FirstOrDefaultAsync(x => x.Email == lowered && x.EmailConfirmedUtc == null, cancellationToken);
        if (signUp is null || signUp.ConfirmationEmailsSent >= Options.ConfirmationEmailLimit)
        {
            return;
        }

        await using var transaction = db.Database.IsNpgsql() ? await db.Database.BeginTransactionAsync(cancellationToken) : null;
        var token = Passwords.NewToken();
        signUp.ConfirmationTokenHash = Passwords.HashToken(token);
        signUp.ConfirmationEmailsSent++;
        await email.QueueEmailConfirmationAsync(signUp.Email, signUp.Username, ConfirmLink(request, token), cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        if (transaction is not null)
        {
            await transaction.CommitAsync(cancellationToken);
        }
    }

    /// <summary>The application behind an applicant's reply link, or null.</summary>
    public async Task<SignUpThread?> ThreadAsync(string? token, CancellationToken cancellationToken = default)
        => await ByReplyTokenAsync(token, cancellationToken) is { } signUp
            ? new SignUpThread(signUp.Username, StateCode(signUp), Messages(signUp))
            : null;

    /// <summary>The applicant's answer to an admin's question. Null on success, otherwise the error.</summary>
    public async Task<string?> ReplyAsync(HttpRequest request, string? token, string? text, CancellationToken cancellationToken = default)
    {
        var signUp = await ByReplyTokenAsync(token, cancellationToken);
        if (signUp is null)
        {
            return "This link is invalid, or the application has been decided.";
        }

        var answer = text?.Trim();
        if (string.IsNullOrEmpty(answer) || answer.Length > SignUpLimits.MaxMessageLength)
        {
            return $"Write an answer of up to {SignUpLimits.MaxMessageLength} characters.";
        }

        db.SignUpMessages.Add(new SignUpMessage { SignUpId = signUp.Id, FromAdmin = false, Text = answer });
        signUp.State = SignUpState.Pending;
        await NotifyAdminsAsync(request, signUp, answered: true, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return null;
    }

    /// <summary>Every application in progress, oldest first: unconfirmed ones too, so admins can see them coming.</summary>
    public async Task<IReadOnlyList<SignUpSummary>> ListAsync(CancellationToken cancellationToken = default)
    {
        var rows = await db.SignUps.AsNoTracking()
            .Include(x => x.Messages)
            .Include(x => x.Invite).ThenInclude(x => x!.CreatedBy)
            .OrderBy(x => x.CreatedUtc)
            .ToListAsync(cancellationToken);
        return rows.Select(x => new SignUpSummary(
            x.Id,
            x.Username,
            x.Email,
            x.Reason,
            StateCode(x),
            x.EmailConfirmedUtc is not null,
            x.NeedsApproval,
            x.Invite?.CreatedBy?.Username,
            x.CreatedUtc,
            Messages(x))).ToList();
    }

    /// <summary>
    /// Approves an application. The account is created now if the email is confirmed, otherwise once it is.
    /// Null on success, otherwise the error.
    /// </summary>
    public async Task<string?> ApproveAsync(HttpRequest request, Guid id, CancellationToken cancellationToken = default)
    {
        var signUp = await db.SignUps.Include(x => x.Invite).FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (signUp is null)
        {
            return "No such application.";
        }

        signUp.NeedsApproval = false;
        signUp.ReviewedUtc = DateTimeOffset.UtcNow;
        if (signUp.EmailConfirmedUtc is null)
        {
            await db.SaveChangesAsync(cancellationToken);
            return null;
        }

        // Saved with the account, or not at all.
        await email.QueueSignUpApprovedAsync(signUp.Email, signUp.Username, urls.Absolute(request, "/auth"), cancellationToken);
        var result = await CompleteAsync(request, signUp, cancellationToken);
        return result.Success ? null : result.Error;
    }

    /// <summary>Rejects and deletes an application (as Mastodon does), telling the applicant if asked to.</summary>
    public async Task<bool> RejectAsync(Guid id, string? message, bool notify, CancellationToken cancellationToken = default)
    {
        var signUp = await db.SignUps.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (signUp is null)
        {
            return false;
        }

        db.SignUps.Remove(signUp);
        if (notify && signUp.EmailConfirmedUtc is not null)
        {
            await email.QueueSignUpRejectedAsync(signUp.Email, signUp.Username, string.IsNullOrWhiteSpace(message) ? null : message.Trim(), cancellationToken);
        }

        await db.SaveChangesAsync(cancellationToken);
        return true;
    }

    /// <summary>Asks the applicant a question by email (Pixelfed's "request more info"). Null on success, otherwise the error.</summary>
    public async Task<string?> RequestInfoAsync(HttpRequest request, Guid id, string? admin, string? message, CancellationToken cancellationToken = default)
    {
        if (!emailOptions.Value.Enabled)
        {
            return "Email delivery is off, so there's no way to reach the applicant.";
        }

        var question = message?.Trim();
        if (string.IsNullOrEmpty(question) || question.Length > SignUpLimits.MaxMessageLength)
        {
            return $"Write a question of up to {SignUpLimits.MaxMessageLength} characters.";
        }

        var signUp = await db.SignUps.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (signUp is null)
        {
            return "No such application.";
        }

        if (signUp.EmailConfirmedUtc is null)
        {
            return "Their email address isn't confirmed yet.";
        }

        var token = Passwords.NewToken();
        signUp.ReplyTokenHash = Passwords.HashToken(token);
        signUp.State = SignUpState.AwaitingInfo;
        db.SignUpMessages.Add(new SignUpMessage { SignUpId = signUp.Id, FromAdmin = true, AuthorUsername = admin, Text = question });
        await email.QueueSignUpQuestionAsync(signUp.Email, signUp.Username, question, urls.Absolute(request, $"/join/reply?token={Uri.EscapeDataString(token)}"), cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return null;
    }

    /// <summary>Deletes sign-ups whose email wasn't confirmed in time, as Mastodon does. Returns how many.</summary>
    public Task<int> RemoveUnconfirmedAsync(CancellationToken cancellationToken = default)
    {
        var cutoff = DateTimeOffset.UtcNow.AddDays(-Math.Max(1, Options.UnconfirmedDays));
        var stale = db.SignUps.Where(x => x.EmailConfirmedUtc == null && x.CreatedUtc < cutoff);
        return db.Database.IsRelational()
            ? stale.ExecuteDeleteAsync(cancellationToken)
            : RemoveTrackedAsync(stale, cancellationToken);
    }

    private async Task<int> RemoveTrackedAsync(IQueryable<SignUp> rows, CancellationToken cancellationToken)
    {
        var list = await rows.ToListAsync(cancellationToken);
        db.SignUps.RemoveRange(list);
        await db.SaveChangesAsync(cancellationToken);
        return list.Count;
    }

    // Turns a finished sign-up into an account and signs them in.
    private async Task<RegisterResult> CompleteAsync(HttpRequest request, SignUp signUp, CancellationToken cancellationToken)
    {
        db.SignUps.Remove(signUp);
        return await CreateAccountAsync(request, signUp.Username, signUp.Email, signUp.PasswordHash, signUp.Invite, signUp.PoliciesAcceptedUtc, cancellationToken);
    }

    private async Task<RegisterResult> CreateAccountAsync(HttpRequest request, string username, string address, string passwordHash, Invite? invite, DateTimeOffset? policiesAcceptedUtc, CancellationToken cancellationToken)
    {
        var user = new LocalUser
        {
            Username = username,
            Email = address,
            PoliciesAcceptedUtc = policiesAcceptedUtc,
            DisplayName = username,
            Summary = string.Empty,
            PasswordHash = passwordHash,
            Role = UserRole.User
        };

        try
        {
            // Saves the account with anything else pending, such as the sign-up's removal.
            await users.CreateAsync(user, cancellationToken);
        }
        catch (DbUpdateException)
        {
            // Someone took the name (in any case) or email between the checks and now; the unique indexes said no.
            db.ChangeTracker.Clear();
            return RegisterResult.Fail("Username or email is already taken.");
        }

        if (invite is { AutoFollow: true } && await db.LocalUsers.FirstOrDefaultAsync(x => x.Id == invite.CreatedById, cancellationToken) is { } inviter)
        {
            // Mastodon's invite autofollow: the new account follows whoever invited them.
            db.FollowRequests.Add(new FollowRequest
            {
                LocalUserId = inviter.Id,
                FollowerUserId = user.Id,
                RemoteActorId = urls.Absolute(request, $"/users/{user.Username}"),
                RemoteInbox = string.Empty,
                ActivityId = $"local-follow:{Guid.NewGuid():N}",
                Approved = inviter.AutoApproveFollows,
                ApprovedUtc = inviter.AutoApproveFollows ? DateTimeOffset.UtcNow : null
            });
            await db.SaveChangesAsync(cancellationToken);
        }

        logger.LogInformation("Created account {Username}", user.Username);
        var token = await Passwords.CreateSessionAsync(db, user.Id, authOptions.Value.SessionDays, cancellationToken);
        return new RegisterResult(true, null, RegisterOutcome.SignedIn, token, AuthService.BuildAuthUser(user));
    }

    // An admin's invite skips approval (Mastodon's invite_bypass_approval, which admins hold); anyone else's doesn't.
    private bool NeedsApproval(Invite? invite) => Options.Mode != RegistrationMode.Open && invite?.CreatedBy is not { Role: UserRole.Admin or UserRole.Moderator };

    private async Task<string?> TakenAsync(string username, string address, CancellationToken cancellationToken)
    {
        var lowered = username.ToLowerInvariant();
        // Deleted accounts keep their username, as on Mastodon: other servers still know that actor address.
        if (await users.FindIncludingInactiveAsync(username, cancellationToken) is not null
            || await db.SignUps.AnyAsync(x => x.NormalizedUsername == lowered, cancellationToken))
        {
            return "Username is already taken.";
        }

        if (await users.FindByEmailAsync(address, cancellationToken) is not null
            || await db.SignUps.AnyAsync(x => x.Email == address, cancellationToken))
        {
            return "Email is already registered.";
        }

        return null;
    }

    private async Task<Invite?> UsableInviteAsync(string? code, CancellationToken cancellationToken)
    {
        if (!InvitesEnabled || string.IsNullOrWhiteSpace(code))
        {
            return null;
        }

        var trimmed = code.Trim();
        var invite = await db.Invites.Include(x => x.CreatedBy).FirstOrDefaultAsync(x => x.Code == trimmed, cancellationToken);
        // An invite made while everyone could invite stops working once only admins can.
        return invite is { CreatedBy: not null } && invite.IsUsable(DateTimeOffset.UtcNow) && Invites.MayInvite(Options.Invites, invite.CreatedBy)
            ? invite
            : null;
    }

    // Counted by the database, so people signing up at once can't share an invite's last use.
    private async Task<bool> UseInviteAsync(Invite invite, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        if (db.Database.IsNpgsql())
        {
            return await db.Invites
                .Where(x => x.Id == invite.Id && (x.MaxUses == null || x.Uses < x.MaxUses) && (x.ExpiresUtc == null || x.ExpiresUtc > now))
                .ExecuteUpdateAsync(x => x.SetProperty(i => i.Uses, i => i.Uses + 1), cancellationToken) == 1;
        }

        if (!invite.IsUsable(now))
        {
            return false;
        }

        invite.Uses++;
        return true;
    }

    private async Task<SignUp?> ByReplyTokenAsync(string? token, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return null;
        }

        var hash = Passwords.HashToken(token.Trim());
        return await db.SignUps.Include(x => x.Messages).FirstOrDefaultAsync(x => x.ReplyTokenHash == hash, cancellationToken);
    }

    private async Task NotifyAdminsAsync(HttpRequest request, SignUp signUp, bool answered, CancellationToken cancellationToken)
    {
        if (Options.NotifyAdmins)
        {
            await email.QueueSignUpForReviewAsync(signUp, answered, urls.Absolute(request, "/admin?tab=sign-ups"), cancellationToken);
        }
    }

    private string ConfirmLink(HttpRequest request, string token) => urls.Absolute(request, $"/confirm-email?token={Uri.EscapeDataString(token)}");

    private static string StateCode(SignUp signUp)
        => signUp.EmailConfirmedUtc is null ? "unconfirmed"
            : signUp.State == SignUpState.AwaitingInfo ? "awaiting-info"
            : signUp.NeedsApproval ? "pending"
            : "approved";

    private static List<SignUpMessageView> Messages(SignUp signUp)
        => signUp.Messages.OrderBy(m => m.CreatedUtc).Select(m => new SignUpMessageView(m.FromAdmin, m.AuthorUsername, m.Text, m.CreatedUtc)).ToList();

    // Enough to catch typos; the confirmation email is the real check.
    internal static bool LooksLikeEmail(string address)
    {
        var at = address.IndexOf('@');
        return address.Length <= 320 && at > 0 && at == address.LastIndexOf('@') && address.IndexOf('.', at) > at + 1
               && !address.EndsWith('.') && !address.Any(char.IsWhiteSpace);
    }
}

/// <summary>Deletes unconfirmed sign-ups past their time, hourly, on one replica.</summary>
public sealed class SignUpCleanupService(IServiceScopeFactory scopeFactory, IClusterLock clusterLock, ILogger<SignUpCleanupService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1));
        do
        {
            try
            {
                await using var held = await clusterLock.TryAcquireAsync("sign-up-cleanup", stoppingToken);
                if (held is null)
                {
                    continue;
                }

                using var scope = scopeFactory.CreateScope();
                var removed = await scope.ServiceProvider.GetRequiredService<Registrations>().RemoveUnconfirmedAsync(stoppingToken);
                if (removed > 0)
                {
                    logger.LogInformation("Deleted {Count} sign-ups whose email was never confirmed", removed);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Sign-up cleanup failed");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
