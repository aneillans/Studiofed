using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Studiofed.Web.Controllers;
using Studiofed.Web.Data;
using Studiofed.Web.Middleware;
using Studiofed.Web.Models;
using Studiofed.Web.Options;
using Studiofed.Web.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

using static Studiofed.Web.Tests.InteractionKit;

namespace Studiofed.Web.Tests;

/// <summary>The fixes from the adversarial review (REVIEW-ISSUES.md), one region per issue.</summary>
public sealed class HardeningTests
{
    // ---- #2 rate limits key on the real client, not a made-up X-Forwarded-For ----

    [Theory]
    // The SPA's nginx (10.42.3.116) passes on Cloudflare's edge, which passes on the visitor.
    [InlineData(true, "37.27.142.228, 162.158.239.75", "37.27.142.228")]
    // Without trusting Cloudflare the edge is the client: never the address a client wrote itself.
    [InlineData(false, "37.27.142.228, 162.158.239.75", "162.158.239.75")]
    // A made-up entry at the front is ignored: the first untrusted hop from the right wins.
    [InlineData(true, "1.2.3.4, 37.27.142.228, 162.158.239.75", "37.27.142.228")]
    [InlineData(false, "10.0.0.1, 37.27.142.228", "37.27.142.228")]
    public async Task ForwardedHeaders_BelieveOnlyTrustedProxies(bool trustCloudflare, string forwardedFor, string client)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse("10.42.3.116");
        context.Request.Headers["X-Forwarded-For"] = forwardedFor;
        var middleware = new ForwardedHeadersMiddleware(
            _ => Task.CompletedTask,
            NullLoggerFactory.Instance,
            Microsoft.Extensions.Options.Options.Create(ClientNetwork.ForwardedHeaders(new NetworkOptions { TrustCloudflare = trustCloudflare })));

        await middleware.Invoke(context);

