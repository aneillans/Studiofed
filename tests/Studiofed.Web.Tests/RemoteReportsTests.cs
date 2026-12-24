using System.Text.Json;
using Studiofed.Web.Controllers;
using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Studiofed.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using static Studiofed.Web.Tests.InteractionKit;

namespace Studiofed.Web.Tests;

public sealed class RemoteReportsTests
{
    private const string Sender = "https://remote.example/actor";

    [Theory]
    [InlineData("shared")]
    [InlineData("alice")]
    [InlineData("instance")]
    public async Task AReport_IsStoredWhicheverInboxItReaches_WithNoOneToReceiveIt(string inbox)
    {
        // Nobody here is called admin, which is the default admin's name.
        var (db, email) = New();
        var alice = AddUser(db, "alice");
        var post = AddPost(db, alice);

        await SendAsync(db, email, Flag([$"{Base}/users/alice", PostUri(post)]), inbox);

        var report = Assert.Single(db.ModerationReports.AsNoTracking());
        Assert.Equal($"{Base}/users/alice", report.TargetActorId);
        Assert.Equal([post.Id], report.TargetPostIds);
        Assert.Equal($"remote:{Sender}", report.ReporterUsername);
        Assert.Equal("Spam", report.Reason);
        Assert.Equal($"Photo: {Base}/photo/{post.Id}", Assert.Single(Assert.Single(email.Reports).Reported));
    }

    [Fact]
    public async Task AReport_OfASuspendedAccount_IsIgnored_ButReachingItsInboxDoesntLoseOneOfSomeoneElse()
    {
        var (db, email) = New();
        var alice = AddUser(db, "alice");
        alice.SuspendedUtc = DateTimeOffset.UtcNow;
        AddUser(db, "bob");
        await db.SaveChangesAsync();

        await SendAsync(db, email, Flag([$"{Base}/users/alice"]), "alice");
        Assert.Empty(db.ModerationReports);

        await SendAsync(db, email, Flag([$"{Base}/users/bob"]), "alice");
        Assert.Equal($"{Base}/users/bob", Assert.Single(db.ModerationReports).TargetActorId);
    }

    [Fact]
    public async Task EveryPostAndCommentOfTheAccount_IsKept_InAnyOrder_WithoutWhatIsGoneOrSomeoneElses()
    {
        var (db, email) = New();
        var (alice, bob) = (AddUser(db, "alice"), AddUser(db, "bob"));
        var (first, second, bobs) = (AddPost(db, alice), AddPost(db, alice), AddPost(db, bob));
        var comment = AddComment(db, bobs, alice);

        await SendAsync(db, email, Flag([PostUri(first), $"{Base}/posts/{Guid.NewGuid()}", comment.Uri, new { id = $"{Base}/users/Alice" }, PostUri(bobs), 5, new { id = PostUri(second) }]));

        var report = Assert.Single(db.ModerationReports.AsNoTracking());
        Assert.Equal($"{Base}/users/alice", report.TargetActorId);
        Assert.Equal(new[] { first.Id, second.Id }.Order(), report.TargetPostIds.Order());
        Assert.Equal([comment.Id], report.TargetCommentIds);
        Assert.Contains($"Comment on: {Base}/photo/{bobs.Id}", Assert.Single(email.Reports).Reported);
    }

    [Fact]
    public async Task ADeletedPost_DoesntLoseTheReportOfItsAccount()
    {
        var (db, email) = New();
        AddUser(db, "alice");

        await SendAsync(db, email, Flag([$"{Base}/users/alice", $"{Base}/posts/{Guid.NewGuid()}"]));

        Assert.Empty(Assert.Single(db.ModerationReports.AsNoTracking()).TargetPostIds);
    }

