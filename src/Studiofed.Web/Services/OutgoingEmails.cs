using System.Net.Mail;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Studiofed.Web.Options;
using Studiofed.Web.Telemetry;

namespace Studiofed.Web.Services;

/// <summary>
/// The emails still to be sent, kept in the database so a restart or a mail server that's down doesn't lose any. Each is
/// saved with the change it's about: neither exists without the other.
/// </summary>
public sealed partial class OutgoingEmails(AppDbContext db, IEmailSender sender, IOptions<EmailOptions> options, ILogger<OutgoingEmails> logger)
{
    /// <summary>How long sending is tried for, unless what's in the email stops working sooner.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromDays(3);

    private static readonly TimeSpan SendTimeout = TimeSpan.FromMinutes(1);

    // Longer than sending can take, so it isn't taken over and sent twice. One interrupted by a restart waits this long.
    private static readonly TimeSpan Lease = SendTimeout * 1.5;
    private static readonly TimeSpan LongestWait = TimeSpan.FromHours(1);

    /// <summary>Queues an email with the caller's next save. Nothing is kept while email is turned off.</summary>
    public void Add(string recipient, string subject, string body, DateTimeOffset? expiresUtc = null, bool bulk = false, string? topic = null)
    {
        if (!options.Value.Enabled)
        {
            logger.LogDebug("Email is off, so one with the subject {Subject} isn't sent", subject);
            return;
        }

        var last = DateTimeOffset.UtcNow + Lifetime;
        db.OutgoingEmails.Add(new OutgoingEmail
        {
            Recipient = recipient,
            Subject = subject,
            Body = body,
            Bulk = bulk,
            Topic = topic,
            ExpiresUtc = expiresUtc < last ? expiresUtc.Value : last
        });
    }

    /// <summary>
    /// As <see cref="Add"/>, for a link that stops an earlier one from working: those still waiting on the same
    /// <paramref name="topic"/> are removed, or they could arrive after it. That's done at once, so call it in a transaction.
    /// </summary>
    public async Task AddLatestAsync(string topic, string recipient, string subject, string body, DateTimeOffset? expiresUtc = null, CancellationToken cancellationToken = default)
    {
        var earlier = db.OutgoingEmails.Where(x => x.Topic == topic);
        if (db.Database.IsNpgsql())
        {
            // Not by loading them, as one that's sent meanwhile would make the caller's save fail.
            await earlier.ExecuteDeleteAsync(cancellationToken);
        }
        else
        {
            db.OutgoingEmails.RemoveRange(await earlier.ToListAsync(cancellationToken));
        }

        Add(recipient, subject, body, expiresUtc, topic: topic);
    }

    /// <summary>Sends the next one that's due. False when there's none.</summary>
    public async Task<bool> SendNextAsync(CancellationToken cancellationToken = default)
    {
        // Kept until it's turned on again, or they expire.
        if (!options.Value.Enabled || await ClaimAsync(cancellationToken) is not { } email)
        {
            return false;
        }

        await SendAsync(email, cancellationToken);
        return true;
    }

    /// <summary>Removes those that are no longer worth sending.</summary>
    public async Task DropExpiredAsync(CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow;
        var expired = await db.OutgoingEmails.Where(x => x.ExpiresUtc <= now).Select(x => new { x.Id, x.Attempts, x.LastError }).ToListAsync(cancellationToken);
        foreach (var email in expired)
        {
            logger.LogWarning("Email {EmailId} expired unsent after {Attempts} attempts: {Reason}", email.Id, email.Attempts, email.LastError);
            await RemoveAsync(email.Id, cancellationToken);
        }
    }

    private async Task<OutgoingEmail?> ClaimAsync(CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var until = now + Lease;
        if (db.Database.IsNpgsql())
        {
            // As deliveries are claimed: what another replica is taking is skipped.
            return (await db.OutgoingEmails.FromSql($"""
                UPDATE "OutgoingEmails" SET "NextAttemptUtc" = {until}, "Attempts" = "Attempts" + 1
                WHERE "Id" = (
                    SELECT "Id" FROM "OutgoingEmails" WHERE "NextAttemptUtc" <= {now} AND "ExpiresUtc" > {now}
                    ORDER BY "Bulk", "NextAttemptUtc" LIMIT 1 FOR UPDATE SKIP LOCKED)
                RETURNING *
                """).AsNoTracking().ToListAsync(cancellationToken)).FirstOrDefault();
        }

        var due = await db.OutgoingEmails.Where(x => x.NextAttemptUtc <= now && x.ExpiresUtc > now)
            .OrderBy(x => x.Bulk).ThenBy(x => x.NextAttemptUtc).FirstOrDefaultAsync(cancellationToken);
        if (due is not null)
        {
            (due.NextAttemptUtc, due.Attempts) = (until, due.Attempts + 1);
            await db.SaveChangesAsync(cancellationToken);
        }

        return due;
    }

