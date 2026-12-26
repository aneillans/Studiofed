using System.Text.Json;
using System.Text.Json.Nodes;
using Studiofed.Web.Controllers;
using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Studiofed.Web.Options;
using Studiofed.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using static Studiofed.Web.Tests.InteractionKit;

namespace Studiofed.Web.Tests;

public sealed class CommentsTests
{
    private const string Public = "https://www.w3.org/ns/activitystreams#Public";

    // ---- local users commenting ----

    [Fact]
    public async Task Comment_OnAPublicPostHere_IsStored_AndSentToTheCommentersRemoteFollowers()
    {
        var (db, comments) = New();
        var alice = AddUser(db, "alice");
        var bob = AddUser(db, "bob");
        var post = await FindPost(db, AddPost(db, alice));
        AddRemoteFollower(db, bob, Carol);
        AddRemoteFollower(db, bob, Dave, approved: false);
        db.FollowRequests.Add(new FollowRequest { LocalUserId = bob.Id, FollowerUserId = alice.Id, RemoteActorId = $"{Base}/users/alice", ActivityId = "lf", Approved = true });
        await db.SaveChangesAsync();

        var view = await comments.AddAsync(Request(), Viewer(bob), post, "  Lovely light  ");

        var stored = await db.Comments.SingleAsync();
        Assert.Equal("Lovely light", stored.Content);
        Assert.Equal($"{Base}/users/bob/comments/{stored.Id}", stored.Uri);
        Assert.Equal((post.Id, bob.Id), (stored.PostId!.Value, stored.LocalUserId!.Value));
        Assert.Equal(new AccountSummary(false, "@bob@studiofed.example", "bob", "bob", null, "/@bob"), view.Author);

        var sent = await db.FederatedActivities.SingleAsync();
        Assert.Equal(("Create", "bob", $"{Carol}/inbox"), (sent.Type, sent.Username, sent.DestinationInbox));
        var create = JsonDocument.Parse(sent.PayloadJson).RootElement;
        Assert.Equal($"{stored.Uri}#create", create.GetProperty("id").GetString());
        var note = create.GetProperty("object");
        Assert.Equal("Note", note.GetProperty("type").GetString());
        Assert.Equal(stored.Uri, note.GetProperty("id").GetString());
        Assert.Equal($"{Base}/users/bob", note.GetProperty("attributedTo").GetString());
        Assert.Equal(PostUri(post), note.GetProperty("inReplyTo").GetString());
        Assert.Equal("<p>Lovely light</p>", note.GetProperty("content").GetString());
        Assert.Equal($"{Base}/photo/{post.Id}", note.GetProperty("url").GetString());
        Assert.Equal([Public], Strings(note, "to"));
        Assert.Equal([$"{Base}/users/bob/followers", $"{Base}/users/alice"], Strings(note, "cc"));
        var mention = Assert.Single(note.GetProperty("tag").EnumerateArray());
        Assert.Equal(("Mention", $"{Base}/users/alice", "@alice@studiofed.example"), (mention.GetProperty("type").GetString(), mention.GetProperty("href").GetString(), mention.GetProperty("name").GetString()));
    }

    [Fact]
    public async Task Comment_WithAContentWarning_SendsItAsSummary_AndShowsIt()
    {
        var (db, comments) = New();
        var alice = AddUser(db, "alice");
        var bob = AddUser(db, "bob");
        var post = await FindPost(db, AddPost(db, alice));
        AddRemoteFollower(db, bob, Carol);
        await db.SaveChangesAsync();

        var view = await comments.AddAsync(Request(), Viewer(bob), post, "Spoilers ahead", "  Film ending  ");
        var plain = await comments.AddAsync(Request(), Viewer(bob), post, "No warning", "   ");

        Assert.Equal("Film ending", view.ContentWarning);
        Assert.Null(plain.ContentWarning);
        Assert.Equal("Film ending", (await db.Comments.SingleAsync(x => x.Id == view.Id)).ContentWarning);
        var notes = (await db.FederatedActivities.ToListAsync())
            .Select(a => JsonDocument.Parse(a.PayloadJson).RootElement.GetProperty("object"))
            .ToDictionary(n => n.GetProperty("id").GetString()!);
        var warned = notes.Values.Single(n => n.GetProperty("content").GetString() == "<p>Spoilers ahead</p>");
        Assert.Equal("Film ending", warned.GetProperty("summary").GetString());
        Assert.True(warned.GetProperty("sensitive").GetBoolean());
        var bare = notes.Values.Single(n => n.GetProperty("content").GetString() == "<p>No warning</p>");
        Assert.Equal(JsonValueKind.Null, bare.GetProperty("summary").ValueKind);
        Assert.False(bare.GetProperty("sensitive").GetBoolean());
    }

    [Fact]
    public async Task Comment_OnYourOwnPost_MentionsNobody()
    {
        var (db, comments) = New();
        var alice = AddUser(db, "alice");
        AddRemoteFollower(db, alice, Carol);
        var post = await FindPost(db, AddPost(db, alice, PostVisibility.Unlisted));

        await comments.AddAsync(Request(), Viewer(alice), post, "Shot on film");

        var note = JsonDocument.Parse((await db.FederatedActivities.SingleAsync()).PayloadJson).RootElement.GetProperty("object");
        Assert.Equal([$"{Base}/users/alice/followers"], Strings(note, "to"));
        Assert.Equal([Public], Strings(note, "cc"));
        Assert.Empty(note.GetProperty("tag").EnumerateArray());
    }

