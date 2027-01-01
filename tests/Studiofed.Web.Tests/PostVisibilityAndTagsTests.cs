using System.Text.Json;
using Studiofed.Web.Controllers;
using Studiofed.Web.Models;
using Studiofed.Web.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;

namespace Studiofed.Web.Tests;

public sealed class PostVisibilityAndTagsTests
{
    private const string PublicAudience = "https://www.w3.org/ns/activitystreams#Public";
    private const string FollowersUrl = "https://gallery.example/users/alice/followers";

    // ---- parsing and normalization ----

    [Theory]
    [InlineData(null, PostVisibility.Public)]
    [InlineData("", PostVisibility.Public)]
    [InlineData("Public", PostVisibility.Public)]
    [InlineData("unlisted", PostVisibility.Unlisted)]
    [InlineData("Followers", PostVisibility.FollowersOnly)]
    [InlineData("FollowersOnly", PostVisibility.FollowersOnly)]
    [InlineData("PRIVATE", PostVisibility.Private)]
    public void VisibilityParser_AcceptsKnownValues(string? value, PostVisibility expected)
    {
        Assert.True(PostVisibilityParser.TryParse(value, out var visibility));
        Assert.Equal(expected, visibility);
    }

    [Fact]
    public void VisibilityParser_RejectsUnknownValues()
        => Assert.False(PostVisibilityParser.TryParse("everyone", out _));

    [Fact]
    public void Tags_AreNormalizedDedupedAndCapped()
    {
        var raw = new[] { "#Sunset", "sunset", " Golden Hour ", "a,b", "", "###", "naïve_tag!" };

        var tags = PostTags.Normalize(raw);

        Assert.Equal(["sunset", "goldenhour", "a", "b", "naïve_tag"], tags);
    }

    [Fact]
    public void Tags_LimitCountAndLength()
    {
        var many = Enumerable.Range(0, 25).Select(i => $"tag{i}");
        Assert.Equal(PostTags.MaxTags, PostTags.Normalize(many).Count);

        var long30 = PostTags.Normalize([new string('x', 100)]);
        Assert.Equal(PostTags.MaxTagLength, Assert.Single(long30).Length);
        Assert.Empty(PostTags.Normalize(null));
    }

    [Theory]
    [InlineData("Golden hour #Sunset at the pier #2026 #a1", new[] { "Sunset", "a1" })]
    [InlineData("#first then (#second), #third.", new[] { "first", "second", "third" })]
    [InlineData("https://example.com/page#anchor and a&#38;b and x#y", new string[0])]
    [InlineData("#café #日本 ##double", new[] { "café", "日本" })]
    public void Hashtags_AreFoundInText_AsMastodonFindsThem(string text, string[] expected)
        => Assert.Equal(expected, PostTags.InText(text));

    [Fact]
    public void Merge_AddsCaptionHashtags_AfterTheGivenTags()
        => Assert.Equal(["film", "sunset", "pier"], PostTags.Merge(["film", "Sunset"], "Evening #sunset at the #Pier"));

    [Fact]
    public async Task UpdatePost_TakesHashtagsFromAnEditedCaption()
    {
        var harness = new PostingHarness();
        var post = OwnedPost(PostVisibility.Public);
        post.Owner = new LocalUser { Id = Alice.Id, Username = "alice" };
        post.Tags = ["film"];

        await harness.With(post).UpdatePostAsync(NewRequest(), post, new PostEdits(Caption: "Now with #Grain"));

        Assert.Equal(["film", "grain"], post.Tags);
        var note = JsonDocument.Parse(harness.Activities.Outbound.Last(a => a.DestinationInbox is null).PayloadJson).RootElement.GetProperty("object");
        Assert.Contains("class=\"mention hashtag\" rel=\"tag\">#<span>Grain</span></a>", note.GetProperty("content").GetString());
        Assert.Contains("/explore?tag=grain", note.GetProperty("content").GetString());
    }

    [Fact]
    public void ToHtml_LinksHashtags_OnlyWhenAskedTo()
    {
        Assert.Equal("<p>a #b &amp; c</p>", ActivityPubText.ToHtml("a #b & c"));
        Assert.Equal("<p>a <a href=\"/t/b\" class=\"mention hashtag\" rel=\"tag\">#<span>B</span></a> &amp; c</p>", ActivityPubText.ToHtml("a #B & c", t => $"/t/{t}"));
    }

    // ---- ActivityPub addressing ----

    [Theory]
    [InlineData(PostVisibility.Public, new[] { PublicAudience }, new[] { FollowersUrl })]
    [InlineData(PostVisibility.Unlisted, new[] { FollowersUrl }, new[] { PublicAudience })]
    [InlineData(PostVisibility.FollowersOnly, new[] { FollowersUrl }, new string[0])]
    public void CreateActivity_AddressesAudienceByVisibility(PostVisibility visibility, string[] expectedTo, string[] expectedCc)
    {
        var post = NewPost(visibility, ["sunset"]);

        var root = Serialize(new ActivityPubService().BuildCreateActivity(NewRequest(), post));

        Assert.Equal(expectedTo, root.GetProperty("to").EnumerateArray().Select(x => x.GetString()).ToArray());
        Assert.Equal(expectedCc, root.GetProperty("cc").EnumerateArray().Select(x => x.GetString()).ToArray());
    }

    [Fact]
    public void ImageObject_IncludesHashtags()
    {
        var post = NewPost(PostVisibility.Public, ["sunset", "golden_hour"]);

        var root = Serialize(new ActivityPubService().BuildImageObject(NewRequest(), post, 0, 0, 0));

        var tags = root.GetProperty("tag").EnumerateArray().ToList();
        Assert.Equal(2, tags.Count);
        Assert.Equal("Hashtag", tags[0].GetProperty("type").GetString());
        Assert.Equal("#sunset", tags[0].GetProperty("name").GetString());
        Assert.Equal("https://gallery.example/explore?tag=sunset", tags[0].GetProperty("href").GetString());
    }

    // ---- posting service: persistence and federation by visibility ----

    [Fact]
    public async Task CreatePost_PersistsVisibilityAndNormalizedTags()
    {
        var harness = new PostingHarness();

        var post = await harness.Service.CreatePostAsync(NewRequest(), "alice", "caption", [new NewMedia(NewFile())], visibility: PostVisibility.Unlisted, tags: ["#Sunset", "sunset", "Sea"]);

        Assert.Equal(PostVisibility.Unlisted, post.Visibility);
        Assert.Equal(["sunset", "sea"], post.Tags);
        Assert.Same(post, Assert.Single(harness.Images.Added));
    }