        Assert.Equal(client, ClientNetwork.Address(context));
    }

    [Theory]
    [InlineData("10.42.3.116", "https")]
    [InlineData("37.27.142.228", "http")]
    public async Task ForwardedScheme_IsBelievedFromTrustedProxiesOnly(string from, string scheme)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse(from);
        context.Request.Scheme = "http";
        // Two proxies added themselves to one header, and only the first knows the scheme.
        context.Request.Headers["X-Forwarded-For"] = "203.0.113.9, 10.0.0.7";
        context.Request.Headers["X-Forwarded-Proto"] = "https";
        var middleware = new ForwardedHeadersMiddleware(
            _ => Task.CompletedTask,
            NullLoggerFactory.Instance,
            Microsoft.Extensions.Options.Options.Create(ClientNetwork.ForwardedHeaders(new NetworkOptions())));

        await middleware.Invoke(context);

        Assert.Equal(scheme, context.Request.Scheme);
    }

    [Fact]
    public void RateLimitAddress_GroupsAnIPv6Client_ByItsSlash64()
    {
        var a = new DefaultHttpContext();
        a.Connection.RemoteIpAddress = IPAddress.Parse("2001:4860:1:2:aaaa:bbbb:cccc:dddd");
        var b = new DefaultHttpContext();
        b.Connection.RemoteIpAddress = IPAddress.Parse("2001:4860:1:2::1");

        Assert.Equal(ClientNetwork.Address(a), ClientNetwork.Address(b));
        Assert.Equal("2001:4860:1:2::", ClientNetwork.Address(a));
    }

    // ---- #4 a signature must cover Date ----

    [Fact]
    public void VerifySignedHeaders_RefusesASignatureWithoutTheDate()
    {
        using var rsa = RSA.Create(2048);
        var service = new ActivityPubSignatureService();
        var headers = new Dictionary<string, string>
        {
            ["host"] = "studiofed.example",
            ["date"] = DateTimeOffset.UtcNow.ToString("R"),
            ["digest"] = service.CalculateDigest("{}")
        };

        var withoutDate = Sign(rsa, "(request-target) host digest", $"(request-target): post /users/alice/inbox\nhost: {headers["host"]}\ndigest: {headers["digest"]}");
        var withDate = Sign(rsa, "(request-target) host date digest", $"(request-target): post /users/alice/inbox\nhost: {headers["host"]}\ndate: {headers["date"]}\ndigest: {headers["digest"]}");

        Assert.False(service.VerifySignedHeaders(rsa.ExportSubjectPublicKeyInfoPem(), "POST", "/users/alice/inbox", n => headers.GetValueOrDefault(n), withoutDate));
        Assert.True(service.VerifySignedHeaders(rsa.ExportSubjectPublicKeyInfoPem(), "POST", "/users/alice/inbox", n => headers.GetValueOrDefault(n), withDate));
    }

    // ---- #5 and #13 the signature middleware ----

    [Theory]
    [InlineData("/users/alice/inbox", true)]
    [InlineData("/users/alice/inbox/", true)]
    [InlineData("/USERS/alice/INBOX", true)]
    [InlineData("/users/inbox", true)]
    [InlineData("/f/inbox", true)]
    [InlineData("/actor/inbox", true)]
    [InlineData("/api/inbox-settings", false)]
    [InlineData("/api/users/alice/inbox", false)]
    [InlineData("/users/alice/outbox", false)]
    public void InboxPaths_AreMatchedExactly(string path, bool inbox)
        => Assert.Equal(inbox, SignatureVerificationMiddleware.IsInboxPath(path));

    [Fact]
    public void DigestMatches_TheBodysBytes_InAnyCase()
    {
        var body = Encoding.UTF8.GetBytes("""{"type":"Like"}""");
        var digest = Convert.ToBase64String(SHA256.HashData(body));

        Assert.True(SignatureVerificationMiddleware.DigestMatches($"SHA-256={digest}", body));
        Assert.True(SignatureVerificationMiddleware.DigestMatches($"sha-256={digest}", body));
        Assert.True(SignatureVerificationMiddleware.DigestMatches($"SHA-512=abc, SHA-256={digest}", body));
        Assert.False(SignatureVerificationMiddleware.DigestMatches($"SHA-512={digest}", body));
        Assert.False(SignatureVerificationMiddleware.DigestMatches($"SHA-256={digest}", [.. body, (byte)' ']));
    }

    [Fact]
    public async Task Middleware_RefusesAnOversizedDelivery_WithoutReadingIt()
    {
        var replay = new RecordingReplay();
        var (middleware, called) = Middleware(replay);
        var context = InboxRequest(new UnreadableStream(), DateTimeOffset.UtcNow);
        context.Request.ContentLength = SignatureVerificationMiddleware.MaxBodyBytes + 1;

        await middleware.InvokeAsync(context, new StubRemoteActors(), Verifying());

        Assert.Equal(413, context.Response.StatusCode);
        Assert.False(called());
        Assert.Empty(replay.Keys);
    }

    [Fact]
    public async Task Middleware_RefusesABodyLongerThanTheCap_EvenWithoutAContentLength()
    {
        var (middleware, called) = Middleware(new RecordingReplay());
        var context = InboxRequest(new MemoryStream(new byte[SignatureVerificationMiddleware.MaxBodyBytes + 1]), DateTimeOffset.UtcNow);

        await middleware.InvokeAsync(context, new StubRemoteActors(), Verifying());

        Assert.Equal(413, context.Response.StatusCode);
        Assert.False(called());
    }

    [Fact]
    public async Task Middleware_RefusesAMissingSignature_BeforeReadingTheBody()
    {
        var (middleware, called) = Middleware(new RecordingReplay());
        var context = InboxRequest(new UnreadableStream(), DateTimeOffset.UtcNow);
        context.Request.Headers.Remove("Signature");

        await middleware.InvokeAsync(context, new StubRemoteActors(), Verifying());

        Assert.Equal(401, context.Response.StatusCode);
        Assert.False(called());
    }

    [Fact]
    public async Task Middleware_RecordsOnlyVerifiedDeliveries_UntilTheirDateLeavesTheWindow()
    {
        using var rsa = RSA.Create(2048);
        var actors = new KeyedActors(rsa.ExportSubjectPublicKeyInfoPem());
        var replay = new RecordingReplay();
        var (middleware, called) = Middleware(replay);
        var date = DateTimeOffset.UtcNow.AddMinutes(4);
        var body = Encoding.UTF8.GetBytes("""{"type":"Like"}""");

        // A bad signature isn't recorded, so its sender can retry the same request once its key is fetched.
        var forged = InboxRequest(new MemoryStream(body), date);
        await middleware.InvokeAsync(forged, actors, Verifying());
        Assert.Equal(401, forged.Response.StatusCode);
        Assert.Empty(replay.Keys);

        var signed = InboxRequest(new MemoryStream(body), date, rsa);
        var db = TestInbox.NewDb();
        db.ServerFailures.AddRange(new ServerFailure { Host = "remote.example", Days = 9 }, new ServerFailure { Host = "other.example", Days = 9 });
        await db.SaveChangesAsync();
        await middleware.InvokeAsync(signed, actors, Verifying(), db);
        // Its server works again. The other is only named by it.
        Assert.Equal("other.example", Assert.Single(db.ServerFailures).Host);

        Assert.True(called());
        Assert.Equal(KeyedActors.Actor, signed.Items[SignatureVerificationMiddleware.SignedActorKey]);
        // Dated four minutes ahead, it stays acceptable for nine more: the record has to outlast that.
        var expiry = Assert.Single(replay.Keys).Value;
        Assert.True(expiry >= date + TimeSpan.FromMinutes(5), $"recorded until {expiry}, but the date {date} is accepted until {date + TimeSpan.FromMinutes(5)}");

        var replayed = InboxRequest(new MemoryStream(body), date, rsa);
        await middleware.InvokeAsync(replayed, actors, Verifying());
        Assert.Equal(401, replayed.Response.StatusCode);
    }

    [Fact]
    public async Task InMemoryReplayProtection_RefusesASecondUse_AndForgetsExpiredKeys()
    {
        var replay = new InMemoryReplayProtectionService();

        Assert.True(await replay.TryRegisterAsync("a", DateTimeOffset.UtcNow.AddMinutes(1)));
        Assert.False(await replay.TryRegisterAsync("a", DateTimeOffset.UtcNow.AddMinutes(1)));
        Assert.False(await replay.TryRegisterAsync("b", DateTimeOffset.UtcNow.AddMinutes(-1)));
    }

    // ---- #6 only an accepted relay forwards ----

    [Fact]
    public async Task InboxTrust_DoesNotTreatAnUnapprovedRelayAsARelay()
    {
        var db = TestInbox.NewDb();
        db.RelaySubscriptions.Add(new RelaySubscription { RelayActorId = "https://relay.example/actor", RelayInbox = "https://relay.example/inbox", Approved = false });
        await db.SaveChangesAsync();
        var context = new DefaultHttpContext();
        context.SignedBy("https://relay.example/actor");
        var activity = JsonDocument.Parse("""{"type":"Create","actor":"https://remote.example/users/carol"}""").RootElement;

        // Not a relay: what it sends counts as forwarded, applied only once the actor's server confirms it.
        Assert.Equal(InboxSender.Forwarded, await TestInbox.Trust(db).ClassifyAsync(context, activity));
    }

    // ---- #7 uploads must be web images ----

    [Fact]
    public async Task Upload_RefusesAFileThatIsntAnImage_WhateverItClaims()
    {
        var posting = new RecordingPosting();
        var controller = ImagesController(posting, new FakeImageProcessor { Undecodable = true });

        var result = await controller.Upload("caption", File("malware.png"), null, null, null, null, null, null, null, null, null, null, null, CancellationToken.None);

        var problem = Assert.IsType<ObjectResult>(result);
        Assert.Contains("isn't a JPEG", Assert.IsType<ValidationProblemDetails>(problem.Value).Detail);
        Assert.Equal(0, posting.Calls);
    }

    [Theory]
    [InlineData("image/jxl")]
    [InlineData("image/svg+xml")]
    [InlineData("application/octet-stream")]
    public async Task Upload_RefusesImagesBrowsersCantShow(string format)
    {
        var posting = new RecordingPosting();
        var controller = ImagesController(posting, new FakeImageProcessor { ContentType = format });

        var result = await controller.Upload("caption", File("p.png"), null, null, null, null, null, null, null, null, null, null, null, CancellationToken.None);

        Assert.Contains("isn't a JPEG", Assert.IsType<ValidationProblemDetails>(Assert.IsType<ObjectResult>(result).Value).Detail);
        Assert.Equal(0, posting.Calls);
    }

    [Theory]
    [InlineData("image/heic")]
    [InlineData("image/tiff")]
    public async Task Upload_ConvertsHeicAndTiff_ToJpeg(string format)
    {
        var posting = new RecordingPosting();
        var controller = ImagesController(posting, new FakeImageProcessor { ContentType = format, Converted = "jpeg"u8.ToArray() });

        Assert.IsType<CreatedAtActionResult>(await controller.Upload("caption", File("IMG_0001.HEIC"), null, null, null, null, null, null, null, null, null, null, null, CancellationToken.None));

        var media = Assert.Single(posting.Media);
        Assert.Equal("image/jpeg", media.ContentType);
        Assert.Equal("image/jpeg", media.File.ContentType);
        Assert.Equal("IMG_0001.jpg", media.File.FileName);
        using var stored = new MemoryStream();
        await media.File.CopyToAsync(stored);
        Assert.Equal("jpeg"u8.ToArray(), stored.ToArray());
    }

    [Fact]
    public async Task Upload_RefusesAHeicThatCantBeConverted()
    {
        var posting = new RecordingPosting();
        var controller = ImagesController(posting, new FakeImageProcessor { ContentType = "image/heic", Converted = null });

        var result = await controller.Upload("caption", File("p.heic"), null, null, null, null, null, null, null, null, null, null, null, CancellationToken.None);

        Assert.Contains("couldn't be converted", Assert.IsType<ValidationProblemDetails>(Assert.IsType<ObjectResult>(result).Value).Detail);
        Assert.Equal(0, posting.Calls);
    }

    [Fact]
    public async Task Upload_ChecksTheSizeLimit_AgainstTheConvertedJpeg()
    {
        // The HEIC is within the 100 byte limit; the JPEG made from it isn't.
        var posting = new RecordingPosting();
        var controller = ImagesController(posting, new FakeImageProcessor { ContentType = "image/heic", Converted = new byte[101] });

        var result = await controller.Upload("caption", File("p.heic"), null, null, null, null, null, null, null, null, null, null, null, CancellationToken.None);

        Assert.Contains("once converted to JPEG", Assert.IsType<ValidationProblemDetails>(Assert.IsType<ObjectResult>(result).Value).Detail);
        Assert.Equal(0, posting.Calls);
    }

    [Fact]
    public async Task Upload_ConvertsARealHeic_WithLibvips()
    {
        var posting = new RecordingPosting();
        var heic = HeicSample.Bytes;
        var controller = ImagesController(posting, new VipsImageProcessor(NullLogger<VipsImageProcessor>.Instance), maxFileBytes: 1_000_000);
        var file = new FormFile(new MemoryStream(heic), 0, heic.Length, "file", "IMG_0001.HEIC") { Headers = new HeaderDictionary(), ContentType = "image/heic" };

        Assert.IsType<CreatedAtActionResult>(await controller.Upload("caption", file, null, null, null, null, null, null, null, null, null, null, null, CancellationToken.None));

        var media = Assert.Single(posting.Media);
        Assert.Equal("image/jpeg", media.ContentType);
        await using var stored = media.File.OpenReadStream();
        Assert.Equal("image/jpeg", new VipsImageProcessor(NullLogger<VipsImageProcessor>.Instance).DetectContentType(stored));
    }

    [Fact]
    public async Task Upload_PassesOnTheDetectedFormat_NotTheClaimedOne()
    {
        var posting = new RecordingPosting();
        var controller = ImagesController(posting, new FakeImageProcessor { ContentType = "image/jpeg" });

        Assert.IsType<CreatedAtActionResult>(await controller.Upload("caption", File("p.png"), null, null, null, null, null, null, null, null, null, null, null, CancellationToken.None));
        Assert.Equal("image/jpeg", Assert.Single(posting.Media).ContentType);
    }

    // ---- #8 password reset emails ----

    [Fact]
    public async Task PasswordReset_SendsOneEmailPerCooldown()
    {
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        db.LocalUsers.Add(new LocalUser { Username = "alice", Email = "alice@example.com", PasswordHash = Passwords.Hash("correct horse battery") });
        await db.SaveChangesAsync();
        var email = new CountingEmail();
        var auth = new AuthService(db, new PostgresUserRepository(db), Microsoft.Extensions.Options.Options.Create(new AuthOptions()), email, NullLogger<AuthService>.Instance);

        for (var i = 0; i < 5; i++)
        {
            await auth.RequestPasswordResetAsync("alice");
        }

        Assert.Equal(1, email.Resets);
        Assert.Single(db.PasswordResetTokens);

        (await db.PasswordResetTokens.SingleAsync()).CreatedUtc -= AuthService.PasswordResetCooldown;
        await db.SaveChangesAsync();
        await auth.RequestPasswordResetAsync("alice");
        Assert.Equal(2, email.Resets);
    }

    [Fact]
    public async Task Login_ForAnUnknownAccount_StillFails()
    {
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        db.LocalUsers.Add(new LocalUser { Username = "nopassword" });
        await db.SaveChangesAsync();
        var auth = new AuthService(db, new PostgresUserRepository(db), Microsoft.Extensions.Options.Options.Create(new AuthOptions()), new CountingEmail(), NullLogger<AuthService>.Instance);

        Assert.False((await auth.LoginAsync("nobody", "anything at all")).Success);
        // An account without a password is checked against the stand-in hash, which nothing matches.
        Assert.False((await auth.LoginAsync("nopassword", "anything at all")).Success);
        Assert.False((await auth.LoginAsync("nopassword", "")).Success);
    }

    // ---- #9 and #10 collections ----

    [Fact]
    public async Task Followers_CountsEveryFollower_AndPagesInTheDatabase()
    {
        var db = TestInbox.NewDb();
        var alice = AddUser(db, "alice");
        for (var i = 0; i < 205; i++)
        {
            db.FollowRequests.Add(new FollowRequest
            {
                LocalUserId = alice.Id,
                RemoteActorId = $"https://remote.example/users/f{i:D3}",
                RemoteInbox = "https://remote.example/inbox",
                ActivityId = $"follow:{i}",
                Approved = true,
                ApprovedUtc = DateTimeOffset.UtcNow.AddMinutes(-i)
            });
        }

        await db.SaveChangesAsync();
        var controller = Federation(db);

        var collection = Body(await controller.Followers("alice"));
        Assert.Equal(205, collection.GetProperty("totalItems").GetInt32());

        var second = Body(await controller.Followers("alice", limit: 200, page: 2));
        Assert.Equal(["https://remote.example/users/f200", "https://remote.example/users/f201", "https://remote.example/users/f202", "https://remote.example/users/f203", "https://remote.example/users/f204"],
            second.GetProperty("orderedItems").EnumerateArray().Select(x => x.GetString()));
        Assert.False(second.TryGetProperty("next", out var next) && next.ValueKind != JsonValueKind.Null);

        // A page far past the end is cheap and empty, not an overflow.
        var far = Body(await controller.Followers("alice", limit: 200, page: int.MaxValue));
        Assert.Empty(far.GetProperty("orderedItems").EnumerateArray());
    }

    [Fact]
    public async Task Followers_OfNobody_IsNotFound()
        => Assert.IsType<NotFoundResult>(await Federation(TestInbox.NewDb()).Followers("nobody"));

    [Fact]
    public async Task Following_PagesAcrossLocalAndRemoteFollows()
    {
        var db = TestInbox.NewDb();
        var alice = AddUser(db, "alice");
        foreach (var name in new[] { "bob", "dan" })
        {
            var followed = AddUser(db, name);
            db.FollowRequests.Add(new FollowRequest { LocalUserId = followed.Id, FollowerUserId = alice.Id, RemoteActorId = $"{Base}/users/alice", ActivityId = $"follow:{name}", Approved = true, ApprovedUtc = DateTimeOffset.UtcNow.AddMinutes(name == "bob" ? -10 : -9) });
        }

        var carol = AddCarol(db);
        db.RemoteFollows.Add(new RemoteFollow { LocalUserId = alice.Id, RemoteActorId = carol.Id, FollowActivityId = "f1", State = RemoteFollowState.Accepted, AcceptedUtc = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();
        var follows = FollowsFor(db);

        Assert.Equal([$"{Base}/users/bob", $"{Base}/users/dan"], await follows.ListFollowingActorIdsAsync(Request(), alice.Id, 2, 0));
        Assert.Equal([Carol], await follows.ListFollowingActorIdsAsync(Request(), alice.Id, 2, 2));
        Assert.Equal([$"{Base}/users/dan", Carol], await follows.ListFollowingActorIdsAsync(Request(), alice.Id, 2, 1));
        Assert.Empty(await follows.ListFollowingActorIdsAsync(Request(), alice.Id, 2, 4));
    }

    // ---- #11 addresses that carry a private IPv4 inside IPv6 ----

    [Theory]
    [InlineData("64:ff9b::a9fe:a9fe", false)]      // NAT64 to 169.254.169.254
    [InlineData("64:ff9b::a00:1", false)]          // NAT64 to 10.0.0.1
    [InlineData("64:ff9b::808:808", true)]         // NAT64 to 8.8.8.8
    [InlineData("64:ff9b:1::a00:1", false)]        // local-use NAT64 to 10.0.0.1
    [InlineData("2002:a00:1::1", false)]           // 6to4 from 10.0.0.1
    [InlineData("2002:808:808::1", true)]          // 6to4 from 8.8.8.8
    [InlineData("::a00:1", false)]                 // IPv4-compatible 10.0.0.1
    [InlineData("::ffff:127.0.0.1", false)]
    [InlineData("2001:0:4136:e378::1", false)]     // Teredo
    [InlineData("2001:db8::1", false)]
    [InlineData("192.0.2.10", false)]
    [InlineData("198.51.100.10", false)]
    [InlineData("203.0.113.10", false)]
    [InlineData("192.0.0.8", false)]
    [InlineData("2606:4700::1", true)]
    [InlineData("::1", false)]
    [InlineData("::", false)]
    public void FederationNetwork_JudgesEmbeddedAddressesByTheirIPv4(string address, bool isPublic)
        => Assert.Equal(isPublic, FederationNetwork.IsPublic(IPAddress.Parse(address)));

    // ---- #12 the per-account inbox ----

    [Fact]
    public async Task Inbox_ForAnAccountThatIsntHere_IsNotFound_AndDoesNothing()
    {
        var db = TestInbox.NewDb();
        var controller = Federation(db, """{"type":"Like","actor":"https://remote.example/users/carol","object":"https://studiofed.example/posts/x"}""");

        Assert.IsType<NotFoundResult>(await controller.Inbox("nobody", CancellationToken.None));
        Assert.Empty(db.FederatedActivities);
    }

    [Fact]
    public async Task Inbox_ForADeletedAccount_IsGone()
    {
        var db = TestInbox.NewDb();
        var gone = AddUser(db, "gone");
        gone.DeletedUtc = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();

        var result = Assert.IsType<StatusCodeResult>(await Federation(db, "{}").Inbox("gone", CancellationToken.None));
        Assert.Equal(410, result.StatusCode);
    }

    // ---- helpers ----

    private static JsonElement Body(IActionResult result)
        => JsonSerializer.SerializeToElement(Assert.IsType<JsonResult>(result).Value);

    private static string Sign(RSA rsa, string headers, string signingString)
    {
        var signature = Convert.ToBase64String(rsa.SignData(Encoding.UTF8.GetBytes(signingString), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        return $"keyId=\"{KeyedActors.KeyId}\",algorithm=\"rsa-sha256\",headers=\"{headers}\",signature=\"{signature}\"";
    }

    private static Microsoft.Extensions.Options.IOptions<FederationOptions> Verifying()
        => Microsoft.Extensions.Options.Options.Create(new FederationOptions { VerifyInboundSignatures = true });

    private static (SignatureVerificationMiddleware Middleware, Func<bool> Called) Middleware(IReplayProtectionService replay)
    {
        var called = false;
        var middleware = new SignatureVerificationMiddleware(
            _ => { called = true; return Task.CompletedTask; },
            NullLogger<SignatureVerificationMiddleware>.Instance,
            new ActivityPubSignatureService(),
            replay);
        return (middleware, () => called);
    }

    // A delivery to alice's inbox. Signed with rsa when given; otherwise with a key nobody holds.
    private static DefaultHttpContext InboxRequest(Stream body, DateTimeOffset date, RSA? rsa = null)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Path = "/users/alice/inbox";
        context.Request.Host = new HostString("studiofed.example");
        context.Request.Body = body;
        context.Response.Body = new MemoryStream();

        var bytes = body is MemoryStream memory ? memory.ToArray() : [];
        var digest = "SHA-256=" + Convert.ToBase64String(SHA256.HashData(bytes));
        var dateText = date.ToString("R");
        context.Request.Headers["Date"] = dateText;
        context.Request.Headers["Digest"] = digest;
        using var signer = rsa is null ? RSA.Create(2048) : null;
        context.Request.Headers["Signature"] = Sign(rsa ?? signer!, "(request-target) host date digest",
            $"(request-target): post /users/alice/inbox\nhost: studiofed.example\ndate: {dateText}\ndigest: {digest}");
        return context;
    }

    private static ApiImagesController ImagesController(RecordingPosting posting, IImageProcessor processor, long maxFileBytes = 100)
        => new(null!, posting, new FakeLikes(), null!, new FixedViewer(new AuthUser(Guid.NewGuid(), "alice", null, UserRole.User, null)), new NoFollows(),
            Microsoft.Extensions.Options.Options.Create(new PostOptions { MaxImagesPerPost = 3, MaxFileBytes = maxFileBytes }), new NoBoosts(), new SubmissionKeys(TestInbox.NewDb()), processor)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

    private static IFormFile File(string name)
        => new FormFile(new MemoryStream(new byte[10]), 0, 10, "file", name) { Headers = new HeaderDictionary(), ContentType = "image/png" };

    private sealed class RecordingReplay : IReplayProtectionService
    {
        public Dictionary<string, DateTimeOffset> Keys { get; } = [];

        public Task<bool> TryRegisterAsync(string key, DateTimeOffset expiresAtUtc, CancellationToken cancellationToken = default)
            => Task.FromResult(Keys.TryAdd(key, expiresAtUtc));
    }

    /// <summary>One remote actor whose key the test holds.</summary>
    private sealed class KeyedActors(string publicKeyPem) : IRemoteActors
    {
        public const string Actor = "https://remote.example/users/carol";
        public const string KeyId = Actor + "#main-key";

        public Task<RemoteActor?> GetByKeyIdAsync(string keyId, bool refresh = false, CancellationToken cancellationToken = default)
            => Task.FromResult<RemoteActor?>(keyId == KeyId ? new RemoteActor { Uri = Actor, Inbox = $"{Actor}/inbox", SharedInbox = "https://other.example/inbox", PublicKeyId = KeyId, PublicKeyPem = publicKeyPem } : null);

        public Task<RemoteActor?> ResolveHandleAsync(string username, string domain, CancellationToken cancellationToken = default) => Task.FromResult<RemoteActor?>(null);
        public Task<RemoteActor?> GetAsync(string actorUri, bool refresh = false, CancellationToken cancellationToken = default) => Task.FromResult<RemoteActor?>(null);
        public Task<JsonDocument?> FetchObjectAsync(string uri, CancellationToken cancellationToken = default) => Task.FromResult<JsonDocument?>(null);
    }

    /// <summary>A body that fails the test if anything reads it.</summary>
    private sealed class UnreadableStream : MemoryStream
    {
        public override int Read(byte[] buffer, int offset, int count) => throw new InvalidOperationException("The body was read.");
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => throw new InvalidOperationException("The body was read.");
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => throw new InvalidOperationException("The body was read.");
    }

    private sealed class RecordingPosting : IImagePostingService
    {
        public int Calls { get; private set; }
        public IReadOnlyList<NewMedia> Media { get; private set; } = [];

        public Task<ImagePost> CreatePostAsync(HttpRequest request, string username, string caption, IReadOnlyList<NewMedia> media, PostVisibility visibility = PostVisibility.Public, IReadOnlyList<string>? tags = null, PostSensitivity? sensitivity = null, PhotoLicense? license = null, Action<Guid>? saving = null, CancellationToken cancellationToken = default)
        {
            Calls++;
            Media = media;
            return Task.FromResult(new ImagePost());
        }

        public Task<ImagePost?> UpdatePostAsync(HttpRequest request, ImagePost post, PostEdits edits, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeletePostAsync(HttpRequest request, ImagePost post, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class FixedViewer(AuthUser viewer) : IAuthService
    {
        public Task<AuthUser?> GetUserFromBearerTokenAsync(string? authorizationHeader, CancellationToken cancellationToken = default) => Task.FromResult<AuthUser?>(viewer);
        public Task<AuthResult> LoginAsync(string usernameOrEmail, string password, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<string?> RequestPasswordResetAsync(string usernameOrEmail, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> ResetPasswordAsync(string resetToken, string newPassword, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> SetPasswordAsync(Guid userId, string newPassword, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class CountingEmail : IEmailNotificationService
    {
        public int Resets { get; private set; }

        public Task QueuePasswordResetAsync(LocalUser user, string resetToken, DateTimeOffset expiresUtc, CancellationToken cancellationToken = default)
        {
            Resets++;
            return Task.CompletedTask;
        }

        public Task QueueEmailConfirmationAsync(string email, string username, string confirmLink, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task QueueEmailChangeAsync(string newEmail, string username, string confirmLink, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task QueueEmailChangeNoticeAsync(string currentEmail, string username, string newEmail, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task QueueSignUpForReviewAsync(SignUp signUp, bool answered, string reviewLink, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task QueueSignUpApprovedAsync(string email, string username, string signInLink, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task QueueSignUpRejectedAsync(string email, string username, string? message, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task QueueSignUpQuestionAsync(string email, string username, string message, string replyLink, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task QueuePolicyChangeAsync(string email, string username, string title, DateOnly? effectiveDate, string? changelog, string pageLink, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task QueueRemoteModerationReportAsync(string remoteActorId, IReadOnlyList<ReportNotice> reports, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
