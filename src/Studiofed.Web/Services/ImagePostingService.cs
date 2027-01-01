using System.Text.Json;
using Studiofed.Web.Models;

namespace Studiofed.Web.Services;

public sealed class ImagePostingService : IImagePostingService
{
    private readonly IMediaStorage _mediaStorage;
    private readonly IImageRepository _imageRepository;
    private readonly IActivityRepository _activityRepository;
    private readonly IActivityPubService _activityPubService;
    private readonly IUserRepository _userRepository;
    private readonly IFollowRequestRepository _followRequestRepository;
    private readonly IRelayService _relayService;
    private readonly IImageProcessor _imageProcessor;
    private readonly IImageMetadataReader _metadataReader;
    private readonly IRenditionQueue _renditionQueue;
    private readonly ILogger<ImagePostingService> _logger;
    private readonly IAnnounceActivityRepository _announces;
    private readonly IMentions _mentions;

    public ImagePostingService(
        IMediaStorage mediaStorage,
        IImageRepository imageRepository,
        IActivityRepository activityRepository,
        IActivityPubService activityPubService,
        IUserRepository userRepository,
        IFollowRequestRepository followRequestRepository,
        IRelayService relayService,
        IImageProcessor imageProcessor,
        IImageMetadataReader metadataReader,
        IRenditionQueue renditionQueue,
        ILogger<ImagePostingService> logger,
        IAnnounceActivityRepository announces,
        IMentions mentions)
    {
        _mentions = mentions;
        _announces = announces;
        _mediaStorage = mediaStorage;
        _imageRepository = imageRepository;
        _activityRepository = activityRepository;
        _activityPubService = activityPubService;
        _userRepository = userRepository;
        _followRequestRepository = followRequestRepository;
        _relayService = relayService;
        _imageProcessor = imageProcessor;
        _metadataReader = metadataReader;
        _renditionQueue = renditionQueue;
        _logger = logger;
    }

    /// <summary>Where a post's activities go: the public outbox entry, each approved follower's inbox, each relay.</summary>
    [Flags]
    private enum Audience
    {
        None = 0,
        Outbox = 1,
        Followers = 2,
        Relays = 4
    }

    // Private posts are never federated; restricted posts never appear in the public outbox; relays redistribute
    // publicly, so only public posts go to them.
    private static Audience AudienceFor(PostVisibility visibility) => visibility switch
    {
        PostVisibility.Public => Audience.Outbox | Audience.Followers | Audience.Relays,
        PostVisibility.Unlisted => Audience.Outbox | Audience.Followers,
        PostVisibility.FollowersOnly => Audience.Followers,
        _ => Audience.None
    };

    private static string OutboxActivityId(Guid postId) => $"{postId}:create";

    private static string ObjectKey(ImagePost post) => post.Id.ToString();

