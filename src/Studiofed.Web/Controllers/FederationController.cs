using System.Text.Json;
using Studiofed.Web.Models;
using Studiofed.Web.Options;
using Studiofed.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Studiofed.Web.Controllers;

[ApiController]
public sealed class FederationController : ControllerBase
{
    private readonly IActivityPubService _activityPubService;
    private readonly IActivityRepository _activityRepository;
    private readonly IUserRepository _userRepository;
    private readonly IFollowRequestRepository _followRequestRepository;
    private readonly IFederationInboxService _federationInboxService;
    private readonly IImageRepository _imageRepository;
    private readonly ILikes _likes;
    private readonly IAnnounceActivityRepository _announceActivityRepository;
    private readonly IFollows _follows;
    private readonly InboxTrust _inboxTrust;
    private readonly FederationOptions _federationOptions;
    private readonly PublicUrls _urls;
    private readonly IRemotePosts? _remotePosts;
    private readonly IComments? _comments;
    private readonly IBoosts? _boosts;
    private readonly ILocalBoosts? _localBoosts;
    private readonly AccountMoves? _moves;
    private readonly IRelayFollows? _relayFollows;
    private readonly IRelayParticipationStore? _relayParticipation;
    private readonly ForwardedActivities? _forwarded;
    private readonly ILogger<FederationController> _logger;

    public FederationController(
        IActivityPubService activityPubService,
        IActivityRepository activityRepository,
        IUserRepository userRepository,
        IFollowRequestRepository followRequestRepository,
        IFederationInboxService federationInboxService,
        IImageRepository imageRepository,
        ILikes likes,
        IAnnounceActivityRepository announceActivityRepository,
        IFollows follows,
        InboxTrust inboxTrust,
        IOptions<FederationOptions>? federationOptions = null,
        IRemotePosts? remotePosts = null,
        IComments? comments = null,
        IBoosts? boosts = null,
        AccountMoves? moves = null,
        IRelayFollows? relayFollows = null,
        IRelayParticipationStore? relayParticipation = null,
        ILocalBoosts? localBoosts = null,
        ForwardedActivities? forwarded = null,
        ILogger<FederationController>? logger = null)
    {
        _forwarded = forwarded;
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<FederationController>.Instance;
        _localBoosts = localBoosts;
        _moves = moves;
        _relayFollows = relayFollows;
        _relayParticipation = relayParticipation;
        _remotePosts = remotePosts;
        _comments = comments;
        _boosts = boosts;
        _follows = follows;
        _inboxTrust = inboxTrust;
        _activityPubService = activityPubService;
        _activityRepository = activityRepository;
        _userRepository = userRepository;
        _followRequestRepository = followRequestRepository;
        _federationInboxService = federationInboxService;
        _imageRepository = imageRepository;
        _likes = likes;
        _announceActivityRepository = announceActivityRepository;
        _federationOptions = federationOptions?.Value ?? new FederationOptions();
        _urls = new PublicUrls(federationOptions ?? Microsoft.Extensions.Options.Options.Create(_federationOptions));
    }

    [HttpGet("/.well-known/webfinger")]
    public async Task<IActionResult> WebFinger([FromQuery] string resource, CancellationToken cancellationToken = default)
    {
        string username;
        if (resource.StartsWith("acct:", StringComparison.OrdinalIgnoreCase))
        {
            var parsed = resource["acct:".Length..].Split('@', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parsed.Length != 2)
            {
                return BadRequest("Invalid acct URI.");
            }

            username = parsed[0];
            var host = parsed[1];
            if (!IsAllowedWebFingerHost(host))
            {
                return BadRequest("acct host is not configured for this server.");
            }
        }
        else if (Uri.TryCreate(resource, UriKind.Absolute, out var resourceUri)
            && IsAllowedWebFingerHost(resourceUri.Host)
            && resourceUri.AbsolutePath.Equals(InstanceActor.Path, StringComparison.OrdinalIgnoreCase))
        {
            return InstanceWebFinger();
        }
        else if (Uri.TryCreate(resource, UriKind.Absolute, out resourceUri)
            && IsAllowedWebFingerHost(resourceUri.Host)
            && resourceUri.AbsolutePath.StartsWith("/users/", StringComparison.OrdinalIgnoreCase))
        {
            username = resourceUri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).Last();
        }
        else
        {
            return BadRequest("resource must be an acct URI or local user URL.");
        }

