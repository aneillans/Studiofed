using System.Security.Cryptography;
using System.Text;
using Studiofed.Web.Services;

namespace Studiofed.Web.Middleware;

/// <summary>
/// Verifies HTTP Message Signatures on inbound ActivityPub inbox requests.
/// </summary>
public sealed class SignatureVerificationMiddleware(
    RequestDelegate next,
    ILogger<SignatureVerificationMiddleware> logger,
    IActivityPubSignatureService signatureService,
    IReplayProtectionService replayProtectionService)
{
    /// <summary>HttpContext.Items key holding the verified signer's actor id.</summary>
    public const string SignedActorKey = "studiofed:signed-actor";

    /// <summary>The largest inbox delivery read. Activities are small; Mastodon caps them near this too.</summary>
    public const int MaxBodyBytes = 1_048_576;

    private static readonly TimeSpan MaxClockSkew = TimeSpan.FromMinutes(5);

    public async Task InvokeAsync(HttpContext context, IRemoteActors remoteActors, Microsoft.Extensions.Options.IOptions<Options.FederationOptions> federationOptions)
    {
        if (!federationOptions.Value.VerifyInboundSignatures
            || context.Request.Method != HttpMethods.Post
            || !IsInboxPath(context.Request.Path))
        {
            await next(context);
            return;
        }

        // Everything that can be checked without the body is, so a request that will be refused is never read.
        if (!context.Request.Headers.TryGetValue("Signature", out var signatureHeader))
        {
            await RejectAsync(context, 401, "Missing required Signature header");
            return;
        }

        if (!context.Request.Headers.TryGetValue("Digest", out var digestHeader))
        {
            await RejectAsync(context, 401, "Missing required Digest header");
            return;
        }

        if (!context.Request.Headers.TryGetValue("Date", out var dateHeader))
        {
            await RejectAsync(context, 401, "Missing required Date header");
            return;
        }

        if (!DateTimeOffset.TryParse(dateHeader.ToString(), out var parsedDate))
        {
            await RejectAsync(context, 401, "Invalid Date header format");
            return;
        }

        var nowUtc = DateTimeOffset.UtcNow;
        if (parsedDate < nowUtc - MaxClockSkew || parsedDate > nowUtc + MaxClockSkew)
        {
            logger.LogWarning("Rejecting inbox request: Date header outside allowed clock skew window. Date={Date}", parsedDate);
            await RejectAsync(context, 401, "Date header outside allowed clock skew window");
            return;
        }

        var parsedSignature = signatureService.ParseSignatureHeader(signatureHeader.ToString());
        if (!parsedSignature.TryGetValue("keyId", out var keyId) || string.IsNullOrWhiteSpace(keyId))
        {
            await RejectAsync(context, 401, "Invalid Signature header: keyId missing");
            return;
        }

        if (context.Request.ContentLength > MaxBodyBytes)
        {
            await RejectAsync(context, 413, "Activity too large");
            return;
        }

        var originalBodyStream = context.Request.Body;
        try
        {
            // A missing or wrong Content-Length doesn't get past the cap.
            var body = await ReadAtMostAsync(originalBodyStream, MaxBodyBytes, context.RequestAborted);
            if (body is null)
            {
                await RejectAsync(context, 413, "Activity too large");
                return;
            }

            context.Request.Body = new MemoryStream(body, writable: false);

            if (!DigestMatches(digestHeader.ToString(), body))
            {
                await RejectAsync(context, 401, "Digest mismatch");
                return;
            }

            var signer = await remoteActors.GetByKeyIdAsync(keyId, refresh: false, context.RequestAborted);
            var signatureValid = signer?.PublicKeyPem is not null && Verify(context, signer.PublicKeyPem, signatureHeader.ToString());
            if (!signatureValid)
            {
                // Keys rotate: fetch the actor again once before giving up.
                signer = await remoteActors.GetByKeyIdAsync(keyId, refresh: true, context.RequestAborted);
                signatureValid = signer?.PublicKeyPem is not null && Verify(context, signer.PublicKeyPem, signatureHeader.ToString());
            }

            if (!signatureValid)
            {
                logger.LogWarning("Rejecting inbox request: signature verification failed for keyId {KeyId}", keyId);
                await RejectAsync(context, 401, "Invalid HTTP signature");
                return;
            }

            // Only a verified request is recorded, so one that failed (a stale key, a transient fetch error) can be
            // retried by its sender. It's remembered until its Date leaves the window: until then it would be accepted.
            var replayKey = BuildReplayKey(keyId, signatureHeader.ToString(), digestHeader.ToString(), dateHeader.ToString());
            if (!await replayProtectionService.TryRegisterAsync(replayKey, parsedDate + MaxClockSkew + TimeSpan.FromSeconds(30), context.RequestAborted))
            {
                logger.LogWarning("Replay signature detected and rejected. KeyId={KeyId} Path={Path} RemoteIp={RemoteIp}",
                    keyId,
                    context.Request.Path,
                    context.Connection.RemoteIpAddress?.ToString() ?? "unknown");
                await RejectAsync(context, 401, "Replay detected");
                return;
            }

            context.Items[SignedActorKey] = signer!.Uri;
            logger.LogInformation("Inbox request signature verification passed");

            await next(context);
        }
        finally
        {
            context.Request.Body = originalBodyStream;
        }
    }

    /// <summary>
    /// The inboxes FederationController and RelayController serve: /users/{name}/inbox, the shared /users/inbox,
    /// Pixelfed's /f/inbox and the instance actor's /actor/inbox.
    /// </summary>
    public static bool IsInboxPath(PathString path)
    {
        var segments = (path.Value ?? string.Empty).Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segments switch
        {
            [var users, _, var inbox] => Is(users, "users") && Is(inbox, "inbox"),
            [var first, var inbox] => Is(inbox, "inbox") && (Is(first, "users") || Is(first, "f") || Is(first, "actor")),
            _ => false
        };

        static bool Is(string segment, string name) => string.Equals(segment, name, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Whether the Digest header has a SHA-256 of exactly these bytes. Other algorithms listed alongside are ignored;
    /// one of them alone doesn't pass.
    /// </summary>
    public static bool DigestMatches(string digestHeader, byte[] body)
    {
        var expected = Encoding.ASCII.GetBytes(Convert.ToBase64String(SHA256.HashData(body)));
        foreach (var part in digestHeader.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var at = part.IndexOf('=');
            if (at > 0 && string.Equals(part[..at], "SHA-256", StringComparison.OrdinalIgnoreCase)
                && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(part[(at + 1)..]), expected))
            {
                return true;
            }
        }

        return false;
    }

    private async Task RejectAsync(HttpContext context, int status, string message)
    {
        logger.LogWarning("Rejecting inbox request: {Reason}", message);
        context.Response.StatusCode = status;
        await context.Response.WriteAsync(message);
    }

    private bool Verify(HttpContext context, string publicKeyPem, string signatureHeader)
        => signatureService.VerifySignedHeaders(
            publicKeyPem,
            context.Request.Method,
            context.Request.Path + context.Request.QueryString,
            name => name == "host"
                ? (string.IsNullOrWhiteSpace(context.Request.Host.Value) ? context.Request.Headers.Host.ToString() : context.Request.Host.Value)
                : context.Request.Headers.TryGetValue(name, out var value) ? value.ToString() : null,
            signatureHeader);

    // Null when the body is longer than the limit.
    private static async Task<byte[]?> ReadAtMostAsync(Stream body, int limit, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await body.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + read > limit)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    private static string BuildReplayKey(string keyId, string signatureHeader, string digest, string date)
    {
        var payload = $"{keyId}|{signatureHeader}|{digest}|{date}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));
    }
}