    public async Task<ImagePost> CreatePostAsync(
        HttpRequest request,
        string username,
        string caption,
        IReadOnlyList<NewMedia> media,
        PostVisibility visibility = PostVisibility.Public,
        IReadOnlyList<string>? tags = null,
        PostSensitivity? sensitivity = null,
        PhotoLicense? license = null,
        Action<Guid>? saving = null,
        CancellationToken cancellationToken = default)
    {
        if (media.Count == 0)
        {
            throw new ArgumentException("A post needs at least one image.", nameof(media));
        }

        var user = await _userRepository.FindByUsernameAsync(username, cancellationToken);
        if (user is null)
        {
            throw new InvalidOperationException($"Unknown local user '{username}'. Create the user from the admin API first.");
        }

        var post = new ImagePost
        {
            OwnerId = user.Id,
            Owner = user,
            Caption = caption,
            Tags = PostTags.Merge(tags, caption),
            Visibility = visibility,
            License = license ?? user.DefaultLicense
        };
        post.SetSensitivity(sensitivity?.Sensitive ?? false, sensitivity?.ContentWarning);
        if (visibility != PostVisibility.Private)
        {
            post.Mentions = await _mentions.ResolveAsync(request, post, [], cancellationToken: cancellationToken);
        }

        var saveStarted = false;
        try
        {
            for (var position = 0; position < media.Count; position++)
            {
                post.Media.Add(await StoreAsync(post.Id, position, media[position], cancellationToken));
            }

            saveStarted = true;
            await _imageRepository.AddAsync(post, async () =>
            {
                saving?.Invoke(post.Id);
                var audience = AudienceFor(visibility);
                if (audience != Audience.None)
                {
                    var create = _activityPubService.BuildCreateActivity(request, post);
                    var known = await KnownInboxesAsync(post, audience, cancellationToken);
                    QueueOutboxEntry(post, audience, create);
                    QueueDeliveries(post, "Create", create, known.Of(audience).Concat(known.OfMentioned(post.Mentions)), known);
                }
            }, cancellationToken);
        }
        catch
        {
            // Nothing points at images stored before the failure, so don't leave them behind. A save can go through
            // with only its answer lost, though, and that post needs them: a repeat of the request answers with it.
            if (!saveStarted || !await MayBeSavedAsync(post.Id))
            {
                await DeleteObjectsAsync(post, cancellationToken: CancellationToken.None);
            }

            throw;
        }

        var watermark = Watermarks.For(post, request);
        foreach (var image in post.Media)
        {
            _renditionQueue.TryQueue(image.ObjectKey, watermark, image.Animated);
        }

        return post;
    }

    // True too when it can't be told: a file left behind only costs storage.
    private async Task<bool> MayBeSavedAsync(Guid postId)
    {
        try
        {
            return await _imageRepository.FindAsync(postId, CancellationToken.None) is not null;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not tell whether post {PostId} was saved, so its images are kept", postId);
            return true;
        }
    }

    private async Task<PostMedia> StoreAsync(Guid postId, int position, NewMedia upload, CancellationToken cancellationToken)
    {
        var (width, height) = (upload.Width, upload.Height);
        await using (var header = upload.File.OpenReadStream())
        {
            if (_imageProcessor.ReadDimensions(header) is { } size)
            {
                (width, height) = (size.Width, size.Height);
            }
        }

        PhotoExif exif;
        await using (var metadata = upload.File.OpenReadStream())
        {
            exif = _metadataReader.Read(metadata);
        }

        bool animated;
        await using (var frames = upload.File.OpenReadStream())
        {
            animated = _imageProcessor.IsAnimated(frames);
        }

        // Computed here; a client's own value is only kept when the file can't be decoded.
        string? blurHash;
        await using (var pixels = upload.File.OpenReadStream())
        {
            using var turn = await LargeImages.EnterAsync(_imageProcessor, pixels, LargeImages.RequestPatience, cancellationToken);
            blurHash = _imageProcessor.ComputeBlurHash(pixels);
        }

        if (blurHash is null && upload.ContentType is not null)
        {
            throw new UnreadableImageException(upload.File.FileName);
        }

        // Stored as what the bytes are (when the caller checked), with a matching extension, not as the upload claimed.
        string objectKey;
        var contentType = upload.ContentType ?? upload.File.ContentType;
        if (upload.ContentType is null)
        {
            objectKey = await _mediaStorage.SaveAsync(upload.File, cancellationToken);
        }
        else
        {
            await using var source = upload.File.OpenReadStream();
            var checkedFile = new FormFile(source, 0, upload.File.Length, upload.File.Name, $"upload{ImageFormats.Extension(contentType)}")
            {
                Headers = new HeaderDictionary(),
                ContentType = contentType
            };
            objectKey = await _mediaStorage.SaveAsync(checkedFile, cancellationToken);
        }

        return new PostMedia
        {
            PostId = postId,
            Position = position,
            ObjectKey = objectKey,
            ContentType = contentType,
            Width = width,
            Height = height,
            BlurHash = blurHash ?? (string.IsNullOrWhiteSpace(upload.BlurHash) ? null : upload.BlurHash.Trim()),
            AltText = string.IsNullOrWhiteSpace(upload.AltText) ? null : upload.AltText.Trim(),
            Animated = animated,
            Exif = exif
        };
    }

