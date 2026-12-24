using Studiofed.Web.Services;
using Microsoft.AspNetCore.Mvc;

namespace Studiofed.Web.Controllers;

[ApiController]
public sealed class RelayController(
    IRelayService relayService,
    PublicUrls urls,
    IInstanceActor instanceActor,
    InboxTrust inboxTrust,
    IRelayFollows? relayFollows = null,
    ForwardedActivities? forwarded = null,
    ILogger<RelayController>? logger = null,
    RemoteReports? reports = null) : ControllerBase
{
    [HttpGet("/actor")]
    public async Task<IActionResult> RelayActor(CancellationToken cancellationToken)
    {
        var key = await instanceActor.GetKeyAsync(cancellationToken);
        var payload = relayService.BuildRelayActor(Request, key.PublicKeyPem);
        return new JsonResult(payload)
        {
            ContentType = "application/activity+json"
        };
    }

    [HttpGet("/actor/followers")]
    public async Task<IActionResult> RelayFollowers([FromQuery] int limit = 200, CancellationToken cancellationToken = default)
    {
        var subs = await relayService.ListSubscriptionsAsync(Math.Clamp(limit, 1, 500), cancellationToken);
        var payload = ActivityPubJson.Document(new
        {
            id = $"{urls.Base(Request)}/actor/followers",
            type = "OrderedCollection",
            totalItems = subs.Count,
            orderedItems = subs.Select(x => x.RelayActorId)
        });

        return new JsonResult(payload)
        {
            ContentType = "application/activity+json"
        };
    }

    [HttpGet("/actor/following")]
    public IActionResult RelayFollowing()
    {
        var payload = ActivityPubJson.Document(new
        {
            id = $"{urls.Base(Request)}/actor/following",
            type = "OrderedCollection",
            totalItems = 0,
            orderedItems = Array.Empty<string>()
        });

        return new JsonResult(payload)
        {
            ContentType = "application/activity+json"
        };
    }

    [HttpPost("/actor/inbox")]
    public async Task<IActionResult> RelayInbox(CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(Request.Body);
        var body = await reader.ReadToEndAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(body))
        {
            return BadRequest("Request body must contain an ActivityPub activity.");
        }

        // Follow, Undo, Accept and Reject here change who we deliver to, so only the actor themselves can send them.
        using var document = InboundChecks.ParseObject(body);
        if (document is null)
        {
            return BadRequest("Request body must be a JSON object.");
        }

        var root = document.RootElement;
        if (await inboxTrust.IsSuspendedAsync(root, cancellationToken))
        {
            return StatusCode(StatusCodes.Status403Forbidden);
        }

        var sender = await inboxTrust.ClassifyAsync(HttpContext, root, cancellationToken);
        var log = logger ?? (ILogger)Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
        if (sender is InboxSender.Mismatch or InboxSender.Relay)
        {
            log.LogWarning("Refusing {Type} from {Actor} at /actor/inbox: {Reason}",
                InboundChecks.Text(root, "type"),
                InboxTrust.ActorOf(root),
                sender == InboxSender.Relay ? "a relay can't send these for someone else" : "it isn't signed");
            return Unauthorized();
        }

        if (sender == InboxSender.Forwarded && forwarded is null)
        {
            log.LogWarning("Forwarded {Type} from {Actor} at /actor/inbox not applied: forwarding isn't set up",
                InboundChecks.Text(root, "type"), InboxTrust.ActorOf(root));
        }

        // Someone else's activity, forwarded: applied as the actor's own only once their server confirms it.
        using var confirmed = sender == InboxSender.Forwarded && forwarded is not null
            ? await forwarded.ConfirmAsync(root, HttpContext.Items[Middleware.SignatureVerificationMiddleware.SignedActorKey] as string, cancellationToken)
            : null;
        if (sender == InboxSender.Forwarded)
        {
            if (confirmed is null)
            {
                return Accepted();
            }

            root = confirmed.RootElement;
            body = root.GetRawText();
        }

        if (RemoteReports.IsReport(root))
        {
            if (reports is not null)
            {
                await reports.HandleAsync(Request, root, cancellationToken);
            }

            return Accepted();
        }

        // A relay we subscribed to answering our Follow.
        if (relayFollows is not null)
        {
            await relayFollows.HandleResponseAsync(root, cancellationToken);
        }

        await relayService.ProcessRelayInboxAsync(Request, body, cancellationToken);
        return Accepted();
    }
}