    [Fact]
    public async Task WithNoAccountNamed_ItsAboutWhoeverPosted()
    {
        var (db, email) = New();
        var (alice, bob) = (AddUser(db, "alice"), AddUser(db, "bob"));
        var (alices, bobs) = (AddPost(db, alice), AddPost(db, bob));

        await SendAsync(db, email, Json(new { id = "https://remote.example/flags/1", type = "Flag", actor = Sender, @object = PostUri(alices) }));
        await SendAsync(db, email, Flag([PostUri(alices), PostUri(bobs)], id: "https://remote.example/flags/2"));

        Assert.Equal(
            [("alice", alices.Id), ("alice", alices.Id), ("bob", bobs.Id)],
            db.ModerationReports.AsNoTracking().AsEnumerable().Select(x => (x.TargetActorId!.Split('/')[^1], x.TargetPostIds.Single())).Order());
        // One email for each that arrived, however many accounts it names.
        Assert.Equal(2, email.Emails);
    }

    [Fact]
    public async Task SomeoneOnAnotherServer_CountsForACommentHere_AndNotOtherwise()
    {
        var (db, email) = New();
        var post = AddPost(db, AddUser(db, "alice"));
        var comment = new Comment { PostId = post.Id, RemoteActorId = Dave, Uri = "https://other.example/notes/1", Content = "Rude" };
        db.Comments.Add(comment);
        await db.SaveChangesAsync();

        await SendAsync(db, email, Flag([Dave]));
        Assert.Empty(db.ModerationReports);

        await SendAsync(db, email, Flag([Dave, comment.Uri], id: "https://remote.example/flags/2"));
        var report = Assert.Single(db.ModerationReports.AsNoTracking());
        Assert.Equal(Dave, report.TargetActorId);
        Assert.Equal([comment.Id], report.TargetCommentIds);
    }

    [Theory]
    [InlineData(PostVisibility.Public, "", true)]
    [InlineData(PostVisibility.Unlisted, "", true)]
    [InlineData(PostVisibility.FollowersOnly, "", false)]
    [InlineData(PostVisibility.FollowersOnly, "pending", false)]
    [InlineData(PostVisibility.FollowersOnly, "elsewhere", false)]
    [InlineData(PostVisibility.FollowersOnly, "follower", true)]
    [InlineData(PostVisibility.FollowersOnly, "mentioned", true)]
    [InlineData(PostVisibility.Private, "follower", false)]
    public async Task APost_IsLeftOff_WhenTheSendersServerCouldntHaveSeenIt(PostVisibility visibility, string reach, bool kept)
    {
        var (db, email) = New();
        var alice = AddUser(db, "alice");
        var post = AddPost(db, alice, visibility);
        if (reach == "mentioned")
        {
            post.Mentions = [new PostMention("carol@remote.example", "@carol@remote.example", Carol, Carol, $"{Carol}/inbox")];
        }
        else if (reach.Length > 0)
        {
            var follower = reach == "elsewhere" ? "https://remote.example.other.example/users/x" : Carol;
            db.FollowRequests.Add(new FollowRequest { LocalUserId = alice.Id, RemoteActorId = follower, RemoteInbox = $"{follower}/inbox", ActivityId = "f", Approved = reach != "pending" });
        }

        await db.SaveChangesAsync();

        await SendAsync(db, email, Flag([$"{Base}/users/alice", PostUri(post)]));

        Assert.Equal(kept ? [post.Id] : [], Assert.Single(db.ModerationReports.AsNoTracking()).TargetPostIds);
    }

    [Fact]
    public async Task OneThatArrivesAgain_IsOneReport_AndSomeoneElsesIdDoesntCount()
    {
        var (db, email) = New();
        AddUser(db, "alice");
        AddUser(db, "bob");

        // An id on another server isn't taken as given, so it doesn't stop its owner's.
        await SendAsync(db, email, Flag([$"{Base}/users/bob"], actor: "https://other.example/actor"));
        await SendAsync(db, email, Flag([$"{Base}/users/alice"]));
        await SendAsync(db, email, Flag([$"{Base}/users/alice"]), "alice");

        Assert.Equal(["alice", "bob"], db.ModerationReports.Select(x => x.TargetActorId!).AsEnumerable().Select(x => x.Split('/')[^1]).Order());
        Assert.Equal(2, email.Reports.Count);
    }