    public async Task<ImagePost?> UpdatePostAsync(HttpRequest request, ImagePost post, PostEdits edits, CancellationToken cancellationToken = default)
    {
        // Nobody elsewhere is asked about a private post's mentions, so not unless it turns out to be visible after all.
        var caption = (edits.Visibility ?? post.Visibility) != PostVisibility.Private ? edits.Caption?.Trim() ?? post.Caption : null;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await UpdatePostAsync(request, post, edits, caption, last: attempt == 3, cancellationToken);
            }
            catch (UnaskedCaptionException ex)
            {
                caption = ex.Caption;
            }
        }
    }

    // Another edit made the post visible, or changed its caption, after the caller read it. So nobody may have been asked
    // about the mentions in it yet: someone who couldn't see the post then isn't kept with it.
    private sealed class UnaskedCaptionException(string caption) : Exception
    {
        public string Caption { get; } = caption;
    }

    // lookedUp is the caption whose mentions are to be looked up, if any.
    private async Task<ImagePost?> UpdatePostAsync(HttpRequest request, ImagePost post, PostEdits edits, string? lookedUp, bool last, CancellationToken cancellationToken)
    {
        // Who's mentioned can take seconds to look up, so that's done before the post is held. Whether they may see it
        // is decided once it is.
        List<PostMention> found = [];
        if (lookedUp is not null)
        {
            var draft = new ImagePost { Id = post.Id, OwnerId = post.OwnerId, Caption = lookedUp, Visibility = PostVisibility.Public };
            found = await _mentions.ResolveAsync(request, draft, post.Mentions, cancellationToken: cancellationToken);
        }

        // Everything from here goes by the post as it's stored now, not the caller's copy: another edit can have changed it
        // since that was read, or a mentioned account been given a new id.
        var previousVisibility = post.Visibility;
        Watermark? previousWatermark = null;
        List<PostMention> held = [];
        var saved = await _imageRepository.UpdateAsync(
            post.Id,
            async stored =>
            {
                (previousVisibility, previousWatermark, held) = (stored.Visibility, Watermarks.For(stored, request), stored.Mentions);
                Apply(stored, edits);
                if (!last && stored.Visibility != PostVisibility.Private && stored.Caption != lookedUp)
                {
                    throw new UnaskedCaptionException(stored.Caption);
                }

                held = await _mentions.WithInboxesAsync(held, cancellationToken);
                stored.Mentions = await EditedMentionsAsync(request, stored, held, found, cancellationToken);
                stored.UpdatedUtc = DateTimeOffset.UtcNow;
            },
            stored => QueueEditAsync(request, stored, previousVisibility, held, cancellationToken),
            async () => found = await _mentions.HoldAsync(found, cancellationToken),
            cancellationToken);
        if (saved is null)
        {
            return null;
        }

        // A new licence means a new watermark: render the images with it and drop every other rendition.
        var watermark = Watermarks.For(saved, request);
        if (watermark != previousWatermark)
        {
            foreach (var image in saved.Media)
            {
                _renditionQueue.TryQueue(image.ObjectKey, watermark, image.Animated);
            }

            // The edit is saved, so this finishes even if the caller has gone.
            await RemoveRenditionsAsync(saved, watermark, keepCurrent: true, CancellationToken.None);
        }

        return saved;
    }

    // Only what the edits name.
    private static void Apply(ImagePost post, PostEdits edits)
    {
        var before = post.Caption;
        if (edits.Caption is not null)
        {
            post.Caption = edits.Caption.Trim();
        }

        if (edits.AltText is not null && post.Cover is { } cover)
        {
            cover.AltText = string.IsNullOrWhiteSpace(edits.AltText) ? null : edits.AltText.Trim();
        }

        foreach (var (mediaId, altText) in edits.MediaAltTexts ?? new Dictionary<Guid, string>())
        {
            if (post.Media.FirstOrDefault(x => x.Id == mediaId) is { } image)
            {
                image.AltText = string.IsNullOrWhiteSpace(altText) ? null : altText.Trim();
            }
        }

        // Hashtags written in the caption are tags too, as on Mastodon and Pixelfed.
        if (edits.Tags is not null || edits.Caption is not null)
        {
            var written = edits.DropWrittenTags && edits.Caption is not null ? PostTags.InText(before).Select(PostTags.Clean).ToHashSet() : [];
            post.Tags = PostTags.Merge(edits.Tags ?? post.Tags.Where(x => !written.Contains(PostTags.Clean(x))), post.Caption);
        }

        if (edits.Visibility is { } visibility)
        {
            post.Visibility = visibility;
        }

        if (edits.License is { } license)
        {
            post.License = license;
        }

        if (edits.Sensitive is not null || edits.ContentWarning is not null)
        {
            post.SetSensitivity(edits.Sensitive ?? post.Sensitive, edits.ContentWarning ?? post.ContentWarning);
        }
    }

    // Everything about who gets what comes from one list, the inboxes the post is to go to now. Those on it get an
    // Update, or a Create if it's new to them. Those losing it get a Delete, and nothing that's still on its way to them.
    // Remote servers such as Mastodon don't apply visibility changes from an Update, so a narrower visibility only takes
    // effect remotely where a Delete is sent. They ignore a Create for a post they have, and may ignore an Update for one
    // they don't, so both go where either could be the case.
    private async Task QueueEditAsync(HttpRequest request, ImagePost post, PostVisibility previousVisibility, List<PostMention> held, CancellationToken cancellationToken)
    {
        // What hasn't gone out yet goes out as the post is now, so a server that couldn't be reached doesn't get the old
        // version first, or one addressed to more people. An Update follows a Create all the same: the server may have had
        // the post already, and ignore the Create.
        var create = _activityPubService.BuildCreateActivity(request, post);
        var update = _activityPubService.BuildUpdateActivity(request, post);
        var refreshed = await _activityRepository.RefreshWaitingAsync(ObjectKey(post), JsonSerializer.Serialize(create), JsonSerializer.Serialize(update), cancellationToken);

        var before = AudienceFor(previousVisibility);
        var after = AudienceFor(post.Visibility);
        var known = await KnownInboxesAsync(post, before | after, cancellationToken);
        var waiting = await _activityRepository.ListWaitingInboxesAsync(ObjectKey(post), cancellationToken);
        var kept = post.Mentions.Where(x => held.Any(h => h.Uri == x.Uri)).ToList();
        var dropped = known.OfMentioned(held.Where(x => kept.All(k => k.Uri != x.Uri))).ToList();

        var has = known.Of(after).Concat(known.OfMentioned(post.Mentions)).ToHashSet(StringComparer.Ordinal);
        var updated = known.Of(before & after).Concat(known.OfMentioned(kept)).ToHashSet(StringComparer.Ordinal);
        var added = has.Except(updated).ToHashSet(StringComparer.Ordinal);
        if ((after & ~before).HasFlag(Audience.Relays))
        {
            // Servers behind a relay don't have it, even where the relay's inbox is also a follower's.
            added.UnionWith(known.Relays);
        }

        // Followers may have something on its way to their own inbox, though they're now reached at a shared one.
        updated.UnionWith(waiting.Where(x => !added.Contains(x) && (has.Contains(x) || (after.HasFlag(Audience.Followers) && known.Followers.Any(f => f.Inbox == x)))));

        // A narrower or restricted post is taken from everyone else. What's on its way to them may have been for someone
        // who's to have it and is reached elsewhere now, so it goes to the others on their server again.
        // While anyone can see it, those holding it for another reason aren't losing it.
        var narrower = (before & ~after) != Audience.None;
        var holding = (before & after).HasFlag(Audience.Outbox) ? await HeldElsewhereAsync(post, toDelete: false, cancellationToken) : [];
        var losing = (narrower || !after.HasFlag(Audience.Outbox) ? waiting.Concat(dropped) : dropped).Where(x => !has.Contains(x) && !holding.Contains(x)).ToHashSet(StringComparer.Ordinal);
        if (losing.Count > 0)
        {
            await _activityRepository.CancelWaitingAsync(ObjectKey(post), losing, cancellationToken);
            var servers = losing.Intersect(waiting).Select(ServerOf).ToHashSet(StringComparer.OrdinalIgnoreCase);
            added.UnionWith(known.Of(after & Audience.Followers).Concat(known.OfMentioned(post.Mentions)).Where(x => servers.Contains(ServerOf(x))));
        }

        // A server keeps one copy of a post for everyone on it, and may not take it again after a Delete, so there's none
        // where someone keeps it. A relay passes it on to other servers, which are to lose it whoever is on the relay's.
        // One we no longer send posts to may be any server that once followed us, so it counts as those do.
        // Once it can't be boosted, servers that have it through a boost, like or comment lose it too, as do those it was
        // ever sent to, such as one whose only follower has left.
        var keeping = has.Concat(holding).Select(ServerOf).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var closing = narrower && !after.HasFlag(Audience.Outbox);
        IEnumerable<string> elsewhere = closing
            ? (await HeldElsewhereAsync(post, toDelete: true, cancellationToken)).Concat(await _activityRepository.ListSentInboxesAsync(ObjectKey(post), cancellationToken))
            : [];
        var unused = (before & ~after).HasFlag(Audience.Relays) ? await _relayService.ListUnusedRelayInboxesAsync(cancellationToken) : [];
        var lost = known.Of(before & ~after & Audience.Followers).Concat(losing).Concat(elsewhere).Concat(unused).Where(x => !keeping.Contains(ServerOf(x)))
            .Concat(known.Of(before & ~after & Audience.Relays).Where(x => !has.Contains(x)));
        QueueDeliveries(post, "Delete", _activityPubService.BuildDeleteActivity(request, post, previousVisibility), lost, known, held, unused);

        // Those get the edit as well, as on Mastodon: only as an Update, since some servers would show a new post to
        // whoever's inbox it's sent to. Also where someone there is mentioned for the first time, as their server ignores
        // the Create that brings them.
        var reached = known.Of(before & after & Audience.Followers).Concat(known.OfMentioned(kept)).Select(ServerOf).ToHashSet(StringComparer.OrdinalIgnoreCase);
        updated.UnionWith(holding.Where(x => !reached.Contains(ServerOf(x))));

        // The outbox entry is rebuilt so it always shows the post as it is now.
        await _activityRepository.RemoveOutboundAsync(OutboxActivityId(post.Id), cancellationToken);
        QueueOutboxEntry(post, after, create);
        QueueDeliveries(post, "Create", create, added, known);
        QueueDeliveries(post, "Update", update, updated.Except(refreshed), known);
    }

    // Someone edited out of the caption is kept as a former mention, since their server still holds the post. When the
    // post becomes followers-only, people who don't follow the owner lose it instead.
    private async Task<List<PostMention>> EditedMentionsAsync(HttpRequest request, ImagePost post, List<PostMention> held, List<PostMention> found, CancellationToken cancellationToken)
    {
        if (post.Visibility == PostVisibility.Private)
        {
            return [];
        }

        // Those just looked at have the actor's inbox as it is now. If the ids differ, the post's own is the newer one: it's
        // changed along with the actor's.
        var known = held.Select(x => found.FirstOrDefault(f => f.Written == x.Written && f.Uri == x.Uri) ?? x).Concat(found).ToList();
        var current = await _mentions.ResolveAsync(request, post, known, lookUp: false, cancellationToken);
        if (post.Visibility != PostVisibility.FollowersOnly)
        {
            current.AddRange(held.Where(x => x.Inbox is not null && current.All(c => c.Uri != x.Uri)).Select(x => x with { Former = true }).ToList());
        }

        return current;
    }

    public async Task DeletePostAsync(HttpRequest request, ImagePost post, CancellationToken cancellationToken = default)
    {
        var deleted = await _imageRepository.DeleteAsync(post.Id, async stored =>
        {
            // By the post as it's stored now. Whoever can see it, those with a boost, like or comment of it and those it
            // was ever sent to may hold it from when more people could.
            post = stored;
            post.Mentions = await _mentions.WithInboxesAsync(post.Mentions, cancellationToken);
            var elsewhere = await HeldElsewhereAsync(post, toDelete: true, cancellationToken);
            var sent = await _activityRepository.ListSentInboxesAsync(ObjectKey(post), cancellationToken);

            // What hasn't gone out yet no longer should; servers may hold the post all the same, so they get a Delete.
            var audience = AudienceFor(post.Visibility);
            var known = await KnownInboxesAsync(post, audience, cancellationToken);
            var waiting = await _activityRepository.ListWaitingInboxesAsync(ObjectKey(post), cancellationToken);
            await _activityRepository.CancelWaitingAsync(ObjectKey(post), cancellationToken: cancellationToken);
            await _activityRepository.RemoveOutboundAsync(OutboxActivityId(post.Id), cancellationToken);
            var unused = audience.HasFlag(Audience.Relays) ? await _relayService.ListUnusedRelayInboxesAsync(cancellationToken) : [];
            QueueDeliveries(post, "Delete", _activityPubService.BuildDeleteActivity(request, post, post.Visibility), known.Of(audience).Concat(unused).Concat(known.OfMentioned(post.Mentions)).Concat(waiting).Concat(elsewhere).Concat(sent), known, unusedRelays: unused);
        }, cancellationToken);
        if (deleted)
        {
            // The post is gone, so its images go too even if the caller has.
            await DeleteObjectsAsync(post, CancellationToken.None);
        }
    }

    public async Task<bool> IsFederatedAsync(ImagePost post, CancellationToken cancellationToken = default)
        // One imported with its Pixelfed address was sent from there.
        => (post.LegacyUri is not null && post.Visibility != PostVisibility.Private) || await _activityRepository.WasSentAsync(ObjectKey(post), cancellationToken);

    // Each image's original and every rendition it has in storage. The post is already gone from every listing (or
    // never got there); leftover objects only cost storage, so failures are logged.
    private async Task DeleteObjectsAsync(ImagePost post, CancellationToken cancellationToken = default)
    {
        await RemoveRenditionsAsync(post, null, keepCurrent: false, cancellationToken);
        await DeleteKeysAsync(post, post.Media.Where(x => !string.IsNullOrEmpty(x.ObjectKey)).Select(x => x.ObjectKey), cancellationToken);
    }

    private async Task RemoveRenditionsAsync(ImagePost post, Watermark? current, bool keepCurrent, CancellationToken cancellationToken)
    {
        foreach (var image in post.Media)
        {
            try
            {
                await MediaRenditionService.RemoveStaleAsync(_mediaStorage, image.ObjectKey, current, keepCurrent, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Could not remove renditions of {Key} for post {PostId}", image.ObjectKey, post.Id);
            }
        }
    }

    private async Task DeleteKeysAsync(ImagePost post, IEnumerable<string> keys, CancellationToken cancellationToken)
    {
        foreach (var key in keys)
        {
            try
            {
                await _mediaStorage.DeleteAsync(key, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Could not delete {Key} for post {PostId}", key, post.Id);
            }
        }
    }

    // Where the owner's followers and relays are reached.
    private sealed record KnownInboxes(IReadOnlyList<FollowerInbox> Followers, IReadOnlyList<string> Relays)
    {
        public IEnumerable<string> Of(Audience audience)
            => (audience.HasFlag(Audience.Followers) ? Followers.Select(x => x.Destination) : [])
                .Concat(audience.HasFlag(Audience.Relays) ? Relays : []);

        /// <summary>Remote people mentioned, besides those who follow the owner: they get the post as followers.</summary>
        public IEnumerable<string> OfMentioned(IEnumerable<PostMention> mentions)
            => mentions.Select(x => x.Inbox).OfType<string>().Except(Followers.Select(x => x.Inbox), StringComparer.Ordinal);
    }

    private async Task<KnownInboxes> KnownInboxesAsync(ImagePost post, Audience audience, CancellationToken cancellationToken) => new(
        audience.HasFlag(Audience.Followers) ? await _followRequestRepository.ListFollowerInboxesAsync([post.OwnerId], cancellationToken) : [],
        audience.HasFlag(Audience.Relays) ? await _relayService.ListRelayInboxesAsync(cancellationToken) : []);

    // Where else a post is held, whoever follows its owner. As on Mastodon, that's by the people elsewhere who boosted,
    // liked or commented on it, and by the followers of people here who boosted it. Those blocked here are only among them
    // for a deletion.
    private async Task<IReadOnlyList<string>> HeldElsewhereAsync(ImagePost post, bool toDelete, CancellationToken cancellationToken)
    {
        var boosters = (await _announces.GetByPostAsync(post.Id, int.MaxValue, cancellationToken))
            .Where(x => x.LocalUserId is { } id && id != post.OwnerId)
            .Select(x => x.LocalUserId!.Value)
            .ToList();
        var followers = boosters.Count > 0 ? await _followRequestRepository.ListFollowerInboxesAsync(boosters, cancellationToken) : [];
        return [.. followers.Concat(await _announces.ListInteractingInboxesAsync(post.Id, includeBlocked: toDelete, cancellationToken)).Select(x => x.Destination).Distinct(StringComparer.Ordinal)];
    }

    private static string ServerOf(string inbox) => PostgresFederationMonitor.HostOf(inbox);

    // The null-destination record is the public outbox entry; only a post's Create is listed there.
    private void QueueOutboxEntry(ImagePost post, Audience audience, object create)
    {
        if (audience.HasFlag(Audience.Outbox))
        {
            _activityRepository.QueueOutbound(new FederatedActivity
            {
                ActivityId = OutboxActivityId(post.Id),
                Username = post.Owner!.Username,
                Type = "Create",
                PayloadJson = JsonSerializer.Serialize(create),
                Direction = ActivityDirection.Outbound,
                CreatedUtc = post.CreatedUtc
            });
        }
    }

    // One delivery to each inbox, saved with the change it's about. It names who it's for, also someone who was only
    // mentioned before the change (formerly).
    private void QueueDeliveries(ImagePost post, string type, object activity, IEnumerable<string> inboxes, KnownInboxes known, IEnumerable<PostMention>? formerly = null, IEnumerable<string>? unusedRelays = null)
    {
        var payload = JsonSerializer.Serialize(activity);
        var recipients = Recipients.Of(post.Mentions.Concat(formerly ?? []).Select(x => (x.Uri, x.Inbox)), known.Followers, known.Relays.Concat(unusedRelays ?? []));
        foreach (var inbox in inboxes.Distinct(StringComparer.Ordinal))
        {
            _activityRepository.QueueOutbound(new FederatedActivity
            {
                ActivityId = $"{post.Id}:{type.ToLowerInvariant()}:{Guid.NewGuid():N}",
                Username = post.Owner!.Username,
                Type = type,
                PayloadJson = payload,
                DestinationInbox = inbox,
                ObjectKey = ObjectKey(post),
                RecipientActorId = recipients.GetValueOrDefault(inbox),
                Direction = ActivityDirection.Outbound
            });
        }
    }
}