    [Fact]
    public async Task Comment_MentioningPeople_TagsLinksAndReachesThem_AndSoDoesItsDelete()
    {
        var (db, comments) = New();
        var alice = AddUser(db, "alice");
        var bob = AddUser(db, "bob");
        var post = await FindPost(db, AddPost(db, alice));

        var view = await comments.AddAsync(Request(), Viewer(bob), post, "@alice look, @carol@remote.example and @nobody");

        var sent = await db.FederatedActivities.SingleAsync();
        Assert.Equal(("Create", $"{Carol}/inbox"), (sent.Type, sent.DestinationInbox));
        var create = JsonDocument.Parse(sent.PayloadJson).RootElement;
        var note = create.GetProperty("object");
        // The post's author is mentioned once, though the comment names them too.
        Assert.Equal(["@alice@studiofed.example", "@carol@remote.example"], note.GetProperty("tag").EnumerateArray().Select(x => x.GetProperty("name").GetString()!));
        Assert.Equal([$"{Base}/users/bob/followers", $"{Base}/users/alice", Carol], Strings(note, "cc"));
        Assert.Equal(Strings(note, "cc"), Strings(create, "cc"));
        var content = note.GetProperty("content").GetString()!;
        Assert.Contains($"<a href=\"{Carol}\" class=\"u-url mention\">@<span>carol@remote.example</span></a>", content);
        Assert.Contains($"<a href=\"{Base}/@alice\" class=\"u-url mention\">", content);
        Assert.EndsWith("and @nobody</p>", content);

        await comments.DeleteAsync(Request(), (await comments.FindAsync(view.Id))!);
        Assert.Equal($"{Carol}/inbox", (await db.FederatedActivities.SingleAsync(x => x.Type == "Delete")).DestinationInbox);
    }

    [Fact]
    public async Task Comment_OnAFollowersOnlyPost_IsFollowersOnly_AndReachesTheCommentersFollowersAndWhoItMentions()
    {
        var (db, comments) = New();
        var alice = AddUser(db, "alice");
        AddRemoteFollower(db, alice, Carol);
        var post = await FindPost(db, AddPost(db, alice, PostVisibility.FollowersOnly));

        await comments.AddAsync(Request(), Viewer(alice), post, "Just for us, @dave@other.example");

        Assert.Equal(PostVisibility.FollowersOnly, (await db.Comments.SingleAsync()).Visibility);
        var sent = await db.FederatedActivities.ToListAsync();
        Assert.Equal([$"{Dave}/inbox", $"{Carol}/inbox"], sent.Select(x => x.DestinationInbox!).Order());
        var note = JsonDocument.Parse(sent[0].PayloadJson).RootElement.GetProperty("object");
        Assert.Equal([$"{Base}/users/alice/followers"], Strings(note, "to"));
        Assert.Equal([Dave], Strings(note, "cc"));
    }

    [Fact]
    public async Task Comment_OnAPrivatePost_IsPrivate_AndReachesOnlyWhoItMentions()
    {
        var (db, comments) = New();
        var alice = AddUser(db, "alice");
        AddRemoteFollower(db, alice, Carol);
        var post = await FindPost(db, AddPost(db, alice, PostVisibility.Private));

        await comments.AddAsync(Request(), Viewer(alice), post, "Just for us, @dave@other.example");

        Assert.Equal(PostVisibility.Private, (await db.Comments.SingleAsync()).Visibility);
        var sent = await db.FederatedActivities.SingleAsync();
        Assert.Equal($"{Dave}/inbox", sent.DestinationInbox);
        var note = JsonDocument.Parse(sent.PayloadJson).RootElement.GetProperty("object");
        Assert.Equal([Dave], Strings(note, "to"));
        Assert.Empty(Strings(note, "cc"));
    }

    [Fact]
    public async Task Comment_AskedToBeNarrower_IsReadOnlyByItsAudience_AndNeverWiderThanThePost()
    {
        var (db, comments) = New();
        var alice = AddUser(db, "alice");
        var bob = AddUser(db, "bob");
        var carl = AddUser(db, "carl");
        var erin = AddUser(db, "erin");
        var stranger = AddUser(db, "stranger");
        db.FollowRequests.Add(new FollowRequest { LocalUserId = bob.Id, FollowerUserId = carl.Id, RemoteActorId = $"{Base}/users/carl", ActivityId = "lf1", Approved = true });
        await db.SaveChangesAsync();
        var post = await FindPost(db, AddPost(db, alice));

        var direct = await comments.AddAsync(Request(), Viewer(bob), post, "Only you two, @erin", visibility: PostVisibility.Private);
        var followers = await comments.AddAsync(Request(), Viewer(bob), post, "For my followers", visibility: PostVisibility.FollowersOnly);
        var open = await comments.AddAsync(Request(), Viewer(bob), post, "For everyone");
        var unlistedPost = await FindPost(db, AddPost(db, alice, PostVisibility.Unlisted));
        var widened = await comments.AddAsync(Request(), Viewer(bob), unlistedPost, "Trying public", visibility: PostVisibility.Public);

        Assert.Equal(PostVisibility.Private, direct.Visibility);
        Assert.Equal(PostVisibility.Unlisted, widened.Visibility);
        async Task<Guid[]> Read(LocalUser? viewer) => [.. (await comments.ListAsync(Request(), post.Id, viewer?.Id)).Select(x => x.Id)];
        Assert.Equal([open.Id], await Read(null));
        Assert.Equal([open.Id], await Read(stranger));
        Assert.Equal([followers.Id, open.Id], await Read(carl));
        Assert.Equal([direct.Id, open.Id], await Read(erin));
        Assert.Equal([direct.Id, followers.Id, open.Id], await Read(alice));
        Assert.Equal([direct.Id, followers.Id, open.Id], await Read(bob));
        Assert.Equal(1, await comments.CountAsync(post.Id));
    }

    [Fact]
    public async Task Comment_OnARemotePost_GoesToItsAuthorAndTheCommentersFollowers()
    {
        var (db, comments) = New();
        var alice = AddUser(db, "alice");
        AddRemoteFollower(db, alice, Dave);
        var post = AddRemotePost(db);

        await comments.AddToRemoteAsync(Request(), Viewer(alice), post, "Great shot");

        var stored = await db.Comments.SingleAsync();
        Assert.Equal(post.Id, stored.RemotePostId);
        var sent = await db.FederatedActivities.ToListAsync();
        Assert.Equal([$"{Carol}/inbox", $"{Dave}/inbox"], sent.Select(x => x.DestinationInbox!).OrderByDescending(x => x));
        var note = JsonDocument.Parse(sent[0].PayloadJson).RootElement.GetProperty("object");
        Assert.Equal(post.Uri, note.GetProperty("inReplyTo").GetString());
        Assert.Equal([$"{Base}/users/alice/followers", Carol], Strings(note, "cc"));
        Assert.False(note.TryGetProperty("url", out var url) && url.ValueKind != JsonValueKind.Null);
        Assert.Equal("@carol@remote.example", note.GetProperty("tag")[0].GetProperty("name").GetString());
    }

