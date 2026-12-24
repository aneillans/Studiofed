using System.Text.Json;
using Studiofed.Web.Data;
using Studiofed.Web.Middleware;
using Studiofed.Web.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Studiofed.Web.Services;

public enum InboxSender
{
    /// <summary>Signature checks are turned off (Federation:VerifyInboundSignatures), so nothing is known.</summary>
    Unverified,

    /// <summary>Signed by the activity's own actor.</summary>
    Actor,

    /// <summary>Signed by a relay we subscribe to, forwarding someone else's activity.</summary>
    Relay,

    /// <summary>
    /// Signed by someone other than the actor who isn't one of our relays: forwarded, as Mastodon forwards replies and
    /// deletions to the followers of the post they concern. Only what the actor's own server confirms is applied
    /// (see <see cref="ForwardedActivities"/>).
    /// </summary>
    Forwarded,

    /// <summary>Not signed at all while signatures are checked: refused.</summary>
    Mismatch
}

/// <summary>
/// Decides whether an inbox delivery can be believed. The signature middleware proves who signed; this
/// checks that the signer is the activity's actor. Relays sign activities they forward for others, so a
/// subscribed relay is let through, marked as such, and what it forwards isn't trusted as written. Anyone else's
/// forwarding is marked too, and checked with the actor's server before it's applied.
/// </summary>
public sealed class InboxTrust(AppDbContext db, IOptions<FederationOptions> options)
{
    public async Task<InboxSender> ClassifyAsync(HttpContext context, JsonElement activity, CancellationToken cancellationToken = default)
    {
        if (!options.Value.VerifyInboundSignatures)
        {
            return InboxSender.Unverified;
        }

        if (context.Items[SignatureVerificationMiddleware.SignedActorKey] is not string signer)
        {
            return InboxSender.Mismatch;
        }

        if (string.Equals(ActorOf(activity), signer, StringComparison.Ordinal))
        {
            return InboxSender.Actor;
        }

        // Only a relay that accepted our subscription may forward others' activities.
        return await db.RelaySubscriptions.AnyAsync(x => x.RelayActorId == signer && x.Approved, cancellationToken)
            ? InboxSender.Relay
            : InboxSender.Forwarded;
    }

    /// <summary>Whether <paramref name="actorUri"/> is a relay this instance subscribes to and that has accepted.</summary>
    public Task<bool> IsRelayAsync(string? actorUri, CancellationToken cancellationToken = default)
        => actorUri is null ? Task.FromResult(false) : db.RelaySubscriptions.AnyAsync(x => x.RelayActorId == actorUri && x.Approved, cancellationToken);

    /// <summary>Whether an activity's actor is on a suspended server, whose deliveries are refused with 403 as on Mastodon.</summary>
    public Task<bool> IsSuspendedAsync(JsonElement activity, CancellationToken cancellationToken = default)
        => DomainBlocks.IsSuspendedAsync(db, ActorOf(activity), cancellationToken);

    public static string? ActorOf(JsonElement activity)
    {
        if (activity.ValueKind != JsonValueKind.Object || !activity.TryGetProperty("actor", out var actor))
        {
            return null;
        }

        return actor.ValueKind switch
        {
            JsonValueKind.String => actor.GetString(),
            JsonValueKind.Object when actor.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String => id.GetString(),
            _ => null
        };
    }
}