    private async Task SendAsync(OutgoingEmail email, CancellationToken cancellationToken)
    {
        using var span = StudiofedTelemetry.Source.StartActivity("email send");
        span?.SetTag("studiofed.email.attempt", email.Attempts);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(SendTimeout);
        try
        {
            await sender.SendAsync(new EmailMessage(email.Recipient, email.Subject, email.Body), timeout.Token);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            // The exception's own text can hold the address, so it's kept out of logs and traces.
            var reason = ReasonFor(ex);
            span?.SetStatus(System.Diagnostics.ActivityStatusCode.Error, reason);
            if (IsPermanent(ex))
            {
                logger.LogError("Email {EmailId} was refused: {Reason}", email.Id, reason);
                await RemoveAsync(email.Id, cancellationToken);
                return;
            }

            logger.LogWarning("Email {EmailId} couldn't be sent (attempt {Attempt}): {Reason}. It's tried again until {Expires}.", email.Id, email.Attempts, reason, email.ExpiresUtc);
            await RetryAsync(email, reason, cancellationToken);
            return;
        }

        // It has gone, so it isn't left to go again if the server is stopping.
        await RemoveAsync(email.Id, CancellationToken.None);
    }

    private async Task RetryAsync(OutgoingEmail email, string reason, CancellationToken cancellationToken)
    {
        var wait = TimeSpan.FromSeconds(30 * Math.Pow(2, Math.Min(email.Attempts - 1, 10)));
        var next = DateTimeOffset.UtcNow + (wait < LongestWait ? wait : LongestWait);
        if (db.Database.IsNpgsql())
        {
            // A newer one can take its place at any moment: see AddLatestAsync.
            await db.OutgoingEmails.Where(x => x.Id == email.Id)
                .ExecuteUpdateAsync(x => x.SetProperty(e => e.NextAttemptUtc, next).SetProperty(e => e.LastError, reason), cancellationToken);
        }
        else if (await db.OutgoingEmails.FirstOrDefaultAsync(x => x.Id == email.Id, cancellationToken) is { } row)
        {
            (row.NextAttemptUtc, row.LastError) = (next, reason);
            await db.SaveChangesAsync(cancellationToken);
        }
    }

    private async Task RemoveAsync(Guid id, CancellationToken cancellationToken)
    {
        if (db.Database.IsNpgsql())
        {
            await db.OutgoingEmails.Where(x => x.Id == id).ExecuteDeleteAsync(cancellationToken);
        }
        else if (await db.OutgoingEmails.FirstOrDefaultAsync(x => x.Id == id, cancellationToken) is { } row)
        {
            db.OutgoingEmails.Remove(row);
            await db.SaveChangesAsync(cancellationToken);
        }
    }

    private static string ReasonFor(Exception ex) => ex switch
    {
        SmtpException smtp => $"{ex.GetType().Name} ({smtp.StatusCode}{(smtp.InnerException is { } inner ? $", {inner.GetType().Name}" : "")})",
        OperationCanceledException => "Timed out",
        _ => ex.GetType().Name
    };

    /// <summary>
    /// Whether sending it again would give the same answer: there's no such address. Any other refusal can be about how this
    /// server is set up (its sign-in, its sender address, a relay that won't take it), so the email waits for that to be
    /// put right.
    /// </summary>
    public static bool IsPermanent(Exception ex)
        => ex is FormatException || (ex is SmtpException smtp && (int)smtp.StatusCode >= 500 && NoSuchAddress().IsMatch(smtp.Message));

    // Of the enhanced status codes (RFC 3463), those that say the recipient's address is wrong. Not part of an IP address.
    [GeneratedRegex(@"(?<![\d.])5\.1\.(1|2|3|6|10)(?!\.?\d)")]
    private static partial Regex NoSuchAddress();
}
