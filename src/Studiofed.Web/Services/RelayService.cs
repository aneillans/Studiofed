using System.Text.Json;
using Studiofed.Web.Models;
using Studiofed.Web.Options;
using Microsoft.Extensions.Options;
using Microsoft.EntityFrameworkCore;

namespace Studiofed.Web.Services;

public sealed class RelayParticipationStore(Data.AppDbContext db, IOptions<FederationOptions> federationOptions) : IRelayParticipationStore
{
    public async Task<bool> IsEnabledAsync(CancellationToken cancellationToken = default)
    {
        var stored = await db.InstanceSettings.AsNoTracking()
            .Where(x => x.Key == InstanceSettingKeys.RelayParticipation)
            .Select(x => x.Value)
            .FirstOrDefaultAsync(cancellationToken);
        return stored is null ? federationOptions.Value.RelayEnabled : bool.TryParse(stored, out var enabled) && enabled;
    }

    public async Task SetEnabledAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        var value = enabled ? "true" : "false";
        var row = await db.InstanceSettings.FirstOrDefaultAsync(x => x.Key == InstanceSettingKeys.RelayParticipation, cancellationToken);
        if (row is null)
        {
            db.InstanceSettings.Add(new InstanceSetting { Key = InstanceSettingKeys.RelayParticipation, Value = value });
        }
        else
        {
            row.Value = value;
            row.UpdatedUtc = DateTimeOffset.UtcNow;
        }

        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException) when (row is null)
        {
            // Another replica added it at the same moment: write over theirs.
            db.ChangeTracker.Clear();
            await SetEnabledAsync(enabled, cancellationToken);
        }
    }
}

public sealed class PostgresRelaySubscriptionRepository(Data.AppDbContext dbContext) : IRelaySubscriptionRepository
{
    public async Task<bool> IsFollowedAsync(string actorId, CancellationToken cancellationToken = default)
    {
        var followed = await dbContext.RelaySubscriptions.AsNoTracking().Where(x => x.FollowActivityId != null).ToListAsync(cancellationToken);
        return followed.Any(x => x.RelayActorId == actorId || (!x.Approved && InboundChecks.SameOrigin(actorId, x.RelayInbox)));
    }

    public async Task<IReadOnlyList<string>> ListUnusedInboxesAsync(CancellationToken cancellationToken = default)
        => await dbContext.RelaySubscriptions.Where(x => !x.Approved || x.FollowActivityId == null).Select(x => x.RelayInbox).Distinct().ToListAsync(cancellationToken);

