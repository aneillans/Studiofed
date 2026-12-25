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

    public async Task InvokeAsync(HttpContext context, IRemoteActors remoteActors, Microsoft.Extensions.Options.IOptions<Options.FederationOptions> federationOptions, Data.AppDbContext? db = null)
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

        // RFC 9421 names its signatures in Signature-Input; the older draft puts everything in Signature.
        var (signature, refusal) = context.Request.Headers.TryGetValue("Signature-Input", out var signatureInput)
            ? ReadMessageSignature(context, signatureInput.ToString(), signatureHeader.ToString(), federationOptions.Value)
            : ReadDraftSignature(context, signatureHeader.ToString());
        if (signature is null)
        {
            await RejectAsync(context, 401, refusal!);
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

            if (!signature.DigestMatches(body))
            {
                await RejectAsync(context, 401, "Digest mismatch");
                return;
            }

            // As Mastodon does: an account deleting or updating itself that was never stored here has nothing here to
            // change. Its key usually can't be fetched any more (HTTP 410), and refusing would only bring retries.
            if (await AcceptUnknownAsync())
            {
                return;
            }

            var keyId = signature.KeyId;

            // As Mastodon does: a key on a suspended server is refused with 403 before anything is fetched from there.
            if (db is not null && await Services.DomainBlocks.IsSuspendedAsync(db, keyId, context.RequestAborted))
            {
                await RejectAsync(context, 403, "The signer's server is suspended here");
                return;
            }

            var signer = await remoteActors.GetByKeyIdAsync(keyId, refresh: false, context.RequestAborted);
            var signatureValid = signer?.PublicKeyPem is not null && signature.Verify(signer.PublicKeyPem);
            if (!signatureValid)
            {
                // Keys rotate: fetch the actor again once before giving up.
                signer = await remoteActors.GetByKeyIdAsync(keyId, refresh: true, context.RequestAborted);
                signatureValid = signer?.PublicKeyPem is not null && signature.Verify(signer.PublicKeyPem);
            }

            // Fetching the key removes an account whose server says it's gone, which is all its own Delete asks for.
            if (!signatureValid && await AcceptUnknownAsync())
            {
                return;
            }

            if (!signatureValid)
            {
                logger.LogWarning("Rejecting inbox request: signature verification failed for keyId {KeyId} ({Scheme})", keyId, signature.Scheme);
                await RejectAsync(context, 401, "Invalid HTTP signature");
                return;
            }

            // Only a verified request is recorded, so one that failed (a stale key, a transient fetch error) can be
            // retried by its sender. It's remembered until its time leaves the window: until then it would be accepted.
            var replayKey = BuildReplayKey(keyId, signature.ReplayMaterial);
            if (!await replayProtectionService.TryRegisterAsync(replayKey, signature.SignedAt + MaxClockSkew + TimeSpan.FromSeconds(30), context.RequestAborted))
            {
                logger.LogWarning("Replay signature detected and rejected. KeyId={KeyId} Path={Path} RemoteIp={RemoteIp}",
                    keyId,
                    context.Request.Path,
                    context.Connection.RemoteIpAddress?.ToString() ?? "unknown");
                await RejectAsync(context, 401, "Replay detected");
                return;
            }

            context.Items[SignedActorKey] = signer!.Uri;
            if (db is not null)
            {
                // Its server is up, so deliveries to it are worth trying again. An actor can name any inbox as its own, so
                // only those on its server count.
                await new Services.ServerFailures(db).WorksAsync(new[] { signer.Inbox, signer.SharedInbox }.Where(x => x is not null && Services.InboundChecks.SameOrigin(x, signer.Uri)), context.RequestAborted);
            }

            logger.LogInformation("Inbox request signature verification passed ({Scheme})", signature.Scheme);

            await next(context);

            async Task<bool> AcceptUnknownAsync()
            {
                if (ActorActingOnItself(body) is not { } self || await remoteActors.IsKnownAsync(self.Actor, context.RequestAborted))
                {
                    return false;
                }

                logger.LogInformation("Ignoring {Type} of {Actor}: the actor isn't stored here, so there's nothing to change", self.Type, self.Actor);
                context.Response.StatusCode = StatusCodes.Status202Accepted;
                return true;
            }
        }
        finally
        {
            context.Request.Body = originalBodyStream;
        }
    }

    /// <summary>A signature read from the headers, ready to check against the body and a key.</summary>
    private sealed record InboundSignature(
        string Scheme,
        string KeyId,
        DateTimeOffset SignedAt,
        string ReplayMaterial,
        Func<byte[], bool> DigestMatches,
        Func<string, bool> Verify);

    // draft-cavage-http-signatures, as Mastodon has always signed: Signature, Digest and Date headers.
    private (InboundSignature? Signature, string? Refusal) ReadDraftSignature(HttpContext context, string signatureHeader)
    {
        if (!context.Request.Headers.TryGetValue("Digest", out var digestHeader))
        {
            return (null, "Missing required Digest header");
        }

        if (!context.Request.Headers.TryGetValue("Date", out var dateHeader))
        {
            return (null, "Missing required Date header");
        }

        if (!DateTimeOffset.TryParse(dateHeader.ToString(), out var parsedDate))
        {
            return (null, "Invalid Date header format");
        }

        if (!WithinSkew(parsedDate))
        {
            logger.LogWarning("Rejecting inbox request: Date header outside allowed clock skew window. Date={Date}", parsedDate);
            return (null, "Date header outside allowed clock skew window");
        }

        var parsedSignature = signatureService.ParseSignatureHeader(signatureHeader);
        if (!parsedSignature.TryGetValue("keyId", out var keyId) || string.IsNullOrWhiteSpace(keyId))
        {
            return (null, "Invalid Signature header: keyId missing");
        }

        var digest = digestHeader.ToString();
        return (new InboundSignature(
            "draft-cavage",
            keyId,
            parsedDate,
            $"{signatureHeader}|{digest}|{dateHeader}",
            body => DigestMatches(digest, body),
            pem => Verify(context, pem, signatureHeader)), null);
    }

    // RFC 9421 HTTP Message Signatures, which Mastodon 4.7+ falls back to: Signature-Input, Signature and an RFC 9530
    // Content-Digest. What Mastodon requires of one is required here: a created time, and coverage of the method, the
    // target URI and the body's digest.
    private (InboundSignature? Signature, string? Refusal) ReadMessageSignature(
        HttpContext context, string signatureInput, string signatureHeader, Options.FederationOptions options)
    {
        if (!context.Request.Headers.TryGetValue("Content-Digest", out var contentDigestHeader))
        {
            return (null, "Missing required Content-Digest header");
        }

        var entries = MessageSignatures.Parse(signatureInput, signatureHeader);
        if (entries.Count == 0)
        {
            return (null, "Invalid Signature-Input or Signature header");
        }

        var entry = entries.FirstOrDefault(CoversTheRequest);
        if (entry is null)
        {
            return (null, "Signature doesn't cover @method, @target-uri and content-digest with a keyid and created time");
        }

        var created = MessageSignatures.Time(entry.Created);
        if (created is null || !WithinSkew(created.Value))
        {
            logger.LogWarning("Rejecting inbox request: signature created outside allowed clock skew window. Created={Created}", created);
            return (null, "Signature created outside allowed clock skew window");
        }

        if (entry.Expires is not null && (MessageSignatures.Time(entry.Expires) is not { } expires || expires < DateTimeOffset.UtcNow))
        {
            return (null, "Signature expired");
        }

        var contentDigest = contentDigestHeader.ToString();
        return (new InboundSignature(
            "rfc9421",
            entry.KeyId!,
            created.Value,
            $"{Convert.ToBase64String(entry.Signature)}|{contentDigest}|{entry.Created}",
            body => MessageSignatures.ContentDigestMatches(contentDigest, body),
            pem => VerifyMessageSignature(context, entry, pem, options)), null);
    }

    private static bool CoversTheRequest(MessageSignatures.Entry entry)
        => !string.IsNullOrWhiteSpace(entry.KeyId)
           && entry.Created is not null
           && entry.Components.Contains("@method")
           && (entry.Components.Contains("@target-uri")
               || (entry.Components.Contains("@authority") && (entry.Components.Contains("@path") || entry.Components.Contains("@request-target"))))
           && entry.Components.Contains("content-digest");

    // The target URI as the sender saw it. TLS ends at the proxy, so this app sees http: the public base URL and the
    // https form of the request's host are tried too. Each is this server's own address, so none widens what's accepted.
    private static bool VerifyMessageSignature(HttpContext context, MessageSignatures.Entry entry, string publicKeyPem, Options.FederationOptions options)
    {
        var request = context.Request;
        var origins = new List<(string Scheme, string Authority)>();
        if (TryOrigin(PublicUrls.TryNormalizeBaseUrl(options.PublicBaseUrl)) is { } configured)
        {
            origins.Add(configured);
        }

        if (request.Host.HasValue)
        {
            origins.Add(("https", request.Host.Value.ToLowerInvariant()));
            origins.Add((request.Scheme, request.Host.Value.ToLowerInvariant()));
        }

        var path = request.PathBase.Add(request.Path).ToUriComponent();
        var query = request.QueryString.HasValue ? request.QueryString.Value! : string.Empty;
        foreach (var (scheme, authority) in origins.Distinct())
        {
            var signatureBase = MessageSignatures.SignatureBase(entry, name => name switch
            {
                "@method" => request.Method,
                "@target-uri" => $"{scheme}://{AuthorityWithoutDefaultPort(scheme, authority)}{path}{query}",
                "@authority" => AuthorityWithoutDefaultPort(scheme, authority),
                "@scheme" => scheme,
                "@request-target" => path + query,
                "@path" => path,
                "@query" => query.Length > 0 ? query : "?",
                _ => null
            }, name => request.Headers.TryGetValue(name, out var values)
                ? string.Join(", ", values.Select(v => (v ?? string.Empty).Trim()))
                : null);
            if (signatureBase is not null && MessageSignatures.Verify(publicKeyPem, entry, signatureBase))
            {
                return true;
            }
        }

        return false;

        static (string, string)? TryOrigin(string? baseUrl)
            => Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) ? (uri.Scheme, uri.Authority.ToLowerInvariant()) : null;
    }

    private static string AuthorityWithoutDefaultPort(string scheme, string authority)
        => (scheme == "https" && authority.EndsWith(":443", StringComparison.Ordinal)) || (scheme == "http" && authority.EndsWith(":80", StringComparison.Ordinal))
            ? authority[..authority.LastIndexOf(':')]
            : authority;

    private static bool WithinSkew(DateTimeOffset time)
    {
        var nowUtc = DateTimeOffset.UtcNow;
        return time >= nowUtc - MaxClockSkew && time <= nowUtc + MaxClockSkew;
    }

    /// <summary>
    /// The actor and type when a body is a Delete or Update whose object is its own actor (an account deleting or
    /// updating itself), else null.
    /// </summary>
    public static (string Type, string Actor)? ActorActingOnItself(byte[] body)
    {
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind != System.Text.Json.JsonValueKind.Object
                || InboundChecks.Text(root, "type") is not (("Delete" or "Update") and { } type))
            {
                return null;
            }

            var actor = InboxTrust.ActorOf(root);
            var target = root.TryGetProperty("object", out var obj)
                ? obj.ValueKind switch
                {
                    System.Text.Json.JsonValueKind.String => obj.GetString(),
                    System.Text.Json.JsonValueKind.Object when obj.TryGetProperty("id", out var id) && id.ValueKind == System.Text.Json.JsonValueKind.String => id.GetString(),
                    _ => null
                }
                : null;
            return !string.IsNullOrEmpty(actor) && actor == target ? (type, actor) : null;
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException)
        {
            // Not JSON, or a string in it isn't valid text.
            return null;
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

    private static string BuildReplayKey(string keyId, string material)
    {
        var payload = $"{keyId}|{material}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));
    }
}
