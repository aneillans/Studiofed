using System.Net.Mail;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Studiofed.Web.Options;
using Studiofed.Web.Services;

namespace Studiofed.Web.Tests;

public sealed class OutgoingEmailsTests
{
    private const string Address = "alice@example.com";
    private readonly DbContextOptions<AppDbContext> _options = TestInbox.NewOptions();
    private readonly Sender _sender = new();
    private readonly Written _log = new();
    private readonly EmailOptions _email = new() { Enabled = true };

    // As after a restart: nothing but the database is kept from one to the next.
    private (AppDbContext Db, OutgoingEmails Emails) New()
    {
        var db = new AppDbContext(_options);
        return (db, new OutgoingEmails(db, _sender, Microsoft.Extensions.Options.Options.Create(_email), _log));
    }

    private async Task QueueAsync(DateTimeOffset? expires = null, bool bulk = false, string address = Address)
    {
        var (db, emails) = New();
        emails.Add(address, "Hello", "Text", expires, bulk);
        await db.SaveChangesAsync();
    }

    private async Task DueNowAsync()
    {
        var (db, _) = New();
        await db.OutgoingEmails.ForEachAsync(x => x.NextAttemptUtc = DateTimeOffset.UtcNow.AddSeconds(-1));
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task AnEmail_IsSentOnce_AndThenForgotten_AlsoAfterARestart()
    {
        await QueueAsync();

        Assert.True(await New().Emails.SendNextAsync());
        Assert.False(await New().Emails.SendNextAsync());

        Assert.Equal(Address, Assert.Single(_sender.Sent).To);
        Assert.Empty(New().Db.OutgoingEmails);
    }

    [Fact]
    public async Task AnEmail_ThatWasntSaved_IsntSent()
    {
        New().Emails.Add(Address, "Hello", "Text");

        Assert.False(await New().Emails.SendNextAsync());
    }

    [Fact]
    public async Task AnEmail_IsTriedAgainLater_WhenItCouldntBeSent()
    {
        await QueueAsync();
        _sender.Error = new SmtpException(SmtpStatusCode.ServiceNotAvailable, $"No room for {Address}");

        await New().Emails.SendNextAsync();

        var row = Assert.Single(New().Db.OutgoingEmails);
        Assert.Equal(1, row.Attempts);
        Assert.InRange(row.NextAttemptUtc, DateTimeOffset.UtcNow.AddSeconds(10), DateTimeOffset.UtcNow.AddSeconds(40));
        Assert.False(await New().Emails.SendNextAsync());

        _sender.Error = null;
        await DueNowAsync();
        await New().Emails.SendNextAsync();
        Assert.Single(_sender.Sent);
        // What the mail server said can have the address in it.
        Assert.DoesNotContain(Address, row.LastError);
        Assert.NotEmpty(_log.Lines);
        Assert.DoesNotContain(_log.Lines, x => x.Contains(Address));
    }

    [Theory]
    [InlineData(550, "5.1.1 No such user", true)]
    [InlineData(550, "5.1.10 Null MX", true)]
    // The rest can be about this server's settings.
    [InlineData(550, "No", false)]
    [InlineData(550, "5.1.8 Sender address rejected", false)]
    [InlineData(554, "5.7.1 Relay access denied", false)]
    [InlineData(554, "5.7.1 <host[10.5.1.2]>: Client host rejected", false)]
    [InlineData(554, "5.7.1 <host[5.1.1.7]>: Client host rejected", false)]
    [InlineData(535, "5.7.8 Authentication failed", false)]
    [InlineData(450, "4.1.1 Try later", false)]
    [InlineData(-1, "Failure sending mail.", false)]
    public async Task AnEmail_IsGivenUp_OnlyWhenThereIsNoSuchAddress(int status, string answer, bool given)
    {
        await QueueAsync();
        _sender.Error = new SmtpException((SmtpStatusCode)status, $"Mailbox unavailable. The server response was: {answer}");

        await New().Emails.SendNextAsync();

        Assert.Equal(given ? 0 : 1, New().Db.OutgoingEmails.Count());
    }

    [Fact]
    public async Task AnExpiredEmail_IsntSent()
    {
        await QueueAsync(DateTimeOffset.UtcNow.AddSeconds(-1));

        Assert.False(await New().Emails.SendNextAsync());
        Assert.Empty(_sender.Sent);
        await New().Emails.DropExpiredAsync();
        Assert.Empty(New().Db.OutgoingEmails);
    }

    [Fact]
    public async Task ANoticeToEveryone_GoesAfterOtherMail()
    {
        await QueueAsync(bulk: true, address: "everyone@example.com");
        await QueueAsync();

        Assert.True(await New().Emails.SendNextAsync());
        Assert.Equal(Address, Assert.Single(_sender.Sent).To);
    }

    [Fact]
    public async Task ARestartWhileSending_HoldsUpNoOtherEmail_AndThatOneOnlyBriefly()
    {
        await QueueAsync();
        await QueueAsync(bulk: true, address: "everyone@example.com");
        using var stopping = new CancellationTokenSource();
        _sender.OnSend = stopping.Cancel;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => New().Emails.SendNextAsync(stopping.Token));

        _sender.OnSend = null;
        Assert.True(await New().Emails.SendNextAsync());
        Assert.Equal("everyone@example.com", Assert.Single(_sender.Sent).To);
        Assert.InRange(New().Db.OutgoingEmails.Single().NextAttemptUtc, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddMinutes(2));
    }

    [Fact]
    public async Task AWrongSenderAddress_KeepsTheEmail()
    {
        await QueueAsync();
        var db = new AppDbContext(_options);
        var wrong = Microsoft.Extensions.Options.Options.Create(new EmailOptions { Enabled = true, SmtpHost = "localhost", FromAddress = "Studiofed noreply" });

        await new OutgoingEmails(db, new SmtpEmailSender(wrong), wrong, _log).SendNextAsync();

        Assert.Single(New().Db.OutgoingEmails);
    }

    [Fact]
    public async Task WithEmailOff_NothingIsKept_AndWhatWasWaits()
    {
        await QueueAsync();
        _email.Enabled = false;
        await QueueAsync();

        Assert.False(await New().Emails.SendNextAsync());
        Assert.Single(New().Db.OutgoingEmails);
    }

    [Fact]
    public async Task WithoutAMailServerSet_ItsNotTakenAsSent()
        => await Assert.ThrowsAsync<InvalidOperationException>(() => new SmtpEmailSender(Microsoft.Extensions.Options.Options.Create(_email)).SendAsync(new EmailMessage(Address, "Hello", "Text")));

    private sealed class Sender : IEmailSender
    {
        public List<EmailMessage> Sent { get; } = [];
        public Exception? Error { get; set; }
        public Action? OnSend { get; set; }

        public Task SendAsync(EmailMessage message, CancellationToken cancellationToken = default)
        {
            OnSend?.Invoke();
            cancellationToken.ThrowIfCancellationRequested();
            if (Error is not null)
            {
                return Task.FromException(Error);
            }

            Sent.Add(message);
            return Task.CompletedTask;
        }
    }

    private sealed class Written : ILogger<OutgoingEmails>
    {
        public List<string> Lines { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Lines.Add($"{formatter(state, exception)} {exception}");
    }
}