    public async Task<bool> RemoveFollowerAsync(string relayActorId, CancellationToken cancellationToken = default)
    {
        var existing = await dbContext.RelaySubscriptions.FirstOrDefaultAsync(x => x.RelayActorId == relayActorId && x.FollowActivityId == null, cancellationToken);
        if (existing is null)
        {
            return false;
        }

        dbContext.RelaySubscriptions.Remove(existing);
        await dbContext.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task<IReadOnlyList<RelaySubscription>> ListActiveAsync(int limit, CancellationToken cancellationToken = default)
    {
        return await dbContext.RelaySubscriptions
            .AsNoTracking()
            .Where(RelaySubscription.IsActive)
            .OrderByDescending(x => x.CreatedUtc)
            .Take(limit)
            .ToListAsync(cancellationToken);
    }
}

public sealed class RelayService(
    IOptions<FederationOptions> federationOptions,
    IRelayParticipationStore participationStore,
    IRelaySubscriptionRepository relaySubscriptionRepository,
    IActivityRepository activityRepository,
    IRemoteActors? remoteActors = null) : IRelayService
{
    private readonly PublicUrls _urls = new(federationOptions);

    public object BuildRelayActor(HttpRequest request, string? publicKeyPem)
    {
        var actorUrl = BuildAbsoluteUrl(request, "/actor");
        var domain = _urls.HandleDomain(request);
        return ActivityPubJson.Document(new
        {
            id = actorUrl,
            // As Mastodon's instance actor: an Application named after the domain (acct:domain@domain).
            type = "Application",
            preferredUsername = domain,
            name = domain,
            url = BuildAbsoluteUrl(request, "/"),
            // As on Mastodon: only relays an admin subscribed to may follow it.
            manuallyApprovesFollowers = true,
            discoverable = false,
            inbox = BuildAbsoluteUrl(request, "/actor/inbox"),
            followers = BuildAbsoluteUrl(request, "/actor/followers"),
            following = BuildAbsoluteUrl(request, "/actor/following"),
            endpoints = new { sharedInbox = BuildAbsoluteUrl(request, "/users/inbox") },
            publicKey = publicKeyPem is null ? null : new
            {
                id = $"{actorUrl}#main-key",
                owner = actorUrl,
                publicKeyPem
            }
        });
    }

    public async Task ProcessRelayInboxAsync(HttpRequest request, string payloadJson, CancellationToken cancellationToken = default)
    {
        if (!await participationStore.IsEnabledAsync(cancellationToken))
        {
            return;
        }

        using var document = JsonDocument.Parse(payloadJson);
        var root = document.RootElement;

        var type = InboundChecks.Text(root, "type");
        var actor = InboundChecks.IdOf(root, "actor");
        if (string.IsNullOrWhiteSpace(type) || string.IsNullOrWhiteSpace(actor))
        {
            return;
        }

        var actorUrl = BuildAbsoluteUrl(request, "/actor");

        if (string.Equals(type, "Follow", StringComparison.OrdinalIgnoreCase))
        {
            var objectId = InboundChecks.IdOf(root, "object");
            if (!string.Equals(objectId, actorUrl, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (remoteActors is null || await remoteActors.GetAsync(actor, refresh: false, cancellationToken) is not { Inbox: { Length: > 0 } inbox })
            {
                return;
            }

            // As Mastodon, a Follow of the instance actor is refused, except from a relay we follow ourselves (LitePub
            // relays follow back). Either way nothing is recorded: only our own Follow makes a relay one.
            var answer = await relaySubscriptionRepository.IsFollowedAsync(actor, cancellationToken) ? "Accept" : "Reject";
            await activityRepository.AddOutboundAsync(new FederatedActivity
            {
                ActivityId = $"relay-{answer.ToLowerInvariant()}:{Guid.NewGuid():N}",
                Username = InstanceActor.ActivityUsername,
                Type = answer,
                PayloadJson = JsonSerializer.Serialize(ActivityPubJson.Document(new
                {
                    id = $"{actorUrl}#{answer.ToLowerInvariant()}-{Guid.NewGuid():N}",
                    type = answer,
                    actor = actorUrl,
                    @object = new
                    {
                        id = InboundChecks.Text(root, "id") ?? $"follow:{Guid.NewGuid():N}",
                        type = "Follow",
                        actor,
                        @object = actorUrl
                    }
                })),
                Direction = ActivityDirection.Outbound,
                DestinationInbox = inbox
            }, cancellationToken);

            return;
        }

        if (string.Equals(type, "Undo", StringComparison.OrdinalIgnoreCase))
        {
            await relaySubscriptionRepository.RemoveFollowerAsync(actor, cancellationToken);
        }
    }

    public async Task<IReadOnlyList<string>> ListRelayInboxesAsync(CancellationToken cancellationToken = default)
    {
        if (!await participationStore.IsEnabledAsync(cancellationToken))
        {
            return [];
        }

        var subscribed = (await relaySubscriptionRepository.ListActiveAsync(500, cancellationToken))
            .Select(x => x.RelayInbox)
            .Where(x => Uri.TryCreate(x, UriKind.Absolute, out _));

        return ConfiguredInboxes
            .Concat(subscribed)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private IEnumerable<string> ConfiguredInboxes => federationOptions.Value.RelayInboxes
        .Where(x => !string.IsNullOrWhiteSpace(x))
        .Select(x => x.Trim())
        .Where(x => Uri.TryCreate(x, UriKind.Absolute, out _));

    public async Task<IReadOnlyList<string>> ListUnusedRelayInboxesAsync(CancellationToken cancellationToken = default)
        => await participationStore.IsEnabledAsync(cancellationToken)
            ? [.. (await relaySubscriptionRepository.ListUnusedInboxesAsync(cancellationToken)).Where(x => Uri.TryCreate(x, UriKind.Absolute, out _))]
            : [];

    public Task<IReadOnlyList<RelaySubscription>> ListSubscriptionsAsync(int limit, CancellationToken cancellationToken = default)
        => relaySubscriptionRepository.ListActiveAsync(Math.Clamp(limit, 1, 1000), cancellationToken);

    private string BuildAbsoluteUrl(HttpRequest request, string path) => _urls.Absolute(request, path);
}


