using Amazon.S3;
using Amazon.S3.Model;
using Studiofed.Web.Options;
using Microsoft.Extensions.Options;
using S3CannedACL = Amazon.S3.S3CannedACL;

namespace Studiofed.Web.Services;

public sealed class S3MediaStorage : IMediaStorage
{
    private readonly IAmazonS3 _s3;
    private readonly S3Options _options;

    public S3MediaStorage(IAmazonS3 s3, IOptions<S3Options> options)
    {
        _s3 = s3;
        _options = options.Value;
    }

    public async Task<string> SaveAsync(IFormFile file, CancellationToken cancellationToken = default)
    {
        if (file.Length <= 0)
        {
            throw new InvalidOperationException("File is empty.");
        }

        var extension = Path.GetExtension(file.FileName);
        if (string.IsNullOrWhiteSpace(extension))
        {
            extension = ".bin";
        }

        var objectKey = $"{DateTime.UtcNow:yyyy/MM/dd}/{Guid.NewGuid():N}{extension.ToLowerInvariant()}";

        await using var stream = file.OpenReadStream();
        var request = new PutObjectRequest
        {
            BucketName = _options.Bucket,
            Key = objectKey,
            InputStream = stream,
            ContentType = file.ContentType,
            AutoCloseStream = false,
            CannedACL = S3CannedACL.Private
        };

        await _s3.PutObjectAsync(request, cancellationToken);
        return objectKey;
    }

    public async Task SaveObjectAsync(string objectKey, byte[] content, string contentType, CancellationToken cancellationToken = default)
    {
        using var stream = new MemoryStream(content, writable: false);
        await _s3.PutObjectAsync(new PutObjectRequest
        {
            BucketName = _options.Bucket,
            Key = objectKey,
            InputStream = stream,
            ContentType = contentType,
            AutoCloseStream = false,
            CannedACL = S3CannedACL.Private
        }, cancellationToken);
    }

    public async Task<IReadOnlyList<string>> ListAsync(string prefix, CancellationToken cancellationToken = default)
    {
        var keys = new List<string>();
        var request = new ListObjectsV2Request { BucketName = _options.Bucket, Prefix = prefix };
        ListObjectsV2Response response;
        do
        {
            response = await _s3.ListObjectsV2Async(request, cancellationToken);
            keys.AddRange((response.S3Objects ?? []).Select(x => x.Key));
            request.ContinuationToken = response.NextContinuationToken;
        }
        while (response.IsTruncated == true);

        return keys;
    }

    public async Task DeleteAsync(string objectKey, CancellationToken cancellationToken = default)
        => await _s3.DeleteObjectAsync(new DeleteObjectRequest { BucketName = _options.Bucket, Key = objectKey }, cancellationToken);

    public async Task<MediaObject?> OpenReadAsync(string objectKey, CancellationToken cancellationToken = default)
    {
        try
        {
            var response = await _s3.GetObjectAsync(_options.Bucket, objectKey, cancellationToken);
            return new MediaObject(
                response.ResponseStream,
                response.Headers.ContentType,
                response.ContentLength,
                response.ETag,
                response.LastModified is { } modified ? new DateTimeOffset(modified.ToUniversalTime()) : null,
                response);
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }
    }
}
