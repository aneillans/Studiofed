using Studiofed.Web.Controllers;
using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Studiofed.Web.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Studiofed.Web.Tests;

public sealed class OpsModerationControllerTests
{
    [Fact]
    public async Task Unblock_RemovesTheBlock()
    {
        var db = NewDb();
        var domain = new BlockedDomain { Domain = "bad.example" };
        var user = new BlockedUser { RemoteActorId = "https://bad.example/users/x" };
        db.BlockedDomains.Add(domain);
        db.BlockedUsers.Add(user);
        await db.SaveChangesAsync();
        var controller = Build(db, authorized: true);

        Assert.IsType<NoContentResult>(await controller.UnblockDomain(domain.Id, default));
        Assert.IsType<NoContentResult>(await controller.UnblockUser(user.Id, default));

        Assert.Empty(db.BlockedDomains);
        Assert.Empty(db.BlockedUsers);
        Assert.IsType<NotFoundResult>(await controller.UnblockDomain(domain.Id, default));
    }

    [Fact]
    public async Task Unblock_NeedsOpsAccess()
    {
        var db = NewDb();
        var domain = new BlockedDomain { Domain = "bad.example" };
        db.BlockedDomains.Add(domain);
        await db.SaveChangesAsync();

        Assert.IsType<UnauthorizedResult>(await Build(db, authorized: false).UnblockDomain(domain.Id, default));
        Assert.Single(db.BlockedDomains);
    }

    [Fact]
    public async Task Moderators_CanLiftUserBlocks_ButNotDomainBlocks()
    {
        var db = NewDb();
        var domain = new BlockedDomain { Domain = "bad.example" };
        var user = new BlockedUser { RemoteActorId = "https://bad.example/users/x" };
        db.BlockedDomains.Add(domain);
        db.BlockedUsers.Add(user);
        await db.SaveChangesAsync();
        var controller = Build(db, authorized: false, staff: true);

        Assert.IsType<UnauthorizedResult>(await controller.UnblockDomain(domain.Id, default));
        Assert.IsType<NoContentResult>(await controller.UnblockUser(user.Id, default));
        Assert.Single(db.BlockedDomains);
        Assert.Empty(db.BlockedUsers);
    }

    private static OpsModerationController Build(AppDbContext db, bool authorized, bool? staff = null)
        => new(new FixedOpsAuth(authorized, staff), db, TestDomainBlocks.For(db), new PublicUrls(InteractionKit.Options())) { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };

    private static AppDbContext NewDb()
        => new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    // A moderator is staff without being an admin: FixedOpsAuth(false, staff: true).
    private sealed class FixedOpsAuth(bool authorized, bool? staff = null) : IOpsAuthService
    {
        public Task<bool> IsAuthorizedAsync(HttpRequest request, CancellationToken cancellationToken = default) => Task.FromResult(authorized);
        public Task<bool> IsStaffAsync(HttpRequest request, CancellationToken cancellationToken = default) => Task.FromResult(staff ?? authorized);
    }
}
