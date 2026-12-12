using Studiofed.Web.Controllers;
using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Studiofed.Web.Options;
using Studiofed.Web.Services;
using static Studiofed.Web.Tests.InteractionKit;

namespace Studiofed.Web.Tests;

public sealed class TimelinesTests
{
    [Fact]
    public async Task Federated_IsEveryPublicPostKnownHere_NewestFirst()
    {
        var db = TestInbox.NewDb();
        var alice = AddUser(db, "alice");
        var localPublic = AddPost(db, alice);
        AddPost(db, alice, PostVisibility.Unlisted);
        AddPost(db, alice, PostVisibility.Private);
        var relayed = AddRemotePost(db);
        relayed.RelayedUtc = DateTimeOffset.UtcNow;
        relayed.PublishedUtc = localPublic.CreatedUtc.AddSeconds(1);
        AddRemotePost(db, RemotePostVisibility.Unlisted);
        AddRemotePost(db, RemotePostVisibility.FollowersOnly);
        await db.SaveChangesAsync();

        var rows = JsonArray(await Timelines(db, viewer: null).Federated(cancellationToken: CancellationToken.None));

        Assert.Equal([relayed.Id.ToString(), localPublic.Id.ToString()], rows.Select(r => r.GetProperty("id").GetString()));
        Assert.True(rows[0].GetProperty("remote").GetBoolean());
    }

    [Fact]
    public async Task Federated_LeavesOutBlockedServers_AndPagesWithBefore()
    {
        var db = TestInbox.NewDb();
        var older = AddRemotePost(db);
        older.PublishedUtc = DateTimeOffset.UtcNow.AddHours(-2);
        var newer = AddRemotePost(db);
        await db.SaveChangesAsync();

        var page = JsonArray(await Timelines(db, null).Federated(limit: 1, cancellationToken: CancellationToken.None));
        Assert.Equal(newer.Id.ToString(), page.Single().GetProperty("id").GetString());
        var next = JsonArray(await Timelines(db, null).Federated(limit: 1, before: newer.PublishedUtc, cancellationToken: CancellationToken.None));
        Assert.Equal(older.Id.ToString(), next.Single().GetProperty("id").GetString());

        db.BlockedDomains.Add(new BlockedDomain { Domain = "remote.example", Reason = "test" });
        await db.SaveChangesAsync();
        Assert.Empty(JsonArray(await Timelines(db, null).Federated(cancellationToken: CancellationToken.None)));
    }

    [Fact]
    public async Task Federated_ShowsSignedOutVisitorsOnlyThisServer_WhenRemoteContentNeedsSignIn()
    {
        var db = TestInbox.NewDb();
        var alice = AddUser(db, "alice");
        var local = AddPost(db, alice);
        AddRemotePost(db);
        var options = Microsoft.Extensions.Options.Options.Create(new FederationOptions { PublicBaseUrl = Base, RemoteContentAccess = RemoteContentAccess.Authenticated });

        var signedOut = JsonArray(await Timelines(db, null, options).Federated(cancellationToken: CancellationToken.None));
        Assert.Equal(local.Id.ToString(), signedOut.Single().GetProperty("id").GetString());

        var signedIn = JsonArray(await Timelines(db, alice, options).Federated(cancellationToken: CancellationToken.None));
        Assert.Equal(2, signedIn.Count);
    }

    private static ApiTimelinesController Timelines(AppDbContext db, LocalUser? viewer, Microsoft.Extensions.Options.IOptions<FederationOptions>? options = null)
        => new(db, new PostgresImageRepository(db), new Viewers(viewer), TestLikes.For(db), TestBoosts.For(db), options ?? InteractionKit.Options())
        {
            ControllerContext = Context()
        };
}
