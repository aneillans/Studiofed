using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Studiofed.Web.Options;
using Studiofed.Web.Services;

namespace Studiofed.Web.Tests;

public sealed class MediaUploadsTests
{
    private readonly AppDbContext _db = TestInbox.NewDb();
    private readonly Storage _storage = new();
    private readonly LocalUser _alice = new() { Username = "alice" };

    private MediaUploads Uploads => new(_db, _storage, Microsoft.Extensions.Options.Options.Create(new PostOptions()), NullLogger<MediaUploads>.Instance);

    [Fact]
    public async Task RemoveExpired_TakesEveryonesOldUploads_AndTheirFiles()
    {
        var gone = new LocalUser { Username = "gone", SuspendedUtc = DateTimeOffset.UtcNow };
        _db.LocalUsers.AddRange(_alice, gone);
        // More than it takes at a time.
        var old = Enumerable.Range(0, 230).Select(i => Add(i % 2 == 0 ? _alice : gone, hours: 26)).ToList();
        var opened = Add(_alice, hours: 24.5);
        var fresh = Add(_alice, hours: 1);
        await _db.SaveChangesAsync();

        Assert.Equal(old.Count, await Uploads.RemoveExpiredAsync());

        Assert.Equal(new[] { opened.Id, fresh.Id }.Order(), (await _db.PendingMedia.IgnoreQueryFilters().Select(x => x.Id).ToListAsync()).Order());
        Assert.Equal(new[] { opened.ObjectKey, fresh.ObjectKey }.Order(), _storage.Files.Order());
        Assert.Equal(0, await Uploads.RemoveExpiredAsync());
    }

    [Fact]
    public async Task RemoveExpired_TriesAgainLater_WhenAFileCantBeDeleted()
    {
        _db.LocalUsers.Add(_alice);
        var uploads = Enumerable.Range(0, 3).Select(_ => Add(_alice, hours: 48)).ToList();
        await _db.SaveChangesAsync();
        _storage.Broken = uploads[1].ObjectKey;

        Assert.Equal(2, await Uploads.RemoveExpiredAsync());
        Assert.Equal(uploads[1].Id, (await _db.PendingMedia.SingleAsync()).Id);

        _storage.Broken = null;
        Assert.Equal(1, await Uploads.RemoveExpiredAsync());
        Assert.Empty(_storage.Files);
    }

    [Fact]
    public async Task ExpiredUploads_DontCountTowardsHowManyCanWait()
    {
        _db.LocalUsers.Add(_alice);
        for (var i = 0; i < MediaUploads.MaxPending; i++)
        {
            Add(_alice, hours: 25);
        }

        await _db.SaveChangesAsync();

        var (media, error) = await Uploads.UploadAsync(_alice.Id, MastodonApiTests.Photo(), null);
        Assert.Null(error);
        Assert.NotNull(media);
    }

    private PendingMedia Add(LocalUser user, double hours)
    {
        var media = new PendingMedia { LocalUserId = user.Id, CreatedUtc = DateTimeOffset.UtcNow.AddHours(-hours) };
        media.ObjectKey = $"{MediaUploads.KeyPrefix}{media.Id:N}.jpg";
        _db.PendingMedia.Add(media);
        _storage.Files.Add(media.ObjectKey);
        return media;
    }

    private sealed class Storage : IMediaStorage
    {
        public HashSet<string> Files { get; } = [];
        public string? Broken { get; set; }

        public Task DeleteAsync(string objectKey, CancellationToken cancellationToken = default)
        {
            if (objectKey == Broken)
            {
                throw new IOException("Storage is down.");
            }

            Files.Remove(objectKey);
            return Task.CompletedTask;
        }

        public Task SaveObjectAsync(string objectKey, byte[] content, string contentType, CancellationToken cancellationToken = default)
        {
            Files.Add(objectKey);
            return Task.CompletedTask;
        }

        public Task<string> SaveAsync(IFormFile file, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<string>> ListAsync(string prefix, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<MediaObject?> OpenReadAsync(string objectKey, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