    [Fact]
    public async Task Comment_OnAFollowersOnlyRemotePost_IsFollowersOnly_AndCanBeDirect()
    {
        var (db, comments) = New();
        var alice = AddUser(db, "alice");
        AddRemoteFollower(db, alice, Dave);
        var post = AddRemotePost(db, RemotePostVisibility.FollowersOnly);

        await comments.AddToRemoteAsync(Request(), Viewer(alice), post, "For my followers too");
        var followersNote = JsonDocument.Parse((await db.FederatedActivities.FirstAsync(x => x.DestinationInbox == $"{Carol}/inbox")).PayloadJson).RootElement.GetProperty("object");
        Assert.Equal([$"{Dave}/inbox", $"{Carol}/inbox"], db.FederatedActivities.Select(x => x.DestinationInbox!).AsEnumerable().Order());
        Assert.Equal([$"{Base}/users/alice/followers"], Strings(followersNote, "to"));
        Assert.Equal([Carol], Strings(followersNote, "cc"));

        db.FederatedActivities.RemoveRange(db.FederatedActivities);
        await db.SaveChangesAsync();
        await comments.AddToRemoteAsync(Request(), Viewer(alice), post, "For carol", visibility: PostVisibility.Private);

        var sent = await db.FederatedActivities.SingleAsync();
        Assert.Equal($"{Carol}/inbox", sent.DestinationInbox);
        var note = JsonDocument.Parse(sent.PayloadJson).RootElement.GetProperty("object");
        Assert.Equal([Carol], Strings(note, "to"));
        Assert.Empty(Strings(note, "cc"));
    }

    [Fact]
    public async Task Delete_OfALocalComment_SendsADeleteWhereTheCreateWent()
    {
        var (db, comments) = New();
        var alice = AddUser(db, "alice");
        AddRemoteFollower(db, alice, Dave);
        var view = await comments.AddToRemoteAsync(Request(), Viewer(alice), AddRemotePost(db), "Oops");
        var comment = (await comments.FindAsync(view.Id))!;

        await comments.DeleteAsync(Request(), comment);

        Assert.Empty(db.Comments);
        var deletes = await db.FederatedActivities.Where(x => x.Type == "Delete").ToListAsync();
        Assert.Equal([$"{Carol}/inbox", $"{Dave}/inbox"], deletes.Select(x => x.DestinationInbox!).OrderByDescending(x => x));
        var delete = JsonDocument.Parse(deletes[0].PayloadJson).RootElement;
        Assert.Equal($"{Base}/users/alice", delete.GetProperty("actor").GetString());
        Assert.Equal(comment.Uri, delete.GetProperty("object").GetProperty("id").GetString());
        Assert.Equal("Tombstone", delete.GetProperty("object").GetProperty("type").GetString());
    }

    // ---- replies arriving from other servers ----

    [Fact]
    public async Task InboundReply_ToAPublicPostHere_IsStoredOnce_AsPlainText()
    {
        var (db, comments) = New();
        var post = AddPost(db, AddUser(db, "alice"));
        var reply = Reply(Carol, PostUri(post), "https://remote.example/notes/r1", content: "<p><span class=\"h-card\"><a href=\"https://studiofed.example/@alice\">@<span>alice</span></a></span> Beautiful</p>");

        await comments.HandleAsync(Request(), reply);
        await comments.HandleAsync(Request(), reply);

        var stored = await db.Comments.SingleAsync();
        Assert.Equal(("https://remote.example/notes/r1", Carol, post.Id), (stored.Uri, stored.RemoteActorId!, stored.PostId!.Value));
        Assert.Equal("@alice Beautiful", stored.Content);
        Assert.Equal("https://remote.example/@carol/r1", stored.Url);
        Assert.Null(stored.LocalUserId);
    }

    [Fact]
    public async Task InboundReply_KeepsItsMentions_ForLinkingTheText()
    {
        var (db, comments) = New();
        var post = AddPost(db, AddUser(db, "alice"));
        var reply = JsonNode.Parse(Reply(Carol, PostUri(post), "https://remote.example/notes/m", content: "<p>@ann look</p>").GetRawText())!.AsObject();
        var note = reply["object"]!.AsObject();
        note["tag"] = new JsonArray(new JsonObject { ["type"] = "Mention", ["name"] = "@ann", ["href"] = "https://remote.example/users/ann" });

        await comments.HandleAsync(Request(), JsonDocument.Parse(reply.ToJsonString()).RootElement);

        var stored = await db.Comments.SingleAsync();
        Assert.Equal([("ann", "@ann@remote.example")], stored.Mentions.Select(x => (x.Written, x.Handle)));
        Assert.Equal([("ann", "@ann@remote.example")], (await comments.ListAsync(Request(), post.Id)).Single().Mentions!.Select(x => (x.Written, x.Handle)));
    }

    [Fact]
    public async Task InboundReply_ToAStoredRemotePost_IsStored()
    {
        var (db, comments) = New();
        var post = AddRemotePost(db);

        await comments.HandleAsync(Request(), Reply(Dave, post.Uri, "https://other.example/notes/1"));

        Assert.Equal(post.Id, (await db.Comments.SingleAsync()).RemotePostId);
    }

