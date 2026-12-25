using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Studiofed.Web.Options;

namespace Studiofed.Web.Services;

public enum EmailChangeOutcome
{
    /// <summary>Waiting for the link sent to the new address.</summary>
    ConfirmEmail,
    Changed
}

public sealed record EmailChangeResult(string? Error, EmailChangeOutcome Outcome = default);

/// <summary>
/// Changing an account's email address, which can reset its password. As on Mastodon it takes the password, the old
/// address is told, and nothing changes until the link sent to the new one is opened. With two-factor on it takes a
/// second factor too, like other changes to signing in. Where the server doesn't send email it applies at once.
/// </summary>
public sealed class EmailChanges(
    AppDbContext db,
    TwoFactor twoFactor,
    PublicUrls urls,
    IOptions<EmailOptions> emailOptions,
    IEmailNotificationService email,
    ILogger<EmailChanges> logger)
{
    public static readonly TimeSpan LinkLifetime = TimeSpan.FromDays(2);

    /// <summary>Between links for one account, as with password resets, so they can't be used to flood an address.</summary>
    public static readonly TimeSpan Cooldown = TimeSpan.FromMinutes(5);

    private const string TooSoon = "A link was sent in the last few minutes. Wait 5 minutes before asking for another.";
    private const string Taken = "Email is already registered.";
    private const string BadLink = "This link is invalid or has expired.";

    public async Task<EmailChangeResult> RequestAsync(HttpRequest request, Guid userId, string? newEmail, string? password, StepUp? stepUp, CancellationToken cancellationToken = default)
    {
        var address = (newEmail ?? string.Empty).Trim().ToLowerInvariant();
        if (!Registrations.LooksLikeEmail(address))
        {
            return new("Enter a valid email address.");
        }

        var user = await db.LocalUsers.FirstAsync(x => x.Id == userId, cancellationToken);
        if (address == user.Email)
        {
            return new("That's already your email address.");
        }

        var sendsEmail = emailOptions.Value.Enabled;
        if (sendsEmail && SentRecently(user))
        {
            return new(TooSoon);
        }

        // Before saying whether the address is taken.
        var (provenHash, hadTwoFactor) = (user.PasswordHash, user.TwoFactorEnabled);
        if (await twoFactor.ProveAsync(request, user, password, stepUp, cancellationToken) is { } error)
        {
            return new(error);
        }

        var token = Passwords.NewToken();
        var refused = await AccountLock.RunAsync(db, user, async () =>
        {
            // The password may have been reset, or two-factor turned on, while this one was being checked.
            if (!Passwords.StillMatches(password, provenHash, user.PasswordHash) || user.TwoFactorEnabled != hadTwoFactor || !user.IsActive)
            {
                return "Your account changed meanwhile. Try again.";
            }

            if (!sendsEmail)
            {
                return await ApplyAsync(user, address, cancellationToken);
            }

            if (SentRecently(user))
            {
                return TooSoon;
            }

            if (await IsTakenAsync(address, user.Id, cancellationToken))
            {
                return Taken;
            }

            user.PendingEmail = address;
            user.EmailChangeTokenHash = Passwords.HashToken(token);
            user.EmailChangeExpiresUtc = DateTimeOffset.UtcNow + LinkLifetime;
            await email.QueueEmailChangeAsync(address, user.Username, urls.Absolute(request, $"/confirm-new-email?token={Uri.EscapeDataString(token)}"), cancellationToken);
            if (!string.IsNullOrWhiteSpace(user.Email))
            {
                await email.QueueEmailChangeNoticeAsync(user.Email, user.Username, address, cancellationToken);
            }

            await db.SaveChangesAsync(cancellationToken);
            return null;
        }, cancellationToken);
        if (refused is not null || !sendsEmail)
        {
            return new(refused, EmailChangeOutcome.Changed);
        }

        logger.LogInformation("User {Username} asked to change their email address", user.Username);
        return new(null);
    }

    /// <summary>Makes the change, from the link's token. Null on success, otherwise the error.</summary>
    public async Task<string?> ConfirmAsync(string? token, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return BadLink;
        }

        var hash = Passwords.HashToken(token.Trim());
        if (await db.LocalUsers.FirstOrDefaultAsync(x => x.EmailChangeTokenHash == hash, cancellationToken) is not { } user)
        {
            return BadLink;
        }

        return await AccountLock.RunAsync(db, user, async () =>
            user.EmailChangeTokenHash == hash && user.PendingEmail is { } address && user.EmailChangeExpiresUtc > DateTimeOffset.UtcNow && user.IsActive
                ? await ApplyAsync(user, address, cancellationToken)
                : BadLink, cancellationToken);
    }

    public async Task CancelAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        Drop(db, await db.LocalUsers.FirstAsync(x => x.Id == userId, cancellationToken));
        await db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>
    /// Drops a change that hasn't been confirmed, so its link stops working, when <paramref name="user"/> is next saved.
    /// Written whatever it was when the account was read, as the change may have been asked for since.
    /// </summary>
    public static void Drop(AppDbContext db, LocalUser user)
    {
        user.PendingEmail = null;
        user.EmailChangeTokenHash = null;
        var entry = db.Entry(user);
        if (entry.State != EntityState.Detached)
        {
            entry.Property(x => x.PendingEmail).IsModified = true;
            entry.Property(x => x.EmailChangeTokenHash).IsModified = true;
        }
    }

    /// <summary>The account's address, and the one it's changing to while that link still works.</summary>
    public async Task<(string? Email, string? Pending)> StatusAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var user = await db.LocalUsers.AsNoTracking().FirstAsync(x => x.Id == userId, cancellationToken);
        return (user.Email, user.EmailChangeExpiresUtc > DateTimeOffset.UtcNow ? user.PendingEmail : null);
    }

    private static bool SentRecently(LocalUser user) => user.EmailChangeExpiresUtc > DateTimeOffset.UtcNow + LinkLifetime - Cooldown;

    private async Task<string?> ApplyAsync(LocalUser user, string address, CancellationToken cancellationToken)
    {
        // Someone may have signed up with it since the link was sent.
        if (await IsTakenAsync(address, user.Id, cancellationToken))
        {
            return Taken;
        }

        user.Email = address;
        Drop(db, user);

        // Reset links sent to the old address stop working.
        var now = DateTimeOffset.UtcNow;
        foreach (var reset in await db.PasswordResetTokens.Where(x => x.LocalUserId == user.Id && x.UsedUtc == null).ToListAsync(cancellationToken))
        {
            reset.UsedUtc = now;
        }

        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (ex.IsDuplicate())
        {
            db.ChangeTracker.Clear();
            return Taken;
        }

        logger.LogInformation("Changed the email address of user {Username}", user.Username);
        return null;
    }

    // A sign-up counts once its address is confirmed: until then, anyone could have typed it. One left behind can't be
    // finished, as its address is an account's by then.
    private async Task<bool> IsTakenAsync(string address, Guid userId, CancellationToken cancellationToken)
        => await db.LocalUsers.IgnoreQueryFilters().AnyAsync(x => x.Email == address && x.Id != userId, cancellationToken)
            || await db.SignUps.AnyAsync(x => x.Email == address && x.EmailConfirmedUtc != null, cancellationToken);
}
