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

    private static readonly TimeSpan MaxClockSkew = TimeSpan.FromMinutes(5);

    public async Task InvokeAsync(HttpContext context, IRemoteActors remoteActors, Microsoft.Extensions.Options.IOptions<Options.FederationOptions> federationOptions)
    {
        if (!federationOptions.Value.VerifyInboundSignatures)
        {
            await next(context);
            return;
        }

        // Only verify POST requests to inbox endpoints
        if (context.Request.Method != HttpMethods.Post || !context.Request.Path.Value?.Contains("/inbox", StringComparison.OrdinalIgnoreCase) == true)
        {
            await next(context);
            return;
        }

        // Read body for digest verification (note: body can only be read once)
        var originalBodyStream = context.Request.Body;
        var memoryStream = new MemoryStream();

        try
        {
            await context.Request.Body.CopyToAsync(memoryStream);
            memoryStream.Position = 0;

            var body = await new StreamReader(memoryStream).ReadToEndAsync();
            memoryStream.Position = 0;
            context.Request.Body = memoryStream;

            // Check for required headers
            if (!context.Request.Headers.TryGetValue("Signature", out var signatureHeader))
            {
                logger.LogWarning("Rejecting inbox request: missing Signature header");
                context.Response.StatusCode = 401;
                await context.Response.WriteAsync("Missing required Signature header");
                return;
            }

            if (!context.Request.Headers.TryGetValue("Digest", out var digestHeader))
            {
                logger.LogWarning("Rejecting inbox request: missing Digest header");
                context.Response.StatusCode = 401;
                await context.Response.WriteAsync("Missing required Digest header");
                return;
            }

            if (!context.Request.Headers.TryGetValue("Date", out var dateHeader))
            {
                logger.LogWarning("Rejecting inbox request: missing Date header");
                context.Response.StatusCode = 401;
                await context.Response.WriteAsync("Missing required Date header");
                return;
            }

            if (!DateTimeOffset.TryParse(dateHeader.ToString(), out var parsedDate))
            {
                logger.LogWarning("Rejecting inbox request: invalid Date header format");
                context.Response.StatusCode = 401;
                await context.Response.WriteAsync("Invalid Date header format");
                return;
            }

            var nowUtc = DateTimeOffset.UtcNow;
            if (parsedDate < nowUtc - MaxClockSkew || parsedDate > nowUtc + MaxClockSkew)
            {
                logger.LogWarning("Rejecting inbox request: Date header outside allowed clock skew window. Date={Date}", parsedDate);
                context.Response.StatusCode = 401;
                await context.Response.WriteAsync("Date header outside allowed clock skew window");
                return;
            }

            var suppliedDigest = digestHeader.ToString();
            var calculatedDigest = signatureService.CalculateDigest(body);
            if (!FixedTimeEquals(suppliedDigest, calculatedDigest))
            {
                logger.LogWarning("Rejecting inbox request: digest mismatch");
                context.Response.StatusCode = 401;
                await context.Response.WriteAsync("Digest mismatch");
                return;
            }

            var parsedSignature = signatureService.ParseSignatureHeader(signatureHeader.ToString());
            if (!parsedSignature.TryGetValue("keyId", out var keyId) || string.IsNullOrWhiteSpace(keyId))
            {
                logger.LogWarning("Rejecting inbox request: missing keyId in Signature header");
                context.Response.StatusCode = 401;
                await context.Response.WriteAsync("Invalid Signature header: keyId missing");
                return;
            }

            replayProtectionService.Cleanup(nowUtc);
            var replayKey = BuildReplayKey(keyId, signatureHeader.ToString(), suppliedDigest, dateHeader.ToString());
            if (!replayProtectionService.TryRegister(replayKey, nowUtc.Add(MaxClockSkew)))
            {
                logger.LogWarning("Replay signature detected and rejected. KeyId={KeyId} Path={Path} RemoteIp={RemoteIp}",
                    keyId,
                    context.Request.Path,
                    context.Connection.RemoteIpAddress?.ToString() ?? "unknown");
                context.Response.StatusCode = 401;
                await context.Response.WriteAsync("Replay detected");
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
                context.Response.StatusCode = 401;
                await context.Response.WriteAsync("Invalid HTTP signature");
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

    private bool Verify(HttpContext context, string publicKeyPem, string signatureHeader)
        => signatureService.VerifySignedHeaders(
            publicKeyPem,
            context.Request.Method,
            context.Request.Path + context.Request.QueryString,
            name => name == "host"
                ? (string.IsNullOrWhiteSpace(context.Request.Host.Value) ? context.Request.Headers.Host.ToString() : context.Request.Host.Value)
                : context.Request.Headers.TryGetValue(name, out var value) ? value.ToString() : null,
            signatureHeader);

    private static bool FixedTimeEquals(string left, string right)
    {
        var leftBytes = Encoding.UTF8.GetBytes(left);
        var rightBytes = Encoding.UTF8.GetBytes(right);
        return CryptographicOperations.FixedTimeEquals(leftBytes, rightBytes);
    }

    private static string BuildReplayKey(string keyId, string signatureHeader, string digest, string date)
    {
        using var sha = SHA256.Create();
        var payload = $"{keyId}|{signatureHeader}|{digest}|{date}";
        return Convert.ToHexString(sha.ComputeHash(Encoding.UTF8.GetBytes(payload)));
    }
}

