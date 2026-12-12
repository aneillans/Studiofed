using System.Text.Json;
using System.Text.Json.Nodes;

namespace Studiofed.Web.Services;

/// <summary>
/// Confirms a forwarded activity: one signed by someone other than its actor, as Mastodon does when it passes a reply
/// to one of its users' posts on to that user's followers, or a deletion of one. As with what a relay brings, the
/// copy that arrived isn't trusted as written: the actor's own server is asked. What it confirms comes back as an
/// activity to apply as the actor's own. What it can't confirm is logged with the reason, never dropped silently.
/// </summary>
public sealed class ForwardedActivities(IRemoteActors remoteActors, ILogger<ForwardedActivities> logger)
{
    /// <summary>
    /// The activity as the actor's server confirms it, or null (logged) when it can't be confirmed: a Create or Update
    /// carries the object fetched from its server; a Delete holds once that server says the object is gone; anything
    /// else is the activity fetched by its id.
    /// </summary>
    public async Task<JsonDocument?> ConfirmAsync(JsonElement activity, string? signer, CancellationToken cancellationToken = default)
    {
        var type = InboundChecks.Text(activity, "type");
        var actor = InboxTrust.ActorOf(activity);
        var id = InboundChecks.Text(activity, "id");
        if (type is null || actor is null)
        {
            return NotApplied(type, id, actor, signer, "it names no type or actor");
        }

        var activityId = id is not null && InboundChecks.SameOrigin(id, actor) ? id : null;
        switch (type)
        {
            case "Create" or "Update":
                {
                    var objectId = InboundChecks.IdOf(activity, "object");
                    if (objectId is null || !InboundChecks.SameOrigin(objectId, actor))
                    {
                        return NotApplied(type, id, actor, signer, "its object isn't on the actor's server");
                    }

                    using var fetched = await remoteActors.FetchObjectAsync(objectId, cancellationToken);
                    if (fetched is null)
                    {
                        return NotApplied(type, id, actor, signer, $"the actor's server didn't return {objectId}");
                    }

                    var obj = fetched.RootElement;
                    if (obj.ValueKind != JsonValueKind.Object || InboundChecks.Text(obj, "id") != objectId || InboundChecks.IdOf(obj, "attributedTo") != actor)
                    {
                        return NotApplied(type, id, actor, signer, $"{objectId} as its server has it isn't the actor's");
                    }

                    // Who it's addressed to comes from the object as fetched, not from the forwarded copy.
                    var rebuilt = new JsonObject
                    {
                        ["@context"] = ActivityPubJson.ActivityStreams,
                        ["id"] = activityId,
                        ["type"] = type,
                        ["actor"] = actor,
                        ["object"] = JsonNode.Parse(obj.GetRawText())
                    };
                    CopyAudience(obj, rebuilt);
                    return Applied(type, id, actor, signer, rebuilt);
                }

            case "Delete":
                {
                    var objectId = InboundChecks.IdOf(activity, "object");
                    if (objectId is null || !InboundChecks.SameOrigin(objectId, actor))
                    {
                        return NotApplied(type, id, actor, signer, "its object isn't on the actor's server");
                    }

                    if (!await remoteActors.IsGoneAsync(objectId, cancellationToken))
                    {
                        return NotApplied(type, id, actor, signer, $"the actor's server doesn't say {objectId} is gone");
                    }

                    // The forwarded audience only decides which local inboxes look at it; the deletion itself is confirmed.
                    var rebuilt = new JsonObject
                    {
                        ["@context"] = ActivityPubJson.ActivityStreams,
                        ["id"] = activityId,
                        ["type"] = type,
                        ["actor"] = actor,
                        ["object"] = objectId == actor ? objectId : new JsonObject { ["id"] = objectId, ["type"] = "Tombstone" }
                    };
                    CopyAudience(activity, rebuilt);
                    return Applied(type, id, actor, signer, rebuilt);
                }

            default:
                {
                    if (activityId is null)
                    {
                        return NotApplied(type, id, actor, signer, "it has no id on the actor's server to check it by");
                    }

                    using var fetched = await remoteActors.FetchObjectAsync(activityId, cancellationToken);
                    if (fetched is null)
                    {
                        return NotApplied(type, id, actor, signer, "the actor's server didn't return it");
                    }

                    var root = fetched.RootElement;
                    if (root.ValueKind != JsonValueKind.Object
                        || InboundChecks.Text(root, "id") != activityId
                        || InboundChecks.Text(root, "type") != type
                        || InboxTrust.ActorOf(root) != actor)
                    {
                        return NotApplied(type, id, actor, signer, "what the actor's server returned for its id doesn't match");
                    }

                    return Applied(type, id, actor, signer, JsonNode.Parse(root.GetRawText())!.AsObject());
                }
        }
    }

    private static void CopyAudience(JsonElement from, JsonObject to)
    {
        foreach (var field in new[] { "to", "cc" })
        {
            if (from.TryGetProperty(field, out var value))
            {
                to[field] = JsonNode.Parse(value.GetRawText());
            }
        }
    }

    private JsonDocument Applied(string type, string? id, string actor, string? signer, JsonObject activity)
    {
        logger.LogInformation("Forwarded {Type} {Id} from {Actor}, signed by {Signer}, confirmed with the actor's server", type, id, actor, signer);
        return JsonDocument.Parse(activity.ToJsonString());
    }

    private JsonDocument? NotApplied(string? type, string? id, string? actor, string? signer, string reason)
    {
        logger.LogWarning("Forwarded {Type} {Id} from {Actor}, signed by {Signer}, not applied: {Reason}", type, id, actor, signer, reason);
        return null;
    }
}