    [Fact]
    public async Task InboundReply_KeepsItsVisibility_AndWhoHereItsAddressedTo()
    {
        var (db, comments) = New();
        var owner = AddUser(db, "alice");
        var bystander = AddUser(db, "bea");
        var post = AddPost(db, owner);
        var alice = $"{Base}/users/alice";

        await comments.HandleAsync(Request(), Reply(Carol, PostUri(post), "https://remote.example/notes/unlisted", to: [$"{Carol}/followers"], cc: [Public, alice]));
        await comments.HandleAsync(Request(), Reply(Carol, PostUri(post), "https://remote.example/notes/direct", to: [alice], cc: []));
        await comments.HandleAsync(Request(), Reply(Carol, PostUri(post), "https://remote.example/notes/private", to: [$"{Carol}/followers"], cc: [alice]));
        await comments.HandleAsync(Request(), Reply(Carol, PostUri(post), "https://remote.example/notes/nobody-here", to: ["https://elsewhere.example/users/zed"], cc: []));

        var stored = await db.Comments.OrderBy(x => x.Uri).ToListAsync();
        Assert.Equal(
            [("https://remote.example/notes/direct", PostVisibility.Private), ("https://remote.example/notes/private", PostVisibility.FollowersOnly), ("https://remote.example/notes/unlisted", PostVisibility.Unlisted)],
            stored.Select(x => (x.Uri, x.Visibility)));
        Assert.All(stored, x => Assert.Equal([owner.Id], x.AddressedUserIds));
        Assert.Single(await comments.ListAsync(Request(), post.Id, bystander.Id));
        Assert.Equal(3, (await comments.ListAsync(Request(), post.Id, owner.Id)).Count);
    }

    [Fact]
    public async Task InboundReply_ToAFollowersOnlyPost_IsStoredFromAnApprovedFollower_AddressedToTheAuthor()
    {
        var (db, comments) = New();
        var owner = AddUser(db, "alice");
        var post = AddPost(db, owner, PostVisibility.FollowersOnly);
        AddRemoteFollower(db, owner, Carol);
        var alice = $"{Base}/users/alice";

        await comments.HandleAsync(Request(), Reply(Carol, PostUri(post), "https://remote.example/notes/ok", to: [$"{Carol}/followers"], cc: [alice]));
        await comments.HandleAsync(Request(), Reply(Carol, PostUri(post), "https://remote.example/notes/elsewhere", to: [$"{Carol}/followers"], cc: []));
        await comments.HandleAsync(Request(), Reply(Dave, PostUri(post), "https://other.example/notes/stranger", to: [alice], cc: []));

        Assert.Equal(["https://remote.example/notes/ok"], await db.Comments.Select(x => x.Uri).ToListAsync());
    }

    [Fact]
    public async Task InboundReply_IsIgnored_WhenItIsntTheActorsOwn_OrRepliesToNothingKnown()
    {
        var (db, comments) = New();
        var post = AddPost(db, AddUser(db, "alice"));
        var privatePost = AddPost(db, AddUser(db, "bob"), PostVisibility.Private);

        await comments.HandleAsync(Request(), Reply(Carol, PostUri(post), "https://remote.example/notes/1", attributedTo: Dave));
        await comments.HandleAsync(Request(), Reply(Carol, PostUri(post), "https://elsewhere.example/notes/2"));
        await comments.HandleAsync(Request(), Reply(Carol, $"{Base}/posts/{Guid.NewGuid()}", "https://remote.example/notes/3"));
        await comments.HandleAsync(Request(), Reply(Carol, "https://remote.example/notes/unknown", "https://remote.example/notes/4"));
        await comments.HandleAsync(Request(), Reply(Carol, PostUri(privatePost), "https://remote.example/notes/5"));
        await comments.HandleAsync(Request(), Reply(Carol, PostUri(post), "https://remote.example/notes/6", content: "<p> </p>"));
        await comments.HandleAsync(Request(), Activity("Create", Carol, JsonValue.Create("https://remote.example/notes/7")));

        Assert.Empty(db.Comments);
    }

