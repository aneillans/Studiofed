namespace Studiofed.Web.Services;

public interface IMediaStorage
{
    Task<string> SaveAsync(IFormFile file, CancellationToken cancellationToken = default);

    /// <summary>Stores content the server produced itself (such as a rendition) under a key it chose.</summary>
    Task SaveObjectAsync(string objectKey, byte[] content, string contentType, CancellationToken cancellationToken = default);

    /// <summary>The keys of every stored object whose key starts with <paramref name="prefix"/>.</summary>
    Task<IReadOnlyList<string>> ListAsync(string prefix, CancellationToken cancellationToken = default);

    /// <summary>Deletes an object. Deleting one that doesn't exist is not an error.</summary>
    Task DeleteAsync(string objectKey, CancellationToken cancellationToken = default);

    /// <summary>
    /// Opens a stored object for reading. Returns <c>null</c> when the object does not exist.
    /// The caller must dispose the returned <see cref="MediaObject"/>.
    /// </summary>
    Task<MediaObject?> OpenReadAsync(string objectKey, CancellationToken cancellationToken = default);
}

public sealed class MediaObject(Stream content, string? contentType, long? length, string? eTag, DateTimeOffset? lastModified, IDisposable? owner = null) : IDisposable
{
    public Stream Content { get; } = content;
    public string? ContentType { get; } = contentType;
    public long? Length { get; } = length;
    public string? ETag { get; } = eTag;
    public DateTimeOffset? LastModified { get; } = lastModified;

    public void Dispose()
    {
        Content.Dispose();
        owner?.Dispose();
    }
}
