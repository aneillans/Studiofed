using System.Globalization;
using Studiofed.Web.Telemetry;
using System.Diagnostics;
using System.Text;
using Studiofed.Web.Models;
using Microsoft.AspNetCore.Http;

namespace Studiofed.Web.Services;

public sealed class FederationDeliveryService(
    IActivityRepository activityRepository,
    IUserRepository userRepository,
    IFollowRequestRepository followRequestRepository,
    IActivityPubService activityPubService,
    IActivityPubSignatureService signatureService,
    IDeliveryRepository deliveryRepository,
    IHttpClientFactory httpClientFactory,
    PublicUrls urls,
    ILogger<FederationDeliveryService> logger,
    IInstanceActor instanceActor,
    IBlockedDomainRepository? blockedDomains = null,
    ServerFailures? serverFailures = null) : IFederationDeliveryService
{
    private const int SerialBatchSize = 25;

    // How long one delivery can take: the federation HttpClient's timeout.
    private static readonly TimeSpan DeliveryTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MinimumLease = TimeSpan.FromMinutes(20);

    public async Task<int> DeliverPendingAsync(CancellationToken cancellationToken = default)
    {
        var delivered = 0;
        foreach (var activity in await ClaimPendingAsync(SerialBatchSize, 1, cancellationToken))
        {
            if (await DeliverClaimedAsync(activity, cancellationToken))
            {
                delivered += 1;
            }
        }

        return delivered;
    }

    public async Task<IReadOnlyList<FederatedActivity>> ClaimPendingAsync(int batchSize, int perHostConcurrency, CancellationToken cancellationToken = default)
    {
        // New activities and those due a retry, held so other replicas leave them alone. The lease outlasts the worst
        // case, a whole batch to one server that times out every time, so a slow batch isn't taken over and sent
        // twice.
        var lease = Lease(batchSize, perHostConcurrency);
        var due = await activityRepository.ClaimOutboundAsync(batchSize, lease, cancellationToken);
        // The claim doesn't return rows in its own order; deliveries to one inbox must go out oldest first.
        return [.. due.OrderBy(x => x.NextRetryUtc ?? x.CreatedUtc).ThenBy(x => x.CreatedUtc)];
    }

    public static TimeSpan Lease(int batchSize, int perHostConcurrency)
    {
        var worst = DeliveryTimeout * Math.Ceiling(batchSize / (double)Math.Max(1, perHostConcurrency)) * 1.5;
        return worst > MinimumLease ? worst : MinimumLease;
    }

    public async Task<bool> DeliverClaimedAsync(FederatedActivity claimed, CancellationToken cancellationToken = default)
    {
        // It can have waited for others in its batch, and its post been deleted, restricted or edited meanwhile.
        if (await activityRepository.StillToSendAsync(claimed, cancellationToken) is not { } activity)
        {
            return false;
        }

        var client = httpClientFactory.CreateClient(FederationNetwork.DeliveryClient);

        if (string.Equals(activity.Type, "ProfileUpdateFanout", StringComparison.Ordinal))
        {
            // The updates it queues are saved inside this span, so their deliveries join the same trace.
            using var fanout = StartSpan("federation fanout", activity);
            await ProcessProfileUpdateFanoutAsync(activity, cancellationToken);
            return false;
        }

        if (string.IsNullOrWhiteSpace(activity.DestinationInbox))
        {
            return false;
        }

        var stopwatch = Stopwatch.StartNew();
        using var span = StartSpan("federation deliver", activity);
        span?.SetTag("activitypub.activity.type", activity.Type);
        span?.SetTag("server.address", Uri.TryCreate(activity.DestinationInbox, UriKind.Absolute, out var inbox) ? inbox.Host : null);
        span?.SetTag("studiofed.delivery.attempt", activity.DeliveryAttempts + 1);

        // Nothing more goes to a suspended server, except the Rejects and Undos that end its follows.
        if (blockedDomains is not null
            && activity.Type is not ("Reject" or "Undo")
            && await blockedDomains.IsBlockedAsync(activity.DestinationInbox, cancellationToken))
        {
            Record(span, "dead_letter", "DomainSuspended");
            await activityRepository.MarkAsDeadLetterAsync(activity.Id, "DomainSuspended", cancellationToken);
            return false;
        }

        // Nor to one that hasn't been reached for days, except a Follow, so someone can still try.
        if (serverFailures is not null && activity.Type != "Follow" && await serverFailures.IsUnavailableAsync(activity.DestinationInbox, cancellationToken))
        {
            Record(span, "dead_letter", "ServerUnavailable");
            await activityRepository.MarkAsDeadLetterAsync(activity.Id, "ServerUnavailable", cancellationToken);
            return false;
        }

        var delivered = false;
        try
        {
            // Signed with the sender's key: the instance actor's own, or the user's.
            var privateKeyPem = activity.Username == InstanceActor.ActivityUsername
                ? (await instanceActor.GetKeyAsync(cancellationToken)).PrivateKeyPem
                : (await userRepository.FindIncludingInactiveAsync(activity.Username, cancellationToken))?.PrivateKeyPem;
            if (privateKeyPem is null)
            {
                logger.LogWarning("Cannot deliver activity: user '{Username}' has no private key.", activity.Username);
                Record(span, "dead_letter", "MissingPrivateKey");
                await activityRepository.MarkAsDeadLetterAsync(activity.Id, "MissingPrivateKey", cancellationToken);
                await deliveryRepository.LogDeliveryAttemptAsync(
                    activity.Id,
                    activity.DeliveryAttempts + 1,
                    activity.DestinationInbox,
                    false,
                    null,
                    "MissingPrivateKey",
                    null,
                    cancellationToken);
                return false;
            }

            using var content = new StringContent(activity.PayloadJson, Encoding.UTF8, "application/activity+json");
            var contentType = content.Headers.ContentType?.ToString() ?? "application/activity+json";

            // Calculate digest and sign request
            var destinationUri = new Uri(activity.DestinationInbox);
            var digest = signatureService.CalculateDigest(activity.PayloadJson);
            var path = destinationUri.PathAndQuery;
            var host = destinationUri.IsDefaultPort ? destinationUri.Host : $"{destinationUri.Host}:{destinationUri.Port}";
            var date = DateTimeOffset.UtcNow.ToString("R");
            var actorUrl = TryExtractActorUrl(activity.PayloadJson) ?? $"{urls.BaseUrl ?? "https://localhost"}/users/{activity.Username}";
            var keyId = $"{actorUrl}#main-key";
            var signature = signatureService.SignRequest(privateKeyPem, "POST", path, host, date, digest, keyId, contentType);

            // Add required headers
            var request = new HttpRequestMessage(HttpMethod.Post, activity.DestinationInbox)
            {
                Content = content
            };
            request.Headers.Host = host;
            request.Headers.TryAddWithoutValidation("Date", date);
            request.Headers.Add("Signature", signature);
            request.Headers.Add("Digest", digest);

            // Only the status matters, so the body isn't read.
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            stopwatch.Stop();

            var success = response.IsSuccessStatusCode;
            var statusCode = (int)response.StatusCode;

            // Log delivery attempt
            await deliveryRepository.LogDeliveryAttemptAsync(
                activity.Id,
                activity.DeliveryAttempts + 1,
                activity.DestinationInbox,
                success,
                statusCode,
                success ? null : $"HTTP {statusCode}",
                stopwatch.ElapsedMilliseconds,
                cancellationToken);

            if (success)
            {
                await activityRepository.MarkDeliveredAsync(activity.Id, true, statusCode.ToString(CultureInfo.InvariantCulture), cancellationToken);
                Record(span, "delivered", null);
                logger.LogInformation("Successfully delivered activity {ActivityId} to {Inbox} (attempt {Attempt})",
                    activity.ActivityId, activity.DestinationInbox, activity.DeliveryAttempts + 1);
                delivered = true;
            }
            else
            {
                await FailedAsync(activity, span, $"HTTP {statusCode}", statusCode.ToString(CultureInfo.InvariantCulture), null, DeliveryRetries.IsPermanent(response.StatusCode), cancellationToken);
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            stopwatch.Stop();
            span.Fail(ex);
            await deliveryRepository.LogDeliveryAttemptAsync(
                activity.Id,
                activity.DeliveryAttempts + 1,
                activity.DestinationInbox,
                false,
                null,
                ex is HttpRequestException ? ex.Message : ex.GetType().Name,
                stopwatch.ElapsedMilliseconds,
                cancellationToken);
            await FailedAsync(activity, span, ex is HttpRequestException ? $"Network error: {ex.Message}" : ex.GetType().Name, ex.GetType().Name, ex, false, cancellationToken);
        }

        // Outside the above: it has arrived, whatever comes of this.
        if (delivered && serverFailures is not null)
        {
            await serverFailures.WorksAsync([activity.DestinationInbox], cancellationToken);
        }

        return delivered;
    }

    // Schedules another attempt, or gives up if that won't help. What's worth trying again counts against the server. One
    // that refuses for good works, as on Mastodon.
    private async Task FailedAsync(FederatedActivity activity, Activity? span, string reason, string status, Exception? exception, bool permanent, CancellationToken cancellationToken)
    {
        var attempt = activity.DeliveryAttempts + 1;
        if (permanent || attempt >= DeliveryRetries.MaxAttempts)
        {
            await activityRepository.MarkAsDeadLetterAsync(activity.Id, permanent ? $"Refused: {reason}" : $"Failed after {attempt} attempts, last: {reason}", cancellationToken);
            Record(span, "dead_letter", reason);
            logger.LogError(exception, "Gave up delivering activity {ActivityId} to {Inbox} (attempt {Attempt}, {Reason})",
                activity.ActivityId, activity.DestinationInbox, attempt, reason);
        }
        else
        {
            await activityRepository.MarkDeliveredAsync(activity.Id, false, status, cancellationToken);
            Record(span, "retry", reason);
            logger.LogWarning(exception, "Delivery failed for activity {ActivityId} to {Inbox} (attempt {Attempt}, {Reason}). Scheduled for retry.",
                activity.ActivityId, activity.DestinationInbox, attempt, reason);
        }

        if (serverFailures is null)
        {
            return;
        }

        if (permanent)
        {
            await serverFailures.WorksAsync([activity.DestinationInbox], cancellationToken);
        }
        else if (exception is null or HttpRequestException or OperationCanceledException)
        {
            await serverFailures.FailedAsync(activity.DestinationInbox!, cancellationToken);
        }
    }

    /// <summary>
    /// A span for work on a queued activity. The first attempt continues the trace that queued it; a retry, which
    /// can come hours or days later, starts its own trace linked to that one.
    /// </summary>
    public static Activity? StartSpan(string name, FederatedActivity activity)
    {
        if (!ActivityContext.TryParse(activity.TraceParent, null, out var queuedIn))
        {
            return StudiofedTelemetry.Source.StartActivity(name, ActivityKind.Consumer);
        }

        return activity.DeliveryAttempts == 0
            ? StudiofedTelemetry.Source.StartActivity(name, ActivityKind.Consumer, queuedIn)
            : StudiofedTelemetry.Source.StartActivity(name, ActivityKind.Consumer, default(ActivityContext), links: [new ActivityLink(queuedIn)]);
    }

    // Counts the attempt by outcome (delivered, retry or dead_letter) and marks the span failed unless delivered.
    private static void Record(Activity? span, string outcome, string? error)
    {
        StudiofedTelemetry.Deliveries.Add(1, new KeyValuePair<string, object?>("outcome", outcome));
        span?.SetTag("studiofed.delivery.outcome", outcome);
        if (error is not null && span?.Status != ActivityStatusCode.Error)
        {
            span?.SetStatus(ActivityStatusCode.Error, error);
        }
    }

    private async Task ProcessProfileUpdateFanoutAsync(FederatedActivity activity, CancellationToken cancellationToken)
    {
        try
        {
            // Without Federation:PublicBaseUrl the actor's URLs come from the scheme and host stored when the
            // change was made; with it, ActivityPubService uses the base URL and these are ignored.
            var context = System.Text.Json.JsonSerializer.Deserialize<ProfileUpdateFanoutPayload>(activity.PayloadJson);
            var scheme = string.IsNullOrWhiteSpace(context?.Scheme) ? "https" : context.Scheme;
            var host = string.IsNullOrWhiteSpace(context?.Host) ? "localhost" : context.Host;

            // Suspension and unsuspension go out through here too, so the account may be suspended.
            var user = await userRepository.FindIncludingInactiveAsync(activity.Username, cancellationToken);
            if (user is null)
            {
                await activityRepository.MarkAsDeadLetterAsync(activity.Id, "ProfileUpdateUserMissing", cancellationToken);
                return;
            }

            var requestContext = new DefaultHttpContext();
            requestContext.Request.Scheme = scheme;
            requestContext.Request.Host = new HostString(host);
            var updatePayload = System.Text.Json.JsonSerializer.Serialize(activityPubService.BuildUpdateActorActivity(requestContext.Request, user));

            var followers = await followRequestRepository.ListFollowerInboxesAsync([user.Id], cancellationToken);
            var deliveries = followers.Select(x => x.Destination).Distinct(StringComparer.Ordinal)
                .Select(inbox => new FederatedActivity
                {
                    ActivityId = $"profile-update:{activity.Id}:{Guid.NewGuid():N}",
                    Username = user.Username,
                    Type = "Update",
                    PayloadJson = updatePayload,
                    Direction = ActivityDirection.Outbound,
                    DestinationInbox = inbox,
                    ObjectKey = $"profile:{user.Id}"
                })
                .ToList();
            await activityRepository.CompleteFanoutAsync(activity.Id, deliveries, cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            // Nothing was queued, so it can simply be done again.
            logger.LogError(ex, "Failed to expand profile update fanout activity {ActivityId}", activity.ActivityId);
            if (activity.DeliveryAttempts + 1 >= DeliveryRetries.MaxAttempts)
            {
                await activityRepository.MarkAsDeadLetterAsync(activity.Id, $"ProfileUpdateFanoutFailed:{ex.GetType().Name}", cancellationToken);
            }
            else
            {
                await activityRepository.MarkDeliveredAsync(activity.Id, false, $"ProfileUpdateFanoutFailed:{ex.GetType().Name}", cancellationToken);
            }
        }
    }

    private sealed record ProfileUpdateFanoutPayload(Guid UserId, string Username, string Scheme, string Host);

    private static string? TryExtractActorUrl(string payloadJson)
    {
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(payloadJson);
            if (document.RootElement.TryGetProperty("actor", out var actorElement)
                && actorElement.ValueKind == System.Text.Json.JsonValueKind.String)
            {
                return actorElement.GetString();
            }
        }
        catch
        {
            // Ignore parse errors; caller has fallback behavior.
        }

        return null;
    }
}