    [Fact]
    public async Task CreatePost_WithAContentWarning_IsSensitive_AndFederatesBoth()
    {
        var harness = new PostingHarness();

        var warned = await harness.Service.CreatePostAsync(NewRequest(), "alice", "c", [new NewMedia(NewFile())], sensitivity: new PostSensitivity(false, "  Needles  "));
        var plain = await harness.Service.CreatePostAsync(NewRequest(), "alice", "c", [new NewMedia(NewFile())]);
        var flagged = await harness.Service.CreatePostAsync(NewRequest(), "alice", "c", [new NewMedia(NewFile())], sensitivity: new PostSensitivity(true, "  "));

        Assert.Equal((true, "Needles"), (warned.Sensitive, warned.ContentWarning));
        Assert.Equal((false, (string?)null), (plain.Sensitive, plain.ContentWarning));
        Assert.Equal((true, (string?)null), (flagged.Sensitive, flagged.ContentWarning));
        var note = JsonDocument.Parse(harness.Activities.Outbound.First(a => a.DestinationInbox is null && a.ActivityId == $"{warned.Id}:create").PayloadJson)
            .RootElement.GetProperty("object");
        Assert.Equal("Needles", note.GetProperty("summary").GetString());
        Assert.True(note.GetProperty("sensitive").GetBoolean());
    }

    [Fact]
    public async Task UpdatePost_ChangesTheWarning_ButAWarningKeepsThePostSensitive()
    {
        var harness = new PostingHarness();
        var post = OwnedPost(PostVisibility.Public);
        post.Owner = new LocalUser { Id = Alice.Id, Username = "alice" };

        await harness.With(post).UpdatePostAsync(NewRequest(), post, new PostEdits(ContentWarning: "Blood"));
        Assert.Equal((true, "Blood"), (post.Sensitive, post.ContentWarning));

        await harness.With(post).UpdatePostAsync(NewRequest(), post, new PostEdits(Sensitive: false));
        Assert.Equal((true, "Blood"), (post.Sensitive, post.ContentWarning));

        await harness.With(post).UpdatePostAsync(NewRequest(), post, new PostEdits(Sensitive: false, ContentWarning: ""));
        Assert.Equal((false, (string?)null), (post.Sensitive, post.ContentWarning));

        await harness.With(post).UpdatePostAsync(NewRequest(), post, new PostEdits(Caption: "only the caption"));
        Assert.False(post.Sensitive);
    }

