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
        var queue = new FakeEmailQueue();
        var service = new EmailNotificationService(
            queue,
            new FakeAdminRecipientResolver([]),
            Microsoft.Extensions.Options.Options.Create(new EmailOptions { PasswordResetBaseUrl = "https://spa.example/auth" }),
            NullLogger<EmailNotificationService>.Instance);

        await service.QueuePasswordResetAsync(
            new LocalUser { Username = "alice", Email = "alice@example.com" },
            "token-1",
            DateTimeOffset.Parse("2026-07-08T12:00:00Z"));

        var message = Assert.Single(queue.Messages);
        Assert.Equal("alice@example.com", message.To);
        Assert.Contains("token=token-1", message.BodyText);
    }

    [Fact]
    public async Task QueuePasswordResetAsync_LinksToTheSignInPage_WhenNoResetPageIsSet()
    {
        var queue = new FakeEmailQueue();
        var service = new EmailNotificationService(
            queue,
            new FakeAdminRecipientResolver([]),
            Microsoft.Extensions.Options.Options.Create(new EmailOptions()),
            NullLogger<EmailNotificationService>.Instance,
            Microsoft.Extensions.Options.Options.Create(new FederationOptions { PublicBaseUrl = "https://photos.example/" }));

        await service.QueuePasswordResetAsync(new LocalUser { Username = "alice", Email = "alice@example.com" }, "token-1", DateTimeOffset.UtcNow.AddHours(1));

        Assert.Contains("Reset link: https://photos.example/auth?token=token-1", Assert.Single(queue.Messages).BodyText);
    }

    [Fact]
    public async Task QueueRemoteModerationReportAsync_QueuesEmailForAllAdmins()
    {
        var queue = new FakeEmailQueue();
        var service = new EmailNotificationService(
            queue,
            new FakeAdminRecipientResolver(["admin1@example.com", "admin2@example.com"]),
            Microsoft.Extensions.Options.Options.Create(new EmailOptions { NotifyAdminsOnRemoteReport = true }),
            NullLogger<EmailNotificationService>.Instance);

        await service.QueueRemoteModerationReportAsync(
            new ModerationReport { Reason = "spam" },
            "https://remote.example/users/mod",
            "https://remote.example/posts/123");

        Assert.Equal(2, queue.Messages.Count);
        Assert.All(queue.Messages, msg => Assert.Contains("remote moderation report", msg.Subject, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Emails_UseTheServersBrandedName()
    {
        var queue = new FakeEmailQueue();
        var branding = new Branding(new Studiofed.Web.Data.AppDbContext(new Microsoft.EntityFrameworkCore.DbContextOptionsBuilder<Studiofed.Web.Data.AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options));
        await branding.SaveAsync(new BrandingEdit("Fox Photos", LandingModes.Default, null, null));
        var service = new EmailNotificationService(
            queue,
            new FakeAdminRecipientResolver(["admin@example.com"]),
            Microsoft.Extensions.Options.Options.Create(new EmailOptions { NotifyAdminsOnRemoteReport = true }),
            NullLogger<EmailNotificationService>.Instance,
            branding: branding);

        await service.QueuePasswordResetAsync(new LocalUser { Username = "alice", Email = "alice@example.com" }, "token-1", DateTimeOffset.UtcNow);
        await service.QueueRemoteModerationReportAsync(new ModerationReport { Id = Guid.NewGuid(), Reason = "spam" }, "https://remote.example/users/bob", null);

        Assert.Equal(["Fox Photos password reset", "Fox Photos remote moderation report received"], queue.Messages.Select(x => x.Subject));
        Assert.Contains("your Fox Photos account", queue.Messages[0].BodyText);
        Assert.Contains("your Fox Photos instance", queue.Messages[1].BodyText);
        Assert.DoesNotContain(queue.Messages, x => x.Subject.Contains("Studiofed") || x.BodyText.Contains("Studiofed"));
    }

    private sealed class FakeEmailQueue : IEmailQueue
    {
        public List<EmailMessage> Messages { get; } = [];

        public bool TryQueue(EmailMessage message)
        {
            Messages.Add(message);
            return true;
        }

        public async IAsyncEnumerable<EmailMessage> DequeueAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.CompletedTask;
            yield break;
        }
    }

    private sealed class FakeAdminRecipientResolver(IReadOnlyList<string> recipients) : IAdminRecipientResolver
    {
        public Task<IReadOnlyList<string>> GetAdminRecipientsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(recipients);
    }
}

