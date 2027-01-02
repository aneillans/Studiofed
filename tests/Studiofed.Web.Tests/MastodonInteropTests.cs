using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Studiofed.Web.Middleware;
using Studiofed.Web.Models;
using Studiofed.Web.Options;
using Studiofed.Web.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

using static Studiofed.Web.Tests.InteractionKit;

namespace Studiofed.Web.Tests;

/// <summary>
/// What current Mastodon sends that Studiofed used to refuse: RFC 9421 signatures, deletions of accounts that were
/// never stored here, and activities forwarded by someone other than their actor.
/// </summary>
public sealed class MastodonInteropTests
{
    private const string KeyId = Carol + "#main-key";
    private const string InboxUri = "https://studiofed.example/users/alice/inbox";
    private static readonly byte[] LikeBody = Encoding.UTF8.GetBytes("""{"type":"Like","actor":"https://remote.example/users/carol"}""");

    // ---- RFC 9421 HTTP Message Signatures ----

    [Fact]
    public async Task Rfc9421_AMastodonSignature_Passes_BehindAProxyThatEndsTls()
    {
        using var rsa = RSA.Create(2048);
        var actors = new KeyedActors(rsa);
        var (middleware, called) = Middleware();
        // No PublicBaseUrl, and the request reached the app over http: the https form of its host is what was signed.
        var context = MessageSigned(LikeBody, rsa);

        await middleware.InvokeAsync(context, actors, Verifying(publicBaseUrl: null));

        Assert.True(called(), Response(context));
        Assert.Equal(Carol, context.Items[SignatureVerificationMiddleware.SignedActorKey]);
    }

    [Theory]
    [InlineData("remote.example", 403)]
    [InlineData("example", 403)]
    [InlineData("other.example", 0)]
    public async Task ASignatureFromASuspendedServer_IsRefusedWith403_BeforeItsKeyIsFetched(string suspended, int status)
    {
        using var rsa = RSA.Create(2048);
        var actors = new KeyedActors(rsa);
        var db = TestInbox.NewDb();
        db.BlockedDomains.Add(new Studiofed.Web.Models.BlockedDomain { Domain = suspended });
        db.BlockedDomains.Add(new Studiofed.Web.Models.BlockedDomain { Domain = "remote.example.org", Severity = Studiofed.Web.Models.DomainBlockSeverity.Silence });
        await db.SaveChangesAsync();
        var (middleware, called) = Middleware();
        var context = MessageSigned(LikeBody, rsa);

        await middleware.InvokeAsync(context, actors, Verifying(), db);

        if (status == 403)
        {
            Assert.Equal(403, context.Response.StatusCode);
            Assert.False(called());
            Assert.Equal(0, actors.KeyLookups);
        }
        else
        {
            Assert.True(called(), Response(context));
        }
    }

    [Fact]
    public async Task Rfc9421_ASignatureForThePublicBaseUrl_Passes_WhateverHostTheRequestCarries()
    {
        using var rsa = RSA.Create(2048);
        var (middleware, called) = Middleware();
        var context = MessageSigned(LikeBody, rsa, targetUri: "https://photos.example/users/alice/inbox");
        context.Request.Host = new HostString("studiofed-web:8080");

        await middleware.InvokeAsync(context, new KeyedActors(rsa), Verifying(publicBaseUrl: "https://photos.example"));

        Assert.True(called(), Response(context));
    }

    [Fact]
    public async Task Rfc9421_AReplayedSignature_IsRefused()
    {
        using var rsa = RSA.Create(2048);
        var actors = new KeyedActors(rsa);
        var (middleware, _) = Middleware();
        var created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        var first = MessageSigned(LikeBody, rsa, created: created);
        await middleware.InvokeAsync(first, actors, Verifying());
        var again = MessageSigned(LikeBody, rsa, created: created);
        await middleware.InvokeAsync(again, actors, Verifying());

        Assert.Equal(200, first.Response.StatusCode);
        Assert.Equal(401, again.Response.StatusCode);
        Assert.Equal("Replay detected", Response(again));
    }