        // The instance actor is named after the domain, as on Mastodon: acct:studiofed.example@studiofed.example.
        if (string.Equals(username, _urls.HandleDomain(Request), StringComparison.OrdinalIgnoreCase))
        {
            return InstanceWebFinger();
        }

        // A suspended account still resolves (its actor says it's suspended); a deleted one is gone, as on Mastodon.
        var user = await _userRepository.FindIncludingInactiveAsync(username, cancellationToken);
        if (user is null)
        {
            return NotFound();
        }

        if (user.DeletedUtc is not null)
        {
            return StatusCode(StatusCodes.Status410Gone);
        }

        var document = _activityPubService.BuildWebFinger(Request, user.Username);
        return new JsonResult(document)
        {
            ContentType = "application/jrd+json"
        };
    }

    private JsonResult InstanceWebFinger()
    {
        var domain = _urls.HandleDomain(Request);
        var actorUrl = _urls.Absolute(Request, InstanceActor.Path);
        return new JsonResult(new
        {
            subject = $"acct:{domain}@{domain}",
            aliases = new[] { actorUrl },
            links = new[] { new { rel = "self", type = "application/activity+json", href = actorUrl } }
        })
        {
            ContentType = "application/jrd+json"
        };
    }

    [HttpGet("/users/{username}")]
    public async Task<IActionResult> Actor(string username, CancellationToken cancellationToken)
    {
        // A browser following an actor link (as other servers show them) goes to the profile page.
        if (WantsHtml())
        {
            return Redirect($"/@{Uri.EscapeDataString(username)}");
        }

        var user = await _userRepository.FindIncludingInactiveAsync(username, cancellationToken);
        if (user is null)
        {
            return NotFound();
        }

        if (user.DeletedUtc is not null)
        {
            return StatusCode(StatusCodes.Status410Gone);
        }

        var actor = _activityPubService.BuildActor(Request, user);
        return new JsonResult(actor)
        {
            ContentType = "application/activity+json"
        };
    }

    [HttpGet("/posts/{id:guid}")]
    public async Task<IActionResult> Post(Guid id, CancellationToken cancellationToken)
    {
        if (WantsHtml())
        {
            return Redirect($"/photo/{id}");
        }

        var post = await _imageRepository.FindAsync(id, cancellationToken);
        if (post is null || !post.Visibility.IsLinkReadable())
        {
            return NotFound();
        }

        var likes = await _likes.CountAsync(id, cancellationToken);
        var shares = await _announceActivityRepository.CountByPostAsync(id, cancellationToken);
        var replies = _comments is null ? 0 : await _comments.CountAsync(id, cancellationToken);
        var payload = ActivityPubJson.Document(_activityPubService.BuildImageObject(Request, post, likes, shares, replies));
        return new JsonResult(payload)
        {
            ContentType = "application/activity+json"
        };
    }

    /// <summary>Who liked a public or unlisted post: remote actors' URIs and local users' actor URLs, newest first.</summary>
    [HttpGet("/posts/{id:guid}/likes")]
    public async Task<IActionResult> LikesCollection(Guid id, [FromQuery] int limit = 100, CancellationToken cancellationToken = default)
    {
        var post = await _imageRepository.FindAsync(id, cancellationToken);
        if (post is null || !post.Visibility.IsLinkReadable())
        {
            return NotFound();
        }

        var payload = ActivityPubJson.Document(new
        {
            id = $"{_urls.Base(Request)}/posts/{id}/likes",
            type = "OrderedCollection",
            totalItems = await _likes.CountAsync(id, cancellationToken),
            orderedItems = await _likes.ListActorIdsAsync(Request, id, Math.Clamp(limit, 1, 500), cancellationToken)
        });

        return new JsonResult(payload)
        {
            ContentType = "application/activity+json"
        };
    }

    /// <summary>The accounts elsewhere that boosted a public or unlisted post, newest first.</summary>
    [HttpGet("/posts/{id:guid}/shares")]
    public async Task<IActionResult> SharesCollection(Guid id, [FromQuery] int limit = 100, CancellationToken cancellationToken = default)
    {
        var post = await _imageRepository.FindAsync(id, cancellationToken);
        if (post is null || !post.Visibility.IsLinkReadable())
        {
            return NotFound();
        }

        var shares = await _announceActivityRepository.GetByPostAsync(id, Math.Clamp(limit, 1, 500), cancellationToken);
        var payload = ActivityPubJson.Document(new
        {
            id = $"{_urls.Base(Request)}/posts/{id}/shares",
            type = "OrderedCollection",
            totalItems = await _announceActivityRepository.CountByPostAsync(id, cancellationToken),
            orderedItems = shares.Select(x => x.RemoteActorId ?? _urls.Absolute(Request, $"/users/{x.LocalUser?.Username}"))
        });

        return new JsonResult(payload)
        {
            ContentType = "application/activity+json"
        };
    }

    /// <summary>The comments on a public or unlisted post, from here and elsewhere, oldest first, by id.</summary>
    [HttpGet("/posts/{id:guid}/replies")]
    public async Task<IActionResult> RepliesCollection(Guid id, [FromQuery] int limit = 100, CancellationToken cancellationToken = default)
    {
        var post = await _imageRepository.FindAsync(id, cancellationToken);
        if (post is null || !post.Visibility.IsLinkReadable())
        {
            return NotFound();
        }

        var payload = ActivityPubJson.Document(new
        {
            id = $"{_urls.Base(Request)}/posts/{id}/replies",
            type = "OrderedCollection",
            totalItems = _comments is null ? 0 : await _comments.CountAsync(id, cancellationToken),
            orderedItems = _comments is null ? [] : await _comments.ListUrisAsync(id, Math.Clamp(limit, 1, 500), cancellationToken)
        });

        return new JsonResult(payload)
        {
            ContentType = "application/activity+json"
        };
    }

    /// <summary>A local user's comment as a Note, when it and the post it replies to are public or unlisted.</summary>
    [HttpGet("/users/{username}/comments/{id:guid}")]
    public async Task<IActionResult> Comment(string username, Guid id, CancellationToken cancellationToken)
    {
        var comment = _comments is null ? null : await _comments.FindAsync(id, cancellationToken);
        if (comment?.LocalUser is not { } author || !string.Equals(author.Username, username, StringComparison.OrdinalIgnoreCase))
        {
            return NotFound();
        }

        var parent = _comments!.ParentOf(Request, comment);
        if (parent.Visibility is not (PostVisibility.Public or PostVisibility.Unlisted) || !comment.IsOpen())
        {
            return NotFound();
        }

        if (WantsHtml())
        {
            return Redirect(comment.PostId is { } postId ? $"/photo/{postId}" : $"/remote/{comment.RemotePostId}");
        }

        return new JsonResult(ActivityPubJson.Document(_activityPubService.BuildCommentObject(Request, author.Username, comment, parent)))
        {
            ContentType = "application/activity+json"
        };
    }

    [HttpGet("/users/{username}/outbox")]
    public async Task<IActionResult> Outbox(string username, [FromQuery] int limit = 20, CancellationToken cancellationToken = default)
    {
        limit = Math.Clamp(limit, 1, 100);
        var activities = await _activityRepository.ListOutboxAsync(username, limit, cancellationToken);

        // Posts' Creates are stored; boosts are listed from the boosts themselves, so one undone or of a post since
        // deleted or hidden drops out. Boosts of public and unlisted posts are listed, as those posts' Creates are.
        var boosts = _localBoosts is null ? [] : await _localBoosts.ListForUserAsync(username, null, limit, cancellationToken);
        var items = activities.Select(x => (At: x.CreatedUtc, Item: WithoutContext(x.PayloadJson)))
            .Concat(boosts.Select(b => (At: b.BoostedUtc, Item: WithoutContext(JsonSerializer.Serialize(_localBoosts!.AnnounceFor(Request, b))))))
            .OrderByDescending(x => x.At)
            .Take(limit)
            .Select(x => x.Item)
            .ToList();

        var collection = ActivityPubJson.Document(new
        {
            id = $"{_urls.Base(Request)}/users/{username}/outbox",
            type = "OrderedCollection",
            totalItems = items.Count,
            orderedItems = items
        });

        return new JsonResult(collection)
        {
            ContentType = "application/activity+json"
        };
    }

    /// <summary>Highest collection page served: deeper pages would only make the database skip rows for nothing.</summary>
    public const int MaxCollectionPage = 100_000;

    [HttpGet("/users/{username}/followers")]
    public async Task<IActionResult> Followers(string username, [FromQuery] int limit = 200, [FromQuery] int? page = null, CancellationToken cancellationToken = default)
    {
        var user = await _userRepository.FindByUsernameAsync(username, cancellationToken);
        if (user is null)
        {
            return NotFound();
        }

        limit = Math.Clamp(limit, 1, 200);
        var baseUrl = $"{_urls.Base(Request)}/users/{user.Username}/followers";

        if (page is null)
        {
            var payload = ActivityPubJson.Document(new
            {
                id = baseUrl,
                type = "OrderedCollection",
                totalItems = await _followRequestRepository.CountApprovedForUserAsync(user.Id, cancellationToken),
                first = $"{baseUrl}?page=1&limit={limit}"
            });

            return new JsonResult(payload)
            {
                ContentType = "application/activity+json"
            };
        }

        var safePage = Math.Clamp(page.Value, 1, MaxCollectionPage);
        var followers = await _followRequestRepository.ListApprovedPageAsync(user.Id, (safePage - 1) * limit, limit, cancellationToken);
        var orderedItems = followers.Select(x => x.RemoteActorId).ToList();

        var pagePayload = ActivityPubJson.Document(new
        {
            id = $"{baseUrl}?page={safePage}&limit={limit}",
            type = "OrderedCollectionPage",
            partOf = baseUrl,
            next = orderedItems.Count == limit && safePage < MaxCollectionPage ? $"{baseUrl}?page={safePage + 1}&limit={limit}" : null,
            orderedItems
        });

        return new JsonResult(pagePayload)
        {
            ContentType = "application/activity+json"
        };
    }

    [HttpGet("/users/{username}/following")]
    public async Task<IActionResult> Following(string username, [FromQuery] int limit = 200, [FromQuery] int? page = null, CancellationToken cancellationToken = default)
    {
        var user = await _userRepository.FindByUsernameAsync(username, cancellationToken);
        if (user is null)
        {
            return NotFound();
        }

        limit = Math.Clamp(limit, 1, 200);
        var baseUrl = $"{_urls.Base(Request)}/users/{user.Username}/following";

        if (page is null)
        {
            var payload = ActivityPubJson.Document(new
            {
                id = baseUrl,
                type = "OrderedCollection",
                totalItems = await _follows.CountFollowingAsync(user.Id, cancellationToken),
                first = $"{baseUrl}?page=1&limit={limit}"
            });

            return new JsonResult(payload)
            {
                ContentType = "application/activity+json"
            };
        }

        var safePage = Math.Clamp(page.Value, 1, MaxCollectionPage);
        var items = await _follows.ListFollowingActorIdsAsync(Request, user.Id, limit, (safePage - 1) * limit, cancellationToken);
        var pagePayload = ActivityPubJson.Document(new
        {
            id = $"{baseUrl}?page={safePage}&limit={limit}",
            type = "OrderedCollectionPage",
            partOf = baseUrl,
            next = items.Count == limit && safePage < MaxCollectionPage ? $"{baseUrl}?page={safePage + 1}&limit={limit}" : null,
            orderedItems = items
        });

        return new JsonResult(pagePayload)
        {
            ContentType = "application/activity+json"
        };
    }

    [HttpPost("/users/{username}/inbox")]
    public async Task<IActionResult> Inbox(string username, CancellationToken cancellationToken)
    {
        // Nothing is done for an inbox that isn't here: senders stop retrying on 404 and 410, not on errors.
        var recipient = await _userRepository.FindIncludingInactiveAsync(username, cancellationToken);
        if (recipient is null)
        {
            return NotFound();
        }

        if (recipient.DeletedUtc is not null)
        {
            return StatusCode(StatusCodes.Status410Gone);
        }

        using var reader = new StreamReader(Request.Body);
        var body = await reader.ReadToEndAsync(cancellationToken);

        if (string.IsNullOrWhiteSpace(body))
        {
            return BadRequest("Request body must contain an ActivityPub activity.");
        }

        using var document = ParseOrNull(body);
        if (document is null)
        {
            return BadRequest("Request body must be JSON.");
        }

        var root = document.RootElement;
        if (await _inboxTrust.IsSuspendedAsync(root, cancellationToken))
        {
            return StatusCode(StatusCodes.Status403Forbidden);
        }

        var sender = await _inboxTrust.ClassifyAsync(HttpContext, root, cancellationToken);
        if (sender == InboxSender.Mismatch)
        {
            return RefuseUnsigned(root);
        }

        // A forwarded activity is applied as its actor's own once their server confirms it.
        using var confirmed = sender == InboxSender.Forwarded ? await ConfirmForwardedAsync(root, cancellationToken) : null;
        if (sender == InboxSender.Forwarded)
        {
            if (confirmed is null)
            {
                return Accepted();
            }

            root = confirmed.RootElement;
            body = root.GetRawText();
            sender = InboxSender.Actor;
        }

        var relayed = await IsRelayedAsync(root, sender, cancellationToken);
        await HandleRemotePostAsync(root, relayed, cancellationToken);

        // What a relay brings isn't trusted as written: posts, edits and deletions are checked with their own
        // servers (above), and nothing else it sends is acted on.
        if (!relayed)
        {
            await HandleInteractionsAsync(root, cancellationToken);

            // A suspended account's inbox still takes deliveries for the instance (above), but follows and the like
            // for the account itself wait until it's back.
            if (recipient.SuspendedUtc is null)
            {
                await _federationInboxService.ProcessInboundAsync(recipient.Username, body, cancellationToken);
            }
        }

        return Accepted();
    }

    /// <summary>
    /// Shared inbox for the whole instance. Each activity goes to the local users it concerns: the people
    /// it's addressed to, the account a Follow or Accept is about, and so on. /f/inbox is Pixelfed's address for
    /// it, which servers that knew this domain as Pixelfed keep using until they refetch its actors; it answers
    /// only while Federation:PixelfedCompatibility is on.
    /// </summary>
    [HttpPost("/users/inbox")]
    [HttpPost("/f/inbox")]
    public async Task<IActionResult> SharedInbox(CancellationToken cancellationToken)
    {
        if (!_federationOptions.PixelfedCompatibility && Request.Path.StartsWithSegments("/f/inbox", StringComparison.OrdinalIgnoreCase))
        {
            return NotFound();
        }

        using var reader = new StreamReader(Request.Body);
        var body = await reader.ReadToEndAsync(cancellationToken);

        if (string.IsNullOrWhiteSpace(body))
        {
            return BadRequest("Request body must contain an ActivityPub activity.");
        }

        using var document = ParseOrNull(body);
        if (document is null)
        {
            return Accepted();
        }

        var root = document.RootElement;
        if (await _inboxTrust.IsSuspendedAsync(root, cancellationToken))
        {
            return StatusCode(StatusCodes.Status403Forbidden);
        }

        var sender = await _inboxTrust.ClassifyAsync(HttpContext, root, cancellationToken);
        if (sender == InboxSender.Mismatch)
        {
            return RefuseUnsigned(root);
        }

        // A forwarded activity is applied as its actor's own once their server confirms it.
        using var confirmed = sender == InboxSender.Forwarded ? await ConfirmForwardedAsync(root, cancellationToken) : null;
        if (sender == InboxSender.Forwarded)
        {
            if (confirmed is null)
            {
                return Accepted();
            }

            root = confirmed.RootElement;
            body = root.GetRawText();
            sender = InboxSender.Actor;
        }

        var relayed = await IsRelayedAsync(root, sender, cancellationToken);
        await HandleRemotePostAsync(root, relayed, cancellationToken);
        if (relayed)
        {
            return Accepted();
        }

        await HandleInteractionsAsync(root, cancellationToken);

        // A relay answering the instance actor's Follow. Relays deliver to the shared inbox the instance actor
        // advertises (AodeRelay does), not only to /actor/inbox; answers to anything but a pending relay Follow
        // are ignored there.
        if (_relayFollows is not null)
        {
            await _relayFollows.HandleResponseAsync(root, cancellationToken);
        }

        if (root.TryGetProperty("type", out var typeElement)
            && string.Equals(typeElement.GetString(), "Flag", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(_federationOptions.DefaultAdminUsername))
        {
            await _federationInboxService.ProcessInboundAsync(_federationOptions.DefaultAdminUsername, body, cancellationToken);
            return Accepted();
        }

        foreach (var username in LocalUsernames(root).Take(20))
        {
            if (await _userRepository.FindByUsernameAsync(username, cancellationToken) is not null)
            {
                await _federationInboxService.ProcessInboundAsync(username, body, cancellationToken);
            }
        }

        return Accepted();
    }

    private async Task<JsonDocument?> ConfirmForwardedAsync(JsonElement root, CancellationToken cancellationToken)
    {
        var signer = HttpContext.Items[Middleware.SignatureVerificationMiddleware.SignedActorKey] as string;
        if (_forwarded is null)
        {
            _logger.LogWarning("Forwarded {Type} from {Actor}, signed by {Signer}, not applied: forwarding isn't set up",
                InboundChecks.Text(root, "type"), InboxTrust.ActorOf(root), signer);
            return null;
        }

        return await _forwarded.ConfirmAsync(root, signer, cancellationToken);
    }

    private UnauthorizedResult RefuseUnsigned(JsonElement root)
    {
        _logger.LogWarning("Refusing {Type} from {Actor} at {Path}: it isn't signed", InboundChecks.Text(root, "type"), InboxTrust.ActorOf(root), Request.Path);
        return Unauthorized();
    }

    // Brought by a relay: someone else's activity under a relay's signature, or a relay's own Announce, which is how
    // AodeRelay and Mastodon-style relays pass a post on.
    private async Task<bool> IsRelayedAsync(JsonElement root, InboxSender sender, CancellationToken cancellationToken)
        => sender == InboxSender.Relay
           || (sender == InboxSender.Actor
               && InboundChecks.Text(root, "type") == "Announce"
               && await _inboxTrust.IsRelayAsync(InboxTrust.ActorOf(root), cancellationToken));

    // Posts are kept once for the whole instance, whichever inbox they reach. What relays bring is only taken while
    // the instance takes part in relays.
    private async Task HandleRemotePostAsync(JsonElement root, bool relayed, CancellationToken cancellationToken)
    {
        if (_remotePosts is null || (relayed && _relayParticipation is not null && !await _relayParticipation.IsEnabledAsync(cancellationToken)))
        {
            return;
        }

        await _remotePosts.HandleAsync(root, forwardedByRelay: relayed, cancellationToken);
    }

    // Likes, comments and boosts concern a post, not an addressee, so they're applied once whichever inbox they reach.
    private async Task HandleInteractionsAsync(JsonElement root, CancellationToken cancellationToken)
    {
        await _likes.HandleAsync(Request, root, cancellationToken);
        if (_comments is not null)
        {
            await _comments.HandleAsync(Request, root, cancellationToken);
        }

        if (_boosts is not null)
        {
            await _boosts.HandleAsync(Request, root, cancellationToken);
        }

        // A Move concerns everyone here who follows its actor, so it's also handled once.
        if (_moves is not null)
        {
            await _moves.HandleAsync(Request, root, cancellationToken);
        }
    }

    // Local accounts an activity names: in to and cc, as its object (a Follow), or inside its object
    // (an Accept's Follow, an Undo's Follow). Collections such as /users/alice/followers don't count.
    private IEnumerable<string> LocalUsernames(JsonElement root)
    {
        var candidates = new List<string?>();
        foreach (var field in new[] { "to", "cc" })
        {
            if (root.TryGetProperty(field, out var value))
            {
                candidates.AddRange(Strings(value));
            }
        }

        if (root.TryGetProperty("object", out var obj))
        {
            candidates.AddRange(Strings(obj));
            if (obj.ValueKind == JsonValueKind.Object)
            {
                foreach (var field in new[] { "id", "actor", "object" })
                {
                    if (obj.TryGetProperty(field, out var inner))
                    {
                        candidates.AddRange(Strings(inner));
                    }
                }
            }
        }

        return candidates
            .Select(LocalUsernameOf)
            .Where(x => x is not null)
            .Select(x => x!)
            .Distinct(StringComparer.OrdinalIgnoreCase);
    }

    private string? LocalUsernameOf(string? value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || !(_urls.IsLocalHost(uri.Authority, Request) || _urls.IsLocalHost(uri.Host, Request)))
        {
            return null;
        }

        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segments is ["users", var name] && name != "inbox" ? Uri.UnescapeDataString(name) : null;
    }

    private static IEnumerable<string?> Strings(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => [value.GetString()],
        JsonValueKind.Array => value.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()),
        _ => []
    };

    private static JsonDocument? ParseOrNull(string body)
    {
        try
        {
            return JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // Browsers ask for text/html; servers fetching ActivityPub objects ask for activity+json or ld+json.
    private bool WantsHtml()
    {
        var accept = Request.Headers.Accept.ToString();
        return accept.Contains("text/html", StringComparison.OrdinalIgnoreCase)
            && !accept.Contains("application/activity+json", StringComparison.OrdinalIgnoreCase)
            && !accept.Contains("application/ld+json", StringComparison.OrdinalIgnoreCase);
    }

    private bool IsAllowedWebFingerHost(string host) => _urls.IsLocalHost(host, Request);

    // Outbox items are stored activities: shown inside the collection, they don't repeat its context.
    // Rows written before the context fix carry a stray "context" key, so that goes too.
    private static Dictionary<string, JsonElement> WithoutContext(string payloadJson)
    {
        using var document = JsonDocument.Parse(payloadJson);
        return document.RootElement.EnumerateObject()
            .Where(p => p.Name is not ("@context" or "context"))
            .ToDictionary(p => p.Name, p => p.Value.Clone());
    }
}

