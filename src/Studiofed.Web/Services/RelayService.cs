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
    public async Task<RelaySubscription> UpsertAsync(string relayActorId, string relayInbox, CancellationToken cancellationToken = default)
    {
        var actor = relayActorId.Trim();
        var inbox = relayInbox.Trim();
        var existing = await dbContext.RelaySubscriptions.FirstOrDefaultAsync(x => x.RelayActorId == actor, cancellationToken);
        if (existing is not null)
        {
            existing.RelayInbox = inbox;
            existing.Approved = true;
            await dbContext.SaveChangesAsync(cancellationToken);
            return existing;
        }

        var row = new RelaySubscription
        {
            RelayActorId = actor,
            RelayInbox = inbox,
            Approved = true
        };
        dbContext.RelaySubscriptions.Add(row);
        await dbContext.SaveChangesAsync(cancellationToken);
        return row;
    }

    public async Task<bool> RemoveAsync(string relayActorId, CancellationToken cancellationToken = default)
    {
        var actor = relayActorId.Trim();
        var existing = await dbContext.RelaySubscriptions.FirstOrDefaultAsync(x => x.RelayActorId == actor, cancellationToken);
        if (existing is null)
        {
            return false;
        }

        dbContext.RelaySubscriptions.Remove(existing);
        await dbContext.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task<IReadOnlyList<RelaySubscription>> ListApprovedAsync(int limit, CancellationToken cancellationToken = default)
    {
        return await dbContext.RelaySubscriptions
            .AsNoTracking()
            .Where(x => x.Approved)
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
            manuallyApprovesFollowers = false,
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

        var type = root.TryGetProperty("type", out var typeElement) ? typeElement.GetString() ?? string.Empty : string.Empty;
        var actor = root.TryGetProperty("actor", out var actorElement) ? actorElement.GetString() ?? string.Empty : string.Empty;
        if (string.IsNullOrWhiteSpace(type) || string.IsNullOrWhiteSpace(actor))
        {
            return;
        }

        var actorUrl = BuildAbsoluteUrl(request, "/actor");

        if (string.Equals(type, "Follow", StringComparison.OrdinalIgnoreCase))
        {
            var objectId = root.TryGetProperty("object", out var objectElement) ? objectElement.GetString() ?? string.Empty : string.Empty;
            if (!string.Equals(objectId, actorUrl, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            // The relay's inbox from its actor document, falling back to one named in the Follow.
            var relayActor = remoteActors is null ? null : await remoteActors.GetAsync(actor, refresh: false, cancellationToken);
            var inbox = relayActor?.SharedInbox ?? relayActor?.Inbox
                ?? (root.TryGetProperty("inbox", out var inboxElement) ? inboxElement.GetString() ?? string.Empty : string.Empty);

            if (string.IsNullOrWhiteSpace(inbox))
            {
                return;
            }

            await relaySubscriptionRepository.UpsertAsync(actor, inbox, cancellationToken);

            var acceptPayload = ActivityPubJson.Document(new
            {
                id = $"{actorUrl}#accept-{Guid.NewGuid():N}",
                type = "Accept",
                actor = actorUrl,
                @object = new
                {
                    id = root.TryGetProperty("id", out var followId) ? followId.GetString() ?? $"follow:{Guid.NewGuid():N}" : $"follow:{Guid.NewGuid():N}",
                    type = "Follow",
                    actor,
                    @object = actorUrl
                }
            });

            await activityRepository.AddOutboundAsync(new FederatedActivity
            {
                ActivityId = $"relay-accept:{Guid.NewGuid():N}",
                Username = InstanceActor.ActivityUsername,
                Type = "Accept",
                PayloadJson = JsonSerializer.Serialize(acceptPayload),
                Direction = ActivityDirection.Outbound,
                DestinationInbox = inbox
            }, cancellationToken);

            return;
        }

        if (string.Equals(type, "Undo", StringComparison.OrdinalIgnoreCase))
        {
            await relaySubscriptionRepository.RemoveAsync(actor, cancellationToken);
        }
    }

    public async Task<IReadOnlyList<string>> ListRelayInboxesAsync(CancellationToken cancellationToken = default)
    {
        if (!await participationStore.IsEnabledAsync(cancellationToken))
        {
            return [];
        }

        var configured = federationOptions.Value.RelayInboxes
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => x.Trim())
            .Where(x => Uri.TryCreate(x, UriKind.Absolute, out _));

        var subscribed = (await relaySubscriptionRepository.ListApprovedAsync(500, cancellationToken))
            .Select(x => x.RelayInbox)
            .Where(x => Uri.TryCreate(x, UriKind.Absolute, out _));

        return configured
            .Concat(subscribed)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public Task<IReadOnlyList<RelaySubscription>> ListSubscriptionsAsync(int limit, CancellationToken cancellationToken = default)
        => relaySubscriptionRepository.ListApprovedAsync(Math.Clamp(limit, 1, 1000), cancellationToken);

    private string BuildAbsoluteUrl(HttpRequest request, string path) => _urls.Absolute(request, path);
}


