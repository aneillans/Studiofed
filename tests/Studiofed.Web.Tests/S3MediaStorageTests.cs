using System.Net;
using System.Text;
using Amazon.S3;
using Amazon.S3.Model;
using Studiofed.Web.Options;
using Studiofed.Web.Services;
using Microsoft.AspNetCore.Http;

namespace Studiofed.Web.Tests;

public sealed class S3MediaStorageTests
{
    [Fact]
    public async Task Save_UploadsPrivately_ToConfiguredBucket_WithDatedKeyAndLowercasedExtension()
    {
        PutObjectRequest? sent = null;
        var storage = Build(m => m["PutObjectAsync"] = a =>
        {
            sent = (PutObjectRequest)a[0]!;
            return Task.FromResult(new PutObjectResponse());
        });

        var key = await storage.SaveAsync(File("photo.JPG", "image/jpeg", "bytes"));

        Assert.Equal(key, sent!.Key);
        Assert.Equal("images", sent.BucketName);
        Assert.Equal(S3CannedACL.Private, sent.CannedACL);
        Assert.Equal("image/jpeg", sent.ContentType);
        Assert.Matches(@"^\d{4}/\d{2}/\d{2}/[0-9a-f]{32}\.jpg$", key);
    }

    [Fact]
    public async Task Save_NeverUsesTheClientFileNameInTheKey()
    {
        var storage = Build(m => m["PutObjectAsync"] = _ => Task.FromResult(new PutObjectResponse()));

        var key = await storage.SaveAsync(File("../../etc/passwd.png", "image/png", "x"));

        Assert.DoesNotContain("passwd", key);
        Assert.DoesNotContain("..", key);
        Assert.EndsWith(".png", key);
    }

    [Fact]
    public async Task Save_FallsBackToBinExtension_AndGeneratesUniqueKeys()
    {
        var storage = Build(m => m["PutObjectAsync"] = _ => Task.FromResult(new PutObjectResponse()));

        var a = await storage.SaveAsync(File("noextension", "image/png", "x"));
        var b = await storage.SaveAsync(File("noextension", "image/png", "x"));

        Assert.EndsWith(".bin", a);
        Assert.NotEqual(a, b);
    }

    [Fact]
    public async Task Save_RejectsEmptyFiles_WithoutCallingStorage()
    {
        var storage = Build(_ => { });

        await Assert.ThrowsAsync<InvalidOperationException>(() => storage.SaveAsync(File("a.png", "image/png", "")));
    }

    [Fact]
    public async Task OpenRead_ReturnsNull_WhenObjectMissing()
    {
        var storage = Build(m => m["GetObjectAsync"] = _ =>
            Task.FromException<GetObjectResponse>(new AmazonS3Exception("missing", Amazon.Runtime.ErrorType.Sender, "NoSuchKey", "req", HttpStatusCode.NotFound)));

        Assert.Null(await storage.OpenReadAsync("2026/01/01/none.png"));
    }

    [Fact]
    public async Task OpenRead_PropagatesNonNotFoundErrors()
    {
        var storage = Build(m => m["GetObjectAsync"] = _ =>
            Task.FromException<GetObjectResponse>(new AmazonS3Exception("denied", Amazon.Runtime.ErrorType.Sender, "AccessDenied", "req", HttpStatusCode.Forbidden)));

        await Assert.ThrowsAsync<AmazonS3Exception>(() => storage.OpenReadAsync("k.png"));
    }

    [Fact]
    public async Task Save_ThroughRealS3Client_RunsTheSdkChecksumPipeline()
    {
        // The other tests stub IAmazonS3, so the SDK pipeline never runs. A real client computes upload
        // checksums with System.IO.Hashing, which AWSSDK.Core 4.1.2 omits from its net11.0 dependencies.
        var port = GetFreePort();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();

        string? method = null;
        string? path = null;
        var serve = Task.Run(async () =>
        {
            var context = await listener.GetContextAsync();
            method = context.Request.HttpMethod;
            path = context.Request.Url!.AbsolutePath;
            await context.Request.InputStream.CopyToAsync(Stream.Null);
            context.Response.StatusCode = 200;
            context.Response.AddHeader("ETag", "\"stub\"");
            context.Response.Close();
        });

        using var client = new AmazonS3Client(
            new Amazon.Runtime.BasicAWSCredentials("key", "secret"),
            new AmazonS3Config { ServiceURL = $"http://127.0.0.1:{port}", ForcePathStyle = true, MaxErrorRetry = 0 });
        var storage = new S3MediaStorage(client, Microsoft.Extensions.Options.Options.Create(new S3Options { Bucket = "images" }));

        var key = await storage.SaveAsync(File("photo.png", "image/png", "bytes"));
        await serve.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal("PUT", method);
        Assert.Equal($"/images/{key}", path);
    }

    private static int GetFreePort()
    {
        using var socket = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        socket.Start();
        return ((IPEndPoint)socket.LocalEndpoint).Port;
    }

    private static S3MediaStorage Build(Action<Dictionary<string, Func<object?[], object?>>> configure)
        => new(StubProxy.Create<IAmazonS3>(configure), Microsoft.Extensions.Options.Options.Create(new S3Options { Bucket = "images" }));

    private static IFormFile File(string name, string contentType, string content)
    {
        var bytes = Encoding.UTF8.GetBytes(content);
        return new FormFile(new MemoryStream(bytes), 0, bytes.Length, "file", name) { Headers = new HeaderDictionary(), ContentType = contentType };
    }
}
