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

    private static OpsModerationController Build(AppDbContext db, bool authorized)
        => new(new FixedOpsAuth(authorized), db) { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };

    private static AppDbContext NewDb()
        => new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private sealed class FixedOpsAuth(bool authorized) : IOpsAuthService
    {
        public Task<bool> IsAuthorizedAsync(HttpRequest request, CancellationToken cancellationToken = default) => Task.FromResult(authorized);
    }
}
