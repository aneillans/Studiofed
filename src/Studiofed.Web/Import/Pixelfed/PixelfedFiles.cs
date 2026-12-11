namespace Studiofed.Web.Import.Pixelfed;

/// <summary>A stored Pixelfed file: its path under storage/app (such as public/m/_v2/…) and the URL Pixelfed served it at.</summary>
public sealed record PixelfedFile(string? Path, string? Url);

/// <summary>Reads Pixelfed's stored files (images and avatars) for the import.</summary>
public interface IPixelfedFiles
{
    /// <summary>The file's bytes, or null when no source has it (the reasons are logged).</summary>
    Task<byte[]?> ReadAsync(PixelfedFile file, CancellationToken cancellationToken = default);
}

/// <summary>
/// Tries, in order: the file under <c>mediaDir</c> (Pixelfed's storage/app folder, for servers that kept files on
/// disk), the URL Pixelfed stored (its cloud storage URL), the path under <c>mediaUrl</c>, and Pixelfed's own
/// /storage/ address.
/// </summary>
public sealed class PixelfedFiles(HttpClient http, string appUrl, string? mediaDir, string? mediaUrl, long maxBytes, ILogger logger) : IPixelfedFiles
{
    private const int Attempts = 3;

    public async Task<byte[]?> ReadAsync(PixelfedFile file, CancellationToken cancellationToken = default)
    {
        if (LocalPath(file.Path) is { } local)
        {
            if (File.Exists(local))
            {
                return await File.ReadAllBytesAsync(local, cancellationToken);
            }

            logger.LogDebug("{Path} is not under the media folder", file.Path);
        }

        foreach (var url in Urls(file))
        {
            if (await DownloadAsync(url, cancellationToken) is { } bytes)
            {
                return bytes;
            }
        }

        logger.LogWarning("Could not read {Path} ({Url}) from any source", file.Path, file.Url);
        return null;
    }

    /// <summary>The candidate URLs for a file, in the order they're tried.</summary>
    public IEnumerable<string> Urls(PixelfedFile file)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var url in Candidates())
        {
            if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp) && seen.Add(uri.AbsoluteUri))
            {
                yield return uri.AbsoluteUri;
            }
        }

        IEnumerable<string?> Candidates()
        {
            yield return file.Url;
            var path = file.Path?.TrimStart('/');
            if (string.IsNullOrEmpty(path))
            {
                yield break;
            }

            if (!string.IsNullOrWhiteSpace(mediaUrl))
            {
                yield return $"{mediaUrl.TrimEnd('/')}/{path}";
            }

            // Pixelfed links storage/app/public as public/storage.
            if (path.StartsWith("public/", StringComparison.Ordinal))
            {
                yield return $"{appUrl.TrimEnd('/')}/storage/{path["public/".Length..]}";
            }
        }
    }

    private string? LocalPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(mediaDir) || string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var root = System.IO.Path.GetFullPath(mediaDir);
        var full = System.IO.Path.GetFullPath(System.IO.Path.Combine(root, path.TrimStart('/')));
        return full.StartsWith(root.TrimEnd(System.IO.Path.DirectorySeparatorChar) + System.IO.Path.DirectorySeparatorChar, StringComparison.Ordinal) ? full : null;
    }

    private async Task<byte[]?> DownloadAsync(string url, CancellationToken cancellationToken)
    {
        for (var attempt = 1; attempt <= Attempts; attempt++)
        {
            try
            {
                using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                if ((int)response.StatusCode is 404 or 403 or 410)
                {
                    logger.LogDebug("{Url} answered {Status}", url, (int)response.StatusCode);
                    return null;
                }

                response.EnsureSuccessStatusCode();
                if (response.Content.Headers.ContentLength > maxBytes)
                {
                    logger.LogWarning("{Url} is larger than {Max} bytes", url, maxBytes);
                    return null;
                }

                await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
                using var buffer = new MemoryStream();
                var chunk = new byte[81920];
                int read;
                while ((read = await stream.ReadAsync(chunk, cancellationToken)) > 0)
                {
                    buffer.Write(chunk, 0, read);
                    if (buffer.Length > maxBytes)
                    {
                        logger.LogWarning("{Url} is larger than {Max} bytes", url, maxBytes);
                        return null;
                    }
                }

                return buffer.ToArray();
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
            {
                logger.LogDebug(ex, "Fetching {Url} failed (attempt {Attempt} of {Attempts})", url, attempt, Attempts);
                if (attempt < Attempts)
                {
                    await Task.Delay(TimeSpan.FromSeconds(attempt * 2), cancellationToken);
                }
            }
        }

        return null;
    }
}
