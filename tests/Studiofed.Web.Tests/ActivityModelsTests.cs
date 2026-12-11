using Studiofed.Web.Models;

namespace Studiofed.Web.Tests;

public sealed class ActivityModelsTests
{
    [Fact]
    public void LikeActivity_InitializesIds()
    {
        var like = new LikeActivity
        {
            PostId = Guid.NewGuid(),
            RemoteActorId = "https://mastodon.social/users/bob",
            ActivityId = "https://mastodon.social/objects/12345"
        };

        Assert.NotEqual(Guid.Empty, like.Id);
        Assert.NotEqual(Guid.Empty, like.PostId);
    }

    [Fact]
    public void AnnounceActivity_SupportsContent()
    {
        var announce = new AnnounceActivity
        {
            PostId = Guid.NewGuid(),
            RemoteActorId = "https://pixelfed.social/users/charlie",
            ActivityId = "https://pixelfed.social/objects/99999",
            Content = "Great photo!"
        };

        Assert.Equal("Great photo!", announce.Content);
    }

    [Fact]
    public void DeleteActivity_TracksDeletedObject()
    {
        var deleteActivity = new DeleteActivity
        {
            ActorId = "https://example.com/users/alice",
            ActivityId = "https://example.com/activities/delete/1",
            DeletedObjectId = "https://example.com/posts/post123"
        };

        Assert.NotEmpty(deleteActivity.DeletedObjectId);
        Assert.Null(deleteActivity.PostId);
    }

    [Fact]
    public void UpdateActivity_StoresUpdatedContent()
    {
        var updateActivity = new UpdateActivity
        {
            PostId = Guid.NewGuid(),
            ActorId = "https://example.com/users/alice",
            ActivityId = "https://example.com/activities/update/1",
            UpdatedObjectId = "https://example.com/posts/post123",
            UpdatedContent = "Updated caption text"
        };

        Assert.Equal("Updated caption text", updateActivity.UpdatedContent);
    }

    [Fact]
    public void UndoActivity_TracksOriginalActivity()
    {
        var undoActivity = new UndoActivity
        {
            ActorId = "https://example.com/users/alice",
            ActivityId = "https://example.com/activities/undo/1",
            UndoActivityType = "Like",
            UndoActivityId = "https://example.com/activities/like/1"
        };

        Assert.Equal("Like", undoActivity.UndoActivityType);
        Assert.NotEmpty(undoActivity.UndoActivityId);
    }

    [Fact]
    public void LocalUser_GeneratesNewId()
    {
        var user1 = new LocalUser { Username = "alice" };
        var user2 = new LocalUser { Username = "bob" };

        Assert.NotEqual(Guid.Empty, user1.Id);
        Assert.NotEqual(Guid.Empty, user2.Id);
        Assert.NotEqual(user1.Id, user2.Id);
    }

    [Fact]
    public void FederatedActivity_TracksDeliveryState()
    {
        var activity = new FederatedActivity
        {
            ActivityId = "https://example.com/activities/1",
            Username = "alice",
            Type = "Create",
            Direction = ActivityDirection.Outbound,
            DestinationInbox = "https://remote.com/inbox",
            DeliveryStatus = "pending"
        };

        Assert.Equal("pending", activity.DeliveryStatus);
        Assert.Equal(0, activity.DeliveryAttempts);
        Assert.Null(activity.DeliveredUtc);
        Assert.Null(activity.NextRetryUtc);
        Assert.Empty(activity.DeliveryLogs);
    }
}

