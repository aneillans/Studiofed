using Amazon.S3;
using Amazon.S3.Model;
using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Studiofed.Web.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Studiofed.Web.Services;

public sealed class DataSeeder(
    AppDbContext dbContext,
    IOptions<FederationOptions> federationOptions,
    IOptions<S3Options> s3Options,
    IAmazonS3 s3,
    IClusterLock clusterLock,
    ILogger<DataSeeder> logger)
{
    /// <summary>
    /// Applies pending migrations (when <paramref name="migrate"/>), then makes sure the default admin, the instance
    /// actor's keys and the media bucket exist. Replicas starting together take turns, so only the first does the work.
    /// </summary>
    public async Task SeedAsync(bool migrate = true, CancellationToken cancellationToken = default)
    {
        await using var held = await clusterLock.AcquireAsync("migrate-and-seed", cancellationToken);
        if (migrate)
        {
            await dbContext.Database.MigrateAsync(cancellationToken);
        }

        var adminUsername = federationOptions.Value.DefaultAdminUsername;
        if (!await dbContext.LocalUsers.IgnoreQueryFilters().AnyAsync(x => x.Username == adminUsername, cancellationToken))
        {
            var admin = new LocalUser
            {
                Username = adminUsername,
                DisplayName = "Studiofed Admin",
                Summary = "Default local administrator account",
                Role = UserRole.Admin
            };
            UserKeys.EnsureFor(admin);
            dbContext.LocalUsers.Add(admin);

            await dbContext.SaveChangesAsync(cancellationToken);
            logger.LogInformation("Seeded default admin user '{Username}'.", adminUsername);
        }

        await new InstanceActor(dbContext).GetKeyAsync(cancellationToken);

        // Accounts made before every account got keys (through sign-up or the admin API) can't sign anything
        // they send, so their deliveries fail. Give them keys now.
        var keyless = await dbContext.LocalUsers
            .Where(x => x.PrivateKeyPem == null || x.PrivateKeyPem == "" || x.PublicKeyPem == null || x.PublicKeyPem == "")
            .ToListAsync(cancellationToken);
        foreach (var user in keyless)
        {
            UserKeys.EnsureFor(user);
        }

        if (keyless.Count > 0)
        {
            await dbContext.SaveChangesAsync(cancellationToken);
            logger.LogInformation("Generated signing keys for {Count} accounts that had none.", keyless.Count);
        }

        var bucket = s3Options.Value.Bucket;
        try
        {
            await s3.GetBucketLocationAsync(bucket, cancellationToken);
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            await s3.PutBucketAsync(bucket, cancellationToken);
            logger.LogInformation("Created S3 bucket '{Bucket}'.", bucket);
        }
    }
}
