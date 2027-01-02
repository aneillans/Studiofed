using System.Globalization;
using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Studiofed.Web.Options;
using Studiofed.Web.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.EntityFrameworkCore;

namespace Studiofed.Web.Tests;

public sealed class EmailNotificationServiceTests
{
    [Fact]
    public async Task QueuePasswordResetAsync_QueuesResetEmail()
    {
        var db = TestInbox.NewDb();
        var service = new EmailNotificationService(
            Outgoing(db),
            new FakeAdminRecipientResolver([]),
            Microsoft.Extensions.Options.Options.Create(new EmailOptions { PasswordResetBaseUrl = "https://spa.example/auth" }),
            NullLogger<EmailNotificationService>.Instance);

        await service.QueuePasswordResetAsync(
            new LocalUser { Username = "alice", Email = "alice@example.com" },
            "token-1",
            DateTimeOffset.Parse("2026-07-08T12:00:00Z", CultureInfo.InvariantCulture));

        var message = Assert.Single(Queued(db));
        Assert.Equal("alice@example.com", message.Recipient);
        Assert.Contains("token=token-1", message.Body);
    }

    [Fact]
    public async Task QueuePasswordResetAsync_LinksToTheSignInPage_WhenNoResetPageIsSet()
    {
        var db = TestInbox.NewDb();
        var service = new EmailNotificationService(
            Outgoing(db),
            new FakeAdminRecipientResolver([]),
            Microsoft.Extensions.Options.Options.Create(new EmailOptions()),
            NullLogger<EmailNotificationService>.Instance,
            Microsoft.Extensions.Options.Options.Create(new FederationOptions { PublicBaseUrl = "https://photos.example/" }));

        await service.QueuePasswordResetAsync(new LocalUser { Username = "alice", Email = "alice@example.com" }, "token-1", DateTimeOffset.UtcNow.AddHours(1));

        Assert.Contains("Reset link: https://photos.example/auth?token=token-1", Assert.Single(Queued(db)).Body);
    }

    [Fact]
    public async Task QueueRemoteModerationReportAsync_QueuesEmailForAllAdmins()
    {
        var db = TestInbox.NewDb();
        var service = new EmailNotificationService(
            Outgoing(db),
            new FakeAdminRecipientResolver(["admin1@example.com", "admin2@example.com"]),
            Microsoft.Extensions.Options.Options.Create(new EmailOptions { NotifyAdminsOnRemoteReport = true }),
            NullLogger<EmailNotificationService>.Instance);

        await service.QueueRemoteModerationReportAsync(
            "https://remote.example/users/mod",
            [
                new ReportNotice(new ModerationReport { Reason = "spam", TargetActorId = "https://studiofed.example/users/alice" }, ["Photo: https://studiofed.example/photo/1"]),
                new ReportNotice(new ModerationReport { Reason = "spam", TargetActorId = "https://studiofed.example/users/bob" }, [])
            ]);

        Assert.Equal(2, Queued(db).Count);
        Assert.All(Queued(db), msg => Assert.Contains("Photo: https://studiofed.example/photo/1", msg.Body));
        Assert.All(Queued(db), msg => Assert.Contains("Target: https://studiofed.example/users/bob", msg.Body));
        Assert.All(Queued(db), msg => Assert.Contains("remote moderation report", msg.Subject, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Emails_UseTheServersBrandedName()
    {
        var db = TestInbox.NewDb();
        var branding = new Branding(new Studiofed.Web.Data.AppDbContext(new Microsoft.EntityFrameworkCore.DbContextOptionsBuilder<Studiofed.Web.Data.AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options));
        await branding.SaveAsync(new BrandingEdit("Fox Photos", LandingModes.Default, null, null));
        var service = new EmailNotificationService(
            Outgoing(db),
            new FakeAdminRecipientResolver(["admin@example.com"]),
            Microsoft.Extensions.Options.Options.Create(new EmailOptions { NotifyAdminsOnRemoteReport = true }),
            NullLogger<EmailNotificationService>.Instance,
            branding: branding);

        await service.QueuePasswordResetAsync(new LocalUser { Username = "alice", Email = "alice@example.com" }, "token-1", DateTimeOffset.UtcNow);
        await service.QueueRemoteModerationReportAsync("https://remote.example/users/bob", [new ReportNotice(new ModerationReport { Id = Guid.NewGuid(), Reason = "spam" }, [])]);

        Assert.Equal(["Fox Photos password reset", "Fox Photos remote moderation report received"], Queued(db).Select(x => x.Subject));
        Assert.Contains("your Fox Photos account", Queued(db)[0].Body);
        Assert.Contains("your Fox Photos instance", Queued(db)[1].Body);
        Assert.DoesNotContain(Queued(db), x => x.Subject.Contains("Studiofed") || x.Body.Contains("Studiofed"));
    }

    private static OutgoingEmails Outgoing(AppDbContext db)
        => new(db, null!, Microsoft.Extensions.Options.Options.Create(new EmailOptions { Enabled = true }), NullLogger<OutgoingEmails>.Instance);

    private static List<OutgoingEmail> Queued(AppDbContext db) => db.OutgoingEmails.Local.OrderBy(x => x.CreatedUtc).ToList();

    private sealed class FakeAdminRecipientResolver(IReadOnlyList<string> recipients) : IAdminRecipientResolver
    {
        public Task<IReadOnlyList<string>> GetAdminRecipientsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(recipients);
    }
}