    [Fact]
    public async Task Rfc9421_ABodyThatDoesntMatchItsContentDigest_IsRefused()
    {
        using var rsa = RSA.Create(2048);
        var (middleware, called) = Middleware();
        var context = MessageSigned(LikeBody, rsa);
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("""{"type":"Like","actor":"https://evil.example/u"}"""));

        await middleware.InvokeAsync(context, new KeyedActors(rsa), Verifying());

        Assert.False(called());
        Assert.Equal("Digest mismatch", Response(context));
    }

    [Theory]
    [InlineData("\"@method\" \"@target-uri\"")]
    [InlineData("\"@target-uri\" \"content-digest\"")]
    [InlineData("\"@method\" \"content-digest\"")]
    public async Task Rfc9421_ASignatureThatLeavesOutTheMethodTargetOrDigest_IsRefused(string components)
    {
        using var rsa = RSA.Create(2048);
        var (middleware, called) = Middleware();
        var context = MessageSigned(LikeBody, rsa, components: components);

        await middleware.InvokeAsync(context, new KeyedActors(rsa), Verifying());

        Assert.False(called());
        Assert.Equal(401, context.Response.StatusCode);
    }

    [Fact]
    public async Task Rfc9421_AuthorityAndPath_StandInForTheTargetUri()
    {
        using var rsa = RSA.Create(2048);
        var (middleware, called) = Middleware();
        var context = MessageSigned(LikeBody, rsa, components: "\"@method\" \"@authority\" \"@path\" \"content-digest\"");

        await middleware.InvokeAsync(context, new KeyedActors(rsa), Verifying());

        Assert.True(called(), Response(context));
    }

    [Fact]
    public async Task Rfc9421_ASignatureForAnotherServer_IsRefused()
    {
        using var rsa = RSA.Create(2048);
        var (middleware, called) = Middleware();
        var context = MessageSigned(LikeBody, rsa, targetUri: "https://elsewhere.example/users/alice/inbox");

        await middleware.InvokeAsync(context, new KeyedActors(rsa), Verifying());

        Assert.False(called());
        Assert.Equal("Invalid HTTP signature", Response(context));
    }

    [Theory]
    [InlineData(-10)]
    [InlineData(10)]
    public async Task Rfc9421_ASignatureCreatedOutsideTheWindow_IsRefused(int minutes)
    {
        using var rsa = RSA.Create(2048);
        var (middleware, called) = Middleware();
        var context = MessageSigned(LikeBody, rsa, created: DateTimeOffset.UtcNow.AddMinutes(minutes).ToUnixTimeSeconds());

        await middleware.InvokeAsync(context, new KeyedActors(rsa), Verifying());

        Assert.False(called());
        Assert.Equal("Signature created outside allowed clock skew window", Response(context));
    }

    [Fact]
    public async Task Rfc9421_AnExpiredSignature_IsRefused()
    {
        using var rsa = RSA.Create(2048);
        var (middleware, called) = Middleware();
        var context = MessageSigned(LikeBody, rsa, extraParameters: $";expires={DateTimeOffset.UtcNow.AddSeconds(-5).ToUnixTimeSeconds()}");

        await middleware.InvokeAsync(context, new KeyedActors(rsa), Verifying());

        Assert.False(called());
        Assert.Equal("Signature expired", Response(context));
    }

    [Fact]
    public async Task Rfc9421_WithoutAContentDigestHeader_IsRefused_BeforeTheBodyIsRead()
    {
        using var rsa = RSA.Create(2048);
        var (middleware, called) = Middleware();
        var context = MessageSigned(LikeBody, rsa);
        context.Request.Headers.Remove("Content-Digest");

        await middleware.InvokeAsync(context, new KeyedActors(rsa), Verifying());

        Assert.False(called());
        Assert.Equal("Missing required Content-Digest header", Response(context));
    }

    [Theory]
    [InlineData("rsa-v1_5-sha256", true)]
    [InlineData("rsa-pss-sha512", true)]
    [InlineData("ed25519", false)]
    [InlineData("hmac-sha256", false)]
    public async Task Rfc9421_OnlyRsaAlgorithmsVerify(string alg, bool passes)
    {
        using var rsa = RSA.Create(2048);
        var (middleware, called) = Middleware();
        var context = MessageSigned(LikeBody, rsa, alg: alg);

        await middleware.InvokeAsync(context, new KeyedActors(rsa), Verifying());

        Assert.Equal(passes, called());
    }

    [Fact]
    public async Task DraftCavage_StillPasses_AndNeedsItsDigestHeader()
    {
        using var rsa = RSA.Create(2048);
        var (middleware, called) = Middleware();
        var context = DraftSigned(LikeBody, rsa);

        await middleware.InvokeAsync(context, new KeyedActors(rsa), Verifying());
        Assert.True(called(), Response(context));

        var (strict, strictCalled) = Middleware();
        var withoutDigest = DraftSigned(LikeBody, rsa);
        withoutDigest.Request.Headers.Remove("Digest");
        await strict.InvokeAsync(withoutDigest, new KeyedActors(rsa), Verifying());
        Assert.False(strictCalled());
        Assert.Equal("Missing required Digest header", Response(withoutDigest));
    }

    [Fact]
    public void ContentDigest_NeedsEverySupportedDigestToMatch()
    {
        var body = Encoding.UTF8.GetBytes("hello");
        var sha256 = $"sha-256=:{Convert.ToBase64String(SHA256.HashData(body))}:";
        var sha512 = $"sha-512=:{Convert.ToBase64String(SHA512.HashData(body))}:";
        var wrong = $"sha-256=:{Convert.ToBase64String(SHA256.HashData([1]))}:";

        Assert.True(MessageSignatures.ContentDigestMatches(sha256, body));
        Assert.True(MessageSignatures.ContentDigestMatches($"{sha512}, {sha256}", body));
        Assert.True(MessageSignatures.ContentDigestMatches($"md5=:AAAA:, {sha256}", body));
        Assert.False(MessageSignatures.ContentDigestMatches($"{sha512}, {wrong}", body));
        Assert.False(MessageSignatures.ContentDigestMatches("md5=:AAAA:", body));
        Assert.False(MessageSignatures.ContentDigestMatches("sha-256=notbytes", body));
        Assert.False(MessageSignatures.ContentDigestMatches("not a dictionary", body));
    }

    [Fact]
    public void SignatureInput_ParsesAndSerializesItsParameters_AsTheSignatureBaseNeeds()
    {
        var entries = MessageSignatures.Parse(
            "sig1=(\"@method\"  \"@target-uri\" \"content-digest\");created=1748341414;keyid=\"https://my.example.com/actor#main-key\";alg=\"rsa-v1_5-sha256\";tag=app",
            "sig1=:AQID:");

        var entry = Assert.Single(entries);
        Assert.Equal(["@method", "@target-uri", "content-digest"], entry.Components);
        Assert.Equal("https://my.example.com/actor#main-key", entry.KeyId);
        Assert.Equal(1748341414, entry.Created);
        Assert.Equal("rsa-v1_5-sha256", entry.Algorithm);
        Assert.Equal(new byte[] { 1, 2, 3 }, entry.Signature);
        // Serialized again in canonical form: one space between items, parameters as they came.
        Assert.Equal("(\"@method\" \"@target-uri\" \"content-digest\");created=1748341414;keyid=\"https://my.example.com/actor#main-key\";alg=\"rsa-v1_5-sha256\";tag=app", entry.Parameters);
    }

    [Theory]
    [InlineData("sig1=(\"@method\";req \"@target-uri\");keyid=\"k\";created=1", "sig1=:AQID:")]
    [InlineData("sig1=(\"@method\");keyid=\"k\";created=1", "sig2=:AQID:")]
    [InlineData("sig1=(\"@method\" \"@method\");keyid=\"k\";created=1", "sig1=:AQID:")]
    [InlineData("sig1=(\"@method\");keyid=\"k\";created=1", "sig1=:not base64:")]
    [InlineData("sig1=(\"@method\";keyid=\"k\"", "sig1=:AQID:")]
    public void SignatureInput_ThatCantBeUsed_GivesNoEntries(string input, string signature)
        => Assert.Empty(MessageSignatures.Parse(input, signature));

    // ---- deletions of accounts never stored here ----

    [Fact]
    public async Task ADeletedAccountNeverStoredHere_IsAccepted_WithoutFetchingItsKey()
    {
        var (middleware, called) = Middleware();
        // Signed with a key nobody can fetch any more: the account is gone (HTTP 410).
        using var lost = RSA.Create(2048);
        var body = Encoding.UTF8.GetBytes($$"""{"id":"{{Carol}}#delete","type":"Delete","actor":"{{Carol}}","object":"{{Carol}}"}""");
        var actors = new KeyedActors(null, known: false);
        var context = DraftSigned(body, lost);

        await middleware.InvokeAsync(context, actors, Verifying());

        Assert.Equal(202, context.Response.StatusCode);
        Assert.False(called());
        Assert.Equal(0, actors.KeyLookups);
    }

    [Fact]
    public async Task AnUpdateOfAnAccountNeverStoredHere_IsAccepted_WithoutFetchingItsKey()
    {
        var (middleware, called) = Middleware();
        using var rsa = RSA.Create(2048);
        var body = Encoding.UTF8.GetBytes($$$"""{"type":"Update","actor":"{{{Carol}}}","object":{"id":"{{{Carol}}}","type":"Person"}}""");
        var actors = new KeyedActors(rsa, known: false);

        var context = MessageSigned(body, rsa);
        await middleware.InvokeAsync(context, actors, Verifying());

        Assert.Equal(202, context.Response.StatusCode);
        Assert.False(called());
        Assert.Equal(0, actors.KeyLookups);
    }

    [Fact]
    public async Task ADeletedAccountStoredHere_StillNeedsItsSignatureChecked()
    {
        var (middleware, called) = Middleware();
        using var rsa = RSA.Create(2048);
        var body = Encoding.UTF8.GetBytes($$"""{"type":"Delete","actor":"{{Carol}}","object":"{{Carol}}"}""");

        // Its stored key signs it: it goes through, to be applied (which purges what's kept about them).
        var signed = DraftSigned(body, rsa);
        await middleware.InvokeAsync(signed, new KeyedActors(rsa, known: true), Verifying());
        Assert.True(called(), Response(signed));

        // Anyone else's key doesn't.
        var (strict, strictCalled) = Middleware();
        using var other = RSA.Create(2048);
        var forged = DraftSigned(body, other);
        var actors = new KeyedActors(rsa, known: true);
        await strict.InvokeAsync(forged, actors, Verifying());
        Assert.False(strictCalled());
        Assert.Equal(401, forged.Response.StatusCode);
        Assert.True(actors.KeyLookups > 0);
    }

    [Fact]
    public async Task ADeletionOfAnActor_RemovedWhileFetchingItsKey_IsAccepted()
    {
        var (middleware, called) = Middleware();
        using var lost = RSA.Create(2048);
        var body = Encoding.UTF8.GetBytes($$"""{"type":"Delete","actor":"{{Carol}}","object":"{{Carol}}"}""");
        var context = DraftSigned(body, lost);

        await middleware.InvokeAsync(context, new KeyedActors(null, removedOnLookup: true), Verifying());

        Assert.False(called());
        Assert.Equal(202, context.Response.StatusCode);
    }

    [Fact]
    public async Task ADeletionOfAPost_ByAnUnstoredActor_IsStillVerified()
    {
        var (middleware, called) = Middleware();
        using var lost = RSA.Create(2048);
        var body = Encoding.UTF8.GetBytes($$"""{"type":"Delete","actor":"{{Carol}}","object":"https://remote.example/notes/1"}""");
        var actors = new KeyedActors(null, known: false);
        var context = DraftSigned(body, lost);

        await middleware.InvokeAsync(context, actors, Verifying());

        Assert.False(called());
        Assert.Equal(401, context.Response.StatusCode);
    }

    [Theory]
    [InlineData("""{"type":"Delete","actor":"https://a.example/u","object":"https://a.example/u"}""", true)]
    [InlineData("""{"type":"Update","actor":"https://a.example/u","object":{"id":"https://a.example/u"}}""", true)]
    [InlineData("""{"type":"Delete","actor":{"id":"https://a.example/u"},"object":"https://a.example/u"}""", true)]
    [InlineData("""{"type":"Delete","actor":"https://a.example/u","object":"https://a.example/notes/1"}""", false)]
    [InlineData("""{"type":"Like","actor":"https://a.example/u","object":"https://a.example/u"}""", false)]
    [InlineData("""not json""", false)]
    [InlineData("""[1,2]""", false)]
    [InlineData("""{"type":"\ud800"}""", false)]
    [InlineData("""{"type":["Delete"],"actor":"https://a.example/u","object":"https://a.example/u"}""", false)]
    [InlineData("""{"type":5,"actor":"https://a.example/u","object":"https://a.example/u"}""", false)]
    public void ActorActingOnItself_IsOnlyADeleteOrUpdateOfTheActor(string json, bool matches)
        => Assert.Equal(matches, SignatureVerificationMiddleware.ActorActingOnItself(Encoding.UTF8.GetBytes(json)) is not null);

    [Fact]
    public async Task RemoteActors_KnowOnlyStoredActors()
    {
        var db = TestInbox.NewDb();
        AddCarol(db);
        var actors = new RemoteActors(db, null!, null!, null!, null!, null!, InteractionKit.Options(), NullLogger<RemoteActors>.Instance);

        Assert.True(await actors.IsKnownAsync(Carol));
        Assert.False(await actors.IsKnownAsync(Dave));
    }

    // ---- forwarded activities ----

    private const string Frank = "https://third.example/users/frank";

    [Fact]
    public async Task AForwardedReply_IsStored_OnceTheActorsServerConfirmsIt()
    {
        var db = TestInbox.NewDb();
        var post = AddPost(db, AddUser(db, "alice"));
        var remote = new StubRemoteActors();
        const string noteId = "https://remote.example/notes/1";
        remote.Objects[noteId] = Note(noteId, Carol, PostUri(post), "<p>From the source</p>").ToJsonString();

        // The forwarded copy says something else: what's stored is what Carol's server has.
        var forwarded = Activity("Create", Carol, Note(noteId, Carol, PostUri(post), "<p>Tampered</p>"), id: $"{noteId}/activity");
        var shared = Federation(db, forwarded.GetRawText(), remote);
        shared.HttpContext.SignedBy(Frank);

        Assert.IsType<AcceptedResult>(await shared.SharedInbox(CancellationToken.None));

        var comment = await db.Comments.SingleAsync();
        Assert.Equal(noteId, comment.Uri);
        Assert.Contains("From the source", comment.Content);
        Assert.Contains(noteId, remote.Fetched);
    }

    [Fact]
    public async Task AForwardedReply_ToThePersonalInbox_IsStoredToo()
    {
        var db = TestInbox.NewDb();
        var post = AddPost(db, AddUser(db, "alice"));
        var remote = new StubRemoteActors();
        const string noteId = "https://remote.example/notes/2";
        remote.Objects[noteId] = Note(noteId, Carol, PostUri(post)).ToJsonString();

        var personal = Federation(db, Activity("Create", Carol, Note(noteId, Carol, PostUri(post))).GetRawText(), remote);
        personal.HttpContext.SignedBy(Frank);

        Assert.IsType<AcceptedResult>(await personal.Inbox("alice", CancellationToken.None));
        Assert.Equal(noteId, (await db.Comments.SingleAsync()).Uri);
    }

    [Theory]
    [InlineData("unreachable")]
    [InlineData("someone else's")]
    [InlineData("on another server")]
    public async Task AForwardedReply_ItsServerDoesntConfirm_IsAcceptedButNotStored(string why)
    {
        var db = TestInbox.NewDb();
        var post = AddPost(db, AddUser(db, "alice"));
        var remote = new StubRemoteActors();
        var noteId = why == "on another server" ? "https://other.example/notes/1" : "https://remote.example/notes/1";
        if (why == "someone else's")
        {
            remote.Objects[noteId] = Note(noteId, "https://remote.example/users/eve", PostUri(post)).ToJsonString();
        }

        var shared = Federation(db, Activity("Create", Carol, Note(noteId, Carol, PostUri(post))).GetRawText(), remote);
        shared.HttpContext.SignedBy(Frank);

        // 202, not 401: the sender has nothing to retry, and the reason is logged.
        Assert.IsType<AcceptedResult>(await shared.SharedInbox(CancellationToken.None));
        Assert.Empty(await db.Comments.ToListAsync());
    }

    [Fact]
    public async Task AForwardedDeletion_OfAStoredReply_AppliesOnlyOnceItsServerSaysItsGone()
    {
        var db = TestInbox.NewDb();
        var post = AddPost(db, AddUser(db, "alice"));
        var remote = new StubRemoteActors();
        const string noteId = "https://remote.example/notes/3";
        await CommentsFor(db).HandleAsync(Request(), Activity("Create", Carol, Note(noteId, Carol, PostUri(post))));
        Assert.Single(await db.Comments.ToListAsync());

        var stillThere = Federation(db, Activity("Delete", Carol, noteId).GetRawText(), remote);
        stillThere.HttpContext.SignedBy(Frank);
        Assert.IsType<AcceptedResult>(await stillThere.SharedInbox(CancellationToken.None));
        Assert.Single(await db.Comments.ToListAsync());

        remote.Gone.Add(noteId);
        var gone = Federation(db, Activity("Delete", Carol, new JsonObject { ["id"] = noteId, ["type"] = "Tombstone" }).GetRawText(), remote);
        gone.HttpContext.SignedBy(Frank);
        Assert.IsType<AcceptedResult>(await gone.SharedInbox(CancellationToken.None));
        Assert.Empty(await db.Comments.ToListAsync());
    }

    [Fact]
    public async Task AForwardedLike_IsAppliedAsFetchedByItsId_AndNotOtherwise()
    {
        var db = TestInbox.NewDb();
        var post = AddPost(db, AddUser(db, "alice"));
        var remote = new StubRemoteActors();
        const string likeId = "https://remote.example/likes/1";
        var like = Activity("Like", Carol, PostUri(post), id: likeId);

        var unconfirmed = Federation(db, like.GetRawText(), remote);
        unconfirmed.HttpContext.SignedBy(Frank);
        Assert.IsType<AcceptedResult>(await unconfirmed.SharedInbox(CancellationToken.None));
        Assert.Empty(await db.LikeActivities.ToListAsync());

        remote.Objects[likeId] = like.GetRawText();
        var confirmed = Federation(db, like.GetRawText(), remote);
        confirmed.HttpContext.SignedBy(Frank);
        Assert.IsType<AcceptedResult>(await confirmed.SharedInbox(CancellationToken.None));
        Assert.Equal(Carol, (await db.LikeActivities.SingleAsync()).RemoteActorId);
    }

    [Fact]
    public async Task ForwardedActivities_RebuildACreate_FromTheFetchedObject()
    {
        var remote = new StubRemoteActors();
        const string noteId = "https://remote.example/notes/4";
        var fetched = Note(noteId, Carol, "https://studiofed.example/posts/1");
        fetched["to"] = new JsonArray("https://www.w3.org/ns/activitystreams#Public");
        remote.Objects[noteId] = fetched.ToJsonString();
        var forwarded = new ForwardedActivities(remote, NullLogger<ForwardedActivities>.Instance);

        // The forwarded copy's id is on another server and its audience differs: neither is kept.
        var claimed = Activity("Create", Carol, noteId, id: "https://third.example/activities/9", to: ["https://studiofed.example/users/bob"]);
        using var confirmed = await forwarded.ConfirmAsync(claimed, Frank);

        var root = confirmed!.RootElement;
        Assert.Equal(JsonValueKind.Null, root.GetProperty("id").ValueKind);
        Assert.Equal(Carol, root.GetProperty("actor").GetString());
        Assert.Equal(noteId, root.GetProperty("object").GetProperty("id").GetString());
        Assert.Equal(["https://www.w3.org/ns/activitystreams#Public"], root.GetProperty("to").EnumerateArray().Select(x => x.GetString()));
    }

    [Fact]
    public async Task ForwardedActivities_ConfirmAnAccountDeletion_OnlyWhenTheAccountIsGone()
    {
        var remote = new StubRemoteActors();
        var forwarded = new ForwardedActivities(remote, NullLogger<ForwardedActivities>.Instance);
        var delete = Activity("Delete", Carol, Carol);

        Assert.Null(await forwarded.ConfirmAsync(delete, Frank));

        remote.Gone.Add(Carol);
        using var confirmed = await forwarded.ConfirmAsync(delete, Frank);
        Assert.Equal(Carol, confirmed!.RootElement.GetProperty("object").GetString());
    }

    [Fact]
    public async Task AForwardedActivity_AtTheInstanceActorsInbox_IsConfirmedFirst()
    {
        var db = TestInbox.NewDb();
        var remote = new StubRemoteActors();
        var relay = new RecordingRelayService();
        var follow = Activity("Follow", Carol, "https://studiofed.example/actor", id: "https://remote.example/follows/1");
        var controller = new Studiofed.Web.Controllers.RelayController(relay, new PublicUrls(InteractionKit.Options()), null!, TestInbox.Trust(db),
            forwarded: new ForwardedActivities(remote, NullLogger<ForwardedActivities>.Instance))
        {
            ControllerContext = Context()
        };
        controller.HttpContext.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(follow.GetRawText()));
        controller.HttpContext.SignedBy(Frank);

        Assert.IsType<AcceptedResult>(await controller.RelayInbox(CancellationToken.None));
        Assert.Empty(relay.Processed);

        remote.Objects["https://remote.example/follows/1"] = follow.GetRawText();
        var again = new Studiofed.Web.Controllers.RelayController(relay, new PublicUrls(InteractionKit.Options()), null!, TestInbox.Trust(db),
            forwarded: new ForwardedActivities(remote, NullLogger<ForwardedActivities>.Instance))
        {
            ControllerContext = Context()
        };
        again.HttpContext.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(follow.GetRawText()));
        again.HttpContext.SignedBy(Frank);

        Assert.IsType<AcceptedResult>(await again.RelayInbox(CancellationToken.None));
        Assert.Equal("Follow", JsonElement.Parse(Assert.Single(relay.Processed)).GetProperty("type").GetString());
    }

    // ---- helpers ----

    private static JsonObject Note(string id, string attributedTo, string inReplyTo, string content = "<p>Lovely</p>")
        => new()
        {
            ["id"] = id,
            ["type"] = "Note",
            ["attributedTo"] = attributedTo,
            ["inReplyTo"] = inReplyTo,
            ["content"] = content,
            ["published"] = DateTimeOffset.UtcNow.ToString("O"),
            ["to"] = new JsonArray("https://www.w3.org/ns/activitystreams#Public")
        };

    private static Microsoft.Extensions.Options.IOptions<FederationOptions> Verifying(string? publicBaseUrl = "https://studiofed.example")
        => Microsoft.Extensions.Options.Options.Create(new FederationOptions { VerifyInboundSignatures = true, PublicBaseUrl = publicBaseUrl });

    private static (SignatureVerificationMiddleware Middleware, Func<bool> Called) Middleware()
    {
        var called = false;
        var middleware = new SignatureVerificationMiddleware(
            _ => { called = true; return Task.CompletedTask; },
            NullLogger<SignatureVerificationMiddleware>.Instance,
            new ActivityPubSignatureService(),
            new InMemoryReplayProtectionService());
        return (middleware, () => called);
    }

    private static string Response(HttpContext context)
    {
        context.Response.Body.Position = 0;
        return new StreamReader(context.Response.Body).ReadToEnd();
    }

    // A delivery to alice's inbox as it reaches the app: over http from the proxy, signed the RFC 9421 way.
    private static DefaultHttpContext MessageSigned(
        byte[] body,
        RSA rsa,
        string components = "\"@method\" \"@target-uri\" \"content-digest\"",
        string targetUri = InboxUri,
        long? created = null,
        string? alg = null,
        string extraParameters = "")
    {
        var context = Delivery(body);
        var contentDigest = $"sha-256=:{Convert.ToBase64String(SHA256.HashData(body))}:";
        context.Request.Headers["Content-Digest"] = contentDigest;

        var target = new Uri(targetUri);
        var parameters = $"({components});created={created ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds()};keyid=\"{KeyId}\"{(alg is null ? "" : $";alg=\"{alg}\"")}{extraParameters}";
        var lines = new StringBuilder();
        foreach (var name in components.Split(' ').Select(x => x.Trim('"')))
        {
            var value = name switch
            {
                "@method" => "POST",
                "@target-uri" => targetUri,
                "@authority" => target.Authority,
                "@path" => target.AbsolutePath,
                "content-digest" => contentDigest,
                _ => throw new ArgumentException(name)
            };
            lines.Append(CultureInfo.InvariantCulture, $"\"{name}\": {value}\n");
        }

        lines.Append(CultureInfo.InvariantCulture, $"\"@signature-params\": {parameters}");
        var data = Encoding.UTF8.GetBytes(lines.ToString());
        var signature = alg == "rsa-pss-sha512"
            ? rsa.SignData(data, HashAlgorithmName.SHA512, RSASignaturePadding.Pss)
            : rsa.SignData(data, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

        context.Request.Headers["Signature-Input"] = $"sig1={parameters}";
        context.Request.Headers["Signature"] = $"sig1=:{Convert.ToBase64String(signature)}:";
        return context;
    }

    // The same delivery signed the draft-cavage way, as Mastodon tries first.
    private static DefaultHttpContext DraftSigned(byte[] body, RSA rsa)
    {
        var context = Delivery(body);
        var digest = "SHA-256=" + Convert.ToBase64String(SHA256.HashData(body));
        var date = DateTimeOffset.UtcNow.ToString("R");
        context.Request.Headers["Date"] = date;
        context.Request.Headers["Digest"] = digest;
        var signingString = $"(request-target): post /users/alice/inbox\nhost: studiofed.example\ndate: {date}\ndigest: {digest}";
        var signature = Convert.ToBase64String(rsa.SignData(Encoding.UTF8.GetBytes(signingString), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        context.Request.Headers["Signature"] = $"keyId=\"{KeyId}\",algorithm=\"rsa-sha256\",headers=\"(request-target) host date digest\",signature=\"{signature}\"";
        return context;
    }

    private static DefaultHttpContext Delivery(byte[] body)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Scheme = "http";
        context.Request.Path = "/users/alice/inbox";
        context.Request.Host = new HostString("studiofed.example");
        context.Request.Body = new MemoryStream(body);
        context.Request.Headers["Content-Type"] = "application/activity+json";
        context.Response.Body = new MemoryStream();
        return context;
    }

    /// <summary>Carol, whose key the test holds (or whose key can no longer be fetched, when null).</summary>
    private sealed class KeyedActors(RSA? rsa, bool known = true, bool removedOnLookup = false) : IRemoteActors
    {
        public int KeyLookups { get; private set; }

        public Task<RemoteActor?> GetByKeyIdAsync(string keyId, bool refresh = false, CancellationToken cancellationToken = default)
        {
            KeyLookups++;
            return Task.FromResult<RemoteActor?>(keyId == KeyId && rsa is not null
                ? new RemoteActor { Uri = Carol, PublicKeyId = KeyId, PublicKeyPem = rsa.ExportSubjectPublicKeyInfoPem() }
                : null);
        }

        public Task<bool> IsKnownAsync(string actorUri, CancellationToken cancellationToken = default) => Task.FromResult(known && !(removedOnLookup && KeyLookups > 0));
        public Task<RemoteActor?> ResolveHandleAsync(string username, string domain, CancellationToken cancellationToken = default) => Task.FromResult<RemoteActor?>(null);
        public Task<RemoteActor?> GetAsync(string actorUri, bool refresh = false, CancellationToken cancellationToken = default) => Task.FromResult<RemoteActor?>(null);
        public Task<JsonDocument?> FetchObjectAsync(string uri, CancellationToken cancellationToken = default) => Task.FromResult<JsonDocument?>(null);
    }

    private sealed class RecordingRelayService : IRelayService
    {
        public List<string> Processed { get; } = [];

        public Task ProcessRelayInboxAsync(HttpRequest request, string payloadJson, CancellationToken cancellationToken = default)
        {
            Processed.Add(payloadJson);
            return Task.CompletedTask;
        }

        public object BuildRelayActor(HttpRequest request, string? publicKeyPem) => throw new NotSupportedException();
        public Task<IReadOnlyList<string>> ListRelayInboxesAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<RelaySubscription>> ListSubscriptionsAsync(int limit, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
