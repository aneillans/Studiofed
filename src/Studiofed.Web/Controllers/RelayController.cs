using Studiofed.Web.Services;
using Microsoft.AspNetCore.Mvc;

namespace Studiofed.Web.Controllers;

[ApiController]
public sealed class RelayController(
    IRelayService relayService,
    PublicUrls urls,
    IInstanceActor instanceActor,
    InboxTrust inboxTrust,
    IRelayFollows? relayFollows = null) : ControllerBase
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
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(body);
            if (await inboxTrust.ClassifyAsync(HttpContext, document.RootElement, cancellationToken) is InboxSender.Mismatch or InboxSender.Relay)
            {
                return Unauthorized();
            }

            // A relay we subscribed to answering our Follow.
            if (relayFollows is not null)
            {
                await relayFollows.HandleResponseAsync(document.RootElement, cancellationToken);
            }
        }
        catch (System.Text.Json.JsonException)
        {
            return BadRequest("Request body must be JSON.");
        }

        await relayService.ProcessRelayInboxAsync(Request, body, cancellationToken);
        return Accepted();
    }
}


