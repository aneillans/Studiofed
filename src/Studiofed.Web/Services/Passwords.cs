using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Studiofed.Web.Data;
using Studiofed.Web.Models;

namespace Studiofed.Web.Services;

/// <summary>Password hashing (PBKDF2-SHA256, plus checking Pixelfed's bcrypt) and opaque token hashing.</summary>
public static class Passwords
{
    /// <summary>Rounds for new hashes (OWASP, PBKDF2-SHA256). Each hash carries its own count, so raising this is safe.</summary>
    public const int Pbkdf2Iterations = 600_000;
    private const int SaltSizeBytes = 16;
    private const int HashSizeBytes = 32;

    public static string Hash(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(SaltSizeBytes);
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, Pbkdf2Iterations, HashAlgorithmName.SHA256, HashSizeBytes);
        return $"PBKDF2-SHA256${Pbkdf2Iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }

    /// <summary>
    /// Whether a password that matched <paramref name="proven"/> still does, now that the account holds
    /// <paramref name="current"/>. The same password can have a new hash, as when a first sign-in replaces Pixelfed's.
    /// </summary>
    public static bool StillMatches(string? password, string? proven, string? current)
        => current == proven || (!string.IsNullOrEmpty(password) && !string.IsNullOrWhiteSpace(current) && Verify(password, current));

    public static bool Verify(string password, string storedHash)
    {
        if (IsBcrypt(storedHash))
        {
            try
            {
                return BCrypt.Net.BCrypt.Verify(password, storedHash);
            }
            catch (Exception ex) when (ex is BCrypt.Net.SaltParseException or ArgumentException)
            {
                // A damaged hash can't match any password.
                return false;
            }
        }

        var parts = storedHash.Split('$');
        if (parts.Length != 4 || !string.Equals(parts[0], "PBKDF2-SHA256", StringComparison.Ordinal))
        {
            return false;
        }

        if (!int.TryParse(parts[1], out var iterations))
        {
            return false;
        }

        var salt = Convert.FromBase64String(parts[2]);
        var expected = Convert.FromBase64String(parts[3]);
        var actual = Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, expected.Length);
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }

    /// <summary>
    /// Whether a hash is weaker than new ones: Pixelfed's bcrypt, or fewer rounds. Never for more rounds, so lowering
    /// the count doesn't weaken what's stored.
    /// </summary>
    public static bool NeedsRehash(string storedHash) => IsBcrypt(storedHash) || (Rounds(storedHash) is { } rounds && rounds < Pbkdf2Iterations);

    /// <summary>
    /// Does the rounds an older hash lacks, after a wrong password: otherwise a quicker answer would say the username
    /// exists, as unknown ones are checked against a new hash.
    /// </summary>
    public static void SpendMissingRounds(string password, string storedHash)
    {
        if (Rounds(storedHash) is { } rounds && rounds < Pbkdf2Iterations)
        {
            Rfc2898DeriveBytes.Pbkdf2(password, new byte[SaltSizeBytes], Pbkdf2Iterations - rounds, HashAlgorithmName.SHA256, HashSizeBytes);
        }
    }

    private static int? Rounds(string storedHash)
        => storedHash.Split('$') is ["PBKDF2-SHA256", var count, _, _] && int.TryParse(count, out var rounds) && rounds > 0 ? rounds : null;

    /// <summary>What a sign-in in progress keeps of the password it was started with, to tell if that changes.</summary>
    public static string Digest(string? passwordHash) => HashToken(passwordHash ?? string.Empty);

    // Laravel (Pixelfed) writes $2y$; other bcrypt implementations write $2a$ or $2b$.
    public static bool IsBcrypt(string storedHash)
        => storedHash.StartsWith("$2y$", StringComparison.Ordinal)
           || storedHash.StartsWith("$2a$", StringComparison.Ordinal)
           || storedHash.StartsWith("$2b$", StringComparison.Ordinal);

    /// <summary>A new random token for a link or session (URL-safe base64, 256 bits).</summary>
    public static string NewToken()
        => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>What's stored for a token: its SHA-256 in hex.</summary>
    public static string HashToken(string rawToken) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(rawToken)));

    /// <summary>The stored hash of the session in an Authorization header, or null without one.</summary>
    public static string? SessionHash(string? authorizationHeader)
        => authorizationHeader is { } header && header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            ? HashToken(header["Bearer ".Length..].Trim())
            : null;

    /// <summary>
    /// Whether a session hasn't been ended, checked again under the account's lock: a password reset may have come
    /// after the request was let in. True without a header, for callers that aren't a request.
    /// </summary>
    public static async Task<bool> SessionLivesAsync(AppDbContext db, string? authorizationHeader, CancellationToken cancellationToken)
        => SessionHash(authorizationHeader) is not { } hash
            || await db.UserSessions.AnyAsync(x => x.TokenHash == hash && x.RevokedUtc == null, cancellationToken);

    /// <summary>Starts a session for <paramref name="userId"/> and returns its bearer token.</summary>
    public static async Task<string> CreateSessionAsync(AppDbContext db, Guid userId, int sessionDays, CancellationToken cancellationToken)
    {
        var rawToken = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        db.UserSessions.Add(new UserSession
        {
            LocalUserId = userId,
            TokenHash = HashToken(rawToken),
            ExpiresUtc = DateTimeOffset.UtcNow.AddDays(Math.Clamp(sessionDays, 1, 30))
        });

        await db.SaveChangesAsync(cancellationToken);
        return rawToken;
    }
}
