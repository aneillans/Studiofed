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

    private const Audience Inboxes = Audience.Followers | Audience.Relays;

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

    public async Task<ImagePost> CreatePostAsync(
        HttpRequest request,
        string username,
        string caption,
        IReadOnlyList<NewMedia> media,
        PostVisibility visibility = PostVisibility.Public,
        IReadOnlyList<string>? tags = null,
        PostSensitivity? sensitivity = null,
        PhotoLicense? license = null,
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
            post.Mentions = await _mentions.ResolveAsync(request, post, [], cancellationToken);
        }

        try
        {
            for (var position = 0; position < media.Count; position++)
            {
                post.Media.Add(await StoreAsync(post.Id, position, media[position], cancellationToken));
            }

            await _imageRepository.AddAsync(post, cancellationToken);
        }
        catch
        {
            // Nothing points at images stored before the failure, so don't leave them behind.
            await DeleteObjectsAsync(post, cancellationToken: CancellationToken.None);
            throw;
        }

        var watermark = Watermarks.For(post, request);
        foreach (var image in post.Media)
        {
            _renditionQueue.TryQueue(image.ObjectKey, watermark, image.Animated);
        }

        await QueueAsync(post, "Create", _activityPubService.BuildCreateActivity(request, post), AudienceFor(visibility), cancellationToken);
        await QueueForMentionsAsync(post, "Create", _activityPubService.BuildCreateActivity(request, post), post.Mentions, cancellationToken);
        return post;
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
            blurHash = _imageProcessor.ComputeBlurHash(pixels);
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

    public async Task<ImagePost> UpdatePostAsync(HttpRequest request, ImagePost post, PostEdits edits, CancellationToken cancellationToken = default)
    {
        var previousVisibility = post.Visibility;
        var previousWatermark = Watermarks.For(post, request);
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
            post.Tags = PostTags.Merge(edits.Tags ?? post.Tags, post.Caption);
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

        var held = post.Mentions;
        post.Mentions = await EditedMentionsAsync(request, post, held, cancellationToken);
        post.UpdatedUtc = DateTimeOffset.UtcNow;
        await _imageRepository.UpdateAsync(post, cancellationToken);

        // A new licence means a new watermark: render the images with it and drop every other rendition.
        var watermark = Watermarks.For(post, request);
        if (watermark != previousWatermark)
        {
            foreach (var image in post.Media)
            {
                _renditionQueue.TryQueue(image.ObjectKey, watermark, image.Animated);
            }

            await RemoveRenditionsAsync(post, watermark, keepCurrent: true, cancellationToken);
        }

        // Servers that already hold the post get an Update; ones that lose access get a Delete; ones that gain
        // access get a Create. Remote servers such as Mastodon don't apply visibility changes from an Update, so a
        // narrower visibility only takes effect remotely where a Delete is sent.
        var before = AudienceFor(previousVisibility);
        var after = AudienceFor(post.Visibility);

        // The outbox entry is rebuilt so it always shows the post as it is now.
        await _activityRepository.RemoveOutboundAsync(OutboxActivityId(post.Id), cancellationToken);
        await QueueAsync(post, "Update", _activityPubService.BuildUpdateActivity(request, post), before & after & Inboxes, cancellationToken);
        await QueueAsync(post, "Delete", _activityPubService.BuildDeleteActivity(request, post, previousVisibility), before & ~after & Inboxes, cancellationToken);
        await QueueAsync(post, "Create", _activityPubService.BuildCreateActivity(request, post), (after & ~before & Inboxes) | (after & Audience.Outbox), cancellationToken);

        // The same for the people mentioned: those whose servers hold the post, lose it or newly get it.
        var kept = post.Mentions.Where(x => held.Any(h => h.Uri == x.Uri)).ToList();
        await QueueForMentionsAsync(post, "Update", _activityPubService.BuildUpdateActivity(request, post), kept, cancellationToken);
        await QueueForMentionsAsync(post, "Delete", _activityPubService.BuildDeleteActivity(request, post, previousVisibility), held.Where(x => kept.All(k => k.Uri != x.Uri)), cancellationToken);
        await QueueForMentionsAsync(post, "Create", _activityPubService.BuildCreateActivity(request, post), post.Mentions.Except(kept), cancellationToken);
        return post;
    }

    // Someone edited out of the caption is kept as a former mention, since their server still holds the post. When the
    // post becomes followers-only, people who don't follow the owner lose it instead.
    private async Task<List<PostMention>> EditedMentionsAsync(HttpRequest request, ImagePost post, List<PostMention> held, CancellationToken cancellationToken)
    {
        if (post.Visibility == PostVisibility.Private)
        {
            return [];
        }

        var current = await _mentions.ResolveAsync(request, post, held, cancellationToken);
        if (post.Visibility != PostVisibility.FollowersOnly)
        {
            current.AddRange(held.Where(x => x.Inbox is not null && current.All(c => c.Uri != x.Uri)).Select(x => x with { Former = true }).ToList());
        }

        return current;
    }

    public async Task DeletePostAsync(HttpRequest request, ImagePost post, CancellationToken cancellationToken = default)
    {
        // As Mastodon does, the Delete also goes to the followers of people here who boosted the post: their
        // servers may hold it only because of the boost. The boosts go with the post, so they're read first.
        var boosters = (await _announces.GetByPostAsync(post.Id, 1000, cancellationToken))
            .Where(x => x.LocalUserId is { } id && id != post.OwnerId)
            .Select(x => x.LocalUserId!.Value)
            .ToList();
        if (!await _imageRepository.DeleteAsync(post.Id, cancellationToken))
        {
            return;
        }

        await _activityRepository.RemoveOutboundAsync(OutboxActivityId(post.Id), cancellationToken);
        await QueueAsync(post, "Delete", _activityPubService.BuildDeleteActivity(request, post, post.Visibility), AudienceFor(post.Visibility) & Inboxes, cancellationToken, boosters);
        await QueueForMentionsAsync(post, "Delete", _activityPubService.BuildDeleteActivity(request, post, post.Visibility), post.Mentions, cancellationToken);

        await DeleteObjectsAsync(post, cancellationToken);
    }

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

    // To the inboxes of remote people mentioned, besides those who follow the owner: they get the post as followers.
    private async Task QueueForMentionsAsync(ImagePost post, string type, object activity, IEnumerable<PostMention> mentions, CancellationToken cancellationToken)
    {
        var inboxes = mentions.Select(x => x.Inbox).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
        if (inboxes.Count == 0)
        {
            return;
        }

        var followers = (await _followRequestRepository.ListApprovedForUserAsync(post.Owner!.Username, 1000, cancellationToken))
            .Where(f => f.FollowerUserId is null && !string.IsNullOrWhiteSpace(f.RemoteInbox))
            .Select(f => f.RemoteInbox)
            .ToHashSet(StringComparer.Ordinal);
        // A server keeps one copy of a post for everyone on it, so while followers keep the post, a Delete for someone
        // else on their server would take it from them too.
        var servers = type == "Delete" && post.Visibility == PostVisibility.FollowersOnly
            ? followers.Select(ServerOf).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : [];
        var payload = JsonSerializer.Serialize(activity);
        foreach (var inbox in inboxes.Where(x => !followers.Contains(x) && !servers.Contains(ServerOf(x))))
        {
            await _activityRepository.AddOutboundAsync(new FederatedActivity
            {
                ActivityId = $"{post.Id}:{type.ToLowerInvariant()}:mention:{Guid.NewGuid():N}",
                Username = post.Owner!.Username,
                Type = type,
                PayloadJson = payload,
                DestinationInbox = inbox,
                Direction = ActivityDirection.Outbound
            }, cancellationToken);
        }
    }

    private static string ServerOf(string inbox) => Uri.TryCreate(inbox, UriKind.Absolute, out var uri) ? uri.Authority : inbox;

    private async Task QueueAsync(ImagePost post, string type, object activity, Audience audience, CancellationToken cancellationToken, IReadOnlyList<Guid>? boosters = null)
    {
        if (audience == Audience.None)
        {
            return;
        }

        var username = post.Owner!.Username;
        var payload = JsonSerializer.Serialize(activity);
        var verb = type.ToLowerInvariant();

        // The null-destination record is the public outbox entry; only a post's Create is listed there.
        if (audience.HasFlag(Audience.Outbox))
        {
            await _activityRepository.AddOutboundAsync(new FederatedActivity
            {
                ActivityId = OutboxActivityId(post.Id),
                Username = username,
                Type = type,
                PayloadJson = payload,
                Direction = ActivityDirection.Outbound,
                CreatedUtc = post.CreatedUtc
            }, cancellationToken);
        }

        if (audience.HasFlag(Audience.Followers))
        {
            var approvedFollowers = await _followRequestRepository.ListApprovedForUserAsync(username, 1000, cancellationToken);
            var inboxes = approvedFollowers.Where(f => f.FollowerUserId is null && !string.IsNullOrWhiteSpace(f.RemoteInbox)).Select(f => f.RemoteInbox).ToList();
            var reached = inboxes.ToHashSet(StringComparer.Ordinal);
            foreach (var booster in boosters ?? [])
            {
                var theirs = await _followRequestRepository.ListApprovedForUserAsync(booster, 1000, cancellationToken);
                inboxes.AddRange(theirs
                    .Where(f => f.FollowerUserId is null && !string.IsNullOrWhiteSpace(f.RemoteInbox))
                    .Select(f => f.RemoteInbox)
                    .Where(reached.Add));
            }

            foreach (var inbox in inboxes)
            {
                await _activityRepository.AddOutboundAsync(new FederatedActivity
                {
                    ActivityId = $"{post.Id}:{verb}:{Guid.NewGuid():N}",
                    Username = username,
                    Type = type,
                    PayloadJson = payload,
                    DestinationInbox = inbox,
                    Direction = ActivityDirection.Outbound
                }, cancellationToken);
            }
        }

        if (audience.HasFlag(Audience.Relays))
        {
            var relayInboxes = await _relayService.ListRelayInboxesAsync(cancellationToken);
            foreach (var relayInbox in relayInboxes)
            {
                await _activityRepository.AddOutboundAsync(new FederatedActivity
                {
                    ActivityId = $"{post.Id}:{verb}:relay:{Guid.NewGuid():N}",
                    Username = username,
                    Type = type,
                    PayloadJson = payload,
                    DestinationInbox = relayInbox,
                    Direction = ActivityDirection.Outbound
                }, cancellationToken);
            }
        }
    }
}