    [Theory]
    [InlineData("reports")]
    [InlineData("suspended")]
    [InlineData("actor")]
    public async Task ABlockedSender_IsIgnored(string block)
    {
        var (db, email) = New();
        AddUser(db, "alice");
        if (block == "actor")
        {
            db.BlockedUsers.Add(new BlockedUser { RemoteActorId = Sender });
        }
        else
        {
            db.BlockedDomains.Add(new BlockedDomain { Domain = "remote.example", Severity = block == "reports" ? DomainBlockSeverity.Noop : DomainBlockSeverity.Suspend, RejectReports = block == "reports" });
        }

        await db.SaveChangesAsync();

        await Reports(db, email).HandleAsync(Request(), JsonSerializer.Deserialize<JsonElement>(Flag([$"{Base}/users/alice"])));

        Assert.Empty(db.ModerationReports);
        Assert.Empty(email.Reports);
    }

    [Fact]
    public async Task TheText_IsCut_AndCanHoldAnything()
    {
        var (db, email) = New();
        AddUser(db, "alice");

        // The limit falls between the halves of the last character.
        await SendAsync(db, email, Flag([$"{Base}/users/alice", "a\0b", $"{Base}/users/a%00"], content: "\0" + new string('x', RemoteReports.MaxReasonLength - 1) + "\U0001F600 more"));
        await SendAsync(db, email, Flag([$"{Base}/users/alice"], id: "https://remote.example/flags/2", content: " "));

        var reasons = db.ModerationReports.AsNoTracking().Select(x => x.Reason).AsEnumerable().OrderByDescending(x => x.Length).ToList();
        Assert.Equal(new string('x', RemoteReports.MaxReasonLength - 1), reasons[0]);
        Assert.StartsWith("Remote moderation report", reasons[1]);
    }

    [Fact]
    public async Task WhenTheStaffCantBeTold_TheReportIsStoredAllTheSame()
    {
        var (db, email) = New();
        AddUser(db, "alice");
        email.Fail = true;

        await SendAsync(db, email, Flag([$"{Base}/users/alice"]));

        Assert.Single(db.ModerationReports);
    }

    [Fact]
    public async Task WhenItsSenderHangsUp_TheStaffAreToldOfWhatWasStored()
    {
        using var gone = new CancellationTokenSource();
        var saved = new AfterSave(gone.Cancel);
        var db = new AppDbContext(TestInbox.NewOptions(saved));
        AddUser(db, "alice");
        saved.On = true;
        var email = new StaffEmail();

        await Reports(db, email).HandleAsync(Request(), JsonSerializer.Deserialize<JsonElement>(Flag([$"{Base}/users/alice"])), gone.Token);

        Assert.True(gone.IsCancellationRequested);
        Assert.Single(email.Reports);
    }

    [Theory]
    [InlineData(PostVisibility.Public, PostVisibility.Public, true)]
    [InlineData(PostVisibility.Unlisted, PostVisibility.Unlisted, true)]
    [InlineData(PostVisibility.FollowersOnly, PostVisibility.Public, false)]
    [InlineData(PostVisibility.Public, PostVisibility.Private, false)]
    public async Task ACommentsText_IsForStaff_OnlyWhenItAndItsPostAreOpen(PostVisibility on, PostVisibility visibility, bool shown)
    {
        var (db, _) = New();
        var alice = AddUser(db, "alice");
        var comment = AddComment(db, AddPost(db, alice, on), alice);
        comment.Visibility = visibility;
        var distant = new RemotePost { Uri = "https://remote.example/notes/9", RemoteActorId = AddCarol(db).Id, Content = "", Visibility = on.IsLinkReadable() ? RemotePostVisibility.Public : RemotePostVisibility.FollowersOnly };
        var there = new Comment { RemotePostId = distant.Id, LocalUserId = alice.Id, Content = "Hello", Uri = $"{Base}/c/9", Visibility = visibility };
        db.AddRange(distant, there);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var (_, comments) = await new PostgresModerationRepository(db).FindReportedAsync([new ModerationReport { TargetCommentIds = [comment.Id, there.Id] }]);

        Assert.Equal(2, comments.Count);
        Assert.All(comments.Values, x => Assert.Equal(shown ? "Hello" : null, PostgresModerationRepository.OpenText(x)));
    }