    [Fact]
    public async Task CreatePost_TakesDimensionsFromTheFile_OverClientValues()
    {
        var harness = new PostingHarness(new FakeImageProcessor { Dimensions = (4016, 6016) });

        var post = await harness.Service.CreatePostAsync(NewRequest(), "alice", "c", [new NewMedia(NewFile(), Width: 10, Height: 10)]);

        Assert.Equal((4016, 6016), (post.Cover!.Width, post.Cover.Height));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CreatePost_MarksAnimatedImages_AndQueuesTheirMovingRenditions(bool animated)
    {
        var harness = new PostingHarness(new FakeImageProcessor { Animated = animated });

        var post = await harness.Service.CreatePostAsync(NewRequest(), "alice", "c", [new NewMedia(NewFile())]);

        Assert.Equal(animated, post.Cover!.Animated);
        Assert.Equal([animated], harness.Renditions.QueuedAnimated);
    }

    [Fact]
    public async Task CreatePost_KeepsClientDimensions_WhenTheFileCantBeRead()
    {
        var harness = new PostingHarness(new FakeImageProcessor { Undecodable = true });

        var post = await harness.Service.CreatePostAsync(NewRequest(), "alice", "c", [new NewMedia(NewFile(), Width: 640, Height: 480)]);

        Assert.Equal((640, 480), (post.Cover!.Width, post.Cover.Height));
    }

    [Fact]
    public async Task CreatePost_StoresEveryImage_InOrder_WithItsOwnAltText()
    {
        var harness = new PostingHarness();

        var post = await harness.Service.CreatePostAsync(NewRequest(), "alice", "c",
            [new NewMedia(NewFile(), "first"), new NewMedia(NewFile(), "  "), new NewMedia(NewFile(), " third ")]);

        Assert.Equal([0, 1, 2], post.Ordered.Select(m => m.Position));
        Assert.Equal(["first", null, "third"], post.Ordered.Select(m => m.AltText));
        Assert.All(post.Media, m => Assert.Equal(post.Id, m.PostId));
        Assert.Equal(3, harness.Renditions.Queued.Count);
        var create = Assert.Single(harness.Activities.Outbound, a => a.DestinationInbox is null);
        Assert.Equal(3, JsonDocument.Parse(create.PayloadJson).RootElement.GetProperty("object").GetProperty("attachment").GetArrayLength());
    }

    [Fact]
    public async Task UpdatePost_SetsAltTextPerImage_AndIgnoresUnknownIds()
    {
        var harness = new PostingHarness();
        var post = OwnedPost(PostVisibility.Private);
        var second = new PostMedia { Position = 1, ObjectKey = "k2.png", AltText = "keep?" };
        post.Media.Add(second);

        await harness.With(post).UpdatePostAsync(NewRequest(), post, new PostEdits(MediaAltTexts: new Dictionary<Guid, string> { [second.Id] = " second ", [Guid.NewGuid()] = "x" }));

        Assert.Null(post.Cover!.AltText);
        Assert.Equal("second", second.AltText);
    }

    [Fact]
    public async Task DeletePost_RemovesEveryImage_AndItsRenditions()
    {
        var harness = new PostingHarness();
        var post = OwnedPost(PostVisibility.Private);
        post.Media.Add(new PostMedia { Position = 1, ObjectKey = "k2.png" });
        harness.Images.Post = post;

        await harness.With(post).DeletePostAsync(NewRequest(), post);

        Assert.Contains("k.png", harness.Storage.Deleted);
        Assert.Contains("k2.png", harness.Storage.Deleted);
        Assert.Contains("k2.png.w480.webp", harness.Storage.Deleted);
    }

    [Fact]
    public async Task CreatePost_QueuesRenditionsForTheStoredOriginal()
    {
        var harness = new PostingHarness();

        await harness.Service.CreatePostAsync(NewRequest(), "alice", "c", [new NewMedia(NewFile())], visibility: PostVisibility.Private);

        Assert.Equal(["k.png"], harness.Renditions.Queued);
    }

    [Fact]
    public async Task CreatePost_Public_QueuesOutboxFollowersAndRelays()
    {
        var harness = new PostingHarness();

        await harness.Service.CreatePostAsync(NewRequest(), "alice", "c", [new NewMedia(NewFile())], visibility: PostVisibility.Public);

        Assert.Contains(harness.Activities.Outbound, x => x.DestinationInbox is null);
        Assert.Contains(harness.Activities.Outbound, x => x.DestinationInbox == "https://remote.example/inbox");
        Assert.Contains(harness.Activities.Outbound, x => x.DestinationInbox == "https://relay.example/inbox");
        Assert.DoesNotContain(harness.Activities.Outbound, x => x.DestinationInbox == "");
    }

    [Fact]
    public async Task CreatePost_Unlisted_QueuesOutboxAndFollowersButNotRelays()
    {
        var harness = new PostingHarness();

        await harness.Service.CreatePostAsync(NewRequest(), "alice", "c", [new NewMedia(NewFile())], visibility: PostVisibility.Unlisted);

        Assert.Contains(harness.Activities.Outbound, x => x.DestinationInbox is null);
        Assert.Contains(harness.Activities.Outbound, x => x.DestinationInbox == "https://remote.example/inbox");
        Assert.DoesNotContain(harness.Activities.Outbound, x => x.DestinationInbox == "https://relay.example/inbox");
    }

    [Fact]
    public async Task CreatePost_FollowersOnly_QueuesOnlyFollowerDeliveries()
    {
        var harness = new PostingHarness();

        await harness.Service.CreatePostAsync(NewRequest(), "alice", "c", [new NewMedia(NewFile())], visibility: PostVisibility.FollowersOnly);

        var activity = Assert.Single(harness.Activities.Outbound);
        Assert.Equal("https://remote.example/inbox", activity.DestinationInbox);
    }

    [Fact]
    public async Task CreatePost_Private_IsNeverFederated()
    {
        var harness = new PostingHarness();

        await harness.Service.CreatePostAsync(NewRequest(), "alice", "c", [new NewMedia(NewFile())], visibility: PostVisibility.Private);

        Assert.Empty(harness.Activities.Outbound);
    }

    // ---- images API ----

    [Fact]
    public async Task Upload_PassesVisibilityAndTagsToService()
    {
        var harness = new ApiHarness(viewer: Alice);

        var result = await harness.Controller.Upload("c", NewFile(), null, null, null, null, null, null, "Followers", ["sunset"], null, null, null, CancellationToken.None);

        Assert.IsType<CreatedAtActionResult>(result);
        Assert.Equal(PostVisibility.FollowersOnly, harness.Posting.LastVisibility);
        Assert.Equal(["sunset"], harness.Posting.LastTags);
    }

    [Fact]
    public async Task Upload_PassesSensitivity_AndFallsBackToTheAuthorsDefault()
    {
        var harness = new ApiHarness(viewer: Alice);
        await harness.Controller.Upload("c", NewFile(), null, null, null, null, null, null, null, null, false, "Spiders", null, CancellationToken.None);
        Assert.Equal(new PostSensitivity(false, "Spiders"), harness.Posting.LastSensitivity);

        await harness.Controller.Upload("c", NewFile(), null, null, null, null, null, null, null, null, null, null, null, CancellationToken.None);
        Assert.Equal(new PostSensitivity(false, null), harness.Posting.LastSensitivity);

        var cautious = new ApiHarness(viewer: Alice with { MarkSensitiveByDefault = true });
        await cautious.Controller.Upload("c", NewFile(), null, null, null, null, null, null, null, null, null, null, null, CancellationToken.None);
        Assert.Equal(new PostSensitivity(true, null), cautious.Posting.LastSensitivity);

        var tooLong = await harness.Controller.Upload("c", NewFile(), null, null, null, null, null, null, null, null, null, new string('w', PostLimits.MaxContentWarningLength + 1), null, CancellationToken.None);
        Assert.IsType<ObjectResult>(tooLong);
    }

    [Fact]
    public async Task Upload_DefaultsToPublic_WhenVisibilityOmitted()
    {
        var harness = new ApiHarness(viewer: Alice);

        await harness.Controller.Upload("c", NewFile(), null, null, null, null, null, null, null, null, null, null, null, CancellationToken.None);

        Assert.Equal(PostVisibility.Public, harness.Posting.LastVisibility);
    }

    [Fact]
    public async Task Upload_RejectsUnknownVisibility()
    {
        var harness = new ApiHarness(viewer: Alice);

        var result = await harness.Controller.Upload("c", NewFile(), null, null, null, null, null, null, "everyone", null, null, null, null, CancellationToken.None);

        Assert.IsType<ObjectResult>(result);
        Assert.Null(harness.Posting.LastVisibility);
    }

    [Fact]
    public async Task Upload_RequiresAuthentication()
    {
        var harness = new ApiHarness(viewer: null);

        var result = await harness.Controller.Upload("c", NewFile(), null, null, null, null, null, null, "Public", null, null, null, null, CancellationToken.None);

        Assert.IsType<UnauthorizedObjectResult>(result);
    }

    [Fact]
    public async Task GetById_ReturnsVisibilityAndTags_AsStringAndList()
    {
        var post = NewPost(PostVisibility.Unlisted, ["sunset"]);
        var harness = new ApiHarness(viewer: null, post);

        var ok = Assert.IsType<OkObjectResult>(await harness.Controller.GetById(post.Id, CancellationToken.None));

        var json = JsonSerializer.Serialize(ok.Value);
        Assert.Contains("\"visibility\":\"Unlisted\"", json);
        Assert.Contains("\"Tags\":[\"sunset\"]", json);
        Assert.Contains($"\"mediaUrl\":\"/api/media/{post.Id}\"", json);
    }

    [Fact]
    public async Task GetById_HidesRestrictedPost_FromEveryoneButOwner()
    {
        var post = NewPost(PostVisibility.FollowersOnly, []);
        post.OwnerId = Alice.Id;

        var anonymous = new ApiHarness(viewer: null, post);
        var stranger = new ApiHarness(new AuthUser(Guid.NewGuid(), "bob", null, UserRole.User, null), post);
        var owner = new ApiHarness(Alice, post);

        Assert.IsType<NotFoundResult>(await anonymous.Controller.GetById(post.Id, CancellationToken.None));
        Assert.IsType<NotFoundResult>(await stranger.Controller.GetById(post.Id, CancellationToken.None));
        Assert.IsType<OkObjectResult>(await owner.Controller.GetById(post.Id, CancellationToken.None));
    }

    [Fact]
    public async Task Adjacent_ReturnsPreviousAndNextIds()
    {
        var post = NewPost(PostVisibility.Public, []);
        var harness = new ApiHarness(viewer: null, post);
        var newer = Guid.NewGuid();
        harness.Images.Adjacent = (newer, null);

        var ok = Assert.IsType<OkObjectResult>(await harness.Controller.Adjacent(post.Id, CancellationToken.None));

        var json = JsonSerializer.Serialize(ok.Value);
        Assert.Contains($"\"previousId\":\"{newer}\"", json);
        Assert.Contains("\"nextId\":null", json);
        Assert.False(harness.Images.LastAdjacentIncludeRestricted);
    }

    [Fact]
    public async Task Adjacent_IncludesRestrictedNeighbours_OnlyForOwner()
    {
        var post = NewPost(PostVisibility.Public, []);
        post.OwnerId = Alice.Id;
        var stranger = new ApiHarness(new AuthUser(Guid.NewGuid(), "bob", null, UserRole.User, null), post);
        var owner = new ApiHarness(Alice, post);

        await stranger.Controller.Adjacent(post.Id, CancellationToken.None);
        await owner.Controller.Adjacent(post.Id, CancellationToken.None);

        Assert.False(stranger.Images.LastAdjacentIncludeRestricted);
        Assert.True(owner.Images.LastAdjacentIncludeRestricted);
    }

    [Fact]
    public async Task Adjacent_HidesRestrictedPost_FromEveryoneButOwner()
    {
        var post = NewPost(PostVisibility.Private, []);
        post.OwnerId = Alice.Id;

        var anonymous = new ApiHarness(viewer: null, post);
        var owner = new ApiHarness(Alice, post);

        Assert.IsType<NotFoundResult>(await anonymous.Controller.Adjacent(post.Id, CancellationToken.None));
        Assert.Null(anonymous.Images.LastAdjacentIncludeRestricted);
        Assert.IsType<OkObjectResult>(await owner.Controller.Adjacent(post.Id, CancellationToken.None));
    }

    [Fact]
    public async Task Adjacent_ReturnsNotFound_ForUnknownPost()
    {
        var harness = new ApiHarness(viewer: null);

        Assert.IsType<NotFoundResult>(await harness.Controller.Adjacent(Guid.NewGuid(), CancellationToken.None));
    }

    [Theory]
    [InlineData(10, 30, 10, 30)]
    [InlineData(0, 0, 1, 1)]
    [InlineData(500, 9999, 50, 365)]
    public async Task TrendingTags_ClampsLimitAndWindow(int limit, int days, int expectedLimit, int expectedDays)
    {
        var harness = new ApiHarness(viewer: null);
        var before = DateTimeOffset.UtcNow;

        await harness.Controller.TrendingTags(limit, days, CancellationToken.None);

        var (since, actualLimit) = harness.Images.LastTrendingQuery!.Value;
        Assert.Equal(expectedLimit, actualLimit);
        Assert.InRange(since, before.AddDays(-expectedDays).AddSeconds(-5), DateTimeOffset.UtcNow.AddDays(-expectedDays));
    }

    [Fact]
    public async Task TrendingTags_ReturnsTagAndCount()
    {
        var harness = new ApiHarness(viewer: null);
        harness.Images.Trending.Add(new TagCount("sunset", 4));

        var ok = Assert.IsType<OkObjectResult>(await harness.Controller.TrendingTags(10, 30, CancellationToken.None));

        Assert.Equal("[{\"tag\":\"sunset\",\"count\":4}]", JsonSerializer.Serialize(ok.Value));
    }

    [Fact]
    public async Task ListForUser_IncludesRestricted_OnlyForOwner()
    {
        var anonymous = new ApiHarness(viewer: null);
        var stranger = new ApiHarness(new AuthUser(Guid.NewGuid(), "bob", null, UserRole.User, null));
        var owner = new ApiHarness(Alice);

        await anonymous.Controller.ListForUser("alice", 10, cancellationToken: CancellationToken.None);
        await stranger.Controller.ListForUser("alice", 10, cancellationToken: CancellationToken.None);
        await owner.Controller.ListForUser("Alice", 10, cancellationToken: CancellationToken.None);

        Assert.False(anonymous.Images.LastIncludeRestricted);
        Assert.False(stranger.Images.LastIncludeRestricted);
        Assert.True(owner.Images.LastIncludeRestricted);
    }

    [Fact]
    public async Task List_PassesTagFilter()
    {
        var harness = new ApiHarness(viewer: null);

        await harness.Controller.List(20, "sunset", cancellationToken: CancellationToken.None);

        Assert.Equal("sunset", harness.Images.LastTag);
    }

    // ---- helpers ----

    // ---- editing and deleting posts ----

    [Fact]
    public async Task CreatePost_StoresExifFromTheFile()
    {
        var exif = new PhotoExif { CameraModel = "TestCam 9", Iso = 400 };
        var harness = new PostingHarness(exif: exif);

        var post = await harness.Service.CreatePostAsync(NewRequest(), "alice", "c", [new NewMedia(NewFile())]);

        Assert.Equal(exif, post.Cover!.Exif);
    }

    [Fact]
    public async Task UpdatePost_AppliesOnlyGivenFields_AndNormalizes()
    {
        var harness = new PostingHarness();
        var post = OwnedPost(PostVisibility.Private);
        post.Cover!.AltText = "old alt";

        await harness.With(post).UpdatePostAsync(NewRequest(), post, new PostEdits(Caption: "  new  ", AltText: "", Tags: ["#Sea", "sea", "Sky"]));

        var saved = Assert.Single(harness.Images.Updated);
        Assert.Equal(("new", null, PostVisibility.Private), (saved.Caption, saved.Cover!.AltText, saved.Visibility));
        Assert.Equal(["sea", "sky"], saved.Tags);
        Assert.NotNull(saved.UpdatedUtc);
        Assert.Empty(harness.Activities.Outbound);
    }

    [Theory]
    [InlineData(PostVisibility.Public, PostVisibility.Public, "Create@outbox Update@follower Update@relay")]
    [InlineData(PostVisibility.Public, PostVisibility.Unlisted, "Create@outbox Delete@relay Update@follower")]
    [InlineData(PostVisibility.Public, PostVisibility.FollowersOnly, "Delete@relay Update@follower")]
    [InlineData(PostVisibility.Public, PostVisibility.Private, "Delete@follower Delete@relay")]
    [InlineData(PostVisibility.Private, PostVisibility.Public, "Create@follower Create@outbox Create@relay")]
    [InlineData(PostVisibility.FollowersOnly, PostVisibility.Unlisted, "Create@outbox Update@follower")]
    [InlineData(PostVisibility.Private, PostVisibility.Private, "")]
    public async Task UpdatePost_FederatesToServersThatHoldLoseOrGainThePost(PostVisibility from, PostVisibility to, string expected)
    {
        var harness = new PostingHarness();
        var post = OwnedPost(from);

        await harness.With(post).UpdatePostAsync(NewRequest(), post, new PostEdits(Visibility: to));

        Assert.Equal(expected, Describe(harness.Activities.Outbound));
        Assert.Equal([$"{post.Id}:create"], harness.Activities.Removed);
    }

    [Fact]
    public async Task UpdatePost_SendsTheEditedObject_WithItsUpdatedTime()
    {
        var harness = new PostingHarness();
        var post = OwnedPost(PostVisibility.Public);

        await harness.With(post).UpdatePostAsync(NewRequest(), post, new PostEdits(Caption: "edited"));

        var update = JsonDocument.Parse(harness.Activities.Outbound.First(a => a.Type == "Update").PayloadJson).RootElement;
        Assert.Equal("Update", update.GetProperty("type").GetString());
        Assert.Equal("<p>edited</p>", update.GetProperty("object").GetProperty("content").GetString());
        Assert.Equal(post.UpdatedUtc, update.GetProperty("object").GetProperty("updated").GetDateTimeOffset());
    }

    [Fact]
    public async Task UpdatePost_Delete_IsAddressedToTheAudienceThatHeldThePost()
    {
        var harness = new PostingHarness();
        var post = OwnedPost(PostVisibility.Public);

        await harness.With(post).UpdatePostAsync(NewRequest(), post, new PostEdits(Visibility: PostVisibility.Private));

        var delete = JsonDocument.Parse(harness.Activities.Outbound.First().PayloadJson).RootElement;
        Assert.Contains("https://www.w3.org/ns/activitystreams#Public", delete.GetProperty("to").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal("Tombstone", delete.GetProperty("object").GetProperty("type").GetString());
        Assert.Equal($"https://gallery.example/posts/{post.Id}", delete.GetProperty("object").GetProperty("id").GetString());
    }

    [Fact]
    public async Task DeletePost_RemovesPost_FederatesDelete_AndDeletesStoredImages()
    {
        var harness = new PostingHarness();
        var post = OwnedPost(PostVisibility.Public);
        harness.Images.Post = post;

        await harness.With(post).DeletePostAsync(NewRequest(), post);

        Assert.Equal([post.Id], harness.Images.Deleted);
        Assert.Equal("Delete@follower Delete@relay", Describe(harness.Activities.Outbound));
        Assert.Equal([$"{post.Id}:create"], harness.Activities.Removed);
        Assert.Equal(["k.png.w480.webp", "k.png.w960.webp", "k.png.w1600.webp", "k.png.w2400.webp", "k.png"], harness.Storage.Deleted);
    }

    [Fact]
    public async Task DeletePost_Private_DeletesImages_WithoutFederating()
    {
        var harness = new PostingHarness();
        var post = OwnedPost(PostVisibility.Private);
        harness.Images.Post = post;

        await harness.With(post).DeletePostAsync(NewRequest(), post);

        Assert.Empty(harness.Activities.Outbound);
        Assert.Equal(5, harness.Storage.Deleted.Count);
    }

    [Fact]
    public async Task DeletePost_DoesNothingElse_WhenAlreadyGone()
    {
        var harness = new PostingHarness();

        await harness.Service.DeletePostAsync(NewRequest(), OwnedPost(PostVisibility.Public));

        Assert.Empty(harness.Activities.Outbound);
        Assert.Empty(harness.Activities.Removed);
        Assert.Empty(harness.Storage.Deleted);
    }

    [Fact]
    public async Task Update_RequiresAuthentication()
    {
        var post = OwnedPost(PostVisibility.Public);
        var harness = new ApiHarness(viewer: null, post);

        Assert.IsType<UnauthorizedObjectResult>(await harness.Controller.Update(post.Id, new UpdatePostRequest("x", null, null, null), CancellationToken.None));
    }

    [Fact]
    public async Task Update_And_Delete_HideOtherUsersPosts()
    {
        var post = OwnedPost(PostVisibility.Public);
        var harness = new ApiHarness(viewer: new AuthUser(Guid.NewGuid(), "mallory", null, UserRole.User, null), post);

        Assert.IsType<NotFoundResult>(await harness.Controller.Update(post.Id, new UpdatePostRequest("x", null, null, null), CancellationToken.None));
        Assert.IsType<NotFoundResult>(await harness.Controller.Delete(post.Id, CancellationToken.None));
        Assert.Null(harness.Posting.LastEdits);
        Assert.Null(harness.Posting.DeletedPost);
    }

    [Fact]
    public async Task Update_ForwardsPerImageAltTexts_AndRefusesImagesFromElsewhere()
    {
        var post = OwnedPost(PostVisibility.Public);
        var harness = new ApiHarness(viewer: Alice, post);

        var foreign = await harness.Controller.Update(post.Id, new UpdatePostRequest(null, null, null, null, [new MediaAltTextEdit(Guid.NewGuid(), "x")]), CancellationToken.None);
        Assert.IsType<ObjectResult>(foreign);
        Assert.Null(harness.Posting.LastEdits);

        Assert.IsType<OkObjectResult>(await harness.Controller.Update(post.Id, new UpdatePostRequest(null, null, null, null, [new MediaAltTextEdit(post.Cover!.Id, null)]), CancellationToken.None));
        Assert.Equal("", harness.Posting.LastEdits!.MediaAltTexts![post.Cover.Id]);
    }

    [Fact]
    public async Task Update_ForwardsParsedEdits()
    {
        var post = OwnedPost(PostVisibility.Public);
        var harness = new ApiHarness(viewer: Alice, post);

        var result = await harness.Controller.Update(post.Id, new UpdatePostRequest("new", null, ["a"], "Followers"), CancellationToken.None);

        Assert.IsType<OkObjectResult>(result);
        Assert.Equal("new", harness.Posting.LastEdits!.Caption);
        Assert.Null(harness.Posting.LastEdits.AltText);
        Assert.Equal(["a"], harness.Posting.LastEdits.Tags);
        Assert.Equal(PostVisibility.FollowersOnly, harness.Posting.LastEdits.Visibility);
        Assert.Null(harness.Posting.LastEdits.Sensitive);
        Assert.Null(harness.Posting.LastEdits.ContentWarning);
    }

    [Fact]
    public async Task Update_CanTakeTheCaptionAway()
    {
        var post = OwnedPost(PostVisibility.Public);
        var harness = new ApiHarness(viewer: Alice, post);

        Assert.IsType<OkObjectResult>(await harness.Controller.Update(post.Id, new UpdatePostRequest("", null, null, null), CancellationToken.None));

        Assert.Equal("", harness.Posting.LastEdits!.Caption);
    }

    [Fact]
    public async Task Update_ForwardsSensitivity_AndShowsItInTheResponse()
    {
        var post = OwnedPost(PostVisibility.Public);
        post.SetSensitivity(true, "Snakes");
        var harness = new ApiHarness(viewer: Alice, post);

        var tooLong = await harness.Controller.Update(post.Id, new UpdatePostRequest(null, null, null, null, ContentWarning: new string('w', PostLimits.MaxContentWarningLength + 1)), CancellationToken.None);
        Assert.IsType<ObjectResult>(tooLong);
        Assert.Null(harness.Posting.LastEdits);

        var ok = Assert.IsType<OkObjectResult>(await harness.Controller.Update(post.Id, new UpdatePostRequest(null, null, null, null, Sensitive: true, ContentWarning: "Snakes"), CancellationToken.None));
        Assert.Equal((true, "Snakes"), (harness.Posting.LastEdits!.Sensitive, harness.Posting.LastEdits.ContentWarning));
        var body = Serialize(ok.Value!);
        Assert.True(body.GetProperty("Sensitive").GetBoolean());
        Assert.Equal("Snakes", body.GetProperty("ContentWarning").GetString());
    }

    [Theory]
    [InlineData("long caption")]
    [InlineData("long alt text")]
    [InlineData("unknown visibility")]
    [InlineData("blank visibility")]
    public async Task Update_RejectsInvalidInput(string problem)
    {
        var post = OwnedPost(PostVisibility.Public);
        var harness = new ApiHarness(viewer: Alice, post);
        var body = problem switch
        {
            "long caption" => new UpdatePostRequest(new string('a', PostLimits.MaxCaptionLength + 1), null, null, null),
            "long alt text" => new UpdatePostRequest(null, new string('a', PostLimits.MaxAltTextLength + 1), null, null),
            "unknown visibility" => new UpdatePostRequest(null, null, null, "everyone"),
            _ => new UpdatePostRequest(null, null, null, "")
        };

        Assert.IsType<ObjectResult>(await harness.Controller.Update(post.Id, body, CancellationToken.None));
        Assert.Null(harness.Posting.LastEdits);
    }

    [Fact]
    public async Task Delete_OwnPost_ReturnsNoContent()
    {
        var post = OwnedPost(PostVisibility.Public);
        var harness = new ApiHarness(viewer: Alice, post);

        Assert.IsType<NoContentResult>(await harness.Controller.Delete(post.Id, CancellationToken.None));
        Assert.Same(post, harness.Posting.DeletedPost);
    }

    [Fact]
    public async Task Delete_RequiresAuthentication()
    {
        var post = OwnedPost(PostVisibility.Public);

        Assert.IsType<UnauthorizedObjectResult>(await new ApiHarness(viewer: null, post).Controller.Delete(post.Id, CancellationToken.None));
    }

    [Fact]
    public async Task GetById_IncludesExif_OnlyWhenItHasValues()
    {
        var post = OwnedPost(PostVisibility.Public);
        post.Cover!.Exif = new PhotoExif { CameraModel = "TestCam 9" };
        var withExif = JsonSerializer.Serialize(Assert.IsType<OkObjectResult>(await new ApiHarness(null, post).Controller.GetById(post.Id, CancellationToken.None)).Value);
        post.Cover!.Exif = PhotoExif.Empty;
        var empty = JsonSerializer.Serialize(Assert.IsType<OkObjectResult>(await new ApiHarness(null, post).Controller.GetById(post.Id, CancellationToken.None)).Value);

        Assert.Contains("\"CameraModel\":\"TestCam 9\"", withExif);
        Assert.Contains("\"exif\":null", empty);
    }

    [Fact]
    public async Task GetById_IncludesTheAuthorsAvatar_AsAnAppPath()
    {
        var post = OwnedPost(PostVisibility.Public);
        post.Owner!.IconUrl = "2026/01/01/avatar.png";
        var withAvatar = JsonSerializer.Serialize(Assert.IsType<OkObjectResult>(await new ApiHarness(null, post).Controller.GetById(post.Id, CancellationToken.None)).Value);
        post.Owner.IconUrl = null;
        var without = JsonSerializer.Serialize(Assert.IsType<OkObjectResult>(await new ApiHarness(null, post).Controller.GetById(post.Id, CancellationToken.None)).Value);

        Assert.Contains("\"avatarUrl\":\"/api/users/alice/avatar?v=", withAvatar);
        Assert.Contains("\"displayName\":\"alice\"", withAvatar);
        Assert.DoesNotContain("avatar.png", withAvatar);
        Assert.Contains("\"avatarUrl\":null", without);
    }

    private static ImagePost OwnedPost(PostVisibility visibility)
    {
        var post = NewPost(visibility, []);
        post.OwnerId = Alice.Id;
        return post;
    }

    // Each activity as Type@destination, sorted so the assertion doesn't depend on queueing order.
    private static string Describe(IEnumerable<FederatedActivity> activities)
        => string.Join(" ", activities
            .Select(a => $"{a.Type}@{a.DestinationInbox switch { null => "outbox", "https://relay.example/inbox" => "relay", _ => "follower" }}")
            .Order(StringComparer.Ordinal));

    private static readonly AuthUser Alice = new(Guid.NewGuid(), "alice", "alice@example.com", UserRole.User, null);

    private static ImagePost NewPost(PostVisibility visibility, List<string> tags) => new()
    {
        Id = Guid.NewGuid(),
        // Watermarking is covered in WatermarkTests; these posts' owners don't watermark.
        Owner = new LocalUser { Username = "alice", WatermarkLicense = false },
        Caption = "c",
        Visibility = visibility,
        Tags = tags,
        Media = [new PostMedia { ObjectKey = "k.png", ContentType = "image/png" }]
    };

    private static HttpRequest NewRequest()
    {
        var context = new DefaultHttpContext();
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("gallery.example");
        return context.Request;
    }

    private static IFormFile NewFile()
    {
        var stream = new MemoryStream([1, 2, 3]);
        return new FormFile(stream, 0, 3, "file", "a.png") { Headers = new HeaderDictionary(), ContentType = "image/png" };
    }

    private static JsonElement Serialize(object value)
        => JsonSerializer.SerializeToElement(value);

    private sealed class PostingHarness
    {
        public FakeImages Images { get; } = new();
        public FakeActivities Activities { get; } = new();
        public RecordingRenditionQueue Renditions { get; } = new();
        public FakeStorage Storage { get; } = new();
        public ImagePostingService Service { get; }

        public PostingHarness(FakeImageProcessor? processor = null, PhotoExif? exif = null)
        {
            Service = new ImagePostingService(
                Storage,
                Images,
                Activities,
                new ActivityPubService(),
                new FakeUsers(),
                new FakeFollows(),
                new FakeRelay(),
                processor ?? new FakeImageProcessor(),
                new FixedMetadataReader(exif ?? PhotoExif.Empty),
                Renditions,
                NullLogger<ImagePostingService>.Instance,
                new FakeAnnounces(),
                new NoMentions());
        }

        /// <summary>The service, with <paramref name="post"/> as the one that's stored.</summary>
        public ImagePostingService With(ImagePost post)
        {
            Images.Post = post;
            return Service;
        }
    }

    private sealed class ApiHarness
    {
        public FakeImages Images { get; } = new();
        public FakePosting Posting { get; } = new();
        public ApiImagesController Controller { get; }

        public ApiHarness(AuthUser? viewer, ImagePost? post = null)
        {
            Images.Post = post;
            Controller = new ApiImagesController(Images, Posting, new FakeLikes(), new FakeAnnounces(), new FakeAuth(viewer), new NoFollows(), Microsoft.Extensions.Options.Options.Create(new Studiofed.Web.Options.PostOptions()), new NoBoosts(), new SubmissionKeys(TestInbox.NewDb()))
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
            };
        }
    }

    private sealed class FakeImages : IImageRepository
    {
        public List<ImagePost> Updated { get; } = [];
        public List<Guid> Deleted { get; } = [];

        public async Task<ImagePost?> UpdateAsync(Guid id, Func<ImagePost, Task> edit, Func<ImagePost, Task>? queue = null, Func<Task>? first = null, CancellationToken cancellationToken = default)
        {
            await (first?.Invoke() ?? Task.CompletedTask);
            if (Post?.Id != id)
            {
                return null;
            }

            await edit(Post);
            Updated.Add(Post);
            await (queue?.Invoke(Post) ?? Task.CompletedTask);
            return Post;
        }

        public async Task<bool> DeleteAsync(Guid id, Func<ImagePost, Task>? queue = null, CancellationToken cancellationToken = default)
        {
            Deleted.Add(id);
            if (Post?.Id != id)
            {
                return false;
            }

            await (queue?.Invoke(Post) ?? Task.CompletedTask);
            return true;
        }

        public Task<IReadOnlyList<PostMedia>> ListMissingExifAsync(int limit, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task SetExifAsync(Guid id, PhotoExif exif, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public List<ImagePost> Added { get; } = [];
        public ImagePost? Post { get; set; }
        public string? LastTag { get; private set; }
        public bool LastIncludeRestricted { get; private set; }

        public async Task<ImagePost> AddAsync(ImagePost post, Func<Task>? queue = null, CancellationToken cancellationToken = default)
        {
            Added.Add(post);
            await (queue?.Invoke() ?? Task.CompletedTask);
            return post;
        }

        public Task<IReadOnlyList<ImagePost>> ListPublicAsync(int limit, string? tag = null, DateTimeOffset? before = null, CancellationToken cancellationToken = default)
        {
            LastTag = tag;
            return Task.FromResult<IReadOnlyList<ImagePost>>([]);
        }

        public Task<IReadOnlyList<ImagePost>> ListForUserAsync(string username, int limit, PostAudience audience = PostAudience.Anyone, DateTimeOffset? before = null, CancellationToken cancellationToken = default)
        {
            LastIncludeRestricted = audience == PostAudience.Owner;
            return Task.FromResult<IReadOnlyList<ImagePost>>([]);
        }

        public Task<ImagePost?> FindAsync(Guid id, CancellationToken cancellationToken = default)
            => Task.FromResult(Post is not null && Post.Id == id ? Post : null);

        public (Guid? PreviousId, Guid? NextId) Adjacent { get; set; }
        public bool? LastAdjacentIncludeRestricted { get; private set; }

        public Task<(Guid? PreviousId, Guid? NextId)> FindAdjacentForOwnerAsync(ImagePost post, PostAudience audience, CancellationToken cancellationToken = default)
        {
            LastAdjacentIncludeRestricted = audience == PostAudience.Owner;
            return Task.FromResult(Adjacent);
        }

        public List<TagCount> Trending { get; } = [];
        public (DateTimeOffset Since, int Limit)? LastTrendingQuery { get; private set; }

        public Task<IReadOnlyList<TagCount>> ListTrendingTagsAsync(DateTimeOffset since, int limit, CancellationToken cancellationToken = default)
        {
            LastTrendingQuery = (since, limit);
            return Task.FromResult<IReadOnlyList<TagCount>>(Trending);
        }
    }

    private sealed class FakePosting : IImagePostingService
    {
        public PostEdits? LastEdits { get; private set; }
        public ImagePost? DeletedPost { get; private set; }

        public Task<ImagePost?> UpdatePostAsync(HttpRequest request, ImagePost post, PostEdits edits, CancellationToken cancellationToken = default)
        {
            LastEdits = edits;
            return Task.FromResult<ImagePost?>(post);
        }

        public Task DeletePostAsync(HttpRequest request, ImagePost post, CancellationToken cancellationToken = default)
        {
            DeletedPost = post;
            return Task.CompletedTask;
        }

        public PostVisibility? LastVisibility { get; private set; }
        public IReadOnlyList<string>? LastTags { get; private set; }
        public PostSensitivity? LastSensitivity { get; private set; }

        public Task<ImagePost> CreatePostAsync(HttpRequest request, string username, string caption, IReadOnlyList<NewMedia> media, PostVisibility visibility = PostVisibility.Public, IReadOnlyList<string>? tags = null, PostSensitivity? sensitivity = null, PhotoLicense? license = null, Action<Guid>? saving = null, CancellationToken cancellationToken = default)
        {
            LastVisibility = visibility;
            LastTags = tags;
            LastSensitivity = sensitivity;
            return Task.FromResult(new ImagePost { Visibility = visibility });
        }
    }

    private sealed class FakeAuth(AuthUser? viewer) : IAuthService
    {
        public Task<AuthUser?> GetUserFromBearerTokenAsync(string? authorizationHeader, CancellationToken cancellationToken = default)
            => Task.FromResult(viewer);

        public Task<AuthResult> LoginAsync(string usernameOrEmail, string password, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<string?> RequestPasswordResetAsync(string usernameOrEmail, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> ResetPasswordAsync(string resetToken, string newPassword, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> SetPasswordAsync(Guid userId, string newPassword, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class FakeStorage : IMediaStorage
    {
        public List<string> Deleted { get; } = [];

        public Task DeleteAsync(string objectKey, CancellationToken cancellationToken = default)
        {
            Deleted.Add(objectKey);
            return Task.CompletedTask;
        }

        public Task<string> SaveAsync(IFormFile file, CancellationToken cancellationToken = default) => Task.FromResult("k.png");
        public Task SaveObjectAsync(string objectKey, byte[] content, string contentType, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        // Every original has its four unmarked renditions stored.
        public Task<IReadOnlyList<string>> ListAsync(string prefix, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<string>>(prefix.EndsWith(".w", StringComparison.Ordinal) ? [.. MediaRenditionService.KeysFor(prefix[..^2])] : []);
        public Task<MediaObject?> OpenReadAsync(string objectKey, CancellationToken cancellationToken = default) => Task.FromResult<MediaObject?>(null);
    }

    private sealed class FakeUsers : IUserRepository
    {
        public Task<LocalUser?> FindByUsernameAsync(string username, CancellationToken cancellationToken = default)
            => Task.FromResult<LocalUser?>(new LocalUser { Id = Guid.NewGuid(), Username = username });

        public Task<LocalUser?> FindByIdAsync(Guid id, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<LocalUser?> FindByEmailAsync(string email, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<LocalUser> CreateAsync(LocalUser user, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<LocalUser> UpdateAsync(LocalUser user, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class FakeFollows : IFollowRequestRepository
    {
        // The repository leaves out followers on this server.
        public Task<IReadOnlyList<FollowerInbox>> ListFollowerInboxesAsync(IReadOnlyCollection<Guid> localUserIds, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<FollowerInbox>>([new("https://remote.example/inbox", "https://remote.example/inbox")]);

        public Task<IReadOnlyList<FollowRequest>> ListApprovedPageAsync(Guid localUserId, int skip, int take, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<FollowRequest>>([]);

        public Task<int> CountApprovedForUserAsync(Guid localUserId, CancellationToken cancellationToken = default)
            => Task.FromResult(0);

        public Task<IReadOnlyList<FollowRequest>> ListApprovedForUserAsync(string username, int limit, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<FollowRequest>>(
            [
                new FollowRequest { RemoteInbox = "https://remote.example/inbox" },
                // A follower on this server: nothing should be delivered to them over HTTP.
                new FollowRequest { FollowerUserId = Guid.NewGuid(), RemoteActorId = "https://studiofed.example/users/bob", RemoteInbox = "" }
            ]);

        public Task<FollowRequest> UpsertPendingAsync(FollowRequest request, Func<FollowRequest, bool, Task>? beforeSave = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<FollowRequest?> FindByIdAsync(Guid id, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<FollowRequest>> ListPendingAsync(int limit, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<FollowRequest>> ListPendingForUserAsync(Guid localUserId, int limit, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<FollowRequest?> DecideAsync(Guid id, Guid? localUserId, bool approve, string? reason, Func<FollowRequest, bool, Task> beforeSave, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> RemoveByRemoteActorAsync(Guid localUserId, string remoteActorId, Func<FollowRequest, Task>? beforeSave = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<FollowRequest>> ListApprovedForUserAsync(Guid localUserId, int limit, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class FakeRelay : IRelayService
    {
        public Task<IReadOnlyList<string>> ListRelayInboxesAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<string>>(["https://relay.example/inbox"]);

        public object BuildRelayActor(HttpRequest request, string? publicKeyPem) => throw new NotSupportedException();
        public Task ProcessRelayInboxAsync(HttpRequest request, string payloadJson, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<RelaySubscription>> ListSubscriptionsAsync(int limit, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class FakeActivities : IActivityRepository
    {
        public List<string> Removed { get; } = [];

        public Task<bool> RemoveOutboundAsync(string activityId, CancellationToken cancellationToken = default)
        {
            Removed.Add(activityId);
            return Task.FromResult(true);
        }

        public List<FederatedActivity> Outbound { get; } = [];

        public Task<FederatedActivity> AddOutboundAsync(FederatedActivity activity, CancellationToken cancellationToken = default)
        {
            Outbound.Add(activity);
            return Task.FromResult(activity);
        }

        public void QueueInbound(FederatedActivity activity)
        {
        }
        public Task<FederatedActivity?> FindByIdAsync(Guid id, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<FederatedActivity>> ListOutboxAsync(string username, int limit, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<FederatedActivity>> ListPendingOutboundAsync(int limit, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<FederatedActivity>> ListRecentAsync(int limit, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task MarkDeliveredAsync(Guid id, bool success, string? statusMessage, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<FederatedActivity>> ListReadyForRetryAsync(int limit, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task ScheduleRetryAsync(Guid id, int attemptNumber, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task MarkAsDeadLetterAsync(Guid id, string reason, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> RequeueDeadLetterAsync(Guid id, bool resetAttempts = false, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class FakeAnnounces : IAnnounceActivityRepository
    {
        public Task<AnnounceActivity> AddAsync(AnnounceActivity announce, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<AnnounceActivity>> GetByPostAsync(Guid postId, int limit, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<AnnounceActivity>>([]);
        public Task<int> CountByPostAsync(Guid postId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> RemoveAsync(Guid postId, string remoteActorId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
