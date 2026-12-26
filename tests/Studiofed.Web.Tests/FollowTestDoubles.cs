using Studiofed.Web.Data;
using Studiofed.Web.Middleware;
using Studiofed.Web.Models;
using Studiofed.Web.Options;
using Studiofed.Web.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace Studiofed.Web.Tests;

/// <summary>An IFollows that knows of no follows, for tests that don't exercise them.</summary>
internal sealed class NoFollows : IFollows
{
    public Task<FollowTarget?> ResolveAsync(string query, HttpRequest request, CancellationToken cancellationToken = default) => Task.FromResult<FollowTarget?>(null);
    public Task<FollowState> StateAsync(Guid viewerId, FollowTarget target, CancellationToken cancellationToken = default) => Task.FromResult(FollowState.None);
    public Task<FollowState> FollowAsync(HttpRequest request, LocalUser viewer, FollowTarget target, CancellationToken cancellationToken = default) => Task.FromResult(FollowState.None);
    public Task UnfollowAsync(HttpRequest request, LocalUser viewer, FollowTarget target, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<IReadOnlyList<FollowedAccount>> ListFollowingAsync(Guid viewerId, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<FollowedAccount>>([]);
    public Task<IReadOnlyList<string>> ListFollowingActorIdsAsync(HttpRequest request, Guid userId, int limit, int skip = 0, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<string>>([]);
    public Task<int> CountFollowingAsync(Guid userId, CancellationToken cancellationToken = default) => Task.FromResult(0);
    public Task<bool> IsApprovedFollowerAsync(Guid ownerId, Guid viewerId, CancellationToken cancellationToken = default) => Task.FromResult(false);
    public Task<bool> IsApprovedFollowerAsync(string ownerUsername, Guid viewerId, CancellationToken cancellationToken = default) => Task.FromResult(false);
    public Task<bool> ApplyResponseAsync(Guid localUserId, string actorUri, string? followActivityId, bool accepted, bool onlyNamed = false, CancellationToken cancellationToken = default) => Task.FromResult(false);
}

/// <summary>Sends no email.</summary>
internal class NoEmail : IEmailNotificationService
{
    public Task QueueEmailConfirmationAsync(string email, string username, string confirmLink, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task QueueEmailChangeAsync(string newEmail, string username, string confirmLink, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task QueueEmailChangeNoticeAsync(string currentEmail, string username, string newEmail, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task QueueSignUpForReviewAsync(SignUp signUp, bool answered, string reviewLink, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task QueueSignUpApprovedAsync(string email, string username, string signInLink, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task QueueSignUpRejectedAsync(string email, string username, string? message, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task QueueSignUpQuestionAsync(string email, string username, string message, string replyLink, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task QueuePolicyChangeAsync(string email, string username, string title, DateOnly? effectiveDate, string? changelog, string pageLink, CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task QueuePasswordResetAsync(LocalUser user, string resetToken, DateTimeOffset expiresUtc, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task QueueRemoteModerationReportAsync(string remoteActorId, IReadOnlyList<ReportNotice> reports, CancellationToken cancellationToken = default) => Task.CompletedTask;
}

/// <summary>An IMentions that finds nobody.</summary>
internal sealed class NoMentions : IMentions
{
    public Task<List<PostMention>> ResolveAsync(HttpRequest request, ImagePost post, IReadOnlyCollection<PostMention> known, bool lookUp = true, CancellationToken cancellationToken = default) => Task.FromResult<List<PostMention>>([]);
    public Task<List<PostMention>> ResolveAsync(HttpRequest request, string text, IReadOnlyCollection<PostMention> known, CancellationToken cancellationToken = default) => Task.FromResult<List<PostMention>>([]);
}

/// <summary>Knows every actor: each URL is an actor whose inbox is the URL plus /inbox.</summary>
internal sealed class StubRemoteActors : IRemoteActors
{
    public Task<RemoteActor?> ResolveHandleAsync(string username, string domain, CancellationToken cancellationToken = default)
        => GetAsync($"https://{domain}/users/{username}", false, cancellationToken);

    public Task<RemoteActor?> GetAsync(string actorUri, bool refresh = false, CancellationToken cancellationToken = default)
        => Task.FromResult<RemoteActor?>(Uri.TryCreate(actorUri, UriKind.Absolute, out var uri)
            ? new RemoteActor { Uri = actorUri, Username = uri.Segments[^1].Trim('/'), Domain = uri.Authority, Inbox = $"{actorUri}/inbox" }
            : null);

    public Task<RemoteActor?> GetByKeyIdAsync(string keyId, bool refresh = false, CancellationToken cancellationToken = default)
        => Task.FromResult<RemoteActor?>(null);

    /// <summary>What <see cref="FetchObjectAsync"/> returns, by URI, as JSON.</summary>
    public Dictionary<string, string> Objects { get; } = [];

    public List<string> Fetched { get; } = [];

    public Task<System.Text.Json.JsonDocument?> FetchObjectAsync(string uri, CancellationToken cancellationToken = default)
    {
        Fetched.Add(uri);
        return Task.FromResult(Objects.TryGetValue(uri, out var json) ? System.Text.Json.JsonDocument.Parse(json) : null);
    }

    /// <summary>What <see cref="IsGoneAsync"/> reports as deleted on its own server.</summary>
    public HashSet<string> Gone { get; } = [];

    public Task<bool> IsGoneAsync(string uri, CancellationToken cancellationToken = default) => Task.FromResult(Gone.Contains(uri));

    /// <summary>Whose server doesn't answer.</summary>
    public HashSet<string> Silent { get; } = [];

    public Task<bool?> WhetherGoneAsync(string uri, CancellationToken cancellationToken = default) => Task.FromResult<bool?>(Silent.Contains(uri) ? null : Gone.Contains(uri));

    /// <summary>What <see cref="FetchFeedAsync"/> returns, by URL.</summary>
    public Dictionary<string, string> Feeds { get; } = [];

    public Task<string?> FetchFeedAsync(string url, CancellationToken cancellationToken = default)
    {
        Fetched.Add(url);
        return Task.FromResult(Feeds.GetValueOrDefault(url));
    }
}

internal sealed record CapturedRequest(string Method, Uri Uri, string? Signature, Dictionary<string, string> Headers);

/// <summary>Records outgoing federation requests and answers 202 (or 404 for GETs).</summary>
internal sealed class CapturingHttp : IHttpClientFactory
{
    public List<CapturedRequest> Requests { get; } = [];

    public HttpClient CreateClient(string name) => new(new Handler(this));

    private sealed class Handler(CapturingHttp owner) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var headers = request.Headers.ToDictionary(h => h.Key.ToLowerInvariant(), h => string.Join(", ", h.Value));
            if (request.Content is not null)
            {
                foreach (var header in request.Content.Headers)
                {
                    headers[header.Key.ToLowerInvariant()] = string.Join(", ", header.Value);
                }
            }

            owner.Requests.Add(new CapturedRequest(request.Method.Method, request.RequestUri!, headers.GetValueOrDefault("signature"), headers));
            return Task.FromResult(new HttpResponseMessage(request.Method == HttpMethod.Get ? System.Net.HttpStatusCode.NotFound : System.Net.HttpStatusCode.Accepted));
        }
    }
}

/// <summary>An ILikes with fixed answers, for tests that don't exercise likes.</summary>
internal sealed class FakeLikes : ILikes
{
    public int Count { get; set; }
    public List<string> ActorIds { get; set; } = [];
    public List<System.Text.Json.JsonElement> Handled { get; } = [];

    public Task<LikeStats> LikeAsync(Guid postId, Guid userId, CancellationToken cancellationToken = default) => Task.FromResult(new LikeStats(Count + 1, true));
    public Task<LikeStats> UnlikeAsync(Guid postId, Guid userId, CancellationToken cancellationToken = default) => Task.FromResult(new LikeStats(Count, false));
    public Task<LikeStats> LikeRemoteAsync(HttpRequest request, AuthUser viewer, RemotePost post, CancellationToken cancellationToken = default) => Task.FromResult(new LikeStats(Count + 1, true));
    public Task<LikeStats> UnlikeRemoteAsync(HttpRequest request, AuthUser viewer, RemotePost post, CancellationToken cancellationToken = default) => Task.FromResult(new LikeStats(Count, false));

    public Task<IReadOnlyDictionary<Guid, LikeStats>> ForPostsAsync(IReadOnlyCollection<Guid> postIds, Guid? viewerId, CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyDictionary<Guid, LikeStats>>(postIds.Distinct().ToDictionary(id => id, _ => new LikeStats(Count, false)));

    public Task<IReadOnlyDictionary<Guid, LikeStats>> ForRemotePostsAsync(IReadOnlyCollection<Guid> postIds, Guid? viewerId, CancellationToken cancellationToken = default)
        => ForPostsAsync(postIds, viewerId, cancellationToken);

    public Task<int> CountAsync(Guid postId, CancellationToken cancellationToken = default) => Task.FromResult(Count);
    public Task<IReadOnlyList<string>> ListActorIdsAsync(HttpRequest request, Guid postId, int limit, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<string>>(ActorIds);
    public Task<IReadOnlyList<Liker>> ListLikersAsync(HttpRequest request, Guid postId, int limit, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<Liker>>([]);

    public Task HandleAsync(HttpRequest request, System.Text.Json.JsonElement activity, CancellationToken cancellationToken = default)
    {
        Handled.Add(activity.Clone());
        return Task.CompletedTask;
    }
}

internal static class TestLikes
{
    /// <summary>The real service over <paramref name="db"/>, for a server at https://studiofed.example.</summary>
    public static Likes For(AppDbContext db)
    {
        var options = Microsoft.Extensions.Options.Options.Create(new FederationOptions { PublicBaseUrl = "https://studiofed.example" });
        return new Likes(db, new ActivityPubService(options), new PostgresActivityRepository(db), new PublicUrls(options), Microsoft.Extensions.Logging.Abstractions.NullLogger<Likes>.Instance);
    }
}

internal static class TestBoosts
{
    /// <summary>The real service over <paramref name="db"/>, for a server at https://studiofed.example.</summary>
    public static LocalBoosts For(AppDbContext db)
    {
        var options = Microsoft.Extensions.Options.Options.Create(new FederationOptions { PublicBaseUrl = "https://studiofed.example" });
        return new LocalBoosts(db, new ActivityPubService(options), new PostgresActivityRepository(db), new PostgresFollowRequestRepository(db), new PublicUrls(options));
    }
}

internal static class TestAccountBlocks
{
    /// <summary>The real blocks of single accounts over <paramref name="db"/>, for a server at https://studiofed.example unless <paramref name="baseUrl"/> says otherwise.</summary>
    public static PostgresBlockedUserRepository For(AppDbContext db, string? baseUrl = "https://studiofed.example")
    {
        var options = Microsoft.Extensions.Options.Options.Create(new FederationOptions { PublicBaseUrl = baseUrl });
        return new PostgresBlockedUserRepository(db, new ActivityPubService(options), new PublicUrls(options), Microsoft.Extensions.Logging.Abstractions.NullLogger<PostgresBlockedUserRepository>.Instance);
    }
}

internal static class TestDomainBlocks
{
    /// <summary>The real service over <paramref name="db"/>, for a server at https://studiofed.example.</summary>
    public static DomainBlocks For(AppDbContext db, CustomEmojis? emojis = null)
    {
        var options = Microsoft.Extensions.Options.Options.Create(new FederationOptions { PublicBaseUrl = "https://studiofed.example" });
        return new DomainBlocks(db, new ActivityPubService(options), TestBoosts.For(db), new PublicUrls(options), Microsoft.Extensions.Logging.Abstractions.NullLogger<DomainBlocks>.Instance, emojis);
    }
}

/// <summary>An ILocalBoosts that knows of no boosts, for tests without a database.</summary>
internal sealed class NoBoosts : ILocalBoosts
{
    public Task<BoostStats> BoostAsync(HttpRequest request, AuthUser viewer, ImagePost post, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<BoostStats> UnboostAsync(HttpRequest request, AuthUser viewer, ImagePost post, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<BoostStats> BoostRemoteAsync(HttpRequest request, AuthUser viewer, RemotePost post, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<BoostStats> UnboostRemoteAsync(HttpRequest request, AuthUser viewer, RemotePost post, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<IReadOnlyList<LocalBoost>> ListAsync(IReadOnlyCollection<Guid> boosterIds, DateTimeOffset? before, int limit, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<LocalBoost>>([]);
    public Task<IReadOnlyList<LocalBoost>> ListForUserAsync(string username, DateTimeOffset? before, int limit, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<LocalBoost>>([]);
    public object AnnounceFor(HttpRequest request, LocalBoost boost) => throw new NotSupportedException();
    public Task<IReadOnlyDictionary<Guid, BoostStats>> ForPostsAsync(IReadOnlyCollection<Guid> postIds, Guid? viewerId, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyDictionary<Guid, BoostStats>>(new Dictionary<Guid, BoostStats>());
    public Task<IReadOnlyDictionary<Guid, BoostStats>> ForRemotePostsAsync(IReadOnlyCollection<Guid> postIds, Guid? viewerId, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyDictionary<Guid, BoostStats>>(new Dictionary<Guid, BoostStats>());
}

internal static class TestInbox
{
    public static AppDbContext NewDb()
        => new(NewOptions());

    /// <summary>Options for contexts that share one new database.</summary>
    public static DbContextOptions<AppDbContext> NewOptions(params Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor[] interceptors)
        => new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).AddInterceptors(interceptors).Options;

    public static InboxTrust Trust(AppDbContext? db = null, bool verify = true)
        => new(db ?? NewDb(), Microsoft.Extensions.Options.Options.Create(new FederationOptions { VerifyInboundSignatures = verify }));

    /// <summary>Marks the request as signed by <paramref name="actor"/>, as the signature middleware does.</summary>
    public static void SignedBy(this HttpContext context, string actor) => context.Items[SignatureVerificationMiddleware.SignedActorKey] = actor;
}

/// <summary>Refuses to save anything <see cref="Refuse"/> picks out of what has changed.</summary>
internal sealed class FailingSaves : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
{
    public Func<object, bool>? Refuse { get; set; }

    public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> SavingChangesAsync(
        Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData, Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result, CancellationToken cancellationToken = default)
        => Refuse is { } refuse && eventData.Context!.ChangeTracker.Entries().Any(x => x.State != EntityState.Unchanged && refuse(x.Entity))
            ? throw new DbUpdateException("No room.")
            : ValueTask.FromResult(result);
}

/// <summary>Entities that can't be read. EF keeps a service provider for each of these, so only for tests that need one.</summary>
internal sealed class FailingReads : Microsoft.EntityFrameworkCore.Diagnostics.IMaterializationInterceptor
{
    public Func<object, bool>? Refuse { get; set; }

    public object InitializedInstance(Microsoft.EntityFrameworkCore.Diagnostics.MaterializationInterceptionData materializationData, object entity)
        => Refuse is { } refuse && refuse(entity) ? throw new TimeoutException("Out of time.") : entity;
}
