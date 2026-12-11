using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Studiofed.Web.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Studiofed.Web.Tests;

public sealed class HealthTests
{
    [Fact]
    public async Task ResponseWriter_ReportsStatusAndCheckNames_WithoutExceptionDetails()
    {
        var report = new HealthReport(
            new Dictionary<string, HealthReportEntry>
            {
                ["postgres"] = new(HealthStatus.Healthy, null, TimeSpan.FromMilliseconds(3), null, null),
                ["valkey"] = new(HealthStatus.Unhealthy, "boom", TimeSpan.FromMilliseconds(5), new InvalidOperationException("secret host:6379"), null)
            },
            TimeSpan.FromMilliseconds(8));
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();

        await HealthResponseWriter.WriteAsync(context, report);

        context.Response.Body.Position = 0;
        var text = await new StreamReader(context.Response.Body).ReadToEndAsync();
        using var json = JsonDocument.Parse(text);
        Assert.Equal("unhealthy", json.RootElement.GetProperty("status").GetString());
        var checks = json.RootElement.GetProperty("checks").EnumerateArray().ToList();
        Assert.Equal(2, checks.Count);
        Assert.Equal("valkey", checks[1].GetProperty("name").GetString());
        Assert.Equal("unhealthy", checks[1].GetProperty("status").GetString());
        Assert.DoesNotContain("secret", text);
        Assert.DoesNotContain("boom", text);
        Assert.StartsWith("application/json", context.Response.ContentType);
    }
}

public sealed class DependencyHealthCheckTests
{
    [Fact]
    public async Task Postgres_IsHealthy_WhenDatabaseReachable()
    {
        var db = new Studiofed.Web.Data.AppDbContext(new Microsoft.EntityFrameworkCore.DbContextOptionsBuilder<Studiofed.Web.Data.AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

        var result = await new PostgresHealthCheck(db).CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Healthy, result.Status);
    }

    [Fact]
    public async Task Valkey_IsHealthy_WhenPingSucceeds_AndThrowsWhenItFails()
    {
        var ok = StubProxy.Create<StackExchange.Redis.IConnectionMultiplexer>(m =>
            m["GetDatabase"] = _ => StubProxy.Create<StackExchange.Redis.IDatabase>(d => d["PingAsync"] = _ => Task.FromResult(TimeSpan.Zero)));
        var down = StubProxy.Create<StackExchange.Redis.IConnectionMultiplexer>(m =>
            m["GetDatabase"] = _ => StubProxy.Create<StackExchange.Redis.IDatabase>(d => d["PingAsync"] = _ => Task.FromException<TimeSpan>(new InvalidOperationException("down"))));

        Assert.Equal(HealthStatus.Healthy, (await new ValkeyHealthCheck(ok).CheckHealthAsync(new HealthCheckContext())).Status);
        await Assert.ThrowsAsync<InvalidOperationException>(() => new ValkeyHealthCheck(down).CheckHealthAsync(new HealthCheckContext()));
    }

    [Fact]
    public async Task Storage_ChecksTheConfiguredBucket()
    {
        string? bucket = null;
        var s3 = StubProxy.Create<Amazon.S3.IAmazonS3>(m => m["ListObjectsV2Async"] = a =>
        {
            bucket = ((Amazon.S3.Model.ListObjectsV2Request)a[0]!).BucketName;
            return Task.FromResult(new Amazon.S3.Model.ListObjectsV2Response());
        });

        var result = await new StorageHealthCheck(s3, Microsoft.Extensions.Options.Options.Create(new Studiofed.Web.Options.S3Options { Bucket = "pics" }))
            .CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Healthy, result.Status);
        Assert.Equal("pics", bucket);
    }
}