    [Fact]
    public async Task WhatAReportNames_IsFoundForTheStaff_WhileItsHere()
    {
        var (db, _) = New();
        var alice = AddUser(db, "alice");
        var (post, comment) = (AddPost(db, alice), AddComment(db, AddPost(db, alice), alice));
        var report = new ModerationReport { TargetPostId = post.Id, TargetPostIds = [post.Id, Guid.NewGuid()], TargetCommentIds = [comment.Id, Guid.NewGuid()] };
        db.ModerationReports.Add(report);
        await db.SaveChangesAsync();

        var (posts, comments) = await new PostgresModerationRepository(db).FindReportedAsync([report]);

        Assert.Equal([post.Id], posts);
        Assert.Equal(comment.PostId, Assert.Single(comments).Value.PostId);
        Assert.Equal(2, PostgresModerationRepository.PostsOf(report).Count());
    }

    // ---- helpers ----

    private static (AppDbContext Db, StaffEmail Email) New() => (TestInbox.NewDb(), new StaffEmail());

    private static RemoteReports Reports(AppDbContext db, StaffEmail email)
        => new(db, new PublicUrls(InteractionKit.Options()), email, NullLogger<RemoteReports>.Instance);

    private static string PostUri(ImagePost post) => $"{Base}/posts/{post.Id}";

    private static Comment AddComment(AppDbContext db, ImagePost post, LocalUser author)
    {
        var comment = new Comment { PostId = post.Id, LocalUserId = author.Id, Content = "Hello" };
        comment.Uri = $"{Base}/users/{author.Username}/comments/{comment.Id}";
        db.Comments.Add(comment);
        db.SaveChanges();
        return comment;
    }

    private static string Json(object value) => JsonSerializer.Serialize(value);

    private static string Flag(object[] named, string id = "https://remote.example/flags/1", string actor = Sender, string content = "Spam")
        => Json(new { id, type = "Flag", actor, @object = named, content });

    private static async Task SendAsync(AppDbContext db, StaffEmail email, string body, string inbox = "shared")
    {
        db.ChangeTracker.Clear();
        var actor = JsonSerializer.Deserialize<JsonElement>(body).GetProperty("actor").GetString()!;
        IActionResult result;
        if (inbox == "instance")
        {
            var options = InteractionKit.Options();
            var relays = new RelayService(options, new RelayParticipationStore(db, options), new PostgresRelaySubscriptionRepository(db), new PostgresActivityRepository(db), new StubRemoteActors());
            var controller = new RelayController(relays, new PublicUrls(options), new InstanceActor(db), TestInbox.Trust(db), reports: Reports(db, email)) { ControllerContext = Context() };
            controller.HttpContext.Request.Body = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(body));
            controller.HttpContext.SignedBy(actor);
            result = await controller.RelayInbox(CancellationToken.None);
        }
        else
        {
            FederationController controller = Federation(db, body, reports: Reports(db, email));
            controller.HttpContext.SignedBy(actor);
            result = inbox == "shared" ? await controller.SharedInbox(CancellationToken.None) : await controller.Inbox(inbox, CancellationToken.None);
        }

        Assert.IsType<AcceptedResult>(result);
    }
}

/// <summary>Records the reports the staff are told of.</summary>
internal sealed class StaffEmail : NoEmail, IEmailNotificationService
{
    public List<(ModerationReport Report, IReadOnlyList<string> Reported)> Reports { get; } = [];
    public bool Fail { get; set; }
    public int Emails { get; private set; }

    Task IEmailNotificationService.QueueRemoteModerationReportAsync(string remoteActorId, IReadOnlyList<ReportNotice> reports, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Emails++;
        Reports.AddRange(reports.Select(x => (x.Report, x.Links)));
        return Fail ? throw new InvalidOperationException("No mail.") : Task.CompletedTask;
    }
}

/// <summary>Runs something once a save has gone through.</summary>
internal sealed class AfterSave(Action then) : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
{
    public bool On { get; set; }

    public override ValueTask<int> SavedChangesAsync(Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
    {
        if (On)
        {
            then();
        }

        return ValueTask.FromResult(result);
    }
}