    [Fact]
    public async Task InboundReply_FromABlockedAccountOrServer_IsIgnored()
    {
        var (db, comments) = New();
        var post = AddPost(db, AddUser(db, "alice"));
        db.BlockedUsers.Add(new BlockedUser { RemoteActorId = Carol });
        db.BlockedDomains.Add(new BlockedDomain { Domain = "OTHER.example" });
        await db.SaveChangesAsync();

        await comments.HandleAsync(Request(), Reply(Carol, PostUri(post), "https://remote.example/notes/1"));
        await comments.HandleAsync(Request(), Reply(Dave, PostUri(post), "https://other.example/notes/1"));

        Assert.Empty(db.Comments);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ALimitedAccountsComments_ShowOnlyToFollowers_AndThePeopleToldOfThem(bool wholeServer)
    {
        var (db, comments) = New();
        var (alice, bob, follower) = (AddUser(db, "alice"), AddUser(db, "bob"), AddUser(db, "follower"));
        var post = AddPost(db, alice);
        var carol = AddCarol(db);
        db.RemoteFollows.Add(new RemoteFollow { LocalUserId = follower.Id, RemoteActorId = carol.Id, FollowActivityId = "f", State = RemoteFollowState.Accepted });
        db.RemoteFollows.Add(new RemoteFollow { LocalUserId = bob.Id, RemoteActorId = carol.Id, FollowActivityId = "g", State = RemoteFollowState.Pending });
        await db.SaveChangesAsync();
        await comments.HandleAsync(Request(), Reply(Carol, PostUri(post), "https://remote.example/notes/1"));
        await comments.HandleAsync(Request(), Reply(Dave, PostUri(post), "https://other.example/notes/1"));
        async Task<int> Seen(Guid? viewer) => (await comments.ListAsync(Request(), post.Id, viewer)).Count;
        Assert.Equal((2, 2), (await Seen(null), await comments.CountAsync(post.Id)));

        if (wholeServer)
        {
            db.BlockedDomains.Add(new BlockedDomain { Domain = "remote.example", Severity = DomainBlockSeverity.Silence });
        }
        else
        {
            db.BlockedUsers.Add(new BlockedUser { RemoteActorId = Carol, ShadowSilence = true });
        }

        await db.SaveChangesAsync();

        Assert.Equal((1, 1, 2, 2), (await Seen(null), await Seen(bob.Id), await Seen(follower.Id), await Seen(alice.Id)));
        Assert.Equal(1, await comments.CountAsync(post.Id));

        (await db.Comments.SingleAsync(x => x.RemoteActorId == Carol)).AddressedUserIds = [bob.Id];
        await db.SaveChangesAsync();
        Assert.Equal(2, await Seen(bob.Id));

        // A block hides them from everyone.
        db.BlockedUsers.RemoveRange(db.BlockedUsers);
        db.BlockedUsers.Add(new BlockedUser { RemoteActorId = Carol });
        await db.SaveChangesAsync();
        Assert.Equal((1, 1), (await Seen(alice.Id), await Seen(follower.Id)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HiddenComments_DontUseUpTheLimit(bool limited)
    {
        var (db, comments) = New();
        var post = AddPost(db, AddUser(db, "alice"));
        var old = DateTimeOffset.UtcNow.AddYears(-1);
        db.AddRange(Enumerable.Range(0, Comments.MaxListed).Select(i => new Comment { PostId = post.Id, RemoteActorId = Carol, Uri = $"{Carol}/{i}", Content = "spam", CreatedUtc = old }));
        db.Add(new Comment { PostId = post.Id, RemoteActorId = Dave, Uri = $"{Dave}/1", Content = "Lovely" });
        db.BlockedUsers.Add(new BlockedUser { RemoteActorId = Carol, ShadowSilence = limited });
        await db.SaveChangesAsync();

        Assert.Equal("Lovely", Assert.Single(await comments.ListAsync(Request(), post.Id)).Content);
        Assert.Equal(1, await comments.CountAsync(post.Id));
    }

    [Fact]
    public async Task InboundUpdate_EditsTheAuthorsComment_Only()
    {
        var (db, comments) = New();
        var post = AddPost(db, AddUser(db, "alice"));
        await comments.HandleAsync(Request(), Reply(Carol, PostUri(post), "https://remote.example/notes/1", content: "<p>First</p>"));

        await comments.HandleAsync(Request(), Activity("Update", Dave, Note(Dave, PostUri(post), "https://remote.example/notes/1", "<p>Hijacked</p>")));
        Assert.Equal("First", (await db.Comments.SingleAsync()).Content);

        await comments.HandleAsync(Request(), Activity("Update", Carol, Note(Carol, PostUri(post), "https://remote.example/notes/1", "<p>Edited</p>")));
        var stored = await db.Comments.AsNoTracking().SingleAsync();
        Assert.Equal("Edited", stored.Content);
        Assert.NotNull(stored.UpdatedUtc);
    }

    [Fact]
    public async Task InboundUpdate_NarrowsWhoCanReadAComment_ButNeverWidensIt()
    {
        var (db, comments) = New();
        var owner = AddUser(db, "alice");
        var bob = AddUser(db, "bob");
        var dan = AddUser(db, "dan");
        var post = AddPost(db, owner);
        AddCarol(db);
        string[] alice = [$"{Base}/users/alice"], withBob = [.. alice, $"{Base}/users/bob"];
        Task Update(string[] to, string[] cc) => comments.HandleAsync(Request(), Activity("Update", Carol, Note(Carol, PostUri(post), "https://remote.example/notes/1", "<p>Edited</p>", to, cc)));
        async Task AssertStored(PostVisibility visibility, params LocalUser[] addressed)
        {
            var comment = await db.Comments.AsNoTracking().SingleAsync();
            Assert.Equal(visibility, comment.Visibility);
            Assert.Equal(addressed.Select(x => x.Id).Order(), comment.AddressedUserIds.Order());
        }

        await comments.HandleAsync(Request(), Reply(Carol, PostUri(post), "https://remote.example/notes/1", to: [Public], cc: withBob));
        await AssertStored(PostVisibility.Public, owner, bob);

        // Bob is no longer mentioned, and keeps what he could already read. Dan now is.
        await Update([Public], [.. alice, $"{Base}/users/dan"]);
        await AssertStored(PostVisibility.Public, owner, bob, dan);

        // Narrowed, it's for those it names now.
        await Update([$"{Carol}/followers"], alice);
        await AssertStored(PostVisibility.FollowersOnly, owner);

        await Update([Public], withBob);
        await AssertStored(PostVisibility.FollowersOnly, owner, bob);

        await Update(alice, []);
        await AssertStored(PostVisibility.Private, owner);

        // Addressed to no one here any more.
        (await db.Comments.SingleAsync()).Visibility = PostVisibility.FollowersOnly;
        await db.SaveChangesAsync();
        await Update([Dave], []);
        Assert.Empty(db.Comments);
    }

    [Fact]
    public async Task InboundUpdate_WithoutAddressing_LeavesWhoCanReadTheComment()
    {
        var (db, comments) = New();
        var post = AddPost(db, AddUser(db, "alice"));
        await comments.HandleAsync(Request(), Reply(Carol, PostUri(post), "https://remote.example/notes/1"));
        var bare = Note(Carol, PostUri(post), "https://remote.example/notes/1", "<p>Edited</p>");
        bare.Remove("to");
        bare.Remove("cc");

        await comments.HandleAsync(Request(), Activity("Update", Carol, bare));

        var stored = await db.Comments.AsNoTracking().SingleAsync();
        Assert.Equal(("Edited", PostVisibility.Public), (stored.Content, stored.Visibility));
    }

    [Fact]
    public async Task InboundUpdate_OlderThanTheOneApplied_ChangesNothing()
    {
        var (db, comments) = New();
        var post = AddPost(db, AddUser(db, "alice"));
        await comments.HandleAsync(Request(), Reply(Carol, PostUri(post), "https://remote.example/notes/1"));
        async Task<string> Edit(string content, string? updated, string[]? to = null)
        {
            var note = Note(Carol, PostUri(post), "https://remote.example/notes/1", $"<p>{content}</p>", to);
            note["updated"] = updated;
            await comments.HandleAsync(Request(), Activity("Update", Carol, note));
            return (await db.Comments.AsNoTracking().SingleAsync()).Content;
        }

        Assert.Equal("second", await Edit("second", "2026-12-01T10:00:00Z"));
        Assert.Equal("second", await Edit("first", "2026-12-01T09:00:00Z", to: [$"{Carol}/followers"]));
        Assert.Equal(PostVisibility.Public, (await db.Comments.AsNoTracking().SingleAsync()).Visibility);
        Assert.Equal("third", await Edit("third", "2026-12-01T11:00:00Z"));
        Assert.Equal("undated", await Edit("undated", null));
    }

    [Fact]
    public async Task InboundReply_KeepsItsContentWarning_AndAnEditChangesIt()
    {
        var (db, comments) = New();
        var post = AddPost(db, AddUser(db, "alice"));
        var note = Note(Carol, PostUri(post), "https://remote.example/notes/cw");
        note["summary"] = "<p>Eye strain &amp; flashing</p>";
        await comments.HandleAsync(Request(), Activity("Create", Carol, note, to: [Public]));

        Assert.Equal("Eye strain & flashing", (await db.Comments.SingleAsync()).ContentWarning);

        var edited = Note(Carol, PostUri(post), "https://remote.example/notes/cw", "<p>Edited</p>");
        edited["summary"] = new string('w', PostLimits.MaxContentWarningLength + 50);
        await comments.HandleAsync(Request(), Activity("Update", Carol, edited));
        Assert.Equal(PostLimits.MaxContentWarningLength, (await db.Comments.AsNoTracking().SingleAsync()).ContentWarning!.Length);

        var cleared = Note(Carol, PostUri(post), "https://remote.example/notes/cw", "<p>Edited again</p>");
        cleared["summary"] = "";
        await comments.HandleAsync(Request(), Activity("Update", Carol, cleared));
        Assert.Null((await db.Comments.AsNoTracking().SingleAsync()).ContentWarning);
    }

    [Fact]
    public async Task InboundDelete_RemovesTheAuthorsComment_AndAnAccountDeleteRemovesAllOfThem()
    {
        var (db, comments) = New();
        var post = AddPost(db, AddUser(db, "alice"));
        await comments.HandleAsync(Request(), Reply(Carol, PostUri(post), "https://remote.example/notes/1"));
        await comments.HandleAsync(Request(), Reply(Carol, PostUri(post), "https://remote.example/notes/2"));
        await comments.HandleAsync(Request(), Reply(Dave, PostUri(post), "https://other.example/notes/1"));

        await comments.HandleAsync(Request(), Activity("Delete", Dave, new JsonObject { ["id"] = "https://remote.example/notes/1", ["type"] = "Tombstone" }));
        Assert.Equal(3, await db.Comments.CountAsync());

        await comments.HandleAsync(Request(), Activity("Delete", Carol, new JsonObject { ["id"] = "https://remote.example/notes/1", ["type"] = "Tombstone" }));
        Assert.Equal(2, await db.Comments.CountAsync());

        await comments.HandleAsync(Request(), Activity("Delete", Carol, JsonValue.Create(Carol)));
        Assert.Equal(["https://other.example/notes/1"], await db.Comments.Select(x => x.Uri).ToListAsync());
    }

    [Fact]
    public async Task Reply_StoresAnOffsetPublishedTimeAsUtc()
    {
        var (db, comments) = New();
        var alice = AddUser(db, "alice");
        var post = await FindPost(db, AddPost(db, alice));
        AddCarol(db);
        var published = DateTimeOffset.UtcNow.AddMinutes(-10).ToOffset(TimeSpan.FromHours(1));

        await comments.HandleAsync(Request(), Reply(Carol, PostUri(post), "https://remote.example/notes/1", published: published));

        var comment = await db.Comments.SingleAsync();
        Assert.Equal(TimeSpan.Zero, comment.CreatedUtc.Offset);
        Assert.Equal(published, comment.CreatedUtc);
    }

    [Fact]
    public async Task List_NamesAuthors_OldestFirst_AndHidesServersBlockedSince()
    {
        var (db, comments) = New();
        var alice = AddUser(db, "alice");
        var post = await FindPost(db, AddPost(db, alice));
        AddCarol(db);
        await comments.HandleAsync(Request(), Reply(Carol, PostUri(post), "https://remote.example/notes/1", published: DateTimeOffset.UtcNow.AddMinutes(-10)));
        await comments.HandleAsync(Request(), Reply(Dave, PostUri(post), "https://other.example/notes/1", published: DateTimeOffset.UtcNow.AddMinutes(-5)));
        await comments.AddAsync(Request(), Viewer(alice), post, "Thanks both");

        var all = await comments.ListAsync(Request(), post.Id);
        Assert.Equal(["@carol@remote.example", "@dave@other.example", "@alice@studiofed.example"], all.Select(x => x.Author.Handle));
        Assert.Equal("Carol", all[0].Author.DisplayName);
        Assert.Equal(Dave, all[1].Author.ProfileUrl);

        db.BlockedDomains.Add(new BlockedDomain { Domain = "other.example" });
        await db.SaveChangesAsync();

        Assert.Equal(["@carol@remote.example", "@alice@studiofed.example"], (await comments.ListAsync(Request(), post.Id)).Select(x => x.Author.Handle));
        Assert.Equal(2, await comments.CountAsync(post.Id));
    }

    [Fact]
    public async Task DeletingAPost_RemovesItsComments()
    {
        var (db, comments) = New();
        var alice = AddUser(db, "alice");
        var doomed = await FindPost(db, AddPost(db, alice));
        var kept = await FindPost(db, AddPost(db, alice));
        await comments.AddAsync(Request(), Viewer(alice), doomed, "Gone");
        await comments.AddAsync(Request(), Viewer(alice), kept, "Stays");

        await new PostgresImageRepository(db).DeleteAsync(doomed.Id);

        Assert.Equal(["Stays"], await db.Comments.Select(x => x.Content).ToListAsync());
    }

    // ---- the API ----

    [Fact]
    public async Task Api_Comments_FollowThePostsVisibility()
    {
        var (db, comments) = New();
        var alice = AddUser(db, "alice");
        var bob = AddUser(db, "bob");
        var open = await FindPost(db, AddPost(db, alice));
        var followersOnly = await FindPost(db, AddPost(db, alice, PostVisibility.FollowersOnly));
        await comments.AddAsync(Request(), Viewer(alice), open, "Hello");

        var forAnyone = JsonArray(await Api(db, null).List(open.Id, CancellationToken.None));
        Assert.Equal("Hello", Assert.Single(forAnyone).GetProperty("content").GetString());
        Assert.False(forAnyone[0].GetProperty("canDelete").GetBoolean());

        Assert.IsType<NotFoundResult>(await Api(db, bob).List(followersOnly.Id, CancellationToken.None));
        Assert.IsType<NotFoundResult>(await Api(db, bob).Add(followersOnly.Id, new NewCommentRequest("Let me in"), CancellationToken.None));
        Assert.IsType<NotFoundResult>(await Api(db, bob).List(Guid.NewGuid(), CancellationToken.None));
    }

    [Fact]
    public async Task Api_Add_NeedsSignIn_AndText()
    {
        var (db, _) = New();
        var alice = AddUser(db, "alice");
        var post = AddPost(db, alice);

        Assert.IsType<UnauthorizedObjectResult>(await Api(db, null).Add(post.Id, new NewCommentRequest("Hi"), CancellationToken.None));
        Assert.IsType<ObjectResult>(await Api(db, alice).Add(post.Id, new NewCommentRequest("   "), CancellationToken.None));
        Assert.IsType<ObjectResult>(await Api(db, alice).Add(post.Id, new NewCommentRequest(new string('x', PostLimits.MaxCommentLength + 1)), CancellationToken.None));
        Assert.Empty(db.Comments);

        Assert.IsType<ObjectResult>(await Api(db, alice).Add(post.Id, new NewCommentRequest("Hi", new string('w', PostLimits.MaxContentWarningLength + 1)), CancellationToken.None));
        Assert.Empty(db.Comments);

        var created = Assert.IsType<ObjectResult>(await Api(db, alice).Add(post.Id, new NewCommentRequest("Hi", "Mild peril"), CancellationToken.None));
        Assert.Equal(201, created.StatusCode);
        var body = Json(created);
        Assert.Equal("local", body.GetProperty("kind").GetString());
        Assert.Equal("Mild peril", body.GetProperty("contentWarning").GetString());
        Assert.True(body.GetProperty("canDelete").GetBoolean());
    }

    [Fact]
    public async Task Api_Delete_IsForTheAuthor_OrThePostsOwner()
    {
        var (db, comments) = New();
        var alice = AddUser(db, "alice");
        var bob = AddUser(db, "bob");
        var carl = AddUser(db, "carl");
        var post = await FindPost(db, AddPost(db, alice));
        var byBob = await comments.AddAsync(Request(), Viewer(bob), post, "Bob's");
        var byCarl = await comments.AddAsync(Request(), Viewer(carl), post, "Carl's");
        await comments.HandleAsync(Request(), Reply(Carol, PostUri(post), "https://remote.example/notes/1"));
        var remote = await db.Comments.SingleAsync(x => x.RemoteActorId == Carol);

        var forOwner = JsonArray(await Api(db, alice).List(post.Id, CancellationToken.None));
        Assert.All(forOwner, c => Assert.True(c.GetProperty("canDelete").GetBoolean()));
        var forBob = JsonArray(await Api(db, bob).List(post.Id, CancellationToken.None));
        Assert.Equal(["Bob's"], forBob.Where(c => c.GetProperty("canDelete").GetBoolean()).Select(c => c.GetProperty("content").GetString()));

        Assert.IsType<UnauthorizedObjectResult>(await Api(db, null).Delete(byBob.Id, CancellationToken.None));
        Assert.IsType<NotFoundResult>(await Api(db, carl).Delete(byBob.Id, CancellationToken.None));
        Assert.IsType<NoContentResult>(await Api(db, bob).Delete(byBob.Id, CancellationToken.None));
        Assert.IsType<NoContentResult>(await Api(db, alice).Delete(byCarl.Id, CancellationToken.None));
        Assert.IsType<NoContentResult>(await Api(db, alice).Delete(remote.Id, CancellationToken.None));

        Assert.Empty(db.Comments);
        // Nothing to tell: none of the local commenters has followers elsewhere, and the remote reply isn't ours.
        Assert.Empty(db.FederatedActivities);
    }

    [Fact]
    public async Task Api_OwnerRemovingSomeoneElsesComment_DeletesItAsItsAuthor()
    {
        var (db, comments) = New();
        var alice = AddUser(db, "alice");
        var bob = AddUser(db, "bob");
        AddRemoteFollower(db, bob, Carol);
        var post = await FindPost(db, AddPost(db, alice));
        var byBob = await comments.AddAsync(Request(), Viewer(bob), post, "Bob's");

        await Api(db, alice).Delete(byBob.Id, CancellationToken.None);

        var delete = await db.FederatedActivities.SingleAsync(x => x.Type == "Delete");
        Assert.Equal(("bob", $"{Carol}/inbox"), (delete.Username, delete.DestinationInbox));
    }

    [Fact]
    public async Task Api_RemoteComments_ReadLikeThePost_AndAddingNeedsSignIn()
    {
        var (db, _) = New();
        var alice = AddUser(db, "alice");
        var open = AddRemotePost(db);
        var followersOnly = AddRemotePost(db, RemotePostVisibility.FollowersOnly);

        Assert.IsType<OkObjectResult>(await Api(db, null).ListForRemote(open.Id, CancellationToken.None));
        Assert.IsType<NotFoundResult>(await Api(db, null).ListForRemote(followersOnly.Id, CancellationToken.None));
        Assert.IsType<UnauthorizedResult>(await Api(db, null, RemoteContentAccess.Authenticated).ListForRemote(open.Id, CancellationToken.None));
        Assert.IsType<UnauthorizedResult>(await Api(db, null).AddToRemote(open.Id, new NewCommentRequest("Hi"), CancellationToken.None));
        Assert.IsType<NotFoundResult>(await Api(db, alice).AddToRemote(followersOnly.Id, new NewCommentRequest("Hi"), CancellationToken.None));

        Assert.Equal(201, Assert.IsType<ObjectResult>(await Api(db, alice).AddToRemote(open.Id, new NewCommentRequest("Hi"), CancellationToken.None)).StatusCode);
        var listed = JsonArray(await Api(db, alice).ListForRemote(open.Id, CancellationToken.None));
        Assert.Equal("Hi", Assert.Single(listed).GetProperty("content").GetString());
        Assert.Equal("Create", (await db.FederatedActivities.SingleAsync()).Type);
    }

    // ---- federation endpoints ----

    [Fact]
    public async Task SharedAndPersonalInboxes_StoreAReplySignedByItsActor_ButNotOneARelayForwards()
    {
        var (db, _) = New();
        var post = AddPost(db, AddUser(db, "alice"));
        db.RelaySubscriptions.Add(new RelaySubscription { RelayActorId = "https://relay.example/actor", RelayInbox = "https://relay.example/inbox", FollowActivityId = "relay-follow" });
        await db.SaveChangesAsync();

        var shared = Federation(db, Reply(Carol, PostUri(post), "https://remote.example/notes/1").GetRawText());
        shared.HttpContext.SignedBy(Carol);
        Assert.IsType<AcceptedResult>(await shared.SharedInbox(CancellationToken.None));

        var personal = Federation(db, Reply(Carol, PostUri(post), "https://remote.example/notes/2").GetRawText());
        personal.HttpContext.SignedBy(Carol);
        Assert.IsType<AcceptedResult>(await personal.Inbox("alice", CancellationToken.None));

        var relayed = Federation(db, Reply(Carol, PostUri(post), "https://remote.example/notes/3").GetRawText());
        relayed.HttpContext.SignedBy("https://relay.example/actor");
        Assert.IsType<AcceptedResult>(await relayed.SharedInbox(CancellationToken.None));

        Assert.Equal(["https://remote.example/notes/1", "https://remote.example/notes/2"], (await db.Comments.Select(x => x.Uri).ToListAsync()).Order());
    }

    [Fact]
    public async Task RepliesCollection_ListsCommentsOldestFirst_AndHidesRestrictedPosts()
    {
        var (db, comments) = New();
        var alice = AddUser(db, "alice");
        var post = await FindPost(db, AddPost(db, alice));
        var restricted = AddPost(db, alice, PostVisibility.FollowersOnly);
        await comments.HandleAsync(Request(), Reply(Carol, PostUri(post), "https://remote.example/notes/1", published: DateTimeOffset.UtcNow.AddMinutes(-5)));
        var mine = await comments.AddAsync(Request(), Viewer(alice), post, "Thanks");

        var collection = Json(await Federation(db).RepliesCollection(post.Id, 100, CancellationToken.None));
        Assert.Equal(2, collection.GetProperty("totalItems").GetInt32());
        Assert.Equal(["https://remote.example/notes/1", $"{Base}/users/alice/comments/{mine.Id}"], Strings(collection, "orderedItems"));

        Assert.IsType<NotFoundResult>(await Federation(db).RepliesCollection(restricted.Id, 100, CancellationToken.None));

        var obj = Json(await Federation(db).Post(post.Id, CancellationToken.None));
        Assert.Equal(2, obj.GetProperty("repliesCount").GetInt32());
    }

    [Fact]
    public async Task CommentEndpoint_ServesALocalCommentsNote_ForPublicPostsOnly()
    {
        var (db, comments) = New();
        var alice = AddUser(db, "alice");
        var open = await FindPost(db, AddPost(db, alice));
        var restricted = await FindPost(db, AddPost(db, alice, PostVisibility.FollowersOnly));
        var onOpen = await comments.AddAsync(Request(), Viewer(alice), open, "Public reply");
        var onRestricted = await comments.AddAsync(Request(), Viewer(alice), restricted, "Hidden reply");

        var note = Json(await Federation(db).Comment("alice", onOpen.Id, CancellationToken.None));
        Assert.Equal($"{Base}/users/alice/comments/{onOpen.Id}", note.GetProperty("id").GetString());
        Assert.Equal(PostUri(open), note.GetProperty("inReplyTo").GetString());
        Assert.True(note.TryGetProperty("@context", out _));

        Assert.IsType<NotFoundResult>(await Federation(db).Comment("bob", onOpen.Id, CancellationToken.None));
        Assert.IsType<NotFoundResult>(await Federation(db).Comment("alice", onRestricted.Id, CancellationToken.None));
        Assert.IsType<NotFoundResult>(await Federation(db).Comment("alice", Guid.NewGuid(), CancellationToken.None));

        var browser = Federation(db);
        browser.HttpContext.Request.Headers.Accept = "text/html";
        Assert.Equal($"/photo/{open.Id}", Assert.IsType<RedirectResult>(await browser.Comment("alice", onOpen.Id, CancellationToken.None)).Url);
    }

    // ---- helpers ----

    private static (AppDbContext, Comments) New()
    {
        var db = TestInbox.NewDb();
        return (db, CommentsFor(db));
    }

    // As the API hands posts to the service: untracked, with the owner loaded.
    private static async Task<ImagePost> FindPost(AppDbContext db, ImagePost post)
        => (await new PostgresImageRepository(db).FindAsync(post.Id))!;

    private static JsonObject Note(string actor, string inReplyTo, string id, string content = "<p>Lovely</p>", string[]? to = null, string[]? cc = null, string? attributedTo = null, DateTimeOffset? published = null)
        => new()
        {
            ["id"] = id,
            ["type"] = "Note",
            ["attributedTo"] = attributedTo ?? actor,
            ["inReplyTo"] = inReplyTo,
            ["content"] = content,
            ["url"] = id.Replace("/notes/", $"/@{actor.Split('/').Last()}/"),
            ["published"] = (published ?? DateTimeOffset.UtcNow.AddMinutes(-1)).ToString("O"),
            ["to"] = new JsonArray([.. (to ?? [Public]).Select(x => (JsonNode?)x)]),
            ["cc"] = new JsonArray([.. (cc ?? [$"{actor}/followers"]).Select(x => (JsonNode?)x)])
        };

    private static JsonElement Reply(string actor, string inReplyTo, string id, string content = "<p>Lovely</p>", string[]? to = null, string[]? cc = null, string? attributedTo = null, DateTimeOffset? published = null)
        => Activity("Create", actor, Note(actor, inReplyTo, id, content, to, cc, attributedTo, published));

    private static List<string> Strings(JsonElement element, string property)
        => [.. element.GetProperty(property).EnumerateArray().Select(x => x.GetString()!)];

    private static ApiCommentsController Api(AppDbContext db, LocalUser? viewer, RemoteContentAccess access = RemoteContentAccess.Public)
        => new(CommentsFor(db), new PostgresImageRepository(db), FollowsFor(db), new Viewers(viewer), db, Microsoft.Extensions.Options.Options.Create(new FederationOptions { RemoteContentAccess = access }))
        {
            ControllerContext = Context()
        };
}
