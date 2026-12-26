using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Studiofed.Web.Data;
using Studiofed.Web.Models;

namespace Studiofed.Web.Services;

/// <summary>
/// Checks the password of an account that's already signed in, before a change that needs it. A session takes
/// <see cref="MaxFailures"/> wrong ones in <see cref="Window"/>, so a stolen one can't be used to guess it. They're
/// counted in the database, so the limit is the same whichever replica or address is used. Not per account: whoever stole
/// a session could then keep the owner from changing the password.
/// </summary>
public static class PasswordChecks
{
    public const int MaxFailures = 10;
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(10);
    public const string TooMany = "Too many wrong passwords. Wait 10 minutes, then try again.";

    /// <summary>Null when the password is right; otherwise <paramref name="wrong"/> or <see cref="TooMany"/>.</summary>
    public static async Task<string?> RunAsync(AppDbContext db, LocalUser user, string? authorizationHeader, string? password, string wrong, CancellationToken cancellationToken)
    {
        // Counted before it's checked, and taken back if it was right: guesses sent all at once see each other.
        var now = DateTimeOffset.UtcNow;
        var session = Passwords.SessionHash(authorizationHeader);
        var attempt = new AuthChallenge
        {
            Kind = AuthChallengeKind.PasswordCheck,
            TokenHash = Passwords.HashToken(Passwords.NewToken()),
            LocalUserId = user.Id,
            BoundTo = session,
            FailedAttempts = 1,
            CreatedUtc = now,
            ExpiresUtc = now
        };
        db.AuthChallenges.Add(attempt);
        await db.SaveChangesAsync(cancellationToken);

        var since = now - Window;
        var attempts = await db.AuthChallenges.CountAsync(x => x.LocalUserId == user.Id && x.Kind == AuthChallengeKind.PasswordCheck && x.BoundTo == session && x.CreatedUtc > since, cancellationToken);
        var tooMany = attempts > MaxFailures;
        if (!tooMany && (string.IsNullOrEmpty(password) || string.IsNullOrWhiteSpace(user.PasswordHash) || !Passwords.Verify(password, user.PasswordHash)))
        {
            return wrong;
        }

        // One that wasn't checked doesn't count either, or asking again would put off the end of the wait.
        db.AuthChallenges.Remove(attempt);
        await db.SaveChangesAsync(CancellationToken.None);
        return tooMany ? TooMany : null;
    }

    /// <summary>The answer to a change that was refused: 429 after too many wrong passwords or codes, otherwise 400.</summary>
    public static IActionResult Refused(this ControllerBase controller, string? error)
    {
        TimeSpan? wait = error switch
        {
            TooMany => Window,
            TwoFactor.TooManyFailures => TwoFactor.FailureWindow,
            _ => null
        };
        if (wait is null)
        {
            return controller.BadRequest(new { error });
        }

        controller.Response.Headers.RetryAfter = ((int)wait.Value.TotalSeconds).ToString(System.Globalization.CultureInfo.InvariantCulture);
        return controller.StatusCode(StatusCodes.Status429TooManyRequests, new { error });
    }
}
